using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QType.WinCore;

public static class Win32Interop
{
    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;

    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;

    public const uint LLKHF_INJECTED = 0x00000010;
    public const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
    public const uint LLKHF_ALTDOWN = 0x00000020;

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint KEYEVENTF_UNICODE = 0x0004;

    public const int VK_BACK = 0x08;
    public const int VK_TAB = 0x09;
    public const int VK_RETURN = 0x0D;
    public const int VK_SHIFT = 0x10;
    public const int VK_CONTROL = 0x11;
    public const int VK_MENU = 0x12;
    public const int VK_PAUSE = 0x13;
    public const int VK_CAPITAL = 0x14;
    public const int VK_ESCAPE = 0x1B;
    public const int VK_SPACE = 0x20;
    public const int VK_PRIOR = 0x21;
    public const int VK_NEXT = 0x22;
    public const int VK_END = 0x23;
    public const int VK_HOME = 0x24;
    public const int VK_LEFT = 0x25;
    public const int VK_UP = 0x26;
    public const int VK_RIGHT = 0x27;
    public const int VK_DOWN = 0x28;
    public const int VK_SNAPSHOT = 0x2C;
    public const int VK_INSERT = 0x2D;
    public const int VK_DELETE = 0x2E;
    public const int VK_LWIN = 0x5B;
    public const int VK_RWIN = 0x5C;
    public const int VK_APPS = 0x5D;
    public const int VK_NUMPAD0 = 0x60;
    public const int VK_NUMPAD9 = 0x69;
    public const int VK_MULTIPLY = 0x6A;
    public const int VK_ADD = 0x6B;
    public const int VK_SUBTRACT = 0x6D;
    public const int VK_DECIMAL = 0x6E;
    public const int VK_DIVIDE = 0x6F;
    public const int VK_F1 = 0x70;
    public const int VK_F12 = 0x7B;
    public const int VK_F13 = 0x7C;
    public const int VK_F24 = 0x87;
    public const int VK_LSHIFT = 0xA0;
    public const int VK_RSHIFT = 0xA1;
    public const int VK_LCONTROL = 0xA2;
    public const int VK_RCONTROL = 0xA3;
    public const int VK_LMENU = 0xA4;
    public const int VK_RMENU = 0xA5;
    public const int VK_OEM_1 = 0xBA;      // ';:'
    public const int VK_OEM_PLUS = 0xBB;   // '=+'
    public const int VK_OEM_COMMA = 0xBC;  // ',<'
    public const int VK_OEM_MINUS = 0xBD;  // '-_'
    public const int VK_OEM_PERIOD = 0xBE; // '.>'
    public const int VK_OEM_2 = 0xBF;      // '/?'
    public const int VK_OEM_3 = 0xC0;      // '`~'
    public const int VK_OEM_4 = 0xDB;      // '[{'
    public const int VK_OEM_5 = 0xDC;      // '\|'
    public const int VK_OEM_6 = 0xDD;      // ']}'
    public const int VK_OEM_7 = 0xDE;      // ''"'
    public const int VK_OEM_102 = 0xE2;    // ISO '\' / '<>'

    // Distinct marker tagged onto SendInput events so our hook never re-processes our own output.
    public static readonly IntPtr InjectedTag = new(0x504B4231); // "PKB1"

    public delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    public static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int ToUnicodeEx(
        uint wVirtKey,
        uint wScanCode,
        byte[] lpKeyState,
        [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pwszBuff,
        int cchBuff,
        uint wFlags,
        IntPtr dwhkl);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkTitleBar(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
            const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
            int dark = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int round = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows 10 builds where attribute 20/33 is unsupported.
        }
    }

    public static nint GetWindowExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE) : GetWindowLong32(hwnd, GWL_EXSTYLE);

    public static void SetWindowExStyle(IntPtr hwnd, nint style)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, GWL_EXSTYLE, style);
        else SetWindowLong32(hwnd, GWL_EXSTYLE, (int)style);
    }

    public static void ApplyNoActivateOverlayStyles(IntPtr hwnd)
    {
        nint ex = GetWindowExStyle(hwnd);
        ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        SetWindowExStyle(hwnd, ex);
    }

    public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        if (hwnd == IntPtr.Zero) return;
        nint ex = GetWindowExStyle(hwnd);
        if (clickThrough) ex |= WS_EX_TRANSPARENT;
        else ex &= ~WS_EX_TRANSPARENT;
        SetWindowExStyle(hwnd, ex);
    }

    public static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public static (double ScaleX, double ScaleY) GetDpiScaleForPhysicalPoint(int pxX, int pxY)
    {
        try
        {
            const uint MONITOR_DEFAULTTONEAREST = 2;
            const int MDT_EFFECTIVE_DPI = 0;
            IntPtr hmon = MonitorFromPoint(new POINT { X = pxX, Y = pxY }, MONITOR_DEFAULTTONEAREST);
            if (hmon != IntPtr.Zero && GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                return (dx / 96.0, dy / 96.0);
        }
        catch
        {
            // Fall back to 1.0 if shcore is unavailable.
        }
        return (1.0, 1.0);
    }

    public static string GetForegroundProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return "";
        }
    }

    // Translates a raw virtual key using the foreground app's active keyboard layout.
    // Passes wFlags = 4 (Windows 10 1607+) so observing a key NEVER corrupts Czech
    // or European dead-key state inside the target application.
    public static (string Text, bool IsDeadKey) TranslateKeyNonDestructive(uint vkCode, uint scanCode)
    {
        IntPtr fg = GetForegroundWindow();
        uint threadId = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        IntPtr hkl = GetKeyboardLayout(threadId);

        var keyState = new byte[256];
        if (IsKeyDown(VK_SHIFT) || IsKeyDown(VK_LSHIFT) || IsKeyDown(VK_RSHIFT))
        {
            keyState[VK_SHIFT] = 0x80;
            keyState[VK_LSHIFT] = 0x80;
        }
        if ((GetKeyState(VK_CAPITAL) & 0x0001) != 0)
            keyState[VK_CAPITAL] = 0x01;
        if (IsKeyDown(VK_CONTROL) || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL))
        {
            keyState[VK_CONTROL] = 0x80;
            keyState[VK_LCONTROL] = 0x80;
        }
        if (IsKeyDown(VK_MENU) || IsKeyDown(VK_LMENU) || IsKeyDown(VK_RMENU))
        {
            keyState[VK_MENU] = 0x80;
            if (IsKeyDown(VK_RMENU)) keyState[VK_RMENU] = 0x80;
        }

        var sb = new StringBuilder(8);
        const uint FLAG_NO_STATE_CHANGE = 0x00000004;
        int ret = ToUnicodeEx(vkCode, scanCode, keyState, sb, sb.Capacity, FLAG_NO_STATE_CHANGE, hkl);

        if (ret < 0)
        {
            string dead = sb.Length > 0 ? sb[0].ToString() : "";
            return (dead, true);
        }
        if (ret > 0)
        {
            return (sb.ToString(0, Math.Min(ret, sb.Length)), false);
        }
        return ("", false);
    }

    public static void SendTextReplacement(
        int backspaces,
        string text,
        bool releaseAltFirst,
        bool restoreAltAfter = false,
        bool releaseCtrlFirst = false,
        bool restoreCtrlAfter = false,
        int forwardDeletes = 0)
    {
        var inputs = new List<INPUT>((backspaces + forwardDeletes) * 2 + text.Length * 2 + 18);

        void AddVk(ushort vk, bool keyUp)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = 0,
                        dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                        dwExtraInfo = InjectedTag,
                    },
                },
            });
        }

        void AddUnicodeChar(char ch)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE,
                        dwExtraInfo = InjectedTag,
                    },
                },
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = ch,
                        dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                        dwExtraInfo = InjectedTag,
                    },
                },
            });
        }

        bool lAltHeld = releaseAltFirst && IsKeyDown(VK_LMENU);
        bool rAltHeld = releaseAltFirst && IsKeyDown(VK_RMENU);

        // Mask the Alt press with unassigned VK 0xE8 before releasing Alt so Win32 apps
        // (Notepad, Word, Explorer) treat Alt+1..9 as a chord instead of focusing the menu bar,
        // and never turn our injected Backspaces into Alt+Backspace (Undo).
        if (releaseAltFirst)
        {
            const ushort VK_MENU_MASK = 0xE8;
            AddVk(VK_MENU_MASK, keyUp: false);
            AddVk(VK_MENU_MASK, keyUp: true);
            if (lAltHeld) AddVk(VK_LMENU, keyUp: true);
            if (rAltHeld) AddVk(VK_RMENU, keyUp: true);
            if (IsKeyDown(VK_MENU)) AddVk(VK_MENU, keyUp: true);
        }

        // Release physically held Ctrl when triggered by a Ctrl chord (or before VK_BACK / VK_DELETE)
        // so target apps never interpret injected deletes as Ctrl+Backspace/Ctrl+Delete whole-word
        // deletes or treat inserted text as a Ctrl shortcut.
        bool shouldReleaseCtrl = releaseCtrlFirst || backspaces > 0 || forwardDeletes > 0;
        bool lCtrlHeld = shouldReleaseCtrl && IsKeyDown(VK_LCONTROL);
        bool rCtrlHeld = shouldReleaseCtrl && IsKeyDown(VK_RCONTROL);
        if (lCtrlHeld) AddVk(VK_LCONTROL, keyUp: true);
        if (rCtrlHeld) AddVk(VK_RCONTROL, keyUp: true);
        if (shouldReleaseCtrl && (lCtrlHeld || rCtrlHeld) && IsKeyDown(VK_CONTROL))
            AddVk(VK_CONTROL, keyUp: true);

        // If Shift is physically held (for example snapping '?' or '!' over an auto-space),
        // briefly release Shift around VK_BACK / VK_DELETE so every app treats them as plain
        // delete keys (and never as Shift+Delete Cut), then restore Shift immediately.
        bool lShiftHeld = (backspaces > 0 || forwardDeletes > 0) && IsKeyDown(VK_LSHIFT);
        bool rShiftHeld = (backspaces > 0 || forwardDeletes > 0) && IsKeyDown(VK_RSHIFT);
        if (lShiftHeld) AddVk(VK_LSHIFT, keyUp: true);
        if (rShiftHeld) AddVk(VK_RSHIFT, keyUp: true);

        for (int i = 0; i < backspaces; i++)
        {
            AddVk(VK_BACK, keyUp: false);
            AddVk(VK_BACK, keyUp: true);
        }

        for (int i = 0; i < forwardDeletes; i++)
        {
            AddVk(VK_DELETE, keyUp: false);
            AddVk(VK_DELETE, keyUp: true);
        }

        foreach (char ch in text)
        {
            AddUnicodeChar(ch);
        }

        if (lShiftHeld) AddVk(VK_LSHIFT, keyUp: false);
        if (rShiftHeld) AddVk(VK_RSHIFT, keyUp: false);

        if (restoreCtrlAfter && (lCtrlHeld || rCtrlHeld))
        {
            if (lCtrlHeld) AddVk(VK_LCONTROL, keyUp: false);
            if (rCtrlHeld) AddVk(VK_RCONTROL, keyUp: false);
        }

        // When keeping Alt held for rapid multi-emoji insertion (hold Alt, tap 2, 2, 2),
        // restore physical Alt state and re-mask with 0xE8 so releasing Alt later still
        // never activates the foreground window's menu bar.
        if (restoreAltAfter && (lAltHeld || rAltHeld))
        {
            const ushort VK_MENU_MASK = 0xE8;
            if (lAltHeld) AddVk(VK_LMENU, keyUp: false);
            if (rAltHeld) AddVk(VK_RMENU, keyUp: false);
            AddVk(VK_MENU_MASK, keyUp: false);
            AddVk(VK_MENU_MASK, keyUp: true);
        }

        if (inputs.Count > 0)
        {
            var arr = inputs.ToArray();
            _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }
    }

    // Sends unassigned VK 0xE8 so releasing Alt after a swallowed Alt+<key> shortcut never
    // activates the foreground window's menu bar. Pass releaseAlt: true for one-shot chords
    // (like Alt+L or chunked replacements) and false when keeping Alt held for rapid repeat
    // (like Alt+M followed by holding Alt and tapping 1..8).
    public static void MaskAltMenuActivation(bool releaseAlt = false)
    {
        var inputs = new List<INPUT>(6);
        void AddVk(ushort vk, bool keyUp)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = 0,
                        dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                        dwExtraInfo = InjectedTag,
                    },
                },
            });
        }

        const ushort VK_MENU_MASK = 0xE8;
        AddVk(VK_MENU_MASK, keyUp: false);
        AddVk(VK_MENU_MASK, keyUp: true);
        if (releaseAlt)
        {
            if (IsKeyDown(VK_LMENU)) AddVk(VK_LMENU, keyUp: true);
            if (IsKeyDown(VK_RMENU)) AddVk(VK_RMENU, keyUp: true);
            if (IsKeyDown(VK_MENU)) AddVk(VK_MENU, keyUp: true);
        }

        var arr = inputs.ToArray();
        _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    // Injects an Enter press tagged with InjectedTag so Send Guard's second Enter
    // passes straight through to the chat application without re-triggering the hook.
    public static void SendReturnKey()
    {
        var arr = new INPUT[2];
        arr[0] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = VK_RETURN, dwFlags = 0, dwExtraInfo = InjectedTag },
            },
        };
        arr[1] = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = VK_RETURN, dwFlags = KEYEVENTF_KEYUP, dwExtraInfo = InjectedTag },
            },
        };
        _ = SendInput(2, arr, Marshal.SizeOf<INPUT>());
    }

    public static void ReleaseCtrlKeys()
    {
        var inputs = new List<INPUT>(3);
        void AddUp(ushort vk)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = 0,
                        dwFlags = KEYEVENTF_KEYUP,
                        dwExtraInfo = InjectedTag,
                    },
                },
            });
        }

        if (IsKeyDown(VK_LCONTROL)) AddUp(VK_LCONTROL);
        if (IsKeyDown(VK_RCONTROL)) AddUp(VK_RCONTROL);
        if (IsKeyDown(VK_CONTROL)) AddUp(VK_CONTROL);

        if (inputs.Count > 0)
        {
            var arr = inputs.ToArray();
            _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }
    }

    // Paces larger multi-word or whole-paragraph replacements in 50-key batches so
    // Chromium/Electron chat apps (Signal, Discord) never drop events on 200+ char rewrites,
    // without touching or polluting the user's clipboard.
    public static void SendChunkedTextReplacement(int backspaces, string text, bool releaseAltFirst, bool releaseCtrlFirst = false)
    {
        if (backspaces <= 65 && text.Length <= 85)
        {
            SendTextReplacement(backspaces, text, releaseAltFirst, releaseCtrlFirst: releaseCtrlFirst);
            return;
        }

        if (releaseAltFirst)
            MaskAltMenuActivation(releaseAlt: true);
        if (releaseCtrlFirst || IsKeyDown(VK_LCONTROL) || IsKeyDown(VK_RCONTROL))
            ReleaseCtrlKeys();

        const int chunkSize = 50;
        int remBack = backspaces;
        while (remBack > 0)
        {
            int step = Math.Min(chunkSize, remBack);
            SendTextReplacement(step, "", releaseAltFirst: false, releaseCtrlFirst: false);
            remBack -= step;
            if (remBack > 0) Thread.Sleep(3);
        }

        int pos = 0;
        while (pos < text.Length)
        {
            int len = Math.Min(chunkSize, text.Length - pos);
            // Keep UTF-16 surrogate pairs together across chunk boundaries.
            if (pos + len < text.Length && char.IsHighSurrogate(text[pos + len - 1]))
                len++;
            SendTextReplacement(0, text.Substring(pos, len), releaseAltFirst: false, releaseCtrlFirst: false);
            pos += len;
            if (pos < text.Length) Thread.Sleep(3);
        }
    }
}

// Automatically closes any previously launched prototype when the user double-clicks
// a different prototype executable so two global hooks never fight each other.
public sealed class PrototypeInstanceGuard : IDisposable
{
    private const string SignalName = "Local\\qtype_ReplaceSignal_v1";
    private const string LegacySignalName = "Local\\PhonekeebDesktopProto_ReplaceSignal_v1";
    private readonly EventWaitHandle _signal;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public event Action? ShutdownRequested;

    public PrototypeInstanceGuard()
    {
        // Also signal any running older PhonekeebDesktop.exe instance to exit cleanly.
        try
        {
            if (EventWaitHandle.TryOpenExisting(LegacySignalName, out var legacy))
            {
                using (legacy)
                {
                    legacy.Set();
                    Thread.Sleep(220);
                }
            }
        }
        catch { }

        bool createdNew;
        _signal = new EventWaitHandle(false, EventResetMode.ManualReset, SignalName, out createdNew);

        if (!createdNew)
        {
            // Signal the running instance to unhook and exit cleanly, then reset for ourselves.
            _signal.Set();
            Thread.Sleep(260);
            _signal.Reset();
        }

        var thread = new Thread(WaitLoop)
        {
            IsBackground = true,
            Name = "qtypeInstanceGuard",
        };
        thread.Start();
    }

    private void WaitLoop()
    {
        var handles = new WaitHandle[] { _signal, _cts.Token.WaitHandle };
        int idx = WaitHandle.WaitAny(handles);
        if (idx == 0 && !_cts.IsCancellationRequested)
        {
            ShutdownRequested?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _signal.Dispose();
        _cts.Dispose();
    }
}
