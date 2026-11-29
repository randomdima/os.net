# PS/2 keyboard input path

How a key press becomes a character read by a kernel shell or an app's stdin: boot-time setup, the interrupt path, and the consumer side.

Diagrams are Mermaid; GitHub and GitLab render them natively, VS Code preview needs the `bierner.markdown-mermaid` extension.

## Overview

```mermaid
flowchart TB
  subgraph HW["Hardware"]
    direction LR
    KB["Keyboard MCU"] -->|"set 2, serial"| I8042["i8042<br/>translate to set 1<br/>1-byte output buffer"]
    I8042 -->|"IRQ1, edge"| IOAPIC["IOAPIC"]
    IOAPIC -->|"vector 0x21"| LAPIC["LAPIC"]
  end
  subgraph ASM["boot/entry.S"]
    direction LR
    STUB["ISR stub 0x21"] --> COMMON["isr_common<br/>InterruptFrame + XSAVE"]
  end
  subgraph MANAGED["Interrupt handler: IF = 0, KernelLock held"]
    direction LR
    DISPATCH["Interrupts.Dispatch"] --> ONINT["Ps2Keyboard.OnInterrupt"]
    ONINT --> DECODE["Decode"]
    DECODE --> PUSH["ConsoleInput.Push"]
  end
  subgraph THREAD["Reader thread"]
    direction LR
    READ["ConsoleInput.Read"] --> LINE["LineEditor.ReadLine"]
    LINE --> SHELL["KernelShell"]
    LINE --> DEV["ConsoleDevice.Read<br/>app stdin"]
  end
  LAPIC -->|"IDT[0x21]"| STUB
  COMMON --> DISPATCH
  ONINT -.->|"in 0x60"| I8042
  ONINT -.->|"EOI"| LAPIC
  PUSH -.->|"KernelEvent.Set"| READ
```

## Hardware background

- **Keyboard** — own microcontroller; scans the matrix and sends one byte per event (scancode set 2) over a synchronous serial line. Accepts commands (LEDs `0xED`, typematic rate, reset `0xFF`).
- **i8042 controller** — two ports (1 = keyboard, 2 = mouse). CPU access through I/O ports:
  - `0x60` data: read pops the output buffer (1 byte); write sends to the device or a command argument.
  - `0x64` read = status: bit 0 `OutputFull`, bit 1 `InputFull` (do not write), bit 5 byte came from port 2.
  - `0x64` write = controller command (`0x20` read config, `0x60` write config, `0xA7` disable port 2, `0xAE` enable port 1).
  - Config byte: bit 0 port 1 IRQ, bit 4 port 1 clock disabled, bit 6 translate set 2 → set 1.
- **Scancode set 1** (after translation):
  - Make code on press (`0x1E` = A); break = make | `0x80` on release.
  - `0xE0` prefix marks extended keys (right Ctrl `E0 1D`, Up `E0 48`); Pause uses an `E1` sequence.
  - Codes are physical positions; layout, Shift and Caps Lock are the OS's job.
  - Holding a key repeats the make code (typematic); one break code on release.

## Boot-time setup

```mermaid
sequenceDiagram
  participant KM as KernelMain
  participant INT as Interrupts
  participant APIC as LocalApic / IoApic
  participant MADT as Madt
  participant CI as ConsoleInput
  participant PS2 as Ps2Keyboard
  participant HW as i8042

  KM->>INT: Initialize: IDT[v] = osnet_isr_stubs + v*16
  KM->>APIC: LocalApic.Initialize (spurious register enable)
  KM->>MADT: Initialize: IOAPIC address, ISA IRQ overrides
  KM->>APIC: IoApic.Initialize (mask all inputs)
  KM->>CI: Initialize: ring[256] + KernelEvent
  KM->>PS2: Initialize
  PS2->>HW: out 0x64 = 0xA7 (port 2 off)
  loop while status bit 0
    PS2->>HW: in 0x60 (drain stale)
  end
  PS2->>HW: out 0x64 = 0x20 (read config)
  HW-->>PS2: in 0x60 = cfg
  Note over PS2: cfg |= 0x01 IRQ, 0x40 translate<br/>cfg &= ~0x10 clock-disable
  PS2->>HW: out 0x64 = 0x60, out 0x60 = cfg
  PS2->>HW: out 0x64 = 0xAE (port 1 on)
  PS2->>INT: SetHandler(0x21, OnInterrupt)
  PS2->>APIC: IoApic.RouteIsaIrq(1, 0x21)
  APIC->>MADT: IsaGsi(1), IsaFlags(1)
  Note over APIC: redirection entry: vector 0x21,<br/>polarity/trigger, dest LocalApic.Id
  KM->>KM: Cpu.EnableInterrupts (sti)
```

- **1. IDT** — 256 gates, each pointing at a 16-byte asm stub.
   [KernelMain.cs:46](../../src/Kernel/KernelMain.cs#L46) → [Interrupts.cs:41-59](../../src/Kernel/Arch/X64/Interrupts.cs#L41-L59); stub address [Cpu.cs:112](../../src/Kernel/Arch/X64/Cpu.cs#L112); stubs [entry.S:531-551](../../boot/entry.S#L531-L551).
- **2. Local APIC** — software-enabled via the spurious register.
   [KernelMain.cs:71](../../src/Kernel/KernelMain.cs#L71) → [LocalApic.cs:42-50](../../src/Kernel/Arch/X64/LocalApic.cs#L42-L50).
- **3. MADT** — IOAPIC address, ISA IRQ → GSI overrides and flags.
   [KernelMain.cs:76-77](../../src/Kernel/KernelMain.cs#L76-L77) → [Madt.cs:50-56](../../src/Kernel/Platform/Acpi/Madt.cs#L50-L56); `IsaGsi`/`IsaFlags` [Madt.cs:68-79](../../src/Kernel/Platform/Acpi/Madt.cs#L68-L79).
- **4. IOAPIC** — mapped, all inputs masked.
   [KernelMain.cs:78](../../src/Kernel/KernelMain.cs#L78) → [IoApic.cs:22-28](../../src/Kernel/Arch/X64/IoApic.cs#L22-L28).
- **5. Input buffer** — ring and event; must exist before input IRQs are enabled.
   [KernelMain.cs:84](../../src/Kernel/KernelMain.cs#L84) → [ConsoleInput.cs:23-27](../../src/Kernel/Console/ConsoleInput.cs#L23-L27).
- **6. i8042 config** — polled register access.
   [KernelMain.cs:85](../../src/Kernel/KernelMain.cs#L85) → [Ps2Keyboard.cs:41-53](../../src/Kernel/Drivers/Ps2Keyboard.cs#L41-L53); helpers [Ps2Keyboard.cs:110-133](../../src/Kernel/Drivers/Ps2Keyboard.cs#L110-L133); port I/O [Cpu.cs:14-18](../../src/Kernel/Arch/X64/Cpu.cs#L14-L18) → [entry.S:293-305](../../boot/entry.S#L293-L305).
- **7. Handler** — `s_handlers[0x21] = OnInterrupt`.
   [Ps2Keyboard.cs:55](../../src/Kernel/Drivers/Ps2Keyboard.cs#L55) → [Interrupts.cs:90-98](../../src/Kernel/Arch/X64/Interrupts.cs#L90-L98).
- **8. Route IRQ1** — redirection entry: vector `0x21`, MADT polarity/trigger, destination LAPIC.
   [Ps2Keyboard.cs:56](../../src/Kernel/Drivers/Ps2Keyboard.cs#L56) → [IoApic.cs:31-50](../../src/Kernel/Arch/X64/IoApic.cs#L31-L50); `Id` [LocalApic.cs:39](../../src/Kernel/Arch/X64/LocalApic.cs#L39).
- **9. `sti`**.
   [KernelMain.cs:87](../../src/Kernel/KernelMain.cs#L87) → [Cpu.cs:41](../../src/Kernel/Arch/X64/Cpu.cs#L41) → [entry.S:371-373](../../boot/entry.S#L371-L373).

## Keystroke → character

```mermaid
sequenceDiagram
  participant KB as Keyboard
  participant HW as i8042
  participant APIC as IOAPIC / LAPIC
  participant CPU
  participant ASM as entry.S
  participant DSP as Interrupts.Dispatch
  participant PS2 as Ps2Keyboard
  participant CI as ConsoleInput
  participant T as Reader thread

  KB->>HW: set 2 make code (serial)
  Note over HW: translate to set 1<br/>latch in output buffer, status bit 0 = 1
  HW->>APIC: IRQ1 (edge)
  APIC->>CPU: vector 0x21
  Note over CPU: IDT[0x21] interrupt gate<br/>push SS RSP RFLAGS CS RIP, IF = 0
  CPU->>ASM: stub: push 0, push 0x21, jmp isr_common
  Note over ASM: push rax..r15 = InterruptFrame<br/>xsave64 / fxsave64
  ASM->>DSP: osnet_interrupt_dispatch(frame)
  Note over DSP: KernelLock.Acquire, nesting++
  DSP->>PS2: s_handlers[0x21] = OnInterrupt(frame)
  loop while in 0x64 bit 0 set
    PS2->>HW: in 0x60
    HW-->>PS2: scancode, buffer emptied
    alt 0xE0
      Note over PS2: s_extended = true
    else Shift / Ctrl
      Note over PS2: s_shift / s_control = !released
    else released or extended
      Note over PS2: drop
    else Caps Lock make
      Note over PS2: toggle s_capsLock
    else printable
      PS2->>CI: Push(c): Plain/Shifted table, Caps/Ctrl applied
      CI-)T: KernelEvent.Set, Scheduler.WakeAll
    end
  end
  PS2->>APIC: LocalApic.EndOfInterrupt (write 0x0B0)
  PS2-->>DSP: return
  Note over DSP: nesting--, KernelLock.Release
  DSP-->>ASM: return
  Note over ASM: xrstor64 / fxrstor64<br/>pop r15..rax, add rsp 16
  ASM->>CPU: iretq, IF restored from RFLAGS
```

- **10. Hardware** — keyboard sends set 2; i8042 translates, latches, sets status bit 0, raises IRQ1; IOAPIC → LAPIC → CPU vector `0x21`. Routing from step 8.
- **11. CPU entry** — interrupt gate (`0x8E`) clears `IF`; CPU pushes `SS/RSP/RFLAGS/CS/RIP`.
    Gate encoding [Interrupts.cs:49-54](../../src/Kernel/Arch/X64/Interrupts.cs#L49-L54).
- **12. Stub** — `push 0` (dummy error code), `push 0x21`, `jmp isr_common`.
    [entry.S:531-539](../../boot/entry.S#L531-L539).
- **13. `isr_common`** — GPRs pushed → `InterruptFrame`; extended state saved; dispatch called.
    [entry.S:553-593](../../boot/entry.S#L553-L593); layout [InterruptFrame.cs:11-18](../../src/Kernel/Arch/X64/InterruptFrame.cs#L11-L18).
- **14. Managed dispatch** — `KernelLock`, nesting++, handler lookup.
    [Interrupts.cs:101-123](../../src/Kernel/Arch/X64/Interrupts.cs#L101-L123); [KernelLock.cs:21](../../src/Kernel/Threading/KernelLock.cs#L21).
- **15. Read scancode** — loop while `OutputFull`; each `in 0x60` pops a byte.
    [Ps2Keyboard.cs:59-62](../../src/Kernel/Drivers/Ps2Keyboard.cs#L59-L62); `in al, dx` [entry.S:293-298](../../boot/entry.S#L293-L298).
- **16. Decode** — prefix and modifier state, table lookup, Caps/Ctrl transforms.
    [Ps2Keyboard.cs:66-106](../../src/Kernel/Drivers/Ps2Keyboard.cs#L66-L106); `StringData.At` [StringData.cs:13](../../src/Kernel/Runtime/StringData.cs#L13).
- **17. Push** — ring write, event set, waiters woken.
    [Ps2Keyboard.cs:107](../../src/Kernel/Drivers/Ps2Keyboard.cs#L107) → [ConsoleInput.cs:30-42](../../src/Kernel/Console/ConsoleInput.cs#L30-L42) → [KernelEvent.cs:46-63](../../src/Kernel/Threading/KernelEvent.cs#L46-L63).
- **18. EOI** — [Ps2Keyboard.cs:63](../../src/Kernel/Drivers/Ps2Keyboard.cs#L63) → [LocalApic.cs:108](../../src/Kernel/Arch/X64/LocalApic.cs#L108).
- **19. Unwind** — nesting--, `KernelLock` released, state restored, `iretq`.
    [Interrupts.cs:107-108](../../src/Kernel/Arch/X64/Interrupts.cs#L107-L108); [KernelLock.cs:43](../../src/Kernel/Threading/KernelLock.cs#L43); [entry.S:595-620](../../boot/entry.S#L595-L620).

## Character → app

```mermaid
flowchart TD
  WAIT["Reader blocked<br/>KernelEvent.Wait / Scheduler.Block"] -->|"woken by Push"| READ["ConsoleInput.Read<br/>pop ring[head]"]
  READ --> LE{"LineEditor.ReadLine"}
  LE -->|"printable"| ECHO["append + echo"]
  LE -->|"backspace"| BS["erase last + echo"]
  ECHO --> READ
  BS --> READ
  LE -->|"newline"| LINE["return line"]
  LE -->|"Ctrl+C 0x03"| NUL["return null"]
  LINE --> SHELL["KernelShell"]
  LINE --> DEV["ConsoleDevice.Read<br/>UTF-8 line + newline to app stdin"]
  NUL --> EOF["ConsoleDevice.Read returns 0, EOF"]
```

- **20. Reader wakes** — re-checks the ring, pops the character.
    [KernelEvent.cs:17-28](../../src/Kernel/Threading/KernelEvent.cs#L17-L28); [ConsoleInput.cs:44-62](../../src/Kernel/Console/ConsoleInput.cs#L44-L62).
- **21. Line editing** — [LineEditor.cs:12-40](../../src/Kernel/Console/LineEditor.cs#L12-L40).
- **22. Consumers** — kernel shell [KernelShell.cs:25](../../src/Kernel/Console/KernelShell.cs#L25); app stdin `ConsoleDevice.cs:37-54` (since removed).

Serial input takes the same route into `ConsoleInput`: [Serial16550.cs:43-56](../../src/Kernel/Drivers/Serial16550.cs#L43-L56), enabled at [KernelMain.cs:86](../../src/Kernel/KernelMain.cs#L86).

## Stack at `call osnet_interrupt_dispatch`

`rbx` holds `InterruptFrame*`; higher offsets were pushed first.

| Offset from `rbx` | Field | Pushed by |
| --- | --- | --- |
| +168 | `Ss` | CPU |
| +160 | `Rsp` | CPU |
| +152 | `Rflags` | CPU |
| +144 | `Cs` | CPU |
| +136 | `Rip` | CPU |
| +128 | `ErrorCode` | `ISR_STUB` `push 0`; CPU for vectors 8, 10–14, 17, 21, 29, 30 |
| +120 | `Vector` | `ISR_STUB` `push \n` |
| +112 … +0 | `Rax` … `R15` | `isr_common` |
| −1 … −63 | alignment pad | `rsp = (rbx - 4096) & -64` |
| below | XSAVE / FXSAVE area, 4096 B | `isr_common`; `rsp` at call |

Each stub fits its 16-byte slot (`push imm` 2/5 B + `push imm` 2/5 B + `jmp rel32` 5 B ≤ 12 B), so `Interrupts.Initialize` computes stub addresses as `stubs + v*16`.

## Known gaps

- **Fake shifts** — translated set 1 wraps some extended keys in `E0 2A`/`E0 AA`. `Decode` treats them as real Left Shift because the shift check ignores `extended`. Harmless while extended keys are dropped; must be fixed before handling arrows.
- **Caps Lock LED** — never updated (no `0xED` sent).
- **No self-test or reset** — controller `0xAA` and device `0xFF` are not issued; fine on QEMU and firmware-initialized hardware.
- **Config written with port 1 live** — canonical order disables both ports (`0xAD`, `0xA7`) first.
- **`E1` (Pause)** — not recognized; decodes by accident as Ctrl press/release.
- **Caps Lock repeat** — typematic make codes toggle it repeatedly while held.
- **Edge-triggered IRQ1** — a byte arriving before EOI relies on the drain loop in `OnInterrupt`.
