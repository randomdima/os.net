/*
 * os.net boot shim: the only hand-written machine code in the kernel.
 * Everything here is either something C# cannot express (CPU control registers, port I/O,
 * data in a bootloader-scanned section) or must run before managed code may run.
 * Managed callers bind to these symbols through [RuntimeImport] (SysV calling convention).
 */
    .intel_syntax noprefix

/* ---- Limine requests (layout must match OsNet.Kernel.Boot.BootRequests) ---- */

    .section .limine_requests, "aw"
    .balign 8
limine_requests_start_marker:
    .quad 0xf6b8f4b39de7d1ae, 0xfab91a6940fcb9cf, 0x785c6ed015d3e316, 0x181e920a7852b9d9

    .global osnet_boot_request_block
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

limine_requests_end_marker:
    .quad 0xadc0e0531bb10d03, 0x9572709f31764c62

/* ---- Data required by ILC-generated code ---- */

    .section .data
    .balign 8
    /* /GS-style stack cookie checked by methods with stackalloc; randomised in _start before any managed code. */
    .global __security_cookie
__security_cookie:
    .quad 0x2f8a9c4d6b1e3570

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

/* ---- Privileged instructions exposed to C# (OsNet.Kernel.Arch.X64.Cpu) ---- */

    .section .text

    .global osnet_boot_requests
osnet_boot_requests:
    lea rax, [rip + osnet_boot_request_block]
    ret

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

    .global osnet_pause
osnet_pause:
    pause
    ret

    .global osnet_halt_forever
osnet_halt_forever:
    cli
1:  hlt
    jmp 1b

/* ---- Runtime helpers referenced by ILC output, ahead of the real runtime (M2) ---- */

/* Stack cookie mismatch. Reason value = FailFastReason.StackBufferOverrun in the corelib. */
    .global RhpFallbackFailFast
RhpFallbackFailFast:
    mov edi, 10
    and rsp, -16
    call osnet_fail_fast
    jmp osnet_halt_forever

/* Only reached through __managed__Startup / reverse P/Invoke, neither of which the M0 kernel uses:
   trap loudly instead of running without a runtime. */
    .global RhpReversePInvoke
RhpReversePInvoke:
    ud2
    .global RhpReversePInvokeReturn
RhpReversePInvokeReturn:
    ud2

    .section .note.GNU-stack, "", @progbits
