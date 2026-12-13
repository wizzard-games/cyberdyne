using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Cyberdyne.Storage;

namespace Cyberdyne.Hosting;

/// <summary>
/// Pure Win32 system tray icon host (<c>Shell_NotifyIconW</c>) for Cyberdyne on Windows.
/// Keeps the project single-TFM <c>net10.0</c> without a WinForms dependency.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTrayIconHost(
    TrayStatusService statusService,
    CyberdyneEndpointOptions endpointOptions,
    CyberdyneStorageOptions storageOptions,
    IHostApplicationLifetime appLifetime,
    ILogger<WindowsTrayIconHost> logger) : IHostedService, IDisposable
{
    private const string WindowClassName = "CyberdyneTrayMessageWindow";
    private const uint TrayIconId = 1;
    private const uint WmTrayCallback = 0x8000 + 1; // WM_APP + 1
    private const nuint RefreshTimerId = 1;
    private const uint RefreshIntervalMs = 3000;

    private const uint WmDestroy = 0x0002;
    private const uint WmTimer = 0x0113;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint WmNull = 0x0000;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfDisabled = 0x00000002;
    private const uint MfChecked = 0x00000008;
    private const uint MfPopup = 0x00000010;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    private const int CmdIdStart = 1001;

    private Thread? _uiThread;
    private nint _hwnd;
    private nint _hIcon;
    private uint _taskbarCreatedMsg;
    private WndProcDelegate? _wndProc;
    private TrayStatusSnapshot _latestSnapshot = new(0, 0, 0, 0, 0, 0, []);
    private int _refreshing;
    private int _disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.CompletedTask;
        }

        _uiThread = new Thread(RunMessageLoop)
        {
            Name = "Cyberdyne.WindowsTray",
            IsBackground = true
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        var hwnd = Interlocked.Exchange(ref _hwnd, 0);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WmDestroy, 0, 0);
        }

        _uiThread?.Join(TimeSpan.FromSeconds(2));
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var hwnd = Interlocked.Exchange(ref _hwnd, 0);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WmDestroy, 0, 0);
        }
    }

    private void RunMessageLoop()
    {
        try
        {
            var hInstance = GetModuleHandleW(null);
            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            _wndProc = WindowProc;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = WindowClassName
            };

            var atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                var err = Marshal.GetLastWin32Error();
                if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    logger.LogWarning("RegisterClassExW failed with Win32 error {Error}.", err);
                }
            }

            _hwnd = CreateWindowExW(
                0,
                WindowClassName,
                "Cyberdyne",
                0,
                0, 0, 0, 0,
                0, 0, hInstance, 0);

            if (_hwnd == 0)
            {
                logger.LogWarning("CreateWindowExW failed with Win32 error {Error}.", Marshal.GetLastWin32Error());
                return;
            }

            _hIcon = LoadTrayIconHandle();
            if (_hIcon == 0)
            {
                logger.LogWarning("Custom tray icon failed to load (Win32 error {Error}); falling back to default application icon.", Marshal.GetLastWin32Error());
                _hIcon = LoadIconW(0, 32512); // IDI_APPLICATION
            }

            if (AddTrayIcon(_hwnd, _hIcon, "Cyberdyne — Starting..."))
            {
                logger.LogInformation("Windows system tray icon registered (hWnd=0x{Hwnd:X}, hIcon=0x{Icon:X}).", _hwnd, _hIcon);
            }
            else
            {
                var trayWnd = FindWindowW("Shell_TrayWnd", null);
                logger.LogWarning(
                    "Shell_NotifyIconW(NIM_ADD) failed with Win32 error {Error} (cbSize={Size}, hWnd=0x{Hwnd:X}, hIcon=0x{Icon:X}, Shell_TrayWnd=0x{TrayWnd:X}).",
                    Marshal.GetLastWin32Error(),
                    Marshal.SizeOf<NOTIFYICONDATAW>(),
                    _hwnd,
                    _hIcon,
                    trayWnd);
            }
            SetTimer(_hwnd, RefreshTimerId, RefreshIntervalMs, 0);
            TriggerSnapshotRefresh();

            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Windows tray icon loop exited with an error.");
        }
        finally
        {
            if (_hwnd != 0)
            {
                KillTimer(_hwnd, RefreshTimerId);
                RemoveTrayIcon(_hwnd);
            }

            if (_hIcon != 0)
            {
                DestroyIcon(_hIcon);
                _hIcon = 0;
            }
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            AddTrayIcon(hwnd, _hIcon, TrayStatusFormatter.FormatTooltip(_latestSnapshot));
            return 0;
        }

        switch (msg)
        {
            case WmTimer when wParam == RefreshTimerId:
                TriggerSnapshotRefresh();
                return 0;

            case WmTrayCallback:
                var mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseEvent == WmLButtonDblClk)
                {
                    OpenUrl(endpointOptions.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl).ToString());
                }
                else if (mouseEvent is WmRButtonUp or WmContextMenu)
                {
                    ShowContextMenu(hwnd);
                }
                return 0;

            case WmDestroy:
                KillTimer(hwnd, RefreshTimerId);
                RemoveTrayIcon(hwnd);
                PostQuitMessage(0);
                return 0;

            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private void TriggerSnapshotRefresh()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = await statusService.CaptureAsync(appLifetime.ApplicationStopping);
                _latestSnapshot = snapshot;
                var hwnd = _hwnd;
                if (hwnd != 0)
                {
                    UpdateTrayTooltip(hwnd, TrayStatusFormatter.FormatTooltip(snapshot));
                }
            }
            catch (OperationCanceledException) when (appLifetime.ApplicationStopping.IsCancellationRequested)
            {
                // Shutting down; ignore expected cancellation.
            }
            catch (Exception ex)
            {
                // Keep previous snapshot on transient errors.
                logger.LogDebug(ex, "Tray status snapshot refresh failed; keeping previous snapshot.");
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        });
    }

    private void ShowContextMenu(nint hwnd)
    {
        var snapshot = _latestSnapshot;
        var menu = CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }

        var actions = new Dictionary<int, TrayMenuAction>();
        var nextCmd = CmdIdStart;

        try
        {
            var model = TrayMenuModel.Build(snapshot, WindowsAutoStart.IsEnabled());
            PopulateWin32Menu(menu, model.Items, actions, ref nextCmd);

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            var selected = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, hwnd, 0);
            PostMessageW(hwnd, WmNull, 0, 0);

            if (actions.TryGetValue(selected, out var action))
            {
                ExecuteMenuAction(action);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray menu command failed.");
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void PopulateWin32Menu(
        nint hMenu,
        IReadOnlyList<TrayMenuItem> items,
        Dictionary<int, TrayMenuAction> actions,
        ref int nextCmd)
    {
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                AppendMenuW(hMenu, MfSeparator, 0, null);
                continue;
            }

            if (item.Children is not null)
            {
                var subMenu = CreatePopupMenu();
                if (subMenu == 0)
                {
                    continue;
                }

                PopulateWin32Menu(subMenu, item.Children, actions, ref nextCmd);
                if (!AppendMenuW(hMenu, MfPopup, (nuint)subMenu, item.Label))
                {
                    DestroyMenu(subMenu);
                }

                continue;
            }

            var flags = MfString;
            if (!item.IsEnabled)
            {
                flags |= MfDisabled | MfGrayed;
            }

            if (item.IsChecked)
            {
                flags |= MfChecked;
            }

            nuint commandId = 0;
            if (item.Action is { Kind: not TrayMenuActionKind.None } action)
            {
                var id = nextCmd++;
                actions[id] = action;
                commandId = (nuint)id;
            }

            AppendMenuW(hMenu, flags, commandId, item.Label);
        }
    }

    private void ExecuteMenuAction(TrayMenuAction action)
    {
        switch (action.Kind)
        {
            case TrayMenuActionKind.OpenDashboard:
                OpenUrl(endpointOptions.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl).ToString());
                break;

            case TrayMenuActionKind.OpenWorkspaceUi when !string.IsNullOrWhiteSpace(action.Target):
                OpenUrl(action.Target);
                break;

            case TrayMenuActionKind.CopyWorkspaceMcpUrl when !string.IsNullOrWhiteSpace(action.Target):
                CopyToClipboard(action.Target);
                break;

            case TrayMenuActionKind.OpenWorkspaceFolder when !string.IsNullOrWhiteSpace(action.Target):
                OpenPath(action.Target);
                break;

            case TrayMenuActionKind.OpenLogs:
                var logsDir = Path.Combine(storageOptions.DataRoot, "logs");
                Directory.CreateDirectory(logsDir);
                OpenPath(logsDir);
                break;

            case TrayMenuActionKind.ToggleAutoStart:
                var currentlyEnabled = WindowsAutoStart.IsEnabled();
                WindowsAutoStart.SetEnabled(
                    !currentlyEnabled,
                    dataRoot: storageOptions.DataRoot,
                    baseUrl: endpointOptions.BaseUrl?.ToString().TrimEnd('/'));
                break;

            case TrayMenuActionKind.Quit:
                appLifetime.StopApplication();
                break;
        }
    }

    private static nint LoadTrayIconHandle()
    {
        var icoBytes = IcoFrameSelector.ReadEmbeddedFaviconBytes();
        if (icoBytes is null || icoBytes.Length < 22)
        {
            return 0;
        }

        var desiredX = GetSystemMetrics(SmCxSmIcon);
        var desiredY = GetSystemMetrics(SmCySmIcon);
        if (desiredX <= 0) desiredX = 16;
        if (desiredY <= 0) desiredY = 16;

        var frame = IcoFrameSelector.SelectBestPngFrame(icoBytes, desiredX);
        if (frame.Length == 0)
        {
            return 0;
        }

        return CreateIconFromResourceEx(frame.ToArray(), (uint)frame.Length, true, 0x00030000, desiredX, desiredY, 0);
    }

    public static ReadOnlySpan<byte> SelectBestIcoFrame(ReadOnlySpan<byte> icoBytes, int targetSize) =>
        IcoFrameSelector.SelectBestPngFrame(icoBytes, targetSize);

    private static bool AddTrayIcon(nint hwnd, nint hIcon, string tooltip)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = hwnd,
            uID = TrayIconId,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = hIcon,
            szTip = tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        return Shell_NotifyIconW(NimAdd, ref data);
    }

    private static void UpdateTrayTooltip(nint hwnd, string tooltip)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = hwnd,
            uID = TrayIconId,
            uFlags = NifTip,
            szTip = tooltip
        };
        Shell_NotifyIconW(NimModify, ref data);
    }

    private static void RemoveTrayIcon(nint hwnd)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = hwnd,
            uID = TrayIconId
        };
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private static void OpenPath(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static void CopyToClipboard(string text)
    {
        if (!OpenClipboard(0))
        {
            return;
        }

        try
        {
            EmptyClipboard();
            var bytes = System.Text.Encoding.Unicode.GetBytes(text + '\0');
            var hGlobal = GlobalAlloc(GmemMoveable, (nuint)bytes.Length);
            if (hGlobal == 0)
            {
                return;
            }

            var ownershipTransferred = false;
            try
            {
                var target = GlobalLock(hGlobal);
                if (target == 0)
                {
                    return;
                }

                try
                {
                    Marshal.Copy(bytes, 0, target, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CfUnicodeText, hGlobal) != 0)
                {
                    ownershipTransferred = true;
                }
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    GlobalFree(hGlobal);
                }
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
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
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint hWnd, nuint uIDEvent);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint hMem);
}
