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
    /* framebuffer */
    .quad LIMINE_COMMON_MAGIC, 0x9d5827dcd881dd75, 0xa3148604f6fab11b
    .quad 0, 0
    /* RSDP */
    .quad LIMINE_COMMON_MAGIC, 0xc5e77b6b397e7b43, 0x27637845accdcf3c
    .quad 0, 0
    /* modules (the ramdisk: module_path entries in limine.conf) */
    .quad LIMINE_COMMON_MAGIC, 0x3e7e279702be32af, 0xca1c4f3bd1280cee
    .quad 0, 0
    /* multiprocessor (application processors start parked; flags = 0: xAPIC mode) */
    .quad LIMINE_COMMON_MAGIC, 0x95a67b819a1b857e, 0xa0b61b723b6a73e0
    .quad 0, 0, 0

limine_requests_end_marker:
    .quad 0xadc0e0531bb10d03, 0x9572709f31764c62

/* ---- Data shared with C# or required by ILC-generated code ---- */

    .section .data
    .balign 8
    /* /GS-style stack cookie checked by methods with stackalloc; randomised in _start before any managed code. */
    .global __security_cookie
__security_cookie:
    .quad 0x2f8a9c4d6b1e3570

    /* How interrupt entry saves extended state (OsNet.Kernel.Arch.X64.ExtendedState): 0 FXSAVE, 1 XSAVE, 2 XSAVEC. */
osnet_irq_xsave_mode:
    .quad 0
    /* Stack bytes interrupt entry reserves for the extended state: the enabled state's size, 64-byte aligned. */
osnet_irq_save_area_bytes:
    .quad 4096
    /* The widest enabled vector register: 16 (SSE), 32 (AVX state, VEX allowed) or 64 (AVX-512 state, EVEX allowed). */
osnet_vector_bytes:
    .quad 16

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
    mov r8d, ecx
    and ecx, CPUID1_ECX_V2
    cmp ecx, CPUID1_ECX_V2
    jne .Lcpu_unsupported

    /* The stack-guard cookie: the TSC, mixed with RDRAND where the CPU has it (CPUID.1:ECX bit 30). RDRAND can fail
       transiently: Intel's DRNG guide retries ten times. */
    rdtsc
    shl rdx, 32
    or rax, rdx
    xor [rip + __security_cookie], rax
    bt r8d, 30
    jnc 2f
    mov ecx, 10
1:  rdrand rax
    jc 3f
    loop 1b
    jmp 2f
3:  xor [rip + __security_cookie], rax
2:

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
    bt r8d, 31                      /* QEMU's exit port only under a hypervisor (CPUID.1:ECX[31]) */
    jnc osnet_halt_forever
    mov dx, QEMU_DEBUG_EXIT_PORT
    mov eax, QEMU_DEBUG_EXIT_FAILURE
    out dx, eax
    jmp osnet_halt_forever
    .size _start, . - _start

    .section .rodata
    /* Console font: Terminus 8x16 (PSF1, SIL OFL 1.1; see common/third_party/fonts/terminus). */
    .balign 16
    .global osnet_console_font
osnet_console_font:
    .incbin "common/third_party/fonts/terminus/ter-v16n.psf"
    .global osnet_console_font_end
osnet_console_font_end:

.Lcpu_unsupported_msg:
    .asciz "os.net: PANIC: CPU lacks x86-64-v2 (SSE4.2/POPCNT/CX16); use -cpu max or newer hardware\r\n"

/* ---- Boot handoff ---- */

    .section .text

    .global osnet_boot_requests
osnet_boot_requests:
    lea rax, [rip + osnet_boot_request_block]
    ret

/* void osnet_kernel_layout(KernelLayout* out) — section bounds from 1-boot/machine/boot/linker.ld. */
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

/* ---- Threads ---- */

    .global osnet_set_current_thread
osnet_set_current_thread:
    mov gs:[8], rdi                     /* PerCpu.CurrentThread */
    ret

/* void osnet_set_gs_base(PerCpu* block): IA32_GS_BASE (the kernel never uses swapgs: no user mode). */
    .global osnet_set_gs_base
osnet_set_gs_base:
    mov ecx, 0xC0000101
    mov eax, edi
    mov rdx, rdi
    shr rdx, 32
    wrmsr
    ret

/* PerCpu* osnet_this_cpu(void) */
    .global osnet_this_cpu
osnet_this_cpu:
    mov rax, gs:[0]
    ret

/* One gs-relative load each: atomic with respect to the thread moving to another CPU, unlike reading
   osnet_this_cpu and then the field. */
    .global osnet_current_thread
osnet_current_thread:
    mov rax, gs:[8]                     /* PerCpu.CurrentThread */
    ret

    .global osnet_interrupt_nesting
osnet_interrupt_nesting:
    mov eax, gs:[24]                    /* PerCpu.InterruptNesting */
    ret

/* void osnet_switch_context(ulong* saveRsp, ulong loadRsp) — saves the callee-saved registers of the
   current thread on its stack, stores its RSP, and resumes the thread whose RSP is loadRsp. Caller-saved
   and vector registers need no saving at a call boundary (SysV); interrupted threads have their full state
   on their stack, saved by isr_common. Called with interrupts disabled.
   The caller-saved registers, vector registers whole, are cleared for the resumed thread: an idle CPU's interrupt frame
   would otherwise keep the previous thread's last references in front of the conservative collector, keeping an app
   unloaded (P6). */
    .global osnet_switch_context
osnet_switch_context:
    push rbp
    push rbx
    push r12
    push r13
    push r14
    push r15
    mov [rdi], rsp
    mov rsp, rsi
    pop r15
    pop r14
    pop r13
    pop r12
    pop rbx
    pop rbp
    xor eax, eax
    xor ecx, ecx
    xor edx, edx
    xor esi, esi
    xor edi, edi
    xor r8d, r8d
    xor r9d, r9d
    xor r10d, r10d
    xor r11d, r11d
    cmp qword ptr [rip + osnet_vector_bytes], 16
    jne 1f
    pxor xmm0, xmm0
    pxor xmm1, xmm1
    pxor xmm2, xmm2
    pxor xmm3, xmm3
    pxor xmm4, xmm4
    pxor xmm5, xmm5
    pxor xmm6, xmm6
    pxor xmm7, xmm7
    pxor xmm8, xmm8
    pxor xmm9, xmm9
    pxor xmm10, xmm10
    pxor xmm11, xmm11
    pxor xmm12, xmm12
    pxor xmm13, xmm13
    pxor xmm14, xmm14
    pxor xmm15, xmm15
    ret
1:  vzeroall
    cmp qword ptr [rip + osnet_vector_bytes], 64
    jne 2f
    .irp r, 16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31
    vpxord xmm\r, xmm\r, xmm\r                /* EVEX: clears the whole ZMM register */
    .endr
2:  ret

/* First instruction of every new thread: osnet_switch_context "returns" here with r12 = its control block.
   OsNet.Kernel.Threading.Scheduler.ThreadMain never returns. */
    .global osnet_thread_trampoline
osnet_thread_trampoline:
    mov rdi, r12
    xor ebp, ebp
    and rsp, -16
    call osnet_thread_main
    ud2

/* void osnet_spill_registers_and_call(void (*fn)(ulong rsp)) — pushes the callee-saved registers so a
   conservative stack scan from the passed RSP sees every object reference the caller's frames hold. */
    .global osnet_spill_registers_and_call
osnet_spill_registers_and_call:
    push rbp
    push rbx
    push r12
    push r13
    push r14
    push r15
    mov rax, rdi
    mov rdi, rsp
    sub rsp, 8                      /* 16-byte alignment at the call */
    call rax
    add rsp, 8
    pop r15
    pop r14
    pop r13
    pop r12
    pop rbx
    pop rbp
    ret

/* void osnet_capture_context(PAL_LIMITED_CONTEXT* context): the caller's IP (this call's return address), SP after
   the return and callee-saved registers, for an unwinder to start from (FrameIterator.CallerReturnAddresses). */
    .global osnet_capture_context
osnet_capture_context:
    mov rax, [rsp]
    mov [rdi + 0x00], rax
    lea rax, [rsp + 8]
    mov [rdi + 0x08], rax
    mov [rdi + 0x10], rbp
    mov [rdi + 0x20], rbx
    mov [rdi + 0x30], r12
    mov [rdi + 0x38], r13
    mov [rdi + 0x40], r14
    mov [rdi + 0x48], r15
    ret

/* ulong osnet_save_flags_and_disable_interrupts(void) / void osnet_restore_flags(ulong) */
    .global osnet_save_flags_and_disable_interrupts
osnet_save_flags_and_disable_interrupts:
    pushfq
    pop rax
    cli
    ret

    .global osnet_restore_flags
osnet_restore_flags:
    push rdi
    popfq
    ret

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

    .global osnet_in16
osnet_in16:
    mov edx, edi
    in ax, dx
    movzx eax, ax
    ret

    .global osnet_in32
osnet_in32:
    mov edx, edi
    in eax, dx
    ret

    .global osnet_out16
osnet_out16:
    mov edx, edi
    mov eax, esi
    out dx, ax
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

/* The last way to reset: with an empty IDT, int3 cannot be delivered, nor the #DF that follows, and the CPU shuts
   down (Intel SDM Vol. 3A §6.15, interrupt 8: a fault during #DF), which PC chipsets turn into a reset. */
    .global osnet_triple_fault
osnet_triple_fault:
    cli
    lidt [rip + .Lempty_idt]
    int3
    jmp osnet_halt_forever

    .section .rodata
    .balign 8
.Lempty_idt:
    .word 0
    .quad 0
    .text

/* Application processor entry (Limine's goto_address; rdi = limine_mp_info*). extra_argument (+24) points to
   OsNet.Kernel.Arch.X64.Smp.ApStart: { kernel CR3, stack top, entry function }. Leaves the bootloader's page
   tables and stack at once, then calls the entry with the ApStart pointer. */
    .global osnet_ap_entry
osnet_ap_entry:
    /* The CPU state the kernel assumes, as the BSP has it: SSE usable (CR0.EM clear, MP set; CR4.OSFXSR and
       OSXMMEXCPT), and write protection honoured in ring 0 (CR0.WP). Compiled code uses SSE anywhere. */
    mov rax, cr0
    and rax, ~(1 << 2)
    or rax, (1 << 1) | (1 << 16)
    mov cr0, rax
    mov rax, cr4
    or rax, (1 << 9) | (1 << 10)
    mov cr4, rax
    fninit
    mov rsi, [rdi + 24]
    mov rax, [rsi]
    mov cr3, rax
    mov rsp, [rsi + 8]
    xor ebp, ebp
    mov rdi, rsi
    call [rsi + 16]
    jmp osnet_halt_forever

/* Waits for the next interrupt. Called with interrupts off after publishing the idle state: sti's
   one-instruction shadow delivers a wake-up sent after that only once hlt has started. */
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

/* void osnet_wbinvd(void): writes this CPU's caches back to memory, so a reset does not drop what they held (the boot record). */
    .global osnet_wbinvd
osnet_wbinvd:
    wbinvd
    ret

/* int osnet_rdrand64(ulong* out): 1 if the DRNG delivered a value (CF), else 0. */
    .global osnet_rdrand64
osnet_rdrand64:
    rdrand rax
    jnc 1f
    mov [rdi], rax
    mov eax, 1
    ret
1:  xor eax, eax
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

/* void osnet_set_xsave_mode(ulong mode, ulong areaBytes, ulong vectorBytes) */
    .global osnet_set_xsave_mode
osnet_set_xsave_mode:
    mov [rip + osnet_irq_xsave_mode], rdi
    mov [rip + osnet_irq_save_area_bytes], rsi
    mov [rip + osnet_vector_bytes], rdx
    ret

/* ---- Descriptor tables ---- */

/* void osnet_load_gdt(DescriptorTablePointer* gdtr, ushort codeSelector, ushort dataSelector, ushort tssSelector) */
    .global osnet_load_gdt
osnet_load_gdt:
    lgdt [rdi]
    mov ds, dx
    mov es, dx
    mov ss, dx
    /* FS and GS keep their selectors: loading one would reset its base, which the TLS (FS) and per-CPU
       (GS) MSRs hold. */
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
 * Most vectors run on the interrupted thread's stack, so the scheduler can switch threads inside a handler;
 * only #DF, NMI and #MC have IST stacks (Interrupts.IstFor, Gdt.cs).
 */

/* InterruptFrame.Rip: 15 saved registers, the vector and the error code below it. */
#define FRAME_RIP (17 * 8)
#define FRAME_RDI (9 * 8)

/* Vectors for which the CPU pushes an error code. */
#define HAS_ERROR_CODE(n) ((n) == 8 || (n) == 10 || (n) == 11 || (n) == 12 || (n) == 13 || (n) == 14 || (n) == 17 || (n) == 21 || (n) == 29 || (n) == 30)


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

    /* An allocation fast path interrupted before its commit starts again (see "Allocation fast paths"). */
    mov rax, [rbx + FRAME_RIP]
    lea rcx, [rip + RhpNewFast]
    cmp rax, rcx
    jb 6f
    lea rdx, [rip + osnet_new_object_committed]
    cmp rax, rdx
    jb 5f
    lea rcx, [rip + RhpNewArrayFast]
    cmp rax, rcx
    jb 6f
    lea rdx, [rip + osnet_new_array_committed]
    cmp rax, rdx
    jae 6f
5:  mov [rbx + FRAME_RIP], rcx
    lock inc qword ptr [rip + osnet_alloc_restarts]
6:
    /* A write barrier interrupted anywhere has its slot's card marked now (see "GC write barriers"); a card marked
       for a store not yet made is harmless. */
    lea rcx, [rip + osnet_write_barriers]
    cmp rax, rcx
    jb 9f
    lea rcx, [rip + osnet_write_barriers_end]
    cmp rax, rcx
    jae 9f
    mov rdx, [rbx + FRAME_RDI]
    cmp rdx, [rip + g_lowest_address]
    jb 9f
    cmp rdx, [rip + g_highest_address]
    jae 9f
    mov rcx, rdx
    shr rcx, 11
    add rcx, [rip + g_card_table]
    mov byte ptr [rcx], 0xFF
    shr rdx, 21
    add rdx, [rip + g_card_bundle_table]
    mov byte ptr [rdx], 0xFF
    lock inc qword ptr [rip + osnet_barrier_completions]
9:

    /* XSAVEOPT is not used: its modified optimization may skip a component that is unchanged since the last XRSTOR from
       the same address, but this area is stack that other frames reuse in between. */
    sub rsp, [rip + osnet_irq_save_area_bytes]
    and rsp, -64
    mov rcx, [rip + osnet_irq_xsave_mode]
    test rcx, rcx
    je 1f
    /* XRSTOR faults on nonzero reserved header bytes, which neither XSAVE nor XSAVEC is required to write. */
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
    cmp rcx, 2
    je 7f
    xsave64 [rsp]
    jmp 2f
7:  xsavec64 [rsp]
2:  /* The handlers' legacy-SSE code (the kernel is v2) after dirty upper halves costs a transition on some CPUs. */
    cmp qword ptr [rip + osnet_vector_bytes], 16
    je 8f
    vzeroupper
    jmp 8f
1:  fxsave64 [rsp]
8:
    cld
    mov rdi, rbx
    call osnet_interrupt_dispatch

    cmp qword ptr [rip + osnet_irq_xsave_mode], 0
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

/* ---- Allocation fast paths (OS-Plan.md §3.9, D57) ----
 *
 * Small objects are bumped out of the current thread's allocation context (ThreadControlBlock.AllocContext) with
 * interrupts on. From its first instruction to its commit, the store of the bumped pointer, a fast path reads the
 * context and writes only the new object's MethodTable and length, which lie at or beyond the context's pointer and
 * so belong to no object yet. isr_common moves a fast path interrupted before its commit back to its first
 * instruction: a collection, which stops CPUs with an IPI and retires every context, never sees an allocation
 * half-done, and a preempted thread rereads its context when it runs again. Arguments stay untouched until the
 * commit. What the fast path cannot do (a full context, a large object, a GC stress collection due) goes to GcHeap's
 * C# path. Under GC stress each allocation counts down to the next collection first (a restart may count twice).
 */
#define TCB_AllocPointer 0x100
#define TCB_AllocLimit 0x108
#define MT_BaseSize 4
#define LARGE_OBJECT_BYTES 85000
#define MAX_ARRAY_LENGTH 0x7FFFFFFF

    .section .text
    .balign 16
/* void* RhpNewFast(MethodTable* type) */
    .global RhpNewFast
RhpNewFast:
    cmp dword ptr [rip + osnet_alloc_stress], 0
    jne 1f
2:  mov rax, gs:[8]                     /* PerCpu.CurrentThread */
    mov ecx, [rdi + MT_BaseSize]
    mov rdx, [rax + TCB_AllocPointer]
    add rcx, rdx
    cmp rcx, [rax + TCB_AllocLimit]
    ja osnet_new_object_slow
    mov [rdx], rdi
    mov [rax + TCB_AllocPointer], rcx
    .global osnet_new_object_committed
osnet_new_object_committed:
    mov rax, rdx
    ret
1:  lock dec dword ptr [rip + osnet_alloc_stress_countdown]
    jle osnet_new_object_slow
    jmp 2b

/* void* RhpNewArrayFast(MethodTable* type, nint length); also RhpNewPtrArrayFast and RhNewString */
    .balign 16
    .global RhpNewArrayFast
    .global RhpNewPtrArrayFast
    .global RhNewString
RhpNewArrayFast:
RhpNewPtrArrayFast:
RhNewString:
    cmp dword ptr [rip + osnet_alloc_stress], 0
    jne 1f
2:  cmp rsi, MAX_ARRAY_LENGTH
    ja osnet_new_array_slow             /* negative too */
    movzx ecx, word ptr [rdi]           /* component size */
    imul rcx, rsi
    mov edx, [rdi + MT_BaseSize]
    lea rcx, [rcx + rdx + 7]
    and rcx, -8
    cmp rcx, LARGE_OBJECT_BYTES
    jae osnet_new_array_slow
    mov rax, gs:[8]
    mov rdx, [rax + TCB_AllocPointer]
    add rcx, rdx
    cmp rcx, [rax + TCB_AllocLimit]
    ja osnet_new_array_slow
    mov [rdx], rdi
    mov [rdx + 8], esi
    mov [rax + TCB_AllocPointer], rcx
    .global osnet_new_array_committed
osnet_new_array_committed:
    mov rax, rdx
    ret
1:  lock dec dword ptr [rip + osnet_alloc_stress_countdown]
    jle osnet_new_array_slow
    jmp 2b

    .section .data
    .balign 8
    .global osnet_alloc_restarts
osnet_alloc_restarts:
    .quad 0
    .global osnet_barrier_completions
osnet_barrier_completions:
    .quad 0
    /* GC stress (GcEnvironment): whether it is on, and allocations left until its next collection. */
osnet_alloc_stress:
    .long 0
osnet_alloc_stress_countdown:
    .long 0
    .section .text

/* int* osnet_alloc_stress_state(void): the two ints above / ulong osnet_alloc_restart_count(void) */
    .global osnet_alloc_stress_state
osnet_alloc_stress_state:
    lea rax, [rip + osnet_alloc_stress]
    ret

    .global osnet_alloc_restart_count
osnet_alloc_restart_count:
    mov rax, [rip + osnet_alloc_restarts]
    ret

/* ulong osnet_barrier_completion_count(void): write barriers whose card isr_common marked */
    .global osnet_barrier_completion_count
osnet_barrier_completion_count:
    mov rax, [rip + osnet_barrier_completions]
    ret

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

/* void osnet_bench_breakpoints(ulong count): count breakpoint exceptions in a row. */
    .global osnet_bench_breakpoints
osnet_bench_breakpoints:
1:  int3
    dec rdi
    jnz 1b
    ret

/* void osnet_test_hold_vectors(const void* values, void* observed, ulong width, ulong spins)
   Loads every vector register of the enabled width from values (xmm0-15 at 16 bytes each; ymm0-15 at 32; zmm0-31 at 64,
   then k0-7 at 8 bytes each), then takes a breakpoint (spins = 0) or counts spins down without touching them, and stores
   them to observed in the same layout. Whatever interrupts, preempts or moves the thread meanwhile must not change them. */
    .global osnet_test_hold_vectors
osnet_test_hold_vectors:
    cmp rdx, 32
    je .Lhold_ymm
    ja .Lhold_zmm
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    movdqu xmm\r, [rdi + \r * 16]
    .endr
    call .Lhold_wait
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    movdqu [rsi + \r * 16], xmm\r
    .endr
    ret
.Lhold_ymm:
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    vmovdqu ymm\r, [rdi + \r * 32]
    .endr
    call .Lhold_wait
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    vmovdqu [rsi + \r * 32], ymm\r
    .endr
    vzeroupper
    ret
.Lhold_zmm:
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31
    vmovdqu64 zmm\r, [rdi + \r * 64]
    .endr
    .irp r, 0,1,2,3,4,5,6,7
    kmovq k\r, [rdi + 2048 + \r * 8]
    .endr
    call .Lhold_wait
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31
    vmovdqu64 [rsi + \r * 64], zmm\r
    .endr
    .irp r, 0,1,2,3,4,5,6,7
    kmovq [rsi + 2048 + \r * 8], k\r
    .endr
    vzeroupper
    ret
.Lhold_wait:
    test rcx, rcx
    jnz 1f
    int3
    ret
1:  dec rcx
    jnz 1b
    ret

/* void osnet_test_clobber_vectors(ulong width): sets every vector and opmask register of the enabled width to all ones,
   leaving the upper halves dirty, as JIT-compiled code interrupted mid-loop would. */
    .global osnet_test_clobber_vectors
osnet_test_clobber_vectors:
    cmp rdi, 32
    je 2f
    ja 3f
    .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    pcmpeqd xmm\r, xmm\r
    .endr
    ret
2:  .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    vpcmpeqd ymm\r, ymm\r, ymm\r
    .endr
    ret
3:  .irp r, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31
    vpternlogd zmm\r, zmm\r, zmm\r, 0xff
    .endr
    .irp r, 0,1,2,3,4,5,6,7
    kxnorq k\r, k0, k0
    .endr
    ret

/* ---- Runtime helpers referenced by ILC output ---- */

/* GC write barriers: *rdi = rsi, then the card marking upstream's generational GC needs (ported from dotnet/runtime
   src/coreclr/runtime/amd64/WriteBarriers.S, v11.0.0, MIT). The globals are the GC's (1-boot/memory/gc-native/osnet_gc_ee.cpp,
   StompWriteBarrier): software write watch while a background GC runs, then the card of the slot and its card bundle
   when the reference is ephemeral. They keep rdi and rsi, and clobber only r10 and r11 (rax carries the exchanges'
   results): a thread is stopped at any instruction (OS-Plan D38), so isr_common marks the card of a barrier it
   interrupts from the rdi it saved, before a collection could look for it (Tech-Debt C36). The four lie between
   osnet_write_barriers and osnet_write_barriers_end for that check. */
.macro WRITE_BARRIER_CORE name
    mov r11, [rip + g_write_watch_table]
    test r11, r11
    je \name\()_CheckCardTable
    mov r10, rdi
    shr r10, 12
    cmp byte ptr [r10 + r11], 0
    jne \name\()_CheckCardTable
    mov byte ptr [r10 + r11], 0xFF
\name\()_CheckCardTable:
    cmp rsi, [rip + g_ephemeral_low]
    jb \name\()_Done
    cmp rsi, [rip + g_ephemeral_high]
    jae \name\()_Done
    mov r10, rdi
    shr r10, 11
    add r10, [rip + g_card_table]
    cmp byte ptr [r10], 0xFF
    je \name\()_Done
    mov byte ptr [r10], 0xFF
    mov r10, rdi
    shr r10, 21
    add r10, [rip + g_card_bundle_table]
    cmp byte ptr [r10], 0xFF
    je \name\()_Done
    mov byte ptr [r10], 0xFF
\name\()_Done:
    ret
.endm

/* The slot is checked against the heap's bounds first: a store to a stack, static or native slot marks no card. */
.macro CHECKED_WRITE_BARRIER_CORE name
    cmp rdi, [rip + g_lowest_address]
    jb \name\()_Outside
    cmp rdi, [rip + g_highest_address]
    jae \name\()_Outside
    WRITE_BARRIER_CORE \name
\name\()_Outside:
    ret
.endm

    .global osnet_write_barriers
osnet_write_barriers:

    .global RhpAssignRef
RhpAssignRef:
    mov [rdi], rsi
    WRITE_BARRIER_CORE RhpAssignRef

    .global RhpCheckedAssignRef
RhpCheckedAssignRef:
    mov [rdi], rsi
    CHECKED_WRITE_BARRIER_CORE RhpCheckedAssignRef

/* object RhpCheckedLockCmpXchg(ref object location, object value, object comparand) — Interlocked on
   references, with the checked barrier when the store happened. */
    .global RhpCheckedLockCmpXchg
RhpCheckedLockCmpXchg:
    mov rax, rdx
    lock cmpxchg [rdi], rsi
    jne RhpCheckedLockCmpXchg_NoStore
    CHECKED_WRITE_BARRIER_CORE RhpCheckedLockCmpXchg
RhpCheckedLockCmpXchg_NoStore:
    ret

/* object RhpCheckedXchg(ref object location, object value) */
    .global RhpCheckedXchg
RhpCheckedXchg:
    mov rax, rsi
    xchg [rdi], rax
    CHECKED_WRITE_BARRIER_CORE RhpCheckedXchg

    .global osnet_write_barriers_end
osnet_write_barriers_end:

/* Reason codes for osnet_fail_fast (OsNet.Kernel.Diagnostics.Panic.FailFast). */
#define FAIL_FAST_FALLBACK 0
#define FAIL_FAST_THROW_UNSUPPORTED 1   /* a runtime path that is not implemented yet */

/* Runtime fail-fast; also the target of stack-cookie mismatches. */
    .global RhpFallbackFailFast
RhpFallbackFailFast:
    mov edi, FAIL_FAST_FALLBACK
    and rsp, -16
    call osnet_fail_fast
    jmp osnet_halt_forever

/* ---- Exception dispatch (ported from dotnet/runtime nativeaot/Runtime/amd64/ExceptionHandling.S, v11.0.0, MIT) ----
 * Layouts come from src/CoreLib/Generated/AsmOffsets.cs (Unix amd64). The managed dispatcher is
 * Runtime.Base's ExceptionHandling.cs; the stack-frame iterator and EH enumeration are
 * OsNet.Kernel.Runtime.Unwinding. The ExInfo chain head lives in the current thread's control block
 * (TCB_ExInfoHead) instead of upstream's Thread::m_pExInfoStackHead.
 */
#define SIZEOF_ExInfo 0x190
#define ExInfo_m_pPrevExInfo 0x0
#define ExInfo_m_pExContext 0x8
#define ExInfo_m_exception 0x10
#define ExInfo_m_kind 0x18
#define ExInfo_m_passNumber 0x19
#define ExInfo_m_idxCurClause 0x1c
#define SIZEOF_PAL_LIMITED_CONTEXT 0x50
#define REGDISPLAY_pRbx 0x18
#define REGDISPLAY_pRbp 0x20
#define REGDISPLAY_pR12 0x58
#define REGDISPLAY_pR13 0x60
#define REGDISPLAY_pR14 0x68
#define REGDISPLAY_pR15 0x70
#define REGDISPLAY_SP 0x78
#define EXKIND_THROW 1
#define EXKIND_HARDWARE_FAULT 2
#define EXKIND_RETHROW_FLAG 4

/* The current thread's control block (OsNet.Kernel.Threading.ThreadControlBlock) is at gs:[8]
   (OsNet.Kernel.Arch.X64.PerCpu.CurrentThread); the ExInfo chain head is a field of it. */
#define TCB_ExInfoHead 0x8


/* Builds a PAL_LIMITED_CONTEXT for the throw site (the caller of the RhpThrow* entry) and an ExInfo below
   it, links the ExInfo into the chain, and leaves: rsi = ExInfo*, rdx = 0, rax = old chain head.
   Stack on entry: [rsp] = return address into the throw stub, [rsp + 8] = return address of the throw site. */
.macro BUILD_THROW_FRAME kind
    lea rax, [rsp + 8]              /* throw site RSP */
    mov rcx, [rsp]                  /* throw site IP */
    xor edx, edx
    push rdx                        /* padding */
    push r15
    push r14
    push r13
    push r12
    push rdx                        /* Rdx = 0 */
    push rbx
    push rdx                        /* Rax = 0 */
    push rbp
    push rax                        /* Rsp */
    push rcx                        /* IP */
    sub rsp, SIZEOF_ExInfo
    mov rsi, rsp
    mov [rsi + ExInfo_m_exception], rdx
    mov byte ptr [rsi + ExInfo_m_passNumber], 1
    mov dword ptr [rsi + ExInfo_m_idxCurClause], 0xFFFFFFFF
    mov byte ptr [rsi + ExInfo_m_kind], \kind
    mov rcx, gs:[8]
    mov rax, [rcx + TCB_ExInfoHead]
    mov [rsi + ExInfo_m_pPrevExInfo], rax
    mov [rcx + TCB_ExInfoHead], rsi
    lea rcx, [rsp + SIZEOF_ExInfo]
    mov [rsi + ExInfo_m_pExContext], rcx
.endm

/* void RhpThrowEx(object exception) — never returns. */
    .global RhpThrowEx
RhpThrowEx:
    BUILD_THROW_FRAME EXKIND_THROW
    /* rdi = exception, rsi = ExInfo* */
    call RhThrowEx
    int3

/* void RhpThrowExact(object exception) — throw keeping the exception's stack trace (runtime-async
   resumption rethrowing a captured exception); kind as in NativeAOT's amd64/ExceptionHandling.S. */
    .global RhpThrowExact
RhpThrowExact:
    BUILD_THROW_FRAME EXKIND_RETHROW_FLAG
    call RhThrowEx
    int3

/* void RhpRethrow() — `throw;` inside a catch handler; never returns. */
    .global RhpRethrow
RhpRethrow:
    BUILD_THROW_FRAME 0
    mov rdi, rax                    /* rdi = active ExInfo (the one whose catch handler is running) */
    call RhRethrow
    int3

/* void* RhpCallCatchFunclet(object exception, void* handler, REGDISPLAY* regs, ExInfo* exInfo)
   Runs the catch funclet with the handling frame's callee-saved registers, pops every ExInfo whose frame
   is unwound by resuming, then resumes at the address the funclet returns, on the handling frame's stack.
   Frame (after prologue): [rsp+0x10] exception, [+0x18] handler, [+0x20] REGDISPLAY*, [+0x28] ExInfo*;
   OsNet.Kernel.Runtime.Exceptions reads ExInfo* from here when unwinding a frame that threw inside a catch. */
    .global RhpCallCatchFunclet
    .global RhpCallCatchFunclet2
RhpCallCatchFunclet:
    push r15
    push r14
    push r13
    push r12
    push rbx
    push rbp
    sub rsp, 0x38
    mov [rsp + 0x10], rdi
    mov [rsp + 0x18], rsi
    mov [rsp + 0x20], rdx
    mov [rsp + 0x28], rcx
    mov rax, [rdx + REGDISPLAY_pRbx]
    mov rbx, [rax]
    mov rax, [rdx + REGDISPLAY_pRbp]
    mov rbp, [rax]
    mov rax, [rdx + REGDISPLAY_pR12]
    mov r12, [rax]
    mov rax, [rdx + REGDISPLAY_pR13]
    mov r13, [rax]
    mov rax, [rdx + REGDISPLAY_pR14]
    mov r14, [rax]
    mov rax, [rdx + REGDISPLAY_pR15]
    mov r15, [rax]
    mov rdi, [rsp + 0x10]
    call qword ptr [rsp + 0x18]
RhpCallCatchFunclet2:
    mov rdx, [rsp + 0x20]
    mov rdi, [rsp + 0x28]
    mov rdx, [rdx + REGDISPLAY_SP]  /* resume SP */
1:  mov rdi, [rdi + ExInfo_m_pPrevExInfo]
    test rdi, rdi
    jz 2f
    cmp rdi, rdx
    jb 1b                           /* below the resume SP: that ExInfo's frame is gone */
2:  mov rcx, gs:[8]
    mov [rcx + TCB_ExInfoHead], rdi
    mov rsp, rdx
    jmp rax

/* void RhpCallFinallyFunclet(void* handler, REGDISPLAY* regs) — runs a finally/fault funclet and writes
   the callee-saved registers back into the frame it ran for. */
    .global RhpCallFinallyFunclet
    .global RhpCallFinallyFunclet2
RhpCallFinallyFunclet:
    push r15
    push r14
    push r13
    push r12
    push rbx
    push rbp
    sub rsp, 0x18
    mov [rsp + 0x8], rdi
    mov [rsp + 0x10], rsi
    mov rax, [rsi + REGDISPLAY_pRbx]
    mov rbx, [rax]
    mov rax, [rsi + REGDISPLAY_pRbp]
    mov rbp, [rax]
    mov rax, [rsi + REGDISPLAY_pR12]
    mov r12, [rax]
    mov rax, [rsi + REGDISPLAY_pR13]
    mov r13, [rax]
    mov rax, [rsi + REGDISPLAY_pR14]
    mov r14, [rax]
    mov rax, [rsi + REGDISPLAY_pR15]
    mov r15, [rax]
    call qword ptr [rsp + 0x8]
RhpCallFinallyFunclet2:
    mov rsi, [rsp + 0x10]
    mov rax, [rsi + REGDISPLAY_pRbx]
    mov [rax], rbx
    mov rax, [rsi + REGDISPLAY_pRbp]
    mov [rax], rbp
    mov rax, [rsi + REGDISPLAY_pR12]
    mov [rax], r12
    mov rax, [rsi + REGDISPLAY_pR13]
    mov [rax], r13
    mov rax, [rsi + REGDISPLAY_pR14]
    mov [rax], r14
    mov rax, [rsi + REGDISPLAY_pR15]
    mov [rax], r15
    add rsp, 0x18
    pop rbp
    pop rbx
    pop r12
    pop r13
    pop r14
    pop r15
    ret

/* bool RhpCallFilterFunclet(object exception, void* filter, REGDISPLAY* regs) — runs a filter with the
   frame's RBP. Carries CFI so an exception escaping the filter unwinds through it into the managed
   dispatcher, which treats it as "filter returned false". */
    .global RhpCallFilterFunclet
RhpCallFilterFunclet:
    .cfi_startproc
    push r15
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset r15, 0
    push r14
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset r14, 0
    push r13
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset r13, 0
    push r12
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset r12, 0
    push rbx
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset rbx, 0
    push rbp
    .cfi_adjust_cfa_offset 8
    .cfi_rel_offset rbp, 0
    sub rsp, 8
    .cfi_adjust_cfa_offset 8
    mov rax, [rdx + REGDISPLAY_pRbp]
    mov rbp, [rax]
    call rsi
    add rsp, 8
    pop rbp
    pop rbx
    pop r12
    pop r13
    pop r14
    pop r15
    ret
    .cfi_endproc

/* void RhpThrowHwEx(uint exceptionCode, void* faultingIp) — entered (not called) from the CPU-exception
   handler, which rewrote the interrupt frame so that iretq resumes here with every register as at the fault
   except rdi/rsi. Builds the faulting context and dispatches as an instruction fault; never returns. */
    .global RhpThrowHwEx
RhpThrowHwEx:
    mov rax, rsp                    /* faulting RSP */
    and rsp, -16
    xor edx, edx
    push r15
    push r14
    push r13
    push r12
    push rdx                        /* Rdx = 0 */
    push rbx
    push rdx                        /* Rax = 0 */
    push rbp
    push rax                        /* Rsp */
    push rsi                        /* IP: the faulting instruction */
    sub rsp, SIZEOF_ExInfo
    mov rsi, rsp
    mov [rsi + ExInfo_m_exception], rdx
    mov byte ptr [rsi + ExInfo_m_passNumber], 1
    mov dword ptr [rsi + ExInfo_m_idxCurClause], 0xFFFFFFFF
    mov byte ptr [rsi + ExInfo_m_kind], EXKIND_HARDWARE_FAULT
    mov rcx, gs:[8]
    mov rax, [rcx + TCB_ExInfoHead]
    mov [rsi + ExInfo_m_pPrevExInfo], rax
    mov [rcx + TCB_ExInfoHead], rsi
    lea rcx, [rsp + SIZEOF_ExInfo]
    mov [rsi + ExInfo_m_pExContext], rcx
    /* rdi = exception code, rsi = ExInfo* */
    call RhThrowHwEx
    int3

/* Unwind data bounds for OsNet.Kernel.Runtime.Exceptions (symbols from 1-boot/machine/boot/linker.ld). */
    .global osnet_eh_frame_bounds
osnet_eh_frame_bounds:
    lea rax, [rip + __eh_frame_start]
    mov [rdi], rax
    lea rax, [rip + __eh_frame_end]
    mov [rsi], rax
    ret

/* Code ILC compiled (section __managedcode): frames there carry ILC's EH info; C++ frames (the JIT) do not. */
    .global osnet_managed_code_bounds
osnet_managed_code_bounds:
    lea rax, [rip + __managedcode_start]
    mov [rdi], rax
    lea rax, [rip + __managedcode_end]
    mov [rsi], rax
    ret

/* The kernel image's build id note (ld.lld --build-id=sha1): the engine identity cached JIT code is keyed to. */
    .global osnet_build_id
osnet_build_id:
    lea rax, [rip + __build_id_start]
    mov [rdi], rax
    lea rax, [rip + __build_id_end]
    mov [rsi], rax
    ret

/* The kernel image: an address in it is the same in every boot of this build. */
    .global osnet_kernel_bounds
osnet_kernel_bounds:
    lea rax, [rip + __kernel_start]
    mov [rdi], rax
    lea rax, [rip + __kernel_end]
    mov [rsi], rax
    ret

/* Probe of the kernel's interface dispatch cache (CoreLib's CachedInterfaceDispatch.s_cache, a
   GenericCache<(cell, MethodTable), target>), ported from dotnet/runtime nativeaot/Runtime/amd64/DispatchResolve.S
   (v11.0.0, MIT). In: r10 = the object's MethodTable, \cell = dispatch cell. Hit: rax = target, continues at
   \hit. Miss: continues at \miss. rcx, rdx, r8, r9 are preserved; r10 and rax are not. Upstream spills to the
   red zone; the kernel has none (interrupts use the same stack), so this pushes. */
.macro DISPATCH_CACHE_PROBE cell, hit, miss
    push rcx
    push rdx
    push r8
    push r9
    mov r8, [rip + osnet_dispatch_cache]
    test r8, r8
    jz .Lmiss\@
    mov r8, [r8]                        /* the cache's Entry[] */
    mov rcx, \cell                      /* hash = IntPtr.GetHashCode(RotateLeft(cell, 16) ^ type) */
    rol rcx, 16
    xor rcx, r10
    mov r9, rcx
    sar r9, 32
    xor r9d, ecx
    movsxd r9, r9d
    mov rax, 0x9E3779B97F4A7C15         /* bucket = (hash * golden ratio) >> hashShift */
    imul r9, rax
    movzx ecx, byte ptr [r8 + 0x10]
    shr r9, cl
    xor ecx, ecx
.Lprobe\@:
    lea eax, [r9 + 1]                   /* entry = table + 0x10 + (index + 1) * 0x20 */
    movsxd rax, eax
    shl rax, 5
    lea rax, [r8 + rax + 0x10]
    mov edx, dword ptr [rax]            /* version (seqlock): odd while being written */
    test edx, 1
    jne .Lnext\@
    cmp \cell, qword ptr [rax + 8]
    jne .Lnext\@
    cmp r10, qword ptr [rax + 0x10]
    jne .Lnext\@
    mov r10, qword ptr [rax + 0x18]
    cmp edx, dword ptr [rax]
    jne .Lmiss\@
    mov rax, r10
    pop r9
    pop r8
    pop rdx
    pop rcx
    jmp \hit
.Lnext\@:
    test edx, edx                       /* version 0: the rest of the bucket is unclaimed */
    je .Lmiss\@
    inc ecx                             /* quadratic reprobe, at most 8 */
    add r9d, ecx
    mov eax, dword ptr [r8 + 8]
    add eax, 0xFFFFFFFE
    and r9d, eax
    cmp ecx, 8
    jl .Lprobe\@
.Lmiss\@:
    pop r9
    pop r8
    pop rdx
    pop rcx
    jmp \miss
.endm

/* void osnet_set_dispatch_cache(GenericCache* cache) */
    .global osnet_set_dispatch_cache
osnet_set_dispatch_cache:
    mov [rip + osnet_dispatch_cache], rdi
    ret

/* Generic virtual method lookup in ILC-compiled code (ReadyToRunHelper.GVMLookupForSlot; rdi = this, rsi = cell):
   returns the target instead of calling it. Same caches and resolver as RhpInterfaceDispatch. */
    .global RhpDispatchResolve
RhpDispatchResolve:
    mov r10, [rdi]
    cmp [rsi], r10
    jne 1f
    mov rax, [rsi + 8]
    ret
1:  DISPATCH_CACHE_PROBE rsi, 2f, RhpCidResolve_Worker
2:  ret

/* Interface call through a dispatch cell (r11 = cell, rdi = this).
   Fast paths: the cell's monomorphic cache (MethodTable at [cell], target at [cell + 8], see
   Internal.Runtime.DispatchCell), then the shared dispatch cache. Otherwise the managed resolver
   RhpCidResolve_Worker(this, cell) finds the target and caches it. All argument registers are preserved.
   A null `this` faults on the first load. */
    .global RhpInterfaceDispatch
RhpInterfaceDispatch:
    mov r10, [rdi]
    cmp [r11], r10
    jne 1f
    jmp qword ptr [r11 + 8]
1:  DISPATCH_CACHE_PROBE r11, 3f, 2f
3:  jmp rax
2:  push rdi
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

/* Lazy compilation (OsNet.Kernel.Execution.MethodEntryPoints): a method's precode jumps here with its index in
   r10. osnet_jit_prepare compiles the method and patches its entry cell; the call then continues in the
   compiled code with the original arguments. The frame pointer keeps panic stack traces walkable. */
.macro JIT_TRAMPOLINE name, target
    .global \name
\name:
    .cfi_startproc
    push rbp
    .cfi_def_cfa_offset 16
    .cfi_offset rbp, -16
    mov rbp, rsp
    .cfi_def_cfa_register rbp
    push rdi
    push rsi
    push rdx
    push rcx
    push r8
    push r9
    sub rsp, 128                        /* xmm0-7; rsp stays 16-byte aligned for the call */
    movdqu [rsp + 0], xmm0
    movdqu [rsp + 16], xmm1
    movdqu [rsp + 32], xmm2
    movdqu [rsp + 48], xmm3
    movdqu [rsp + 64], xmm4
    movdqu [rsp + 80], xmm5
    movdqu [rsp + 96], xmm6
    movdqu [rsp + 112], xmm7
    mov rdi, r10
    call \target
    movdqu xmm0, [rsp + 0]
    movdqu xmm1, [rsp + 16]
    movdqu xmm2, [rsp + 32]
    movdqu xmm3, [rsp + 48]
    movdqu xmm4, [rsp + 64]
    movdqu xmm5, [rsp + 80]
    movdqu xmm6, [rsp + 96]
    movdqu xmm7, [rsp + 112]
    add rsp, 128
    pop r9
    pop r8
    pop rcx
    pop rdx
    pop rsi
    pop rdi
    pop rbp
    .cfi_def_cfa rsp, 8
    jmp rax
    .cfi_endproc
.endm

    JIT_TRAMPOLINE osnet_jit_prestub, osnet_jit_prepare

/* Tiered compilation (MethodEntryPoints): a tier-0 method's call-counting stub jumps here, with the method's index
   in r10, on the call that uses up its count. osnet_jit_promote queues the optimized recompilation and returns the
   tier-0 code, where this call continues. */
    JIT_TRAMPOLINE osnet_jit_promote_stub, osnet_jit_promote

/* JIT-EE callbacks os.net does not implement yet: one stub per JitInterfaceCallbacks slot (16 bytes apart from
   osnet_jit_stubs), each reporting its slot index to OsNet.Kernel.Execution.JitHost. */
    .macro JIT_STUB n
    .balign 16
    mov edi, \n
    jmp osnet_jit_unimplemented
    .endm

    .balign 16
    .global osnet_jit_stubs
osnet_jit_stubs:
    .altmacro
    .set slot, 0
    .rept 256
    JIT_STUB %slot
    .set slot, slot + 1
    .endr
    .noaltmacro

/* P/Invoke transition frames. The kernel's collector will find threads through the scheduler rather than
   transition frames, so linking a frame to its thread is not needed yet. */
    .global RhpPInvoke
RhpPInvoke:
    ret
    .global RhpPInvokeReturn
RhpPInvokeReturn:
    ret

/* Reverse P/Invoke transitions (entry to [UnmanagedCallersOnly] code, e.g. CoreLib's InitializeModules).
   Threads never leave cooperative mode in this kernel (the collector parks the other CPUs and scans
   every stack conservatively), so there is no state to switch. */
    .global RhpReversePInvoke
RhpReversePInvoke:
    ret
    .global RhpReversePInvokeReturn
RhpReversePInvokeReturn:
    ret

/* GC polling: compiled code tests RhpTrapThreads and calls RhpGcPoll when it is set. Never set: the
   collector does not need threads to reach safe points. */
    .section .data
    .balign 8
    .global RhpTrapThreads
RhpTrapThreads:
    .quad 0
    .section .text
    .global RhpGcPoll
RhpGcPoll:
    ret

/* Stack probe for frames larger than a page (ported from upstream amd64 MiscStubs.S): touches every page from
   the current one down to r11 (the new frame's lowest address), so a stack overflow hits the guard page in
   order instead of skipping past it. Preserves r11. */
    .global RhpStackProbe
RhpStackProbe:
    push rbp
    mov rbp, rsp
    and rsp, -0x1000
1:  sub rsp, 0x1000
    test dword ptr [rsp], eax
    cmp rsp, r11
    ja 1b
    mov rsp, rbp
    pop rbp
    ret

/* C library primitives used by ILC-generated code, CoreLib (Buffer.Memmove and span clears beyond their managed
   thresholds) and the kernel (page and heap zeroing). Blocks of 32 bytes and more move in 16-byte SSE2 registers,
   64 bytes per iteration with aligned stores; the ragged ends are covered by unaligned stores that may overlap.
   xmm0-xmm5 are caller-saved, and interrupt entry saves the vector state, so these are safe in any context. */
    .global memmove
memmove:
    mov rax, rdi
    cmp rdx, 32
    jb .Lmove_small
    mov rcx, rdi
    sub rcx, rsi
    cmp rcx, rdx
    jb .Lmove_backward              /* the destination starts inside the source: copy from the end */
    mov rcx, rsi
    sub rcx, rdi
    cmp rcx, 64
    jb .Lmove_bytes                 /* the source starts just above: blocks would overwrite what they read next */
.Lmove_forward:
    movdqu xmm5, [rsi + rdx - 16]   /* the last 16 bytes, read before any store can reach them */
    movdqu xmm4, [rsi]
    lea r8, [rdi + rdx - 16]        /* where the tail goes */
    mov rcx, rdi
    neg rcx
    and rcx, 15                     /* bytes to the next 16-byte boundary of the destination */
    movdqu [rdi], xmm4
    add rdi, rcx
    add rsi, rcx
    sub rdx, rcx
1:  cmp rdx, 64
    jb 2f
    movdqu xmm0, [rsi]
    movdqu xmm1, [rsi + 16]
    movdqu xmm2, [rsi + 32]
    movdqu xmm3, [rsi + 48]
    movdqa [rdi], xmm0
    movdqa [rdi + 16], xmm1
    movdqa [rdi + 32], xmm2
    movdqa [rdi + 48], xmm3
    add rsi, 64
    add rdi, 64
    sub rdx, 64
    jmp 1b
2:  cmp rdx, 16
    jb 3f
    movdqu xmm0, [rsi]
    movdqa [rdi], xmm0
    add rsi, 16
    add rdi, 16
    sub rdx, 16
    jmp 2b
3:  movdqu [r8], xmm5
    ret
.Lmove_backward:
    lea rsi, [rsi + rdx - 1]
    lea rdi, [rdi + rdx - 1]
    mov rcx, rdx
    std
    rep movsb
    cld
    ret
.Lmove_small:
    mov rcx, rdi
    sub rcx, rsi
    cmp rcx, rdx
    jb .Lmove_backward
.Lmove_bytes:
    mov rcx, rdx
    rep movsb
    ret

    .global memcpy
memcpy:
    jmp memmove

    .global memset
memset:
    mov r8, rdi
    movzx eax, sil
    mov rcx, 0x0101010101010101
    imul rax, rcx
    cmp rdx, 32
    jb .Lset_small
    movq xmm0, rax
    punpcklqdq xmm0, xmm0
    movdqu [rdi], xmm0
    movdqu [rdi + rdx - 16], xmm0
    lea r9, [rdi + rdx - 16]        /* the last aligned store must end by here */
    add rdi, 16
    and rdi, -16
1:  lea rcx, [rdi + 64]
    cmp rcx, r9
    ja 2f
    movdqa [rdi], xmm0
    movdqa [rdi + 16], xmm0
    movdqa [rdi + 32], xmm0
    movdqa [rdi + 48], xmm0
    add rdi, 64
    jmp 1b
2:  cmp rdi, r9
    jae 3f
    movdqa [rdi], xmm0
    add rdi, 16
    jmp 2b
3:  mov rax, r8
    ret
.Lset_small:
    mov rcx, rdx
    rep stosb
    mov rax, r8
    ret

/* Thread-local storage is accessed FS-relative (lld relaxes the general-dynamic sequences in this static
   link), so this is only reached by an unrelaxed access: fail loudly. */
    .global __tls_get_addr
__tls_get_addr:
    ud2

/* void osnet_init_array_bounds(void (***start)(void), void (***end)(void)) */
    .global osnet_init_array_bounds
osnet_init_array_bounds:
    lea rax, [rip + __init_array_start]
    mov [rdi], rax
    lea rax, [rip + __init_array_end]
    mov [rsi], rax
    ret

/* ---- Reload (Remote-Diagnostics-Plan.md A4; OsNet.Kernel.Reload.Reloader) ----
 * osnet_reload_blob..osnet_reload_blob_end is copied into a page of the handover and called there: that page is mapped
 * at the same address in the old nucleus's page tables and the handover's, so the code survives the switch of CR3 that
 * leaves the old image behind. Each CPU sets the machine state Limine's base revision 5+ hands over (PROTOCOL.md, x86-64):
 * PAT0 WB, PAT1 WT, PAT2 UC-, PAT3 UC, PAT4 WP, PAT5 WC; CR4 PAE alone; CR0 PE, ET, WP, PG; EFER LME, LMA and NXE where
 * the CPU has it; Limine's GDT with CS 0x28 and the data selectors 0x30, FS and GS bases 0; no IDT, no LDT; RFLAGS 2;
 * every general register 0 but RDI on an AP. The handover block (rdi) is the layout of Reloader.Block. */
#define HO_CR3 0
#define HO_STACK 8
#define HO_ENTRY 16
#define HO_EFER 24
#define HO_GDTR 32
#define HO_PARKED 48
#define HO_IDTR 56
#define MP_RESERVED 8
#define MP_GOTO 16

.macro RELOAD_MACHINE_STATE
    mov ecx, 0x277                      /* IA32_PAT */
    mov eax, 0x00070406
    mov edx, 0x00070105
    wrmsr
    mov eax, 0x20                       /* CR4: PAE alone; clearing PGE drops the old image's global TLB entries */
    mov cr4, rax
    mov rax, [rdi + HO_CR3]
    mov cr3, rax
    lgdt [rdi + HO_GDTR]
    push 0x28
    lea rax, [rip + 1f]
    push rax
    retfq
1:  mov eax, 0x30
    mov ds, ax
    mov es, ax
    mov ss, ax
    mov fs, ax
    mov gs, ax
    xor eax, eax
    xor edx, edx
    mov ecx, 0xC0000100                 /* FS base */
    wrmsr
    mov ecx, 0xC0000101                 /* GS base */
    wrmsr
    mov ecx, 0xC0000102                 /* kernel GS base */
    wrmsr
    lidt [rdi + HO_IDTR]
    lldt ax
    mov ecx, 0xC0000080                 /* EFER: LME and LMA kept, NXE as the block says, the rest cleared */
    rdmsr
    and eax, 0x500
    or eax, [rdi + HO_EFER]
    xor edx, edx
    wrmsr
    mov eax, 0x80010011                 /* CR0: PG, WP, ET, PE */
    mov cr0, rax
    push 2
    popfq
.endm

.macro ZERO_REGISTERS_BUT_RDI
    xor eax, eax
    xor ebx, ebx
    xor ecx, ecx
    xor edx, edx
    xor esi, esi
    xor ebp, ebp
    xor r8d, r8d
    xor r9d, r9d
    xor r10d, r10d
    xor r11d, r11d
    xor r12d, r12d
    xor r13d, r13d
    xor r14d, r14d
    xor r15d, r15d
.endm

    .section .text
    .balign 16
    .global osnet_reload_blob
osnet_reload_blob:
/* +0: void bsp(Block* rdi): onto the handover's stack, then into the new nucleus's entry point. */
    cli
    mov rsp, [rdi + HO_STACK]
    RELOAD_MACHINE_STATE
    push 0                              /* the return address Limine leaves on the stack */
    push qword ptr [rdi + HO_ENTRY]
    ZERO_REGISTERS_BUT_RDI
    xor edi, edi
    ret

    .balign 16
    .global osnet_reload_blob_ap
osnet_reload_blob_ap:
/* void ap(Block* rdi, MpInfo* rsi): onto the CPU's parking stack, then Limine's parking loop: wait for goto_address and
   jump there with rdi = the MpInfo. */
    cli
    mov rsp, [rsi + MP_RESERVED]
    mov r8, rsi
    RELOAD_MACHINE_STATE
    lock inc qword ptr [rdi + HO_PARKED]
2:  mov rax, [r8 + MP_GOTO]
    test rax, rax
    jnz 3f
    pause
    jmp 2b
3:  mov rdi, r8
    push 0
    push rax
    ZERO_REGISTERS_BUT_RDI
    ret
    .global osnet_reload_blob_end
osnet_reload_blob_end:

/* void osnet_reload_blob_bounds(ulong* start, ulong* ap, ulong* end): the blob's addresses for its copy. */
    .global osnet_reload_blob_bounds
osnet_reload_blob_bounds:
    lea rax, [rip + osnet_reload_blob]
    mov [rdi], rax
    lea rax, [rip + osnet_reload_blob_ap]
    mov [rsi], rax
    lea rax, [rip + osnet_reload_blob_end]
    mov [rdx], rax
    ret

/* void osnet_tls_bounds(TlsTemplate* out) — the TLS template from 1-boot/machine/boot/linker.ld. */
    .global osnet_tls_bounds
osnet_tls_bounds:
    lea rax, [rip + __tls_start]
    mov [rdi + 0], rax
    lea rax, [rip + __tdata_end]
    mov [rdi + 8], rax
    lea rax, [rip + __tls_end]
    mov [rdi + 16], rax
    ret

    .section .note.GNU-stack, "", @progbits

    .section .bss
    .balign 8
osnet_dispatch_cache:
    .quad 0
