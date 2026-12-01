# Interrupt path: potential improvements

**Status: optional, not scheduled. Do not start any stage without an explicit request.**

This plan records what a review of the interrupt path found (who handles what, at which layer, and what could be gained by moving work between the AOT nucleus and JIT-compiled host code), and which follow-ups would be worth doing if the interrupt path ever shows up in a profile. It guides the work. The mechanisms named here are directions; specifics are left to implementation.

## 1. Current state

- **Entry is fixed AOT and asm.**
  - The IDT is built once at boot ([Interrupts.cs](x64/Interrupts.cs) `Initialize`) and points every vector at one of 256 asm stubs.
  - The stubs join `isr_common` ([1-boot/machine/boot/entry.S](boot/entry.S)). It saves the registers, applies the allocation-restart and write-barrier card fix-ups, saves the extended state (`xsave`/`xsavec`, or `fxsave`), and calls `Interrupts.Dispatch`.
  - `Dispatch` runs the vector's handler from `s_handlers`, then reschedules at nesting 0.
- **All handlers are nucleus code.** They cover the timer, the wake/stop/dump IPIs, serial and PS/2, and one shared handler for all MSI/MSI-X lines (`DeviceInterrupts.Dispatch`, vectors 0x40–0xEF).
- **JIT host code never runs in interrupt context**, by design (OS-Plan D13, §5.1).
  - Host drivers get an `InterruptLine` through capabilities (`OsNetCap_PciMsiX`, `OsNetCap_Interrupt*`, bound in `NativeBinding`).
  - The handler only counts and signals. A driver thread wakes, either blocking or through the host's `InterruptDispatcher` for awaitable waits, and reads the device's rings and registers directly from its `DmaBuffer` and mapped BAR.
- **Only console drivers remain in the nucleus.** Every other device driver is already a JIT host driver. `Serial16550` and `Ps2Keyboard` stay in the nucleus on purpose: they serve the boot log and the recovery shell (OS-Plan §3.5).
- **Placement and wake.**
  - MSI-X vectors are spread over the CPUs in turn, with no regard to where the line's driver thread runs ([Scheduling-Plan.md](../threading/Scheduling-Plan.md) S5 "Built").
  - virtio-net's receive thread drains NAPI-style and then blocks again. Nothing suppresses device interrupts while it runs, beyond the drain itself.

### What it costs today (KVM, 4 CPUs)

| Item | Value | Source |
|---|---|---|
| Wake round trip | 21 µs (37 µs before D60) | OS-Plan D60 |
| Wake IPIs per request, 5,000 requests/s | 2.0 (≈10,000/s) | Runtime-Perf-Plan §13 |
| Wake IPIs per request, closed loop | 0.13 | Runtime-Perf-Plan §13 |
| Timer | one-shot; at most about 100/s per busy CPU from slice ends, plus due timed waits; idle CPUs tickless | Scheduling-Plan S5 |
| Device interrupts | at most one per drained batch (estimate; not measured) | — |
| Entry and exit cost of `isr_common` | not measured | — |

The estimated total at 5,000 requests/s is 15,000–20,000 interrupts/s across the guest.

## 2. Findings

1. **The nucleus layer cannot be removed after boot.**
   - The IDT must always point at code that is valid at every instant: before the JIT exists, and while the JIT, type loader, GC or code cache are in the middle of an operation that the interrupt preempted.
   - Recompiling the nucleus with the JIT would keep the layer and its rules (IF=0, no allocation, IRQ-safe locks only) and change only the compiler.
   - The asm trampolines (register save, `xsave`, `iretq`) stay under any design.
2. **JIT-compiled handlers are feasible, but not worth building.**
   - What they would require: one final code version (AggressiveOptimization is already honored), eager compilation and binding of the whole callee closure, class constructors run beforehand, a code region that is never reclaimed or unloaded, a compiler-checked no-allocation rule, and system assemblies only. Prior art: Jikes RVM's `@Uninterruptible`.
   - The gains: run-time CPU specialization (irrelevant for handlers of a few instructions), inlined device top halves (tens of ns), and live patching (niche).
   - The costs: the largest JIT/EE work of any option here, and a second class of compiled code.
3. **The hot data path is already direct.** MMIO, DMA rings and doorbells are plain loads and stores from JIT code. Only setup, port I/O and the "it fired" notification go through the nucleus.
4. **The cost is in the wake, not in the handler.** The handler is a few hundred instructions. The 21 µs round trip is the scheduler plus hypervisor exits.
5. **The extended-state save is the largest handler-side item, and probably small.**
   - The worst case is a few hundred ns per interrupt with dirty AVX-512 state.
   - `xsavec` skips components still in their initial state, and JIT epilogs issue `vzeroupper`, so the typical case is likely far less.
   - At the rates above, even the worst case is under 1% of one core.

## 3. Goal and success criteria

These apply only if the work is started:

- The interrupt-to-thread path is measured by segment, so any change is judged against numbers rather than estimates.
- Latency or CPU per request in `dotnet build -t:NetBench` improves measurably at a fixed load, without raising idle CPU.
- Every driver can be written as JIT host code, including drivers for level-triggered or shared lines, with no device-specific code in the nucleus.
- Recovery (the serial boot log and the recovery shell) never depends on the host.

## 4. Stages

Each stage stands alone and is gated by S0's numbers. Order is by expected value.

### S0. Measure first (gate for all others)

- **Entry and exit cost per interrupt.** Fire a software line (`OsNetCap_InterruptSoftware` / `InterruptRaise`, which uses the real vector path) in a loop. Measure with clean extended state, and with a thread holding dirty AVX-512 state.
- **Segment latency.** Split the time from interrupt entry → `Deliver` → the woken thread running → the driver's first ring read. This is the metric Scheduling-Plan lists as "interrupt → driver thread → socket waiter → app continuation."
- **Rates per source** under `dotnet build -t:NetBench` and at idle: timer, each IPI, and each device vector. The host shell's `cpu` already reports timer interrupts and wake IPIs; device interrupts per line are counted (`InterruptLine.Delivered`) but not reported there.

### S1. MSI affinity

- Deliver a queue's interrupt on the CPU where its completion thread runs. A local wake then needs no IPI, and `RescheduleIfNeeded` switches to the thread on return.
- Two directions:
  - (a) route the MSI-X entry to the thread's CPU;
  - (b) keep the thread on the vector's CPU.
- Trade-off: the round-robin spread balances interrupt load across CPUs, and affinity concentrates it. Measure with several queues and devices, not just one NIC.

### S2. Adaptive polling in completion threads

- Under load, a completion thread suppresses device interrupts (virtio's used-event / no-interrupt flags) and polls its ring for a bounded window before re-arming and blocking.
- Busy periods then take no interrupt, no handler and no wake. This is the change that removes the nucleus from the hot path.
- D13 rejects *pure* polling because it burns a core, badly so under QEMU. The window must be adaptive and bounded, and should be tuned the way D60 tuned idle polling: CPU against latency at fixed loads.

### S3. Mask-and-signal lines for level-triggered and shared interrupts

- **Only when a JIT driver needs an INTx or ISA device.**
- A second generic handler mode: mask the source (an IOAPIC redirection entry), EOI, then signal the line. The driver thread clears the device's cause and unmasks the source through a capability. This is Linux's threaded IRQ with oneshot.
- Port I/O capabilities already exist. The missing piece is an INTx/ISA line capability with mask and unmask, since `IoApic` has routing only.
- **Proof:** a host PS/2 or 16550 driver, with the nucleus driver kept as a fallback and handed over the way the framebuffer is (D22): the host claims the device, and the nucleus takes it back when the host stops or panics.

### S4. Skip the extended-state save for vector-free handlers

- **Only if S0 shows the save matters.**
- Mark the handlers that provably never touch vector registers, and let `isr_common` skip the save for their vectors.
- **Constraint:** an ILC-compiled C# handler gives no such guarantee, because RyuJIT uses SSE for struct copies and zeroing. The guarantee needs either an audit of the generated code for each handler, rechecked whenever its code or the toolchain changes, or the handler moved to asm or C built without vector registers.
- **Constraint:** `RescheduleIfNeeded` may switch threads inside the handler path. Either the skip applies only to handlers that never switch, or the switch path saves the extended state itself.

### Not planned

- **JIT-compiled handlers or a restricted "uninterruptible" JIT mode.** Finding 2: high cost, gains of tens of ns.
- **Removing or JIT-recompiling the nucleus after boot.** Finding 1.
- **Inline port I/O (`in`/`out` as a JIT intrinsic).** It saves one call against a VM exit that costs microseconds. Reconsider only for a port-heavy legacy device.

## 5. Risks

- **Polling** raises guest busy time and host CPU at low load if the window does not adapt. Under KVM it interacts with D60's idle polling and with KVM's own halt polling.
- **Affinity** can overload one CPU with interrupts and the threads they wake. A thread that migrates leaves its vector behind unless the route follows it.
- **Masking a shared line** stalls every device on it until the slowest driver thread unmasks. A driver that dies while masked silences the line, so unmasking must be part of line teardown.
- **Skipping the save** corrupts thread state silently if a handler's generated code uses vector registers after all. `interrupts.extended_state_preserved` and `smp.vector_state_survives_preemption` must cover every vector that skips.
- **Measurement under KVM** is dominated by exits that bare metal does not have (G0). Conclusions may not transfer.

## 6. Test intentions

- **S0:** the benchmarks are repeatable from boot to boot within a stated noise band, and report typical and dirty-state entry costs separately.
- **S1, S2:**
  - `dotnet build -t:NetBench` latency percentiles and CPU per request at fixed loads, against the current baseline;
  - idle CPU unchanged;
  - no lost wakeups (a stress test with interrupts arriving while the thread switches between polling and blocking).
- **S3:**
  - an interrupt arriving while the line is masked is delivered after unmask, not lost;
  - teardown unmasks and frees;
  - the recovery shell takes input after the host stops and after a host panic.
- **S4:** the extended-state tests pass with the skip enabled. A negative control (a handler that deliberately touches vector registers on a skipping vector) must fail them.

## 7. Open decisions

- How S0's counters are exposed: an extension of the shell's `cpu` command, a bench mode, or both.
- S1: whether interrupts follow threads or threads follow interrupts; whether the route is static per queue or updated when a thread migrates.
- S2: the polling window and how it adapts (fixed, load-driven, or latency-driven); whether polling is on under bare metal (D60's idle polling is not).
- S3: the capability's shape for INTx and ISA lines; who unmasks if the driver thread exits abnormally.
- S4: how "uses no vector registers" is established and kept true: a code audit, a build check, or asm/C handlers.
