using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace RSPAudioRecorder;

/// <summary>Win32 pieces WPF does not expose: tool-window style, global hotkey, DWM.</summary>
internal static class Native
{
    public const int WM_HOTKEY = 0x0312;
    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    private const long WS_MINIMIZEBOX = 0x20000, WS_MAXIMIZEBOX = 0x10000;
    private const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
    private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;

    // Hotkey stored like the Win32 hotkey control: LOBYTE = virtual key, HIBYTE = flags.
    public const byte HOTKEYF_SHIFT = 1, HOTKEYF_CONTROL = 2, HOTKEYF_ALT = 4;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    /// <summary>Keeps a window out of the taskbar, Alt+Tab and Task View.</summary>
    public static void MakeToolWindow(Window w)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr((ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW));
    }

    public static void RoundCorners(Window w)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(h, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
    }

    public static void RemoveMinimizeAndMaximize(Window w)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        long style = GetWindowLongPtr(h, GWL_STYLE).ToInt64();
        SetWindowLongPtr(h, GWL_STYLE, new IntPtr(style & ~(WS_MINIMIZEBOX | WS_MAXIMIZEBOX)));
        const uint noSize = 0x1, noMove = 0x2, noZOrder = 0x4, noActivate = 0x10, frameChanged = 0x20;
        SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, noSize | noMove | noZOrder | noActivate | frameChanged);
    }

    /// <summary>Title-bar colour as COLORREF (0x00BBGGRR).</summary>
    public static void TintCaption(Window w, int colorref)
    {
        var h = new WindowInteropHelper(w).EnsureHandle();
        DwmSetWindowAttribute(h, 35 /* DWMWA_CAPTION_COLOR */, ref colorref, sizeof(int));
    }

    public static bool RegisterHotkey(IntPtr hwnd, int id, ushort hotkey)
    {
        UnregisterHotKey(hwnd, id);
        byte vk = (byte)(hotkey & 0xFF), f = (byte)(hotkey >> 8);
        if (vk == 0) return true;
        uint mods = MOD_NOREPEAT;
        if ((f & HOTKEYF_CONTROL) != 0) mods |= MOD_CONTROL;
        if ((f & HOTKEYF_SHIFT) != 0) mods |= MOD_SHIFT;
        if ((f & HOTKEYF_ALT) != 0) mods |= MOD_ALT;
        return RegisterHotKey(hwnd, id, mods, vk);
    }

    public static void UnregisterHotkey(IntPtr hwnd, int id) => UnregisterHotKey(hwnd, id);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    /// <summary>Moves files to the Recycle Bin without any shell prompts. Returns true on success.</summary>
    public static bool MoveToRecycleBin(IEnumerable<string> paths)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = string.Join("\0", paths) + "\0\0",   // double-null-terminated list
            fFlags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI,
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    public static string HotkeyText(ushort hotkey)
    {
        byte vk = (byte)(hotkey & 0xFF), f = (byte)(hotkey >> 8);
        if (vk == 0) return "None";
        var parts = new List<string>();
        if ((f & HOTKEYF_CONTROL) != 0) parts.Add("Ctrl");
        if ((f & HOTKEYF_SHIFT) != 0) parts.Add("Shift");
        if ((f & HOTKEYF_ALT) != 0) parts.Add("Alt");
        var key = KeyInterop.KeyFromVirtualKey(vk);
        string name = key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            Key.Space => "Space",
            Key.Return => "Enter",
            Key.Escape => "Esc",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            _ => key.ToString(),
        };
        parts.Add(name);
        return string.Join(" + ", parts);
    }
}
