using System.Runtime.InteropServices;
using System.Threading;

namespace AutoWatcher.Services;

/// <summary>
/// Lightweight pure Win32 System Tray icon (zero external NuGet packages).
/// Runs its message-only window on a dedicated background thread so WinUI 3 closing
/// its MainWindow (freeing WebView2 RAM) leaves the tray icon completely responsive.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 42;
    private const int WM_COMMAND = 0x0111;
    private const int WM_CLOSE = 0x0010;
    private const int WM_DESTROY = 0x0002;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIIF_INFO = 0x00000001;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const uint LR_DEFAULTSIZE = 0x00000040;
    private const int IDI_APPLICATION = 32512;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_DEFAULT = 0x00001000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const int MenuOpen = 1001;
    private const int MenuToggleWatch = 1002;
    private const int MenuScanNow = 1003;
    private const int MenuTestMove = 1004;
    private const int MenuOpenHydrogen = 1005;
    private const int MenuQuit = 1099;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly string _iconPath;
    private readonly string _className;
    private readonly Func<bool> _isWatchingProvider;
    private readonly Func<int> _activeCountProvider;
    private readonly WndProcDelegate _wndProc;
    private readonly ManualResetEventSlim _readyEvent = new(false);

    private Thread? _thread;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private uint _taskbarCreatedMsg;
    private volatile bool _disposed;
    private string _lastTooltip = "AutoWatcher";

    public event EventHandler? OpenRequested;
    public event EventHandler? ToggleWatchRequested;
    public event EventHandler? ScanNowRequested;
    public event EventHandler? TestMoveRequested;
    public event EventHandler? OpenHydrogenRequested;
    public event EventHandler? QuitRequested;

    public bool IsActive => _hwnd != IntPtr.Zero && !_disposed;

    public TrayIconService(
        string iconPath,
        Func<bool> isWatchingProvider,
        Func<int> activeCountProvider)
    {
        _iconPath = iconPath;
        _isWatchingProvider = isWatchingProvider;
        _activeCountProvider = activeCountProvider;
        _className = $"AutoWatcherTray_{Guid.NewGuid():N}";
        _wndProc = WindowProc;
    }

    public bool Start()
    {
        if (_disposed || _thread is not null) return IsActive;
        _thread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "AutoWatcher.TrayIcon"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _readyEvent.Wait(TimeSpan.FromSeconds(3));
        return IsActive;
    }

    public void UpdateStatus(bool isWatching, int activeSourceCount)
    {
        string tip = isWatching
            ? $"AutoWatcher — Active ({activeSourceCount} source{(activeSourceCount == 1 ? "" : "s")})"
            : "AutoWatcher — Paused";
        if (tip.Length > 127) tip = tip[..127];
        _lastTooltip = tip;

        if (_hwnd == IntPtr.Zero || _disposed) return;

        var nid = CreateBaseNotifyIconData();
        nid.uFlags = NIF_TIP;
        nid.szTip = tip;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    public void ShowBalloon(string title, string message)
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        string safeTitle = (title ?? "AutoWatcher").Trim();
        if (safeTitle.Length > 63) safeTitle = safeTitle[..63];
        string safeMsg = (message ?? string.Empty).Trim();
        if (safeMsg.Length > 255) safeMsg = safeMsg[..255];

        var nid = CreateBaseNotifyIconData();
        nid.uFlags = NIF_INFO | NIF_TIP;
        nid.szTip = _lastTooltip;
        nid.szInfoTitle = safeTitle;
        nid.szInfo = safeMsg;
        nid.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private void RunMessageLoop()
    {
        try
        {
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

            if (File.Exists(_iconPath))
            {
                _hIcon = LoadImageW(IntPtr.Zero, _iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                _ownsIcon = _hIcon != IntPtr.Zero;
            }
            if (_hIcon == IntPtr.Zero)
            {
                _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(IDI_APPLICATION));
                _ownsIcon = false;
            }

            IntPtr hInstance = GetModuleHandleW(null);
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = _className
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                _readyEvent.Set();
                return;
            }

            // Create a hidden top-level tool window (not HWND_MESSAGE) so TaskbarCreated broadcasts arrive
            _hwnd = CreateWindowExW(
                0,
                _className,
                "AutoWatcherTrayWindow",
                0,
                0, 0, 0, 0,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                UnregisterClassW(_className, hInstance);
                _readyEvent.Set();
                return;
            }

            AddTrayIcon();
            _readyEvent.Set();

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            RemoveTrayIcon();
            UnregisterClassW(_className, hInstance);
        }
        catch
        {
            _readyEvent.Set();
        }
        finally
        {
            if (_ownsIcon && _hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
                _ownsIcon = false;
            }
            _hwnd = IntPtr.Zero;
        }
    }

    private NOTIFYICONDATAW CreateBaseNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _lastTooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool watching = _isWatchingProvider();
        int count = _activeCountProvider();
        _lastTooltip = watching
            ? $"AutoWatcher — Active ({count} source{(count == 1 ? "" : "s")})"
            : "AutoWatcher — Paused";
        if (_lastTooltip.Length > 127) _lastTooltip = _lastTooltip[..127];

        var nid = CreateBaseNotifyIconData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void RemoveTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        var nid = CreateBaseNotifyIconData();
        Shell_NotifyIconW(NIM_DELETE, ref nid);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            AddTrayIcon();
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == WM_LBUTTONUP || mouseMsg == WM_LBUTTONDBLCLK)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }
            if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
            {
                ShowContextMenu(hWnd);
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_CLOSE)
        {
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }
        else if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        else if (msg == WM_COMMAND)
        {
            DispatchMenuCommand(unchecked((int)(wParam.ToInt64() & 0xFFFF)));
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(IntPtr hWnd)
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            bool watching = _isWatchingProvider();
            AppendMenuW(menu, MF_STRING | MF_DEFAULT, (nuint)MenuOpen, "Open AutoWatcher");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING | (watching ? MF_CHECKED : 0u), (nuint)MenuToggleWatch,
                watching ? "Watching: Active (Click to Pause)" : "Watching: Paused (Click to Resume)");
            AppendMenuW(menu, MF_STRING, (nuint)MenuScanNow, "Scan Watched Folders Now");
            AppendMenuW(menu, MF_STRING, (nuint)MenuTestMove, "Run Test Auto-Move");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, (nuint)MenuOpenHydrogen, "Open Hydrogen Explorer");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, (nuint)MenuQuit, "Quit AutoWatcher");

            GetCursorPos(out POINT pt);
            SetForegroundWindow(hWnd);
            int cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, pt.X, pt.Y, hWnd, IntPtr.Zero);
            PostMessageW(hWnd, 0, IntPtr.Zero, IntPtr.Zero); // Win32 tray menu dismiss fix
            if (cmd != 0)
            {
                DispatchMenuCommand(cmd);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void DispatchMenuCommand(int cmd)
    {
        switch (cmd)
        {
            case MenuOpen:
                OpenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuToggleWatch:
                ToggleWatchRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuScanNow:
                ScanNowRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuTestMove:
                TestMoveRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuOpenHydrogen:
                OpenHydrogenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case MenuQuit:
                QuitRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        try
        {
            _thread?.Join(TimeSpan.FromMilliseconds(1200));
        }
        catch { }
        _readyEvent.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern sbyte GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
