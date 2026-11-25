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
        *(__managedcode)
        __text_end = .;
    } :text

    . = ALIGN(CONSTANT(MAXPAGESIZE));

    .rodata : {
        __rodata_start = .;
        *(.rodata .rodata.*)
    } :rodata

    /* NativeAOT method metadata: unwind (.eh_frame) and EH/GC info (.dotnet_eh_table). Kept for M2's
       stack walker and exception dispatch. */
    .eh_frame : {
        __eh_frame_start = .;
        KEEP(*(.eh_frame))
        __eh_frame_end = .;
    } :rodata

    .dotnet_eh_table : {
        KEEP(*(.dotnet_eh_table))
        __rodata_end = .;
    } :rodata

    . = ALIGN(CONSTANT(MAXPAGESIZE));

    .data : {
        __data_start = .;
        KEEP(*(.limine_requests))
        *(.data .data.*)
    } :data

    /* ILC module header list, walked by the runtime's module registration in M2. */
    __modules : {
        __modules_a = .;
        KEEP(*(__modules))
        __modules_z = .;
    } :data

    /* Thread-static template. Unused until M2 gives threads an FS-based TLS block copied from it. */
    .tdata : {
        __tdata_start = .;
        *(.tdata .tdata.*)
        __tdata_end = .;
    } :data :tls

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
