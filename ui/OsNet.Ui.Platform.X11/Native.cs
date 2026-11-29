using System.Runtime.InteropServices;

namespace OsNet.Ui.Platform.X11;

/// <summary>
/// libxcb by P/Invoke: the core protocol requests the platform makes. A request returns its cookie (a sequence number) by
/// value; events and replies are malloc'd and freed with <see cref="Libc.Free"/>.
/// </summary>
internal static unsafe partial class Xcb
{
    public const string Library = "libxcb.so.1";

    [StructLayout(LayoutKind.Sequential)]
    public struct ScreenIterator
    {
        public byte* Data;
        public int Rem;
        public int Index;
    }

    // Event types (the response type's low 7 bits), event masks and window attribute bits (xproto.h).
    public const int KeyPress = 2, KeyRelease = 3, ButtonPress = 4, ButtonRelease = 5, MotionNotify = 6, EnterNotify = 7, LeaveNotify = 8,
        FocusIn = 9, FocusOut = 10, UnmapNotify = 18, MapNotify = 19, ConfigureNotify = 22, ClientMessage = 33, MappingNotify = 34;
    public const uint EventMaskKeys = 1 | 2, EventMaskButtons = 4 | 8, EventMaskEnterLeave = 0x10 | 0x20, EventMaskMotion = 0x40,
        EventMaskStructure = 0x20000, EventMaskFocus = 0x200000;
    public const uint CwEventMask = 0x800, CwCursor = 0x4000;

    [LibraryImport(Library, EntryPoint = "xcb_connect")]
    public static partial void* Connect(byte* display, int* screen);

    [LibraryImport(Library, EntryPoint = "xcb_connection_has_error")]
    public static partial int ConnectionHasError(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_disconnect")]
    public static partial void Disconnect(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_get_setup")]
    public static partial byte* GetSetup(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_setup_roots_iterator")]
    public static partial ScreenIterator SetupRootsIterator(byte* setup);

    [LibraryImport(Library, EntryPoint = "xcb_screen_next")]
    public static partial void ScreenNext(ScreenIterator* iterator);

    [LibraryImport(Library, EntryPoint = "xcb_generate_id")]
    public static partial uint GenerateId(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_create_window")]
    public static partial uint CreateWindow(void* connection, byte depth, uint window, uint parent, short x, short y, ushort width, ushort height,
        ushort borderWidth, ushort windowClass, uint visual, uint valueMask, uint* values);

    [LibraryImport(Library, EntryPoint = "xcb_destroy_window")]
    public static partial uint DestroyWindow(void* connection, uint window);

    [LibraryImport(Library, EntryPoint = "xcb_map_window")]
    public static partial uint MapWindow(void* connection, uint window);

    [LibraryImport(Library, EntryPoint = "xcb_change_property")]
    public static partial uint ChangeProperty(void* connection, byte mode, uint window, uint property, uint type, byte format, uint length, void* data);

    [LibraryImport(Library, EntryPoint = "xcb_change_window_attributes")]
    public static partial uint ChangeWindowAttributes(void* connection, uint window, uint valueMask, uint* values);

    [LibraryImport(Library, EntryPoint = "xcb_intern_atom")]
    public static partial uint InternAtom(void* connection, byte onlyIfExists, ushort length, byte* name);

    [LibraryImport(Library, EntryPoint = "xcb_intern_atom_reply")]
    public static partial byte* InternAtomReply(void* connection, uint cookie, void** error);

    [LibraryImport(Library, EntryPoint = "xcb_flush")]
    public static partial int Flush(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_get_file_descriptor")]
    public static partial int GetFileDescriptor(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_poll_for_event")]
    public static partial byte* PollForEvent(void* connection);

    [LibraryImport(Library, EntryPoint = "xcb_get_keyboard_mapping")]
    public static partial uint GetKeyboardMapping(void* connection, byte firstKeycode, byte count);

    [LibraryImport(Library, EntryPoint = "xcb_get_keyboard_mapping_reply")]
    public static partial byte* GetKeyboardMappingReply(void* connection, uint cookie, void** error);

    [LibraryImport(Library, EntryPoint = "xcb_get_keyboard_mapping_keysyms")]
    public static partial uint* GetKeyboardMappingKeysyms(byte* reply);

    [LibraryImport(Library, EntryPoint = "xcb_get_keyboard_mapping_keysyms_length")]
    public static partial int GetKeyboardMappingKeysymsLength(byte* reply);

    [LibraryImport(Library, EntryPoint = "xcb_open_font")]
    public static partial uint OpenFont(void* connection, uint font, ushort length, byte* name);

    [LibraryImport(Library, EntryPoint = "xcb_create_glyph_cursor")]
    public static partial uint CreateGlyphCursor(void* connection, uint cursor, uint sourceFont, uint maskFont, ushort sourceChar, ushort maskChar,
        ushort foreRed, ushort foreGreen, ushort foreBlue, ushort backRed, ushort backGreen, ushort backBlue);

    [LibraryImport(Library, EntryPoint = "xcb_create_pixmap")]
    public static partial uint CreatePixmap(void* connection, byte depth, uint pixmap, uint drawable, ushort width, ushort height);

    [LibraryImport(Library, EntryPoint = "xcb_create_cursor")]
    public static partial uint CreateCursor(void* connection, uint cursor, uint source, uint mask, ushort foreRed, ushort foreGreen, ushort foreBlue,
        ushort backRed, ushort backGreen, ushort backBlue, ushort x, ushort y);
}

/// <summary>libxkbcommon's keysym to character: the one call X11 needs from it.</summary>
internal static partial class Xkb
{
    [LibraryImport("libxkbcommon.so.0", EntryPoint = "xkb_keysym_to_utf32")]
    public static partial uint KeysymToUtf32(uint keysym);
}

internal static unsafe partial class Libc
{
    public const short PollIn = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint count, int timeoutMilliseconds);

    [LibraryImport("libc", EntryPoint = "free")]
    public static partial void Free(void* pointer);
}
