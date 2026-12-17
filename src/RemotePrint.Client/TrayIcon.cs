using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace RemotePrint.Client;

/// <summary>托盘图标上的文字和图案：已连接是绿点，其余状态都是红点；悬停提示写出具体状态。</summary>
static class TrayText
{
    public const string Prefix = "RemotePrint 客户端：";
    /// <summary>悬停提示最多写这么多个字符：结构里留了 128 个，含结尾的空字符。</summary>
    public const int MaxTipLength = 127;

    public static bool IsConnected(DeviceStatus status) => status.State is DeviceState.Online or DeviceState.Printing;

    /// <summary>悬停提示：「RemotePrint 客户端：」加状态文字，太长时截到结构放得下的长度。</summary>
    public static string Tip(DeviceStatus status) => Truncate(Prefix + status.Message, MaxTipLength);

    // 截断的地方不能把一个代理对拆成两半
    static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        while (max > 0 && char.IsHighSurrogate(text[max - 1])) max--;
        return text[..max];
    }
}

/// <summary>
/// 通知区域（托盘）里的图标和它背后的常驻窗口。窗口不显示，但持有消息循环：设置窗口关掉之后客户端还在，靠的就是它。
/// 它必须是普通的顶层窗口，不能是 message-only 窗口：资源管理器重启、注销和关机这些系统广播不会送到 message-only 窗口。
/// </summary>
sealed class TrayIcon : IDisposable
{
    public const string WindowClass = "RemotePrintTray";
    // 客户端已经在运行时，后启动的那个用这个事件请它打开设置窗口
    public const string ShowSettingsEvent = @"Local\RemotePrint.Client.ShowSettings";

    // 自己定的窗口消息，WM_APP 起编
    const uint Callback = 0x8001, Refresh = 0x8002, ShowSettings = 0x8003;
    // 没有设置版本的托盘图标，鼠标事件原样放在 lParam 里；键盘和触摸选中图标是另一套通知
    const uint LeftButtonUp = 0x0202, LeftButtonDoubleClick = 0x0203, RightButtonUp = 0x0205, ContextMenu = 0x007B, TraySelect = 0x0400, TrayKeySelect = 0x0401;
    const uint Close = 0x0010, Destroy = 0x0002, QueryEndSession = 0x0011, EndSession = 0x0016;
    const uint Add = 0, Modify = 1, Delete = 2, FlagMessage = 1, FlagIcon = 2, FlagTip = 4;
    const uint MenuString = 0, MenuSeparator = 0x800, RightButton = 0x0002, BottomAlign = 0x0020, ReturnCommand = 0x0100;
    const nint CommandOpen = 1, CommandExit = 2;
    // 小图标和大图标在当前缩放下的像素数
    internal const int SmallIconMetric = 49, LargeIconMetric = 11;
    // WM_ENDSESSION 的 lParam 标志：不是系统要关机，而是有程序在更新本程序占用的文件、请它关闭（Restart Manager）
    const nint CloseApp = 0x1;

    static readonly Win.WndProc Procedure = WindowProcedure; // 系统会反复回调，必须保持存活
    static readonly uint TaskbarCreated = Win.RegisterWindowMessageW("TaskbarCreated");
    static TrayIcon? _current;
    static int _classRegistered;

    readonly DeviceWorker _worker;
    readonly ILogger _log;
    // 句柄归这些对象所有，它们要一直活着
    readonly Icon _connected, _disconnected;
    readonly EventWaitHandle? _showRequest;
    readonly RegisteredWaitHandle? _showRequestWait;
    nint _window;
    // 别的线程要看 _window：先看这个标记，再读句柄
    volatile bool _alive;
    bool _iconAdded;
    bool _addFailureLogged;
    bool? _shownConnected;
    string _shownTip = "";

    /// <summary>在界面线程上打开设置窗口，常驻窗口收到通知后用它触发。设置窗口已经开着时由订阅方把它拿到前面。</summary>
    public event Action? OpenSettings;

    /// <summary>打开设置窗口（在界面线程上调用）。</summary>
    public void Open() => OpenSettings?.Invoke();

    public TrayIcon(DeviceWorker worker, ILogger log)
    {
        _worker = worker;
        _log = log;
        _connected = LoadIcon("tray-connected.ico", Win.GetSystemMetrics(SmallIconMetric));
        _disconnected = LoadIcon("tray-disconnected.ico", Win.GetSystemMetrics(SmallIconMetric));

        nint instance = Win.GetModuleHandleW(null);
        if (Interlocked.Exchange(ref _classRegistered, 1) == 0)
        {
            var windowClass = new Win.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win.WNDCLASSEX>(),
                lpfnWndProc = Procedure,
                hInstance = instance,
                lpszClassName = WindowClass,
            };
            Win.RegisterClassExW(ref windowClass);
        }
        // 从不显示的顶层窗口：不显示就没有任务栏按钮
        _window = Win.CreateWindowExW(0, WindowClass, "RemotePrint 客户端", 0, 0, 0, 0, 0, 0, 0, instance, 0);
        if (_window == 0) throw new InvalidOperationException("托盘窗口创建失败。");
        _current = this;
        _alive = true;
        UpdateIcon();
        // 主循环在别的线程上改状态，回到界面线程再换图标
        _worker.StatusChanged += OnStatusChanged;
        try
        {
            _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEvent);
            _showRequestWait = ThreadPool.RegisterWaitForSingleObject(_showRequest,
                (_, _) => Post(ShowSettings), null, -1, false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // 别的用户的客户端先占了这个名字一类的情况：只是「再次启动时打开设置窗口」用不了，不影响运行
            _log.LogWarning(ex, "再次启动时打开设置窗口的功能不可用。");
        }
    }

    /// <summary>从嵌在程序里的资源取一枚图标，按指定的大小选最合适的一档。</summary>
    internal static Icon LoadIcon(string name, int size)
    {
        var assembly = typeof(TrayIcon).Assembly;
        using var stream = assembly.GetManifestResourceStream("RemotePrint.Client.Icons." + name)
            ?? throw new InvalidOperationException($"程序里缺少图标 {name}。");
        return new Icon(stream, size, size);
    }

    /// <summary>消息循环，跑到托盘窗口被销毁（托盘菜单里的退出，或者系统结束会话）。dialog 给出当前的设置窗口，没有时返回 0。</summary>
    public void Run(Func<nint> dialog)
    {
        while (Win.GetMessageW(out var message, 0, 0, 0) > 0)
        {
            // 对话框式的键盘处理：Tab 切换控件，回车触发保存，Esc 关闭窗口
            var owner = dialog();
            if (owner != 0 && Win.IsDialogMessageW(owner, ref message)) continue;
            Win.TranslateMessage(ref message);
            Win.DispatchMessageW(ref message);
        }
    }

    /// <summary>客户端已经在运行时请它打开设置窗口。没有托盘窗口（无界面运行，或者刚启动还没建好窗口）时返回 false。</summary>
    public static bool RequestShowSettings()
    {
        var window = Win.FindWindowW(WindowClass, null);
        if (window == 0) return false;
        // 把设置窗口放到前台需要许可：由正在被使用者启动的这个进程交给它
        Win.GetWindowThreadProcessId(window, out var process);
        Win.AllowSetForegroundWindow(process);
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEvent);
        signal.Set();
        return true;
    }

    void OnStatusChanged() => Post(Refresh);

    void Post(uint message)
    {
        if (!_alive) return;
        Win.PostMessageW(_window, message, 0, 0);
    }

    Win.NOTIFYICONDATA NotifyData(nint icon, string tip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<Win.NOTIFYICONDATA>(),
        hWnd = _window,
        uID = 1,
        uFlags = FlagMessage | FlagIcon | FlagTip,
        uCallbackMessage = Callback,
        hIcon = icon,
        szTip = tip,
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>让托盘图标和悬停提示跟上当前状态；和已经显示的相同就不动。</summary>
    void UpdateIcon()
    {
        var status = _worker.Status;
        var connected = TrayText.IsConnected(status);
        var tip = TrayText.Tip(status);
        if (_iconAdded && _shownConnected == connected && _shownTip == tip) return;
        var data = NotifyData(connected ? _connected.Handle : _disconnected.Handle, tip);
        if (!_iconAdded)
        {
            // 没有桌面（比如在服务会话里跑）时加不上：客户端照常领作业，只是看不见图标
            if (!Win.Shell_NotifyIconW(Add, ref data))
            {
                if (!_addFailureLogged) _log.LogWarning("通知区域里加不上图标；客户端照常运行。");
                _addFailureLogged = true;
                return;
            }
            _iconAdded = true;
        }
        else Win.Shell_NotifyIconW(Modify, ref data);
        if (_shownConnected != connected) _log.LogInformation("托盘图标：{State}。", connected ? "已连接" : "未连接");
        _shownConnected = connected;
        _shownTip = tip;
    }

    void RemoveIcon()
    {
        if (!_iconAdded) return;
        var data = NotifyData(0, "");
        Win.Shell_NotifyIconW(Delete, ref data);
        _iconAdded = false;
    }

    void ShowMenu()
    {
        var menu = Win.CreatePopupMenu();
        Win.AppendMenuW(menu, MenuString, CommandOpen, "打开设置(&O)");
        Win.AppendMenuW(menu, MenuSeparator, 0, null);
        Win.AppendMenuW(menu, MenuString, CommandExit, "退出(&X)");
        Win.GetCursorPos(out var cursor);
        // 菜单要能在别处点一下就关掉，本线程得先拿到前台；点托盘图标时系统允许这一下
        Win.SetForegroundWindow(_window);
        var command = Win.TrackPopupMenu(menu, ReturnCommand | RightButton | BottomAlign, cursor.X, cursor.Y, 0, _window, 0);
        Win.DestroyMenu(menu);
        // 文档要求的收尾
        Win.PostMessageW(_window, 0, 0, 0);
        if (command == CommandOpen) Open();
        else if (command == CommandExit) Win.DestroyWindow(_window);
    }

    static nint WindowProcedure(nint window, uint message, nint wParam, nint lParam)
    {
        var self = _current;
        if (self is null || window != self._window) return Win.DefWindowProcW(window, message, wParam, lParam);
        // 资源管理器重启过：新任务栏不认识旧图标，重新加一遍
        if (message == TaskbarCreated)
        {
            self._iconAdded = false;
            self.UpdateIcon();
            return 0;
        }
        switch (message)
        {
            case Callback:
                switch ((uint)lParam)
                {
                    case LeftButtonUp or LeftButtonDoubleClick or TraySelect or TrayKeySelect:
                        self.Open();
                        return 0;
                    case RightButtonUp or ContextMenu:
                        self.ShowMenu();
                        return 0;
                }
                break;
            case Refresh:
                self.UpdateIcon();
                return 0;
            case ShowSettings:
                self.Open();
                return 0;
            case Close:
                // taskkill、Restart Manager 这些「请关闭」都是发它：等同于托盘菜单里的退出
                Win.DestroyWindow(window);
                return 0;
            case QueryEndSession:
                return 1;
            case EndSession when wParam != 0:
                self._log.LogInformation((lParam & CloseApp) != 0
                    ? "有程序在更新客户端的文件，要求它关闭：客户端退出。"
                    : "系统结束会话（注销或关机），客户端退出。");
                self.RemoveIcon();
                Win.PostQuitMessage(0);
                return 0;
            case Destroy:
                self.RemoveIcon();
                _current = null;
                self._alive = false;
                self._window = 0;
                Win.PostQuitMessage(0);
                return 0;
        }
        return Win.DefWindowProcW(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        _worker.StatusChanged -= OnStatusChanged;
        _showRequestWait?.Unregister(null);
        _showRequest?.Dispose();
        if (_window != 0) Win.DestroyWindow(_window);
        _connected.Dispose();
        _disconnected.Dispose();
    }
}
