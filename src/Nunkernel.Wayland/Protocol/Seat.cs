using System.Text;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Protocol;

internal sealed class WlSeat(WaylandClient client, uint id, uint version) : Resource(client, id, version), IBound
{
    public override string Interface => "wl_seat";

    public void OnBound()
    {
        Event(0).UInt(3 /* pointer | keyboard */).End();
        if (Version >= 2) Event(1).String("seat0").End();
    }

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0:
            {
                var pointer = Client.Add(new WlPointer(Client, args.ReadNewId(), Version));
                Client.Pointers.Add(pointer);
                Compositor.Seat.OnPointerCreated(pointer);
                break;
            }
            case 1:
            {
                var keyboard = Client.Add(new WlKeyboard(Client, args.ReadNewId(), Version));
                Client.Keyboards.Add(keyboard);
                Compositor.Seat.OnKeyboardCreated(keyboard);
                break;
            }
            case 2:
                Client.Add(new WlTouch(Client, args.ReadNewId(), Version));
                break;
            case 3: DestroySelf(); break; // release (v5)
            default: throw BadOpcode(opcode);
        }
    }
}

internal sealed class WlPointer(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_pointer";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        switch (opcode)
        {
            case 0: // set_cursor(serial, surface, hotspot_x, hotspot_y)
            {
                uint serial = args.ReadUInt();
                var surface = Client.GetOptional<WlSurface>(args.ReadObject());
                int hx = args.ReadInt(), hy = args.ReadInt();
                if (surface is not null && surface.Role is not null and not CursorRole)
                    throw Error(0 /* role */, $"{surface} already has another role");
                Compositor.Seat.SetCursor(this, serial, surface, hx, hy);
                break;
            }
            case 1: DestroySelf(); break; // release (v3)
            default: throw BadOpcode(opcode);
        }
    }

    internal override void OnDestroyed() => Client.Pointers.Remove(this);

    public void Enter(uint serial, WlSurface surface, double x, double y) => Event(0).UInt(serial).Object(surface.Id).Fixed(x).Fixed(y).End();
    public void Leave(uint serial, WlSurface surface) => Event(1).UInt(serial).Object(surface.Id).End();
    public void Motion(uint time, double x, double y) => Event(2).UInt(time).Fixed(x).Fixed(y).End();
    public void Button(uint serial, uint time, uint button, bool pressed) => Event(3).UInt(serial).UInt(time).UInt(button).UInt(pressed ? 1u : 0u).End();

    public void Axis(uint time, uint axis, double value, int value120, uint source)
    {
        if (Version >= 5) Event(6).UInt(source).End();
        if (value120 != 0)
        {
            if (Version >= 8) Event(9).UInt(axis).Int(value120).End();
            else if (Version >= 5 && value120 % 120 == 0) Event(8).UInt(axis).Int(value120 / 120).End();
        }
        Event(4).UInt(time).UInt(axis).Fixed(value).End();
    }

    public void Frame()
    {
        if (Version >= 5) Event(5).End();
    }
}

internal sealed class WlKeyboard(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_keyboard";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        DestroySelf(); // release (v3)
    }

    internal override void OnDestroyed() => Client.Keyboards.Remove(this);

    /// <summary>keymap(format, fd, size): the relay makes the fd (a memfd of the text and a NUL).</summary>
    public void Keymap(byte[] text)
    {
        var w = Event(0).UInt(1 /* xkb_v1 */).UInt((uint)text.Length + 1);
        Compositor.SendFdMessage(Client, FdKind.Memfd, w.End(), text);
    }

    public void Enter(uint serial, WlSurface surface, ReadOnlySpan<uint> keys) => Event(1).UInt(serial).Object(surface.Id).Array(keys).End();
    public void Leave(uint serial, WlSurface surface) => Event(2).UInt(serial).Object(surface.Id).End();
    public void Key(uint serial, uint time, uint key, bool pressed) => Event(3).UInt(serial).UInt(time).UInt(key).UInt(pressed ? 1u : 0u).End();
    public void Modifiers(uint serial, uint depressed, uint latched, uint locked, uint group) => Event(4).UInt(serial).UInt(depressed).UInt(latched).UInt(locked).UInt(group).End();

    public void RepeatInfo(int rate, int delay)
    {
        if (Version >= 4) Event(5).Int(rate).Int(delay).End();
    }
}

internal sealed class WlTouch(WaylandClient client, uint id, uint version) : Resource(client, id, version)
{
    public override string Interface => "wl_touch";

    internal override void Dispatch(ushort opcode, ref WireReader args)
    {
        if (opcode != 0) throw BadOpcode(opcode);
        DestroySelf();
    }
}

/// <summary>The role of a surface set as the pointer's image.</summary>
internal sealed class CursorRole(WlSurface surface) : ISurfaceRole
{
    public WlSurface Surface { get; } = surface;
    public int HotspotX { get; set; }
    public int HotspotY { get; set; }

    public void OnCommit(WlSurface surface)
    {
        var (dx, dy) = surface.PendingOffset;
        HotspotX -= dx;
        HotspotY -= dy;
        surface.PendingOffset = (0, 0);
        surface.Compositor.Seat.OnCursorSurfaceCommitted(this);
    }
}

/// <summary>The pointer's image: a named shape, a surface's pixels, or hidden.</summary>
public sealed record CursorImage
{
    /// <summary>A cursor_shape_v1 shape (1 = default ... 34 = zoom_out), or 0 for an image.</summary>
    public uint Shape { get; init; }
    /// <summary>The image: BGRA, premultiplied; null with a shape, or when hidden.</summary>
    public byte[]? Pixels { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>The buffer scale of the image (its pixels per logical pixel).</summary>
    public int Scale { get; init; } = 1;
    public int HotspotX { get; init; }
    public int HotspotY { get; init; }
    public bool Hidden { get; init; }

    public static CursorImage Default { get; } = new() { Shape = 1 };
    public static CursorImage None { get; } = new() { Hidden = true };
}

/// <summary>The seat: pointer and keyboard focus, pressed keys and modifiers.</summary>
internal sealed class Seat(WaylandCompositor compositor)
{
    // evdev codes
    private const uint KeyLeftCtrl = 29, KeyLeftShift = 42, KeyRightShift = 54, KeyLeftAlt = 56, KeyCapsLock = 58,
        KeyNumLock = 69, KeyRightCtrl = 97, KeyRightAlt = 100, KeyLeftMeta = 125, KeyRightMeta = 126;
    // Real modifiers of the keymap
    private const uint ModShift = 1, ModLock = 2, ModControl = 4, ModMod1 = 8, ModMod2 = 16, ModMod4 = 64;

    private readonly List<uint> _pressed = [];
    private uint _depressed, _locked;
    private uint _sentDepressed = uint.MaxValue, _sentLocked = uint.MaxValue;
    private uint _pointerEnterSerial;
    private int _buttonsDown;
    private CursorImage _cursor = CursorImage.Default;
    private (WaylandClient Client, CursorRole? Role, uint Shape)? _clientCursor;

    public WlSurface? PointerFocus { get; private set; }
    public double PointerX { get; private set; }
    public double PointerY { get; private set; }
    public WlSurface? KeyboardFocus { get; private set; }
    public bool ButtonsDown => _buttonsDown > 0;
    public CursorImage Cursor => _cursor;

    /// <summary>The pointer is over <paramref name="surface"/> at (x, y) surface-local, or over nothing of ours.</summary>
    public void PointerMotion(WlSurface? surface, double x, double y, uint time)
    {
        if (surface is { IsDestroyed: true }) surface = null;
        if (surface != PointerFocus)
        {
            if (PointerFocus is { IsDestroyed: false } old)
                foreach (var p in old.Client.Pointers) { p.Leave(compositor.NextSerial(), old); p.Frame(); }
            PointerFocus = surface;
            compositor.Trace($"pointer: focus {surface?.ToString() ?? "none"} ({x:F1}, {y:F1})");
            PointerX = x;
            PointerY = y;
            if (surface is not null)
            {
                _pointerEnterSerial = compositor.NextSerial();
                foreach (var p in surface.Client.Pointers) { p.Enter(_pointerEnterSerial, surface, x, y); p.Frame(); }
                // Until the app sets its own image (it does after the enter), keep the default one
                if (_clientCursor?.Client != surface.Client) SetCursorImage(CursorImage.Default);
            }
            else
            {
                _clientCursor = null;
                SetCursorImage(CursorImage.Default);
            }
            return;
        }
        if (surface is null || (x == PointerX && y == PointerY)) return;
        PointerX = x;
        PointerY = y;
        foreach (var p in surface.Client.Pointers) { p.Motion(time, x, y); p.Frame(); }
    }

    public void PointerButton(uint button, bool pressed, uint time)
    {
        _buttonsDown = Math.Max(0, _buttonsDown + (pressed ? 1 : -1));
        compositor.Trace($"pointer: button 0x{button:x} {(pressed ? "down" : "up")} on {PointerFocus?.ToString() ?? "nothing"}");
        if (PointerFocus is not { IsDestroyed: false } s) return;
        uint serial = compositor.NextSerial();
        if (pressed) compositor.LastInputSerial = serial;
        foreach (var p in s.Client.Pointers) { p.Button(serial, time, button, pressed); p.Frame(); }
    }

    /// <summary>A wheel: <paramref name="value120"/> in 120ths of a detent (positive: down or right).</summary>
    public void PointerAxis(uint axis, int value120, uint time)
    {
        if (PointerFocus is not { IsDestroyed: false } s || value120 == 0) return;
        double value = value120 / 120.0 * 10.0;
        foreach (var p in s.Client.Pointers) { p.Axis(time, axis, value, value120, 0 /* wheel */); p.Frame(); }
    }

    public void ResetButtons() => _buttonsDown = 0;

    public void SetKeyboardFocus(WlSurface? surface)
    {
        if (surface is { IsDestroyed: true }) surface = null;
        if (surface == KeyboardFocus) return;
        if (KeyboardFocus is { IsDestroyed: false } old)
        {
            uint serial = compositor.NextSerial();
            foreach (var k in old.Client.Keyboards) k.Leave(serial, old);
        }
        var oldClient = KeyboardFocus?.Client;
        KeyboardFocus = surface;
        if (surface is null) return;
        uint enter = compositor.NextSerial();
        var keys = _pressed.ToArray();
        foreach (var k in surface.Client.Keyboards)
        {
            k.Enter(enter, surface, keys);
            k.Modifiers(compositor.NextSerial(), _depressed, 0, _locked, 0);
        }
        _sentDepressed = _depressed;
        _sentLocked = _locked;
        if (oldClient != surface.Client) compositor.DataDevices.OnKeyboardFocus(surface.Client);
    }

    /// <summary>The lock keys' state on the host (at focus, so that the app starts with the same state).</summary>
    public void SetLocks(bool capsLock, bool numLock)
    {
        _locked = (capsLock ? ModLock : 0) | (numLock ? ModMod2 : 0);
        SendModifiers();
    }

    public void Key(uint key, bool pressed, uint time)
    {
        if (pressed)
        {
            if (_pressed.Contains(key)) return; // auto-repeat: apps repeat by themselves (repeat_info)
            _pressed.Add(key);
            if (key == KeyCapsLock) _locked ^= ModLock;
            if (key == KeyNumLock) _locked ^= ModMod2;
        }
        else if (!_pressed.Remove(key)) return;
        _depressed = 0;
        foreach (var k in _pressed)
        {
            _depressed |= k switch
            {
                KeyLeftShift or KeyRightShift => ModShift,
                KeyLeftCtrl or KeyRightCtrl => ModControl,
                KeyLeftAlt or KeyRightAlt => ModMod1,
                KeyLeftMeta or KeyRightMeta => ModMod4,
                _ => 0u,
            };
        }
        if (KeyboardFocus is { IsDestroyed: false } s)
        {
            uint serial = compositor.NextSerial();
            if (pressed) compositor.LastInputSerial = serial;
            foreach (var k in s.Client.Keyboards) k.Key(serial, time, key, pressed);
        }
        SendModifiers();
    }

    /// <summary>Every key is up (the host window lost the keyboard).</summary>
    public void ReleaseAllKeys(uint time)
    {
        foreach (var key in _pressed.ToArray()) Key(key, false, time);
    }

    private void SendModifiers()
    {
        if (_depressed == _sentDepressed && _locked == _sentLocked) return;
        _sentDepressed = _depressed;
        _sentLocked = _locked;
        if (KeyboardFocus is not { IsDestroyed: false } s) return;
        uint serial = compositor.NextSerial();
        foreach (var k in s.Client.Keyboards) k.Modifiers(serial, _depressed, 0, _locked, 0);
    }

    public void OnPointerCreated(WlPointer pointer)
    {
        if (PointerFocus is { IsDestroyed: false } s && s.Client == pointer.Client)
        {
            pointer.Enter(_pointerEnterSerial, s, PointerX, PointerY);
            pointer.Frame();
        }
    }

    public void OnKeyboardCreated(WlKeyboard keyboard)
    {
        keyboard.Keymap(compositor.KeymapText);
        keyboard.RepeatInfo(compositor.RepeatRate, compositor.RepeatDelay);
        if (KeyboardFocus is { IsDestroyed: false } s && s.Client == keyboard.Client)
        {
            keyboard.Enter(compositor.NextSerial(), s, _pressed.ToArray());
            keyboard.Modifiers(compositor.NextSerial(), _depressed, 0, _locked, 0);
        }
    }

    // ---- Cursor ----

    public void SetCursor(WlPointer pointer, uint serial, WlSurface? surface, int hx, int hy)
    {
        // Only the app the pointer is over may set it (the serial of its enter or later)
        if (PointerFocus?.Client != pointer.Client) return;
        if (surface is null)
        {
            _clientCursor = (pointer.Client, null, 0);
            SetCursorImage(CursorImage.None);
            return;
        }
        var role = surface.Role as CursorRole;
        if (role is null)
        {
            role = new CursorRole(surface);
            surface.Role = role;
        }
        role.HotspotX = hx;
        role.HotspotY = hy;
        _clientCursor = (pointer.Client, role, 0);
        UpdateCursorFromSurface(role);
    }

    public void SetCursorShape(WaylandClient client, uint shape)
    {
        if (PointerFocus?.Client != client) return;
        _clientCursor = (client, null, shape);
        SetCursorImage(new CursorImage { Shape = shape });
    }

    public void OnCursorSurfaceCommitted(CursorRole role)
    {
        if (_clientCursor?.Role == role) UpdateCursorFromSurface(role);
    }

    /// <summary>The pixels of a cursor surface changed (after its commit).</summary>
    public void OnCursorContent(WlSurface surface)
    {
        if (_clientCursor?.Role is { } role && role.Surface == surface) UpdateCursorFromSurface(role);
    }

    private void UpdateCursorFromSurface(CursorRole role)
    {
        var s = role.Surface;
        if (s.Content is not { } content || s.Buffer is null)
        {
            SetCursorImage(CursorImage.None);
            return;
        }
        var pixels = (byte[])content.Pixels.Clone();
        if (content.Opaque) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        SetCursorImage(new CursorImage
        {
            Pixels = pixels, Width = content.Width, Height = content.Height, Scale = s.BufferScale,
            HotspotX = role.HotspotX * s.BufferScale, HotspotY = role.HotspotY * s.BufferScale,
        });
    }

    private void SetCursorImage(CursorImage image)
    {
        if (image == _cursor) return;
        _cursor = image;
        compositor.RaiseCursorChanged(image);
    }

    // ---- Lifetime ----

    public void OnSurfaceDestroyed(WlSurface surface)
    {
        if (PointerFocus == surface)
        {
            PointerFocus = null;
            _buttonsDown = 0;
        }
        if (KeyboardFocus == surface) KeyboardFocus = null;
        if (_clientCursor?.Role?.Surface == surface)
        {
            _clientCursor = null;
            SetCursorImage(CursorImage.Default);
        }
    }

    public void OnClientGone(WaylandClient client)
    {
        if (PointerFocus?.Client == client) PointerFocus = null;
        if (KeyboardFocus?.Client == client) KeyboardFocus = null;
        if (_clientCursor?.Client == client)
        {
            _clientCursor = null;
            SetCursorImage(CursorImage.Default);
        }
    }
}

/// <summary>Builds the xkb keymap the compositor gives apps' keyboards.</summary>
public static class Keymaps
{
    /// <summary>The keymap text for a layout ("us" or "jp").</summary>
    public static string Build(string layout)
    {
        bool jp = layout == "jp";
        var sb = new StringBuilder();
        sb.Append("xkb_keymap {\n");
        sb.Append("xkb_keycodes \"nunkernel\" {\n\tminimum = 8;\n\tmaximum = 255;\n");
        foreach (var k in Keys) sb.Append($"\t<{k.Name}> = {k.Code + 8};\n");
        sb.Append("\tindicator 1 = \"Caps Lock\";\n\tindicator 2 = \"Num Lock\";\n\tindicator 3 = \"Scroll Lock\";\n");
        sb.Append("\talias <MENU> = <COMP>;\n\talias <ALGR> = <RALT>;\n};\n");
        sb.Append(Types);
        sb.Append(Compat);
        sb.Append("xkb_symbols \"nunkernel\" {\n");
        sb.Append(jp ? "\tname[group1]=\"Japanese\";\n" : "\tname[group1]=\"English (US)\";\n");
        foreach (var k in Keys)
        {
            string? syms = jp && k.Jp is not null ? k.Jp : k.Us;
            if (syms is null) continue;
            sb.Append($"\tkey <{k.Name}> {{ [ {syms} ] }};\n");
        }
        sb.Append("\tmodifier_map Shift { <LFSH>, <RTSH> };\n");
        sb.Append("\tmodifier_map Lock { <CAPS> };\n");
        sb.Append("\tmodifier_map Control { <LCTL>, <RCTL> };\n");
        sb.Append("\tmodifier_map Mod1 { <LALT>, <RALT> };\n");
        sb.Append("\tmodifier_map Mod2 { <NMLK> };\n");
        sb.Append("\tmodifier_map Mod4 { <LWIN>, <RWIN> };\n");
        sb.Append("};\n};\n");
        return sb.ToString();
    }

    private sealed record Key(string Name, uint Code, string? Us, string? Jp = null);

    // xkb key names, evdev codes, symbols (US, and Japanese where they differ)
    private static readonly Key[] Keys =
    [
        new("ESC", 1, "Escape"),
        new("AE01", 2, "1, exclam"), new("AE02", 3, "2, at", "2, quotedbl"), new("AE03", 4, "3, numbersign"),
        new("AE04", 5, "4, dollar"), new("AE05", 6, "5, percent"), new("AE06", 7, "6, asciicircum", "6, ampersand"),
        new("AE07", 8, "7, ampersand", "7, apostrophe"), new("AE08", 9, "8, asterisk", "8, parenleft"),
        new("AE09", 10, "9, parenleft", "9, parenright"), new("AE10", 11, "0, parenright", "0, asciitilde"),
        new("AE11", 12, "minus, underscore", "minus, equal"), new("AE12", 13, "equal, plus", "asciicircum, asciitilde"),
        new("BKSP", 14, "BackSpace"), new("TAB", 15, "Tab, ISO_Left_Tab"),
        new("AD01", 16, "q, Q"), new("AD02", 17, "w, W"), new("AD03", 18, "e, E"), new("AD04", 19, "r, R"),
        new("AD05", 20, "t, T"), new("AD06", 21, "y, Y"), new("AD07", 22, "u, U"), new("AD08", 23, "i, I"),
        new("AD09", 24, "o, O"), new("AD10", 25, "p, P"),
        new("AD11", 26, "bracketleft, braceleft", "at, grave"), new("AD12", 27, "bracketright, braceright", "bracketleft, braceleft"),
        new("RTRN", 28, "Return"), new("LCTL", 29, "Control_L"),
        new("AC01", 30, "a, A"), new("AC02", 31, "s, S"), new("AC03", 32, "d, D"), new("AC04", 33, "f, F"),
        new("AC05", 34, "g, G"), new("AC06", 35, "h, H"), new("AC07", 36, "j, J"), new("AC08", 37, "k, K"),
        new("AC09", 38, "l, L"), new("AC10", 39, "semicolon, colon", "semicolon, plus"),
        new("AC11", 40, "apostrophe, quotedbl", "colon, asterisk"), new("TLDE", 41, "grave, asciitilde", "Zenkaku_Hankaku"),
        new("LFSH", 42, "Shift_L"), new("BKSL", 43, "backslash, bar", "bracketright, braceright"),
        new("AB01", 44, "z, Z"), new("AB02", 45, "x, X"), new("AB03", 46, "c, C"), new("AB04", 47, "v, V"),
        new("AB05", 48, "b, B"), new("AB06", 49, "n, N"), new("AB07", 50, "m, M"), new("AB08", 51, "comma, less"),
        new("AB09", 52, "period, greater"), new("AB10", 53, "slash, question"), new("RTSH", 54, "Shift_R"),
        new("KPMU", 55, "KP_Multiply"), new("LALT", 56, "Alt_L, Meta_L"), new("SPCE", 57, "space"),
        new("CAPS", 58, "Caps_Lock", "Eisu_toggle, Caps_Lock"),
        new("FK01", 59, "F1"), new("FK02", 60, "F2"), new("FK03", 61, "F3"), new("FK04", 62, "F4"), new("FK05", 63, "F5"),
        new("FK06", 64, "F6"), new("FK07", 65, "F7"), new("FK08", 66, "F8"), new("FK09", 67, "F9"), new("FK10", 68, "F10"),
        new("NMLK", 69, "Num_Lock"), new("SCLK", 70, "Scroll_Lock"),
        new("KP7", 71, "KP_Home, KP_7"), new("KP8", 72, "KP_Up, KP_8"), new("KP9", 73, "KP_Prior, KP_9"), new("KPSU", 74, "KP_Subtract"),
        new("KP4", 75, "KP_Left, KP_4"), new("KP5", 76, "KP_Begin, KP_5"), new("KP6", 77, "KP_Right, KP_6"), new("KPAD", 78, "KP_Add"),
        new("KP1", 79, "KP_End, KP_1"), new("KP2", 80, "KP_Down, KP_2"), new("KP3", 81, "KP_Next, KP_3"),
        new("KP0", 82, "KP_Insert, KP_0"), new("KPDL", 83, "KP_Delete, KP_Decimal"),
        new("LSGT", 86, "less, greater"), new("FK11", 87, "F11"), new("FK12", 88, "F12"),
        new("AB11", 89, null, "backslash, underscore"),
        new("HENK", 92, null, "Henkan_Mode"), new("HKTG", 93, null, "Hiragana_Katakana, Romaji"), new("MUHE", 94, null, "Muhenkan"),
        new("KPEN", 96, "KP_Enter"), new("RCTL", 97, "Control_R"), new("KPDV", 98, "KP_Divide"), new("PRSC", 99, "Print, Sys_Req"),
        new("RALT", 100, "Alt_R, Meta_R"), new("HOME", 102, "Home"), new("UP", 103, "Up"), new("PGUP", 104, "Prior"),
        new("LEFT", 105, "Left"), new("RGHT", 106, "Right"), new("END", 107, "End"), new("DOWN", 108, "Down"),
        new("PGDN", 109, "Next"), new("INS", 110, "Insert"), new("DELE", 111, "Delete"),
        new("MUTE", 113, "XF86AudioMute"), new("VOL-", 114, "XF86AudioLowerVolume"), new("VOL+", 115, "XF86AudioRaiseVolume"),
        new("KPEQ", 117, "KP_Equal"), new("PAUS", 119, "Pause, Break"),
        new("AE13", 124, null, "yen, bar"),
        new("LWIN", 125, "Super_L"), new("RWIN", 126, "Super_R"), new("COMP", 127, "Menu"),
    ];

    private const string Types = """
        xkb_types "nunkernel" {
        	virtual_modifiers NumLock,Alt,Super,Meta;
        	type "ONE_LEVEL" {
        		modifiers= none;
        		level_name[Level1]= "Any";
        	};
        	type "TWO_LEVEL" {
        		modifiers= Shift;
        		map[Shift]= Level2;
        		level_name[Level1]= "Base";
        		level_name[Level2]= "Shift";
        	};
        	type "ALPHABETIC" {
        		modifiers= Shift+Lock;
        		map[Shift]= Level2;
        		map[Lock]= Level2;
        		level_name[Level1]= "Base";
        		level_name[Level2]= "Caps";
        	};
        	type "KEYPAD" {
        		modifiers= Shift+NumLock;
        		map[None]= Level1;
        		map[Shift]= Level2;
        		map[NumLock]= Level2;
        		map[Shift+NumLock]= Level1;
        		level_name[Level1]= "Base";
        		level_name[Level2]= "Number";
        	};
        	type "PC_ALT_LEVEL2" {
        		modifiers= Alt;
        		map[Alt]= Level2;
        		level_name[Level1]= "Base";
        		level_name[Level2]= "Alt";
        	};
        };

        """;

    private const string Compat = """
        xkb_compat "nunkernel" {
        	virtual_modifiers NumLock,Alt,Super,Meta;
        	interpret.useModMapMods= AnyLevel;
        	interpret.repeat= False;
        	interpret ISO_Left_Tab+AnyOfOrNone(all) {
        		action= NoAction();
        	};
        	interpret Shift_L+AnyOfOrNone(all) {
        		action= SetMods(modifiers=Shift,clearLocks);
        	};
        	interpret Shift_R+AnyOfOrNone(all) {
        		action= SetMods(modifiers=Shift,clearLocks);
        	};
        	interpret Control_L+AnyOfOrNone(all) {
        		action= SetMods(modifiers=Control,clearLocks);
        	};
        	interpret Control_R+AnyOfOrNone(all) {
        		action= SetMods(modifiers=Control,clearLocks);
        	};
        	interpret Caps_Lock+AnyOfOrNone(all) {
        		action= LockMods(modifiers=Lock);
        	};
        	interpret Num_Lock+AnyOf(all) {
        		virtualModifier= NumLock;
        		action= LockMods(modifiers=NumLock);
        	};
        	interpret Alt_L+AnyOf(all) {
        		virtualModifier= Alt;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Alt_R+AnyOf(all) {
        		virtualModifier= Alt;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Meta_L+AnyOf(all) {
        		virtualModifier= Meta;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Meta_R+AnyOf(all) {
        		virtualModifier= Meta;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Super_L+AnyOf(all) {
        		virtualModifier= Super;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Super_R+AnyOf(all) {
        		virtualModifier= Super;
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	interpret Any+AnyOf(all) {
        		action= SetMods(modifiers=modMapMods,clearLocks);
        	};
        	indicator "Caps Lock" {
        		whichModState= locked;
        		modifiers= Lock;
        	};
        	indicator "Num Lock" {
        		whichModState= locked;
        		modifiers= NumLock;
        	};
        };

        """;
}
