using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;

namespace SqueezeBar;

/// <summary>
/// Notification-area icon through Shell_NotifyIcon; handles left-click toggle, native Win32
/// right-click context menu, Explorer restart recovery (WM_TASKBARCREATED), dynamic taskbar
/// light/dark theme updates (cached so unrelated WM_SETTINGCHANGE broadcasts are ignored),
/// proper RemoveWindowSubclass teardown, and HICON cleanup.
/// </summary>
static class Tray
{
    const uint TrayMessage = 0x8000 + 1;
    const uint WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_DESTROY = 0x0002, WM_SETTINGCHANGE = 0x001A;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    const uint MF_STRING = 0x0000, MF_SEPARATOR = 0x0800;
    const uint TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100, TPM_NONOTIFY = 0x0080;

    const uint CmdOpen = 1001, CmdResetPos = 1003, CmdClearHistory = 1004, CmdQuit = 1005;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize; public IntPtr hWnd; public uint uID; public int uFlags; public uint uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data);

    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATA data);
    [DllImport("comctl32")] static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id, IntPtr data);
    [DllImport("comctl32")] static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id);
    [DllImport("comctl32")] static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32")] static extern IntPtr CreateIcon(IntPtr instance, int width, int height, byte planes, byte bitsPerPixel, byte[] andBits, byte[] xorBits);
    [DllImport("user32")] static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("user32")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);
    [DllImport("user32")] static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);
    [DllImport("user32")] static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32")] static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32")] static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    static SubclassProc? _proc;
    static IntPtr _hwnd;
    static DispatcherQueue? _dispatcher;
    static NOTIFYICONDATA _data;
    static IntPtr _iconHandle;
    static uint _taskbarCreatedMsg;
    static bool _added;
    static bool? _lastLightTaskbar;

    public sealed record TrayMenuActions(
        Action Open,
        Action ResetPosition,
        Action ClearHistory,
        Action Quit);

    public static void Add(IntPtr hwnd, DispatcherQueue dispatcher, string tip, Action onClick, TrayMenuActions menu)
    {
        _hwnd = hwnd;
        _dispatcher = dispatcher;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _proc = (h, msg, w, l, _, _) =>
        {
            if (msg == TrayMessage)
            {
                uint mouse = (uint)l.ToInt64() & 0xFFFF;
                if (mouse == WM_LBUTTONUP) _dispatcher?.TryEnqueue(() => onClick());
                if (mouse == WM_RBUTTONUP) ShowContextMenu(h, menu);
                return IntPtr.Zero;
            }
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                RefreshIcon(reAdd: true);
                return IntPtr.Zero;
            }
            if (msg == WM_SETTINGCHANGE)
            {
                // Only re-render when the taskbar theme actually flips (ignores unrelated system broadcasts).
                bool light = IsLightTaskbar();
                if (_lastLightTaskbar != light) RefreshIcon(reAdd: false);
            }
            if (msg == WM_DESTROY)
            {
                var proc = _proc;
                Remove();
                if (proc is not null) RemoveWindowSubclass(h, proc, 1);
                _proc = null;
            }
            return DefSubclassProc(h, msg, w, l);
        };

        SetWindowSubclass(hwnd, _proc, 1, IntPtr.Zero);
        bool lightNow = IsLightTaskbar();
        _lastLightTaskbar = lightNow;
        _iconHandle = MarkIcon(32, lightNow);
        _data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP, uCallbackMessage = TrayMessage,
            hIcon = _iconHandle, szTip = tip, szInfo = "", szInfoTitle = "",
        };
        Shell_NotifyIconW(NIM_ADD, ref _data);
        _added = true;
        _ = Task.Run(Promote);
    }

    public static void Remove()
    {
        if (_added)
        {
            Shell_NotifyIconW(NIM_DELETE, ref _data);
            _added = false;
        }
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }
        if (_proc is not null && _hwnd != IntPtr.Zero)
        {
            RemoveWindowSubclass(_hwnd, _proc, 1);
            _proc = null;
            _hwnd = IntPtr.Zero;
        }
    }

    static bool IsLightTaskbar()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1; }
        catch { return false; }
    }

    static void RefreshIcon(bool reAdd)
    {
        if (!_added && !reAdd) return;
        bool light = IsLightTaskbar();
        _lastLightTaskbar = light;
        var nextIcon = MarkIcon(32, light);
        var oldIcon = _iconHandle;
        _iconHandle = nextIcon;
        _data.hIcon = nextIcon;
        Shell_NotifyIconW(reAdd ? NIM_ADD : NIM_MODIFY, ref _data);
        _added = true;
        if (oldIcon != IntPtr.Zero) DestroyIcon(oldIcon);
    }

    static void ShowContextMenu(IntPtr hwnd, TrayMenuActions menu)
    {
        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(hMenu, MF_STRING, CmdOpen, "Open SqueezeBar");
            AppendMenuW(hMenu, MF_STRING, CmdResetPos, "Reset Window Position");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, CmdClearHistory, "Clear History");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, CmdQuit, "Quit SqueezeBar");

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            Action? chosen = cmd switch
            {
                CmdOpen => menu.Open,
                CmdResetPos => menu.ResetPosition,
                CmdClearHistory => menu.ClearHistory,
                CmdQuit => menu.Quit,
                _ => null,
            };
            if (chosen is not null) _dispatcher?.TryEnqueue(() => chosen());
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    /// <summary>Windows 11 files a new tray icon in the overflow flyout; show ours on the taskbar the first time only.</summary>
    static void Promote()
    {
        try
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                Thread.Sleep(500);
                using var all = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
                if (all is null) return;
                foreach (var name in all.GetSubKeyNames())
                {
                    using var key = all.OpenSubKey(name, writable: true);
                    if (key?.GetValue("ExecutablePath") is string path && path.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (key.GetValue("IsPromoted") is null) key.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                        return;
                    }
                }
            }
        }
        catch { }
    }

    static IntPtr MarkIcon(int size, bool lightTaskbar)
    {
        byte tone = lightTaskbar ? (byte)0 : (byte)255;
        (double X0, double X1, double Y)[] bars = [(290, 800, 170), (224, 484, 312), (224, 800, 454), (540, 800, 596), (224, 734, 738)];
        const double barHeight = 116, radius = 58, designWidth = 576, designHeight = 684, samples = 4;
        double scale = size / designHeight, offsetX = (size - designWidth * scale) / 2;

        var bgra = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int hits = 0;
                for (int sy = 0; sy < samples; sy++)
                    for (int sx = 0; sx < samples; sx++)
                    {
                        double dx = (x + (sx + 0.5) / samples - offsetX) / scale + 224, dy = (y + (sy + 0.5) / samples) / scale + 170;
                        foreach (var (x0, x1, top) in bars)
                        {
                            double cx = Math.Clamp(dx, x0 + radius, x1 - radius), cy = top + barHeight / 2;
                            if ((dx - cx) * (dx - cx) + (dy - cy) * (dy - cy) <= radius * radius) { hits++; break; }
                        }
                    }
                byte alpha = (byte)(hits * 255 / (samples * samples));
                byte value = (byte)(tone * alpha / 255);
                int i = (y * size + x) * 4;
                bgra[i] = bgra[i + 1] = bgra[i + 2] = value;
                bgra[i + 3] = alpha;
            }
        return CreateIcon(IntPtr.Zero, size, size, 1, 32, new byte[size * size / 8], bgra);
    }
}
