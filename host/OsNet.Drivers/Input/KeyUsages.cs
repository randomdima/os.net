using System;
using OsNet.Devices;

namespace OsNet.Drivers.Input
{
    /// <summary>
    /// Physical key codes (Input-Plan.md §3.3): USB HID keyboard usages (page 7), which every device's codes are mapped
    /// to, and the names of the keys that produce no text, which do not depend on the layout.
    /// </summary>
    public static class KeyUsages
    {
        public const ushort LeftControl = 0xE0, LeftShift = 0xE1, LeftAlt = 0xE2, LeftMeta = 0xE3;
        public const ushort RightControl = 0xE4, RightShift = 0xE5, RightAlt = 0xE6, RightMeta = 0xE7;

        /// <summary>Linux input key codes (virtio-input's EV_KEY codes) 0..127 to HID usages; 0 where there is none.</summary>
        private static readonly ushort[] s_fromLinux =
        [
            0x00, 0x29, 0x1E, 0x1F, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x2D, 0x2E, 0x2A, 0x2B,     // 0-15: Esc, 1-0, -, =, Backspace, Tab
            0x14, 0x1A, 0x08, 0x15, 0x17, 0x1C, 0x18, 0x0C, 0x12, 0x13, 0x2F, 0x30, 0x28, 0xE0, 0x04, 0x16,     // 16-31: Q-P, [, ], Enter, LCtrl, A, S
            0x07, 0x09, 0x0A, 0x0B, 0x0D, 0x0E, 0x0F, 0x33, 0x34, 0x35, 0xE1, 0x31, 0x1D, 0x1B, 0x06, 0x19,     // 32-47: D-L, ;, ', `, LShift, \, Z-V
            0x05, 0x11, 0x10, 0x36, 0x37, 0x38, 0xE5, 0x55, 0xE2, 0x2C, 0x39, 0x3A, 0x3B, 0x3C, 0x3D, 0x3E,     // 48-63: B-M, ,, ., /, RShift, KP*, LAlt, Space, Caps, F1-F5
            0x3F, 0x40, 0x41, 0x42, 0x43, 0x53, 0x47, 0x5F, 0x60, 0x61, 0x56, 0x5C, 0x5D, 0x5E, 0x57, 0x59,     // 64-79: F6-F10, NumLock, ScrollLock, KP7-9, KP-, KP4-6, KP+, KP1
            0x5A, 0x5B, 0x62, 0x63, 0x00, 0x00, 0x64, 0x44, 0x45, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,     // 80-95: KP2, KP3, KP0, KP., -, -, 102nd, F11, F12
            0x58, 0xE4, 0x54, 0x46, 0xE6, 0x00, 0x4A, 0x52, 0x4B, 0x50, 0x4F, 0x4D, 0x51, 0x4E, 0x49, 0x4C,     // 96-111: KPEnter, RCtrl, KP/, SysRq, RAlt, -, Home, Up, PgUp, Left, Right, End, Down, PgDn, Ins, Del
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x48, 0x00, 0x00, 0x00, 0x00, 0x00, 0xE3, 0xE7, 0x65,     // 112-127: Pause, LMeta, RMeta, Compose (Menu)
        ];

        public static ushort FromLinux(int code) => (uint)code < (uint)s_fromLinux.Length ? s_fromLinux[code] : (ushort)0;

        /// <summary>The key's name when it produces no text; <see cref="NamedKey.Character"/> for the keys a layout gives text.</summary>
        public static NamedKey Name(ushort usage) => usage switch
        {
            0x28 or 0x58 => NamedKey.Enter,
            0x29 => NamedKey.Escape,
            0x2A => NamedKey.Backspace,
            0x2B => NamedKey.Tab,
            0x39 => NamedKey.CapsLock,
            >= 0x3A and <= 0x45 => (NamedKey)((int)NamedKey.F1 + usage - 0x3A),
            0x46 => NamedKey.PrintScreen,
            0x47 => NamedKey.ScrollLock,
            0x48 => NamedKey.Pause,
            0x49 => NamedKey.Insert,
            0x4A => NamedKey.Home,
            0x4B => NamedKey.PageUp,
            0x4C => NamedKey.Delete,
            0x4D => NamedKey.End,
            0x4E => NamedKey.PageDown,
            0x4F => NamedKey.ArrowRight,
            0x50 => NamedKey.ArrowLeft,
            0x51 => NamedKey.ArrowDown,
            0x52 => NamedKey.ArrowUp,
            0x53 => NamedKey.NumLock,
            0x65 => NamedKey.ContextMenu,
            LeftControl or RightControl => NamedKey.Control,
            LeftShift or RightShift => NamedKey.Shift,
            LeftAlt => NamedKey.Alt,
            RightAlt => NamedKey.AltGraph,
            LeftMeta or RightMeta => NamedKey.Meta,
            >= 0x04 and <= 0x38 or 0x2C or >= 0x54 and <= 0x57 or >= 0x59 and <= 0x64 => NamedKey.Character,
            _ => NamedKey.Unidentified,
        };

        /// <summary>The modifier a key is, or none.</summary>
        public static KeyModifiers Modifier(ushort usage) => usage switch
        {
            LeftControl or RightControl => KeyModifiers.Control,
            LeftShift or RightShift => KeyModifiers.Shift,
            LeftAlt => KeyModifiers.Alt,
            RightAlt => KeyModifiers.AltGraph,
            LeftMeta or RightMeta => KeyModifiers.Meta,
            _ => KeyModifiers.None,
        };
    }
}
