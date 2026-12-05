namespace Nunkernel.Desktop.Windows;

/// <summary>Maps Windows keyboard messages (set 1 scan codes) to Linux evdev key codes.</summary>
internal static class KeyCodes
{
    /// <summary>
    /// The evdev code of a WM_KEYDOWN/UP: <paramref name="lParam"/> carries the scan code (bits 16–23) and the
    /// extended flag (bit 24). 0 when the key has no evdev code.
    /// </summary>
    public static uint FromMessage(nint wParam, nint lParam)
    {
        int vk = (int)wParam;
        uint scan = (uint)((lParam >> 16) & 0xFF);
        bool extended = ((lParam >> 24) & 1) != 0;
        // Keys whose scan codes Windows reports oddly
        if (vk == Native.VK_PAUSE) return 119;
        if (vk == Native.VK_NUMLOCK) return 69;
        if (vk == Native.VK_SNAPSHOT) return 99;
        if (extended)
        {
            return scan switch
            {
                0x1C => 96,  // keypad Enter
                0x1D => 97,  // right Ctrl
                0x35 => 98,  // keypad /
                0x37 => 99,  // Print Screen
                0x38 => 100, // right Alt
                0x47 => 102, // Home
                0x48 => 103, // Up
                0x49 => 104, // Page Up
                0x4B => 105, // Left
                0x4D => 106, // Right
                0x4F => 107, // End
                0x50 => 108, // Down
                0x51 => 109, // Page Down
                0x52 => 110, // Insert
                0x53 => 111, // Delete
                0x5B => 125, // left Windows
                0x5C => 126, // right Windows
                0x5D => 127, // Menu
                0x20 => 113, // Mute
                0x2E => 114, // Volume Down
                0x30 => 115, // Volume Up
                0x19 => 163, // Next Track
                0x10 => 165, // Previous Track
                0x22 => 164, // Play/Pause
                0x24 => 166, // Stop
                _ => 0,
            };
        }
        return scan switch
        {
            >= 0x01 and <= 0x53 => scan, // set 1 and evdev agree here
            0x54 => 99,  // Alt+Print Screen (SysRq)
            0x56 => 86,  // the key between left Shift and Z (ISO)
            0x57 => 87,  // F11
            0x58 => 88,  // F12
            0x70 => 93,  // Hiragana/Katakana
            0x73 => 89,  // Ro (\ _)
            0x79 => 92,  // Henkan
            0x7B => 94,  // Muhenkan
            0x7D => 124, // Yen
            0x64 => 183, 0x65 => 184, 0x66 => 185, 0x67 => 186, 0x68 => 187, 0x69 => 188, // F13–F18
            0x6A => 189, 0x6B => 190, 0x6C => 191, 0x6D => 192, 0x6E => 193, 0x76 => 194, // F19–F24
            _ => 0,
        };
    }

    /// <summary>The keymap layout for the current Windows keyboard layout: "jp" for Japanese, else "us".</summary>
    public static string CurrentLayout()
    {
        int lang = (int)(Native.GetKeyboardLayout(0) & 0xFFFF);
        return lang == 0x0411 ? "jp" : "us";
    }
}
