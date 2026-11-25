/*
 * os.net boot shim: the only hand-written machine code in the kernel.
 * Everything here is either something C# cannot express (control registers, port I/O, interrupt
 * entry, data in a bootloader-scanned section) or must run before managed code may run.
 * Managed callers bind to these symbols through [RuntimeImport] (SysV calling convention).
 */
    .intel_syntax noprefix

/* ---- Limine requests (layout must match OsNet.Kernel.Boot.BootRequests) ---- */

    .section .limine_requests, "aw"
    .balign 8
limine_requests_start_marker:
    .quad 0xf6b8f4b39de7d1ae, 0xfab91a6940fcb9cf, 0x785c6ed015d3e316, 0x181e920a7852b9d9

osnet_boot_request_block:
    /* base revision 6 */
    .quad 0xf9562b2d5c95a6c8, 0x6a7b384944536bdc, 6

#define LIMINE_COMMON_MAGIC 0xc7b1dd30df4c8b88, 0x0a82e883a194f07b
    /* bootloader info */
    .quad LIMINE_COMMON_MAGIC, 0xf55038d8e2a1202f, 0x279426fcf5f59740
    .quad 0, 0
    /* HHDM */
    .quad LIMINE_COMMON_MAGIC, 0x48dcf1cb8ad2b852, 0x63984e959a98244b
    .quad 0, 0
    /* memory map */
    .quad LIMINE_COMMON_MAGIC, 0x67cf3d9d378a806f, 0xe304acdfc50c3c62
    .quad 0, 0
    /* executable address */
    .quad LIMINE_COMMON_MAGIC, 0x71ba76863cc55f63, 0xb2644a48c516a487
    .quad 0, 0
    /* executable command line */
    .quad LIMINE_COMMON_MAGIC, 0x4b161536e598651e, 0xb390ad4a2f1f303a
    .quad 0, 0
    /* TSC frequency */
    .quad LIMINE_COMMON_MAGIC, 0x10f2ee1d87d195e4, 0xf747a2b78f6ddb31
    .quad 0, 0

limine_requests_end_marker:
    .quad 0xadc0e0531bb10d03, 0x9572709f31764c62

/* ---- Data shared with C# or required by ILC-generated code ---- */

    .section .data
    .balign 8
    /* /GS-style stack cookie checked by methods with stackalloc; randomised in _start before any managed code. */
    .global __security_cookie
__security_cookie:
    .quad 0x2f8a9c4d6b1e3570

    /* Nonzero once CR4.OSXSAVE/XCR0 are set up: interrupt entry then uses XSAVE instead of FXSAVE. */
osnet_irq_use_xsave:
    .quad 0

/* ---- Entry ---- */

    .section .text

#define CR0_MP (1 << 1)
#define CR0_EM (1 << 2)
#define CR4_OSFXSR (1 << 9)
#define CR4_OSXMMEXCPT (1 << 10)

/* CPUID.1:ECX features implied by the x86-64-v2 ISA the kernel is compiled for (--instruction-set). */
#define CPUID1_ECX_V2 ((1 << 0) | (1 << 9) | (1 << 13) | (1 << 19) | (1 << 20) | (1 << 23))

#define COM1 0x3f8

/* Mirrors OsNet.Kernel.Platform.QemuDebugExit; ignored on hardware without the device. */
#define QEMU_DEBUG_EXIT_PORT 0xf4
#define QEMU_DEBUG_EXIT_FAILURE 0x11

    .global _start
    .type _start, @function
_start:
    /* Limine base revision 6 hands over with every CR4 extension cleared: SSE must be enabled
       before managed code runs, because RyuJIT uses SSE for ordinary struct copies and zeroing. */
    mov rax, cr0
    and rax, ~CR0_EM
    or rax, CR0_MP
    mov cr0, rax
    mov rax, cr4
    or rax, CR4_OSFXSR | CR4_OSXMMEXCPT
    mov cr4, rax

    mov eax, 1
    cpuid
    and ecx, CPUID1_ECX_V2
    cmp ecx, CPUID1_ECX_V2
    jne .Lcpu_unsupported

    rdtsc
    shl rdx, 32
    or rax, rdx
    xor [rip + __security_cookie], rax

    xor ebp, ebp
    and rsp, -16
    call osnet_kmain
    jmp osnet_halt_forever

.Lcpu_unsupported:
    lea rsi, [rip + .Lcpu_unsupported_msg]
.Lputs:
    mov al, [rsi]
    test al, al
    jz .Lreport_failure
    mov dx, COM1
    out dx, al
    inc rsi
    jmp .Lputs
.Lreport_failure:
    mov dx, QEMU_DEBUG_EXIT_PORT
    mov eax, QEMU_DEBUG_EXIT_FAILURE
    out dx, eax
    jmp osnet_halt_forever
    .size _start, . - _start

    .section .rodata
.Lcpu_unsupported_msg:
    .asciz "os.net: PANIC: CPU lacks x86-64-v2 (SSE4.2/POPCNT/CX16); use -cpu max or newer hardware\r\n"

/* ---- Boot handoff ---- */

    .section .text

    .global osnet_boot_requests
osnet_boot_requests:
    lea rax, [rip + osnet_boot_request_block]
    ret

/* void osnet_kernel_layout(KernelLayout* out) — section bounds from boot/linker.ld. */
    .global osnet_kernel_layout
osnet_kernel_layout:
    lea rax, [rip + __kernel_start]
    mov [rdi + 0], rax
    lea rax, [rip + __text_end]
    mov [rdi + 8], rax
    lea rax, [rip + __rodata_start]
    mov [rdi + 16], rax
    lea rax, [rip + __rodata_end]
    mov [rdi + 24], rax
    lea rax, [rip + __data_start]
    mov [rdi + 32], rax
    lea rax, [rip + __kernel_end]
    mov [rdi + 40], rax
    ret

/* void osnet_module_headers(void*** start, void*** end) — the ILC module header pointer list (__modules section). */
    .global osnet_module_headers
osnet_module_headers:
    lea rax, [rip + __modules_a]
    mov [rdi], rax
    lea rax, [rip + __modules_z]
    mov [rsi], rax
    ret

/* void osnet_call_on_stack(void* stackTop, void (*fn)(void)) — never returns; fn must not return either. */
    .global osnet_call_on_stack
osnet_call_on_stack:
    mov rsp, rdi
    xor ebp, ebp
    call rsi
    jmp osnet_halt_forever

/* ---- Port I/O ---- */

    .global osnet_in8
osnet_in8:
    mov edx, edi
    in al, dx
    movzx eax, al
    ret

    .global osnet_out8
osnet_out8:
    mov edx, edi
    mov eax, esi
    out dx, al
    ret

    .global osnet_out32
osnet_out32:
    mov edx, edi
    mov eax, esi
    out dx, eax
    ret

/* ---- MMIO: one access of exactly the given width, never merged or reordered by the compiler ---- */

    .global osnet_mmio_read32
osnet_mmio_read32:
    mov eax, [rdi]
    ret

    .global osnet_mmio_write32
osnet_mmio_write32:
    mov [rdi], esi
    ret

/* ---- CPU control ---- */

    .global osnet_pause
osnet_pause:
    pause
    ret

    .global osnet_halt_forever
osnet_halt_forever:
    cli
1:  hlt
    jmp 1b

/* Waits for the next interrupt with interrupts enabled; sti's one-instruction shadow closes the wake-up race. */
    .global osnet_enable_interrupts_and_halt
osnet_enable_interrupts_and_halt:
    sti
    hlt
    ret

    .global osnet_enable_interrupts
osnet_enable_interrupts:
    sti
    ret

    .global osnet_disable_interrupts
osnet_disable_interrupts:
    cli
    ret

    .global osnet_read_rflags
osnet_read_rflags:
    pushfq
    pop rax
    ret

/* Frame pointer of the caller (this function has no frame of its own). */
    .global osnet_read_rbp
osnet_read_rbp:
    mov rax, rbp
    ret

    .global osnet_rdtsc
osnet_rdtsc:
    rdtsc
    shl rdx, 32
    or rax, rdx
    ret

/* void osnet_cpuid(uint leaf, uint subleaf, CpuidResult* out) */
    .global osnet_cpuid
osnet_cpuid:
    mov r8, rdx
    mov r9, rbx
    mov eax, edi
    mov ecx, esi
    cpuid
    mov [r8 + 0], eax
    mov [r8 + 4], ebx
    mov [r8 + 8], ecx
    mov [r8 + 12], edx
    mov rbx, r9
    ret

    .global osnet_rdmsr
osnet_rdmsr:
    mov ecx, edi
    rdmsr
    shl rdx, 32
    or rax, rdx
    ret

    .global osnet_wrmsr
osnet_wrmsr:
    mov ecx, edi
    mov eax, esi
    mov rdx, rsi
    shr rdx, 32
    wrmsr
    ret

    .global osnet_xsetbv
osnet_xsetbv:
    mov ecx, edi
    mov eax, esi
    mov rdx, rsi
    shr rdx, 32
    xsetbv
    ret

    .global osnet_read_cr0
osnet_read_cr0:
    mov rax, cr0
    ret

    .global osnet_read_cr2
osnet_read_cr2:
    mov rax, cr2
    ret

    .global osnet_read_cr3
osnet_read_cr3:
    mov rax, cr3
    ret

    .global osnet_write_cr3
osnet_write_cr3:
    mov cr3, rdi
    ret

    .global osnet_read_cr4
osnet_read_cr4:
    mov rax, cr4
    ret

    .global osnet_write_cr4
osnet_write_cr4:
    mov cr4, rdi
    ret

    .global osnet_invlpg
osnet_invlpg:
    invlpg [rdi]
    ret

/* void osnet_set_xsave_mode(ulong enabled) */
    .global osnet_set_xsave_mode
osnet_set_xsave_mode:
    mov [rip + osnet_irq_use_xsave], rdi
    ret

/* ---- Descriptor tables ---- */

/* void osnet_load_gdt(DescriptorTablePointer* gdtr, ushort codeSelector, ushort dataSelector, ushort tssSelector) */
    .global osnet_load_gdt
osnet_load_gdt:
    lgdt [rdi]
    mov ds, dx
    mov es, dx
    mov ss, dx
    xor eax, eax
    mov fs, ax
    mov gs, ax
    ltr cx
    /* reload CS with a far return */
    pop rax
    push rsi
    push rax
    retfq

    .global osnet_load_idt
osnet_load_idt:
    lidt [rdi]
    ret

/* ---- Interrupt entry ----
 *
 * 256 stubs, 16 bytes apart starting at osnet_isr_stubs. Each pushes a uniform (error code, vector)
 * pair and joins isr_common, which builds an InterruptFrame (OsNet.Kernel.Arch.X64.InterruptFrame),
 * saves extended state (managed handlers freely use SSE) and calls osnet_interrupt_dispatch(frame).
 * Every vector runs on an IST stack (see Gdt.cs), so the interrupted stack is never written.
 */

/* Vectors for which the CPU pushes an error code. */
#define HAS_ERROR_CODE(n) ((n) == 8 || (n) == 10 || (n) == 11 || (n) == 12 || (n) == 13 || (n) == 14 || (n) == 17 || (n) == 21 || (n) == 29 || (n) == 30)

/* Upper bound for the XSAVE area; Xsave.cs panics at boot if the CPU needs more for the enabled XCR0. */
#define EXTENDED_STATE_AREA 4096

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
    mov [rsp + 520], rax
    mov [rsp + 528], rax
    mov [rsp + 536], rax
    mov [rsp + 544], rax
    mov [rsp + 552], rax
    mov [rsp + 560], rax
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
    pop r14
    pop r13
    pop r12
    pop r11
    pop r10
    pop r9
    pop r8
    pop rbp
    pop rdi
    pop rsi
    pop rdx
    pop rcx
    pop rbx
    pop rax
    add rsp, 16                         /* vector + error code */
    iretq

/* ---- Fault probes ----
 * Memory accesses that may fault. The dispatcher recognises the probe instruction address and resumes
 * at the matching fixup with rax = 1 (OsNet.Kernel.Arch.X64.FaultProbe).
 */

/* ulong osnet_probe_read8(void* address) — 0 if readable, 1 if the access faulted. */
    .global osnet_probe_read8
    .global osnet_probe_read8_access
    .global osnet_probe_read8_fixup
osnet_probe_read8:
    xor eax, eax
osnet_probe_read8_access:
    mov cl, [rdi]
osnet_probe_read8_fixup:
    ret

/* ulong osnet_probe_write8(void* address, byte value) */
    .global osnet_probe_write8
    .global osnet_probe_write8_access
    .global osnet_probe_write8_fixup
osnet_probe_write8:
    xor eax, eax
osnet_probe_write8_access:
    mov [rdi], sil
osnet_probe_write8_fixup:
    ret

/* ulong osnet_probe_execute(void* address) — calls address, which must contain a bare `ret`. */
    .global osnet_probe_execute
    .global osnet_probe_execute_fixup
osnet_probe_execute:
    xor eax, eax
    call rdi
osnet_probe_execute_fixup:
    ret

/* ---- Test support ---- */

    .global osnet_test_breakpoint
osnet_test_breakpoint:
    int3
    ret

/* Raises #UD; the test handler resumes 2 bytes later (the length of ud2). */
    .global osnet_test_invalid_opcode
osnet_test_invalid_opcode:
    ud2
    ret

/* ulong osnet_test_extended_state_survives_interrupt(void) — loads a pattern into xmm0-15, takes a
   breakpoint exception (whose managed handler uses SSE), and returns the number of corrupted registers. */
    .global osnet_test_extended_state_survives_interrupt
osnet_test_extended_state_survives_interrupt:
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    mov rax, 0x5a5a000000000000 + \r
    movq xmm\r, rax
    pinsrq xmm\r, rax, 1
    .endr
    int3
    xor ecx, ecx
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    mov rax, 0x5a5a000000000000 + \r
    movq rdx, xmm\r
    cmp rdx, rax
    setne dl
    movzx edx, dl
    add ecx, edx
    pextrq rdx, xmm\r, 1
    cmp rdx, rax
    setne dl
    movzx edx, dl
    add ecx, edx
    .endr
    mov eax, ecx
    ret

/* ---- Runtime helpers referenced by ILC output ---- */

/* GC write barriers: *rdi = rsi. RyuJIT assumes these preserve nearly every register, so they stay in asm.
   The heap is non-generational and non-concurrent (OsNet.Kernel.Runtime.GcHeap), so no card marking is
   needed yet; a generational or concurrent collector must extend these. */
    .global RhpAssignRef
RhpAssignRef:
    .global RhpCheckedAssignRef
RhpCheckedAssignRef:
    mov [rdi], rsi
    ret

/* Reason codes for osnet_fail_fast (OsNet.Kernel.Diagnostics.Panic.FailFast). */
#define FAIL_FAST_FALLBACK 0
#define FAIL_FAST_THROW_UNSUPPORTED 1

/* Runtime fail-fast; also the target of stack-cookie mismatches. */
    .global RhpFallbackFailFast
RhpFallbackFailFast:
    mov edi, FAIL_FAST_FALLBACK
    and rsp, -16
    call osnet_fail_fast
    jmp osnet_halt_forever

/* Exception dispatch entry points and its native helpers: stand-ins until the managed exception
   dispatcher runs (next M2 step). Reaching any of them means an exception was thrown. */
    .global RhpThrowEx
RhpThrowEx:
    .global RhpRethrow
RhpRethrow:
    .global RhpThrowHwEx
RhpThrowHwEx:
    .global RhpCallCatchFunclet
RhpCallCatchFunclet:
    .global RhpCallFilterFunclet
RhpCallFilterFunclet:
    .global RhpCallFinallyFunclet
RhpCallFinallyFunclet:
    .global RhpEHEnumInitFromStackFrameIterator
RhpEHEnumInitFromStackFrameIterator:
    .global RhpEHEnumNext
RhpEHEnumNext:
    .global RhpSfiInit
RhpSfiInit:
    .global RhpSfiNext
RhpSfiNext:
    mov edi, FAIL_FAST_THROW_UNSUPPORTED
    and rsp, -16
    call osnet_fail_fast
    jmp osnet_halt_forever

/* Interface call through a dispatch cell (r11 = cell, rdi = this).
   Fast path: the cell's monomorphic cache (MethodTable at [cell], target at [cell + 8], see
   Internal.Runtime.DispatchCell). Otherwise the managed resolver RhpCidResolve_Worker(this, cell) finds and
   caches the target. All argument registers are preserved across it; upstream's lock-free hashtable probe
   in front of the resolver is a later optimisation. A null `this` faults on the first load. */
    .global RhpInterfaceDispatch
RhpInterfaceDispatch:
    mov r10, [rdi]
    cmp [r11], r10
    jne 1f
    jmp qword ptr [r11 + 8]
1:  push rdi
    push rsi
    push rdx
    push rcx
    push r8
    push r9
    sub rsp, 136                        /* 8 pad (16-byte alignment at the call) + xmm0-7 */
    movdqu [rsp + 0], xmm0
    movdqu [rsp + 16], xmm1
    movdqu [rsp + 32], xmm2
    movdqu [rsp + 48], xmm3
    movdqu [rsp + 64], xmm4
    movdqu [rsp + 80], xmm5
    movdqu [rsp + 96], xmm6
    movdqu [rsp + 112], xmm7
    mov rsi, r11
    call RhpCidResolve_Worker
    movdqu xmm0, [rsp + 0]
    movdqu xmm1, [rsp + 16]
    movdqu xmm2, [rsp + 32]
    movdqu xmm3, [rsp + 48]
    movdqu xmm4, [rsp + 64]
    movdqu xmm5, [rsp + 80]
    movdqu xmm6, [rsp + 96]
    movdqu xmm7, [rsp + 112]
    add rsp, 136
    pop r9
    pop r8
    pop rcx
    pop rdx
    pop rsi
    pop rdi
    jmp rax

/* P/Invoke transition frames. The kernel's collector will find threads through the scheduler rather than
   transition frames, so linking a frame to its thread is not needed yet. */
    .global RhpPInvoke
RhpPInvoke:
    ret
    .global RhpPInvokeReturn
RhpPInvokeReturn:
    ret

/* Only reached through __managed__Startup / reverse P/Invoke, neither of which the kernel uses yet:
   trap loudly instead of running without a runtime. */
    .global RhpReversePInvoke
RhpReversePInvoke:
    ud2
    .global RhpReversePInvokeReturn
RhpReversePInvokeReturn:
    ud2

    .section .note.GNU-stack, "", @progbits
