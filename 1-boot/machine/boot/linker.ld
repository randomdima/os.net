/* Higher-half kernel image for Limine (executables must load at or above 0xffffffff80000000). */
OUTPUT_FORMAT(elf64-x86-64)
ENTRY(_start)

PHDRS
{
    text    PT_LOAD FLAGS(5);   /* R X */
    rodata  PT_LOAD FLAGS(4);   /* R   */
    data    PT_LOAD FLAGS(6);   /* R W */
    tls     PT_TLS;             /* describes .tdata inside `data`; the bootloader ignores it */
}

SECTIONS
{
    . = 0xffffffff80000000;

    __kernel_start = .;

    .text : {
        *(.text .text.*)
        __managedcode_start = .;
        *(__managedcode)
        *(__unbox)                  /* ILC's unboxing stubs */
        __managedcode_end = .;
        __text_end = .;
    } :text

    . = ALIGN(CONSTANT(MAXPAGESIZE));

    .rodata : {
        __rodata_start = .;
        *(.rodata .rodata.*)
    } :rodata

    /* NativeAOT method metadata: unwind (.eh_frame) and EH/GC info (.dotnet_eh_table), for the kernel's
       stack walker and exception dispatch. */
    .eh_frame : {
        __eh_frame_start = .;
        KEEP(*(.eh_frame))
        __eh_frame_end = .;
    } :rodata

    .dotnet_eh_table : {
        KEEP(*(.dotnet_eh_table))
    } :rodata

    /* The build id (ld.lld --build-id): cached JIT code is keyed to it. */
    .note.gnu.build-id : {
        __build_id_start = .;
        KEEP(*(.note.gnu.build-id))
        __build_id_end = .;
        __rodata_end = .;
    } :rodata

    . = ALIGN(CONSTANT(MAXPAGESIZE));

    .data : {
        __data_start = .;
        KEEP(*(.limine_requests))
        *(.data .data.*)
    } :data

    /* C++ static constructors of linked native code (the JIT); run by OsNet.Kernel.Runtime.Jit.NativeSupport. */
    .init_array : {
        __init_array_start = .;
        KEEP(*(SORT_BY_INIT_PRIORITY(.init_array.*)))
        KEEP(*(.init_array))
        __init_array_end = .;
    } :data

    /* ILC module header list, walked by the runtime's module registration. */
    __modules : {
        __modules_a = .;
        KEEP(*(__modules))
        __modules_z = .;
    } :data

    /* Thread-local storage template: initialised data (.tdata) then zero-fill (.tbss). Each kernel thread gets a
       copy below its FS base (x86_64 variant II, OsNet.Kernel.Threading.ThreadLocalStorage). */
    . = ALIGN(64);
    __tls_start = .;
    .tdata : {
        *(.tdata .tdata.*)
        __tdata_end = .;
    } :data :tls
    .tbss : {
        *(.tbss .tbss.*)
        *(.tcommon)
    } :data :tls
    __tls_end = __tls_start + SIZEOF(.tdata) + SIZEOF(.tbss);
    . = __tls_end;

    .bss : {
        *(.bss .bss.*)
        *(COMMON)
    } :data

    __kernel_end = .;

    /DISCARD/ : {
        *(.note .note.*)
        *(.comment)
    }
}
