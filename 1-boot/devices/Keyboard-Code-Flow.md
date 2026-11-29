# PS/2 keyboard: code flow

The code that runs for one key press, section by section in execution order, from the interrupt to the line reaching the kernel shell or an app's stdin. Boot-time wiring (IDT, IOAPIC route, i8042 config) and diagrams are in [Keyboard-Input-Path.md](Keyboard-Input-Path.md).

Example used throughout: **A** pressed with no modifiers. Scancode set 1 make code `0x1E`, character `'a'`.

## 0. Hardware, no code

The keyboard sends set 2 `0x1C`. The i8042 translates it to `0x1E`, latches it in its output buffer, sets status bit 0 and raises IRQ1. The IOAPIC redirection entry turns IRQ1 into vector `0x21` for the bootstrap LAPIC. The CPU consults `IDT[0x21]` (an interrupt gate, so `IF` is cleared), pushes `SS, RSP, RFLAGS, CS, RIP` and jumps to the stub.

## 1. Interrupt stub

[boot/entry.S:531-551](../../boot/entry.S#L531-L551)

```asm
    .macro ISR_STUB n
    .balign 16
    .if HAS_ERROR_CODE(\n)
    .else
    push 0
    .endif
    push \n
    jmp isr_common
    .endm

    .section .text
    .balign 16
    .global osnet_isr_stubs
osnet_isr_stubs:
    .altmacro
    .set vector, 0
    .rept 256
    ISR_STUB %vector
    .set vector, vector + 1
    .endr
    .noaltmacro
```

Vector `0x21` lands at `osnet_isr_stubs + 0x210`. It has no CPU error code, so the stub pushes `0` and then `0x21`, giving every vector the same frame shape.

## 2. Common entry: save state, call managed code

[boot/entry.S:553-593](../../boot/entry.S#L553-L593)

```asm
isr_common:
    push rax
    push rbx
    push rcx
    push rdx
    push rsi
    push rdi
    push rbp
    push r8
    push r9
    push r10
    push r11
    push r12
    push r13
    push r14
    push r15
    mov rbx, rsp                        /* InterruptFrame*, callee-saved across the call */

    sub rsp, EXTENDED_STATE_AREA
    and rsp, -64
    cmp qword ptr [rip + osnet_irq_use_xsave], 0
    je 1f
    /* XRSTOR faults on nonzero reserved header bytes, which XSAVE does not write. */
    xor eax, eax
    mov [rsp + 512], rax
    ...
    mov [rsp + 568], rax
    mov eax, -1
    mov edx, -1
    xsave64 [rsp]
    jmp 2f
1:  fxsave64 [rsp]
2:
    cld
    mov rdi, rbx
    call osnet_interrupt_dispatch
```

The push order produces the frame below. The SSE/AVX state is saved because the managed handlers are free to use vector registers.

[src/Kernel/Arch/X64/InterruptFrame.cs:10-19](../../src/Kernel/Arch/X64/InterruptFrame.cs#L10-L19)

```csharp
[StructLayout(LayoutKind.Sequential)]
internal struct InterruptFrame
{
    public ulong R15, R14, R13, R12, R11, R10, R9, R8;
    public ulong Rbp, Rdi, Rsi, Rdx, Rcx, Rbx, Rax;
    public ulong Vector;
    /// <summary>CPU error code, or 0 for vectors without one.</summary>
    public ulong ErrorCode;
    public ulong Rip, Cs, Rflags, Rsp, Ss;
}
```

## 3. Managed dispatch

[src/Kernel/Arch/X64/Interrupts.cs:100-123](../../src/Kernel/Arch/X64/Interrupts.cs#L100-L123)

```csharp
/// <summary>Every handler runs with <see cref="Threading.KernelLock"/> held (interrupts are already off).</summary>
[RuntimeExport("osnet_interrupt_dispatch")]
private static void Dispatch(InterruptFrame* frame)
{
    Threading.KernelLock.Acquire();
    PerCpu.This->InterruptNesting++;
    DispatchCore(frame);
    PerCpu.This->InterruptNesting--;
    Threading.KernelLock.Release();
}

private static void DispatchCore(InterruptFrame* frame)
{
    ulong vector = frame->Vector;

    delegate*<InterruptFrame*, void> handler;
    fixed (ulong* entries = s_handlers.Entries)
        handler = (delegate*<InterruptFrame*, void>)entries[vector & 0xFF];

    if (handler != null)
    {
        handler(frame);
        return;
    }
    ...
```

`RuntimeExport` makes this method the `osnet_interrupt_dispatch` symbol that the asm calls. `s_handlers[0x21]` holds `&Ps2Keyboard.OnInterrupt`, stored at boot by `SetHandler`.

[src/Kernel/Threading/KernelLock.cs:21-41](../../src/Kernel/Threading/KernelLock.cs#L21-L41)

```csharp
public static void Acquire()
{
    PerCpu* cpu = PerCpu.This;
    if (cpu->KernelLockDepth != 0)
    {
        cpu->KernelLockDepth++;
        return;
    }
    // The depth is set only once owned: an NMI or #MC arriving during the spin must not see itself as owner.
    int me = cpu->Index + 1;
    while (Interlocked.CompareExchange(ref s_owner, me, Free) != Free)
    {
        while (Volatile.Read(ref s_owner) != Free)
        {
            if (Smp.StopRequested)
                Smp.Park();             // the owner is collecting: stay out until it is done
            Cpu.Pause();
        }
    }
    cpu->KernelLockDepth = 1;
}
```

There is one big lock, recursive per CPU. This handler is serialized against every `InterruptGuard` section on all CPUs, including the reader in step 9.

## 4. Keyboard handler: drain the controller

[src/Kernel/Drivers/Ps2Keyboard.cs:59-64](../../src/Kernel/Drivers/Ps2Keyboard.cs#L59-L64)

```csharp
private static void OnInterrupt(InterruptFrame* frame)
{
    while ((Cpu.In8(StatusCommandPort) & StatusOutputFull) != 0)
        Decode(Cpu.In8(DataPort));
    LocalApic.EndOfInterrupt();
}
```

`In8(0x64)` reads the status register; bit 0 means a byte is waiting. `In8(0x60)` reads it and frees the buffer. The loop drains every pending byte, so a byte that arrives before the EOI is not lost on the edge-triggered line.

### Port read: C# import → asm

[src/Kernel/Arch/X64/Cpu.cs:14-15](../../src/Kernel/Arch/X64/Cpu.cs#L14-L15)

```csharp
[RuntimeImport("osnet_in8"), MethodImpl(MethodImplOptions.InternalCall)]
public static extern byte In8(ushort port);
```

[boot/entry.S:293-298](../../boot/entry.S#L293-L298)

```asm
    .global osnet_in8
osnet_in8:
    mov edx, edi
    in al, dx
    movzx eax, al
    ret
```

The SysV ABI passes `port` in `edi`. `in al, dx` is the instruction that actually takes the scancode off the hardware. For key A, `al = 0x1E`.

## 5. Decode: scancode → character

[src/Kernel/Drivers/Ps2Keyboard.cs:28-39](../../src/Kernel/Drivers/Ps2Keyboard.cs#L28-L39)

```csharp
private const byte ReleasedBit = 0x80;
private const byte ExtendedPrefix = 0xE0;
private const byte LeftShift = 0x2A, RightShift = 0x36, Control = 0x1D, CapsLock = 0x3A;

// Set 1 make codes 0x00-0x39 to characters; '\0' = no character.
private const string Plain = "\0\x1b" + "1234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
private const string Shifted = "\0\x1b" + "!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

private static bool s_shift;
private static bool s_control;
private static bool s_capsLock;
private static bool s_extended;
```

[src/Kernel/Drivers/Ps2Keyboard.cs:66-108](../../src/Kernel/Drivers/Ps2Keyboard.cs#L66-L108)

```csharp
private static void Decode(byte scancode)
{
    if (scancode == ExtendedPrefix)
    {
        s_extended = true;
        return;
    }
    bool released = (scancode & ReleasedBit) != 0;
    byte code = (byte)(scancode & ~ReleasedBit);
    bool extended = s_extended;
    s_extended = false;

    if (code == LeftShift || code == RightShift)
    {
        s_shift = !released;
        return;
    }
    if (code == Control)
    {
        s_control = !released;
        return;
    }
    if (released || extended)
        return;                                             // arrows and other extended keys: later
    if (code == CapsLock)
    {
        s_capsLock = !s_capsLock;
        return;
    }
    if (code >= Plain.Length)
        return;

    char c = StringData.At(s_shift ? Shifted : Plain, code);
    if (c == '\0')
        return;
    if (s_capsLock && c >= 'a' && c <= 'z' && !s_shift)
        c = (char)(c - 'a' + 'A');
    else if (s_capsLock && c >= 'A' && c <= 'Z' && s_shift)
        c = (char)(c - 'A' + 'a');
    if (s_control && c >= 'a' && c <= 'z')
        c = (char)(c - 'a' + 1);                             // Ctrl+C = 0x03
    ConsoleInput.Push(c);
}
```

For `0x1E`:

- not `E0`, so `released = false`, `code = 0x1E`, `extended = false`;
- not a modifier, not released, not Caps Lock, and `0x1E < Plain.Length`;
- `Plain[0x1E] = 'a'`, with no Caps or Ctrl transform;
- result: `Push('a')`.

When the key is released, `0x9E` arrives as a separate interrupt, goes through steps 1–4 again, and is dropped at `if (released || extended)`.

[src/Kernel/Runtime/StringData.cs:13-18](../../src/Kernel/Runtime/StringData.cs#L13-L18)

```csharp
public static char At(string text, int index)
{
    if ((uint)index >= (uint)text.Length)
        Diagnostics.Panic.Halt("string index out of range");
    return Chars(text)[index];
}
```

This is a bounds-checked index that does not allocate. Managed exceptions are not allowed inside an interrupt handler, so a bad index halts instead of throwing.

## 6. Queue the character, wake readers

[src/Kernel/Console/ConsoleInput.cs:29-42](../../src/Kernel/Console/ConsoleInput.cs#L29-L42)

```csharp
/// <summary>Called from interrupt handlers (interrupts disabled); drops input when full.</summary>
public static void Push(char c)
{
    if (s_buffer == null)
        return;
    if (s_count == Capacity)
    {
        s_dropped++;
        return;
    }
    s_buffer[(s_head + s_count) % Capacity] = c;
    s_count++;
    s_available.Set();
}
```

[src/Kernel/Threading/KernelEvent.cs:46-63](../../src/Kernel/Threading/KernelEvent.cs#L46-L63)

```csharp
public void Set()
{
    InterruptGuard guard = InterruptGuard.Enter();
    fixed (WaitQueue* waiters = &_waiters)
    {
        if (_autoReset)
        {
            _signaled = true;
            Scheduler.WakeOne(waiters);
        }
        else
        {
            _signaled = true;
            Scheduler.WakeAll(waiters);
        }
    }
    guard.Exit();
}
```

`s_available` is manual-reset (`autoReset: false`), so this takes the `WakeAll` branch. `InterruptGuard.Enter` re-enters `KernelLock` on this CPU, which is already held from step 3, so it only increments the depth.

[src/Kernel/Threading/Scheduler.cs:230-236](../../src/Kernel/Threading/Scheduler.cs#L230-L236), [Scheduler.cs:313-322](../../src/Kernel/Threading/Scheduler.cs#L313-L322)

```csharp
public static void WakeAll(WaitQueue* queue)
{
    ThreadControlBlock* thread;
    while ((thread = queue->Dequeue()) != null)
        MakeReady(thread);
}

private static void MakeReady(ThreadControlBlock* thread)
{
    if (thread->Sleeping)
        RemoveSleeper(thread);                  // timed waiter woken through its queue
    thread->WaitingOn = null;
    thread->State = ThreadState.Ready;
    s_ready.Enqueue(thread);
    if (System.Threading.Volatile.Read(ref s_idleCpus) != 0 && Smp.OnlineCount > 1)
        LocalApic.SendToOthers(WakeVector);     // a halted CPU takes it now rather than at its next tick
}
```

The reader thread is now on the ready queue. It runs when a CPU next schedules: immediately if another CPU is idle (wake IPI), otherwise at the next timer tick or when this CPU goes idle.

## 7. End of interrupt

[src/Kernel/Arch/X64/LocalApic.cs:108](../../src/Kernel/Arch/X64/LocalApic.cs#L108)

```csharp
public static void EndOfInterrupt() => Write(RegisterEndOfInterrupt, 0);
```

This writes the LAPIC EOI register (`0x0B0`). Until this write, the LAPIC holds back further interrupts at this priority level.

## 8. Unwind to the interrupted code

[src/Kernel/Arch/X64/Interrupts.cs:107-108](../../src/Kernel/Arch/X64/Interrupts.cs#L107-L108), [src/Kernel/Threading/KernelLock.cs:43-48](../../src/Kernel/Threading/KernelLock.cs#L43-L48)

```csharp
    PerCpu.This->InterruptNesting--;
    Threading.KernelLock.Release();

public static void Release()
{
    PerCpu* cpu = PerCpu.This;
    if (--cpu->KernelLockDepth == 0)
        Volatile.Write(ref s_owner, Free);
}
```

[boot/entry.S:595-620](../../boot/entry.S#L595-L620)

```asm
    cmp qword ptr [rip + osnet_irq_use_xsave], 0
    je 3f
    mov eax, -1
    mov edx, -1
    xrstor64 [rsp]
    jmp 4f
3:  fxrstor64 [rsp]
4:
    mov rsp, rbx
    pop r15
    ...
    pop rax
    add rsp, 16                         /* vector + error code */
    iretq
```

`iretq` reloads `RFLAGS`, which turns `IF` back on, and resumes the interrupted thread. The interrupt side ends here.

## 9. Reader thread wakes

The reader was parked inside `ConsoleInput.Read` → `KernelEvent.Wait` → `Scheduler.Block`. Once scheduled, it returns from `Block` and the loops re-check their conditions.

[src/Kernel/Threading/Scheduler.cs:205-211](../../src/Kernel/Threading/Scheduler.cs#L205-L211)

```csharp
/// <summary>Puts the current thread on <paramref name="queue"/> and runs another. Requires an InterruptGuard.</summary>
public static void Block(WaitQueue* queue)
{
    Current->State = ThreadState.Blocked;
    queue->Enqueue(Current);
    Schedule();
}
```

[src/Kernel/Threading/KernelEvent.cs:17-28](../../src/Kernel/Threading/KernelEvent.cs#L17-L28)

```csharp
public void Wait()
{
    InterruptGuard guard = InterruptGuard.Enter();
    fixed (WaitQueue* waiters = &_waiters)
    {
        while (!_signaled)
            Scheduler.Block(waiters);
    }
    if (_autoReset)
        _signaled = false;
    guard.Exit();
}
```

[src/Kernel/Console/ConsoleInput.cs:44-62](../../src/Kernel/Console/ConsoleInput.cs#L44-L62)

```csharp
public static char Read()
{
    while (true)
    {
        InterruptGuard guard = InterruptGuard.Enter();
        if (s_count > 0)
        {
            char c = s_buffer[s_head];
            s_head = (s_head + 1) % Capacity;
            s_count--;
            if (s_count == 0)
                s_available.Reset();
            guard.Exit();
            return c;
        }
        guard.Exit();
        s_available.Wait();
    }
}
```

`Wait` returns because `_signaled` is set. `Read` loops back, finds `s_count = 1`, pops `'a'`, and resets the event because the ring is now empty. `InterruptGuard` disables interrupts and takes `KernelLock`, so the ring can't be modified by `Push` on any CPU while it is read.

## 10. Line editing

[src/Kernel/Console/LineEditor.cs:11-43](../../src/Kernel/Console/LineEditor.cs#L11-L43)

```csharp
/// <returns>The line without its terminator; null when Ctrl+C abandons it.</returns>
public static string ReadLine()
{
    char* buffer = stackalloc char[MaxLength];
    int length = 0;
    while (true)
    {
        char c = ConsoleInput.Read();
        if (c == '\n')
        {
            Log.WriteChar('\n');
            return StringData.Create(buffer, length);
        }
        if (c == '\b')
        {
            if (length > 0)
            {
                length--;
                Log.Write("\b \b");
            }
            continue;
        }
        if (c == '\x03')
        {
            Log.WriteLine("^C");
            return null;
        }
        if (c < ' ' || length == MaxLength)
            continue;
        buffer[length++] = c;
        Log.WriteChar(c);
    }
}
```

`'a'` is appended and echoed with `Log.WriteChar`, which is when it appears on screen. The loop goes back to `ConsoleInput.Read` and blocks until the next key. The line is returned only when Enter delivers `'\n'`.

## 11. Processing the line

There are two consumers, depending on who is reading.

### Kernel shell

[src/Kernel/Console/KernelShell.cs:19-30](../../src/Kernel/Console/KernelShell.cs#L19-L30)

```csharp
public static void Run()
{
    Log.WriteLine("os.net kernel shell. Type 'help' for commands.");
    while (true)
    {
        Log.Write(Prompt);
        string line = LineEditor.ReadLine();
        if (line == null || line.Length == 0)
            continue;
        Execute(line);
    }
}
```

`Execute` ([KernelShell.cs:32-75](../../src/Kernel/Console/KernelShell.cs#L32-L75)) matches the first word against the built-in commands (`help`, `mem`, `run`, …).

### App stdin

`src/Kernel/FileSystems/ConsoleDevice.cs:36-54` (since removed)

```csharp
/// <summary>Bytes of the current input line, waiting for the next line when it is used up; 0 for end of input (Ctrl+C).</summary>
public override int Read(long position, Span<byte> destination)
{
    lock (_lock)
    {
        if (_pendingOffset == _pendingInput.Length)
        {
            string line = LineEditor.ReadLine();
            if (line == null)
                return 0;
            _pendingInput = Encoding.UTF8.GetBytes(line + "\n");
            _pendingOffset = 0;
        }
        int count = Math.Min(destination.Length, _pendingInput.Length - _pendingOffset);
        _pendingInput.AsSpan(_pendingOffset, count).CopyTo(destination);
        _pendingOffset += count;
        return count;
    }
}
```

An app's `Console.ReadLine` reaches this through the framework's `SystemNative_Read(0, …)` → `SystemNativeFiles.cs:205` (since moved to the host), where fd 0 maps to `ConsoleDevice.Instance` (`SystemNativeFiles.cs:86-92`, since moved). It gets the line as UTF-8 bytes with `\n` restored. Ctrl+C returns `0`, which the app sees as end of input.
