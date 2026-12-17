using System.Drawing.Printing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemotePrint.Client;
using RemotePrint.Logging;

var options = LaunchOptions.Parse(args);
if (options is null)
{
    Win.MessageBoxW(0, "用法：RemotePrint.Client [--config <配置文件>] [--hidden | --no-window] [--exit-after <秒>] [--print-to-file <文件>]", "RemotePrint 客户端", 0x30);
    return 2;
}

// 同一台电脑只跑一个客户端：两个进程会用同一个设备 ID 轮流领走作业
using var single = new Mutex(true, @"Local\RemotePrint.Client", out var firstInstance);
if (!firstInstance)
{
    // 已经有客户端在运行：使用者多半是想改配置，请它打开设置窗口。无界面运行的那个没有托盘，才提示一句
    if (!TrayIcon.RequestShowSettings())
        Win.MessageBoxW(0, "RemotePrint 客户端已经在运行。", "RemotePrint 客户端", 0x40);
    return 0;
}

using var logging = LoggerFactory.Create(factory =>
    factory.AddProvider(new FileLoggerProvider(Path.Combine(ClientConfigStore.DefaultDirectory, "logs"), "client", TimeProvider.System)));
var log = logging.CreateLogger("RemotePrint.Client");
var configPath = options.ConfigPath ?? ClientConfigStore.DefaultPath;
var config = ClientConfigStore.Load(configPath);
await using var worker = new DeviceWorker(() => Volatile.Read(ref config), logging, options.PrintToFile);
worker.Start();

if (options.NoWindow)
{
    // 无界面运行：给自动化和不方便开窗口的场合用，靠结束进程来停止
    var exit = new ManualResetEvent(false);
    AppDomain.CurrentDomain.ProcessExit += (_, _) => worker.DisposeAsync().AsTask().GetAwaiter().GetResult();
    if (options.ExitAfter > TimeSpan.Zero) await Task.Delay(options.ExitAfter);
    else exit.WaitOne();
    return 0;
}

// 带界面运行：常驻的是托盘图标，设置窗口按需打开，关掉只是收起
using var tray = new TrayIcon(worker, logging.CreateLogger<TrayIcon>());
SettingsWindow? settings = null;
tray.OpenSettings += () =>
{
    if (settings is not null)
    {
        settings.Activate();
        return;
    }
    // 换成新的配置对象并通知主循环：它会把挂在旧服务端上的等待撤掉，按新配置重新登记
    settings = new SettingsWindow(configPath, () => Volatile.Read(ref config), value =>
    {
        Volatile.Write(ref config, value);
        worker.ConfigChanged();
    }, worker, () => settings = null);
    settings.Show();
};
// 隐藏启动（登录自启）时配置还不完整：客户端连不上服务端，得让人看见窗口
if (!options.Hidden || !config.IsComplete) tray.Open();
log.LogInformation("客户端启动：{Mode}。", options.Hidden ? "隐藏在通知区域" : "带设置窗口");
tray.Run(() => settings?.Handle ?? 0);
log.LogInformation("客户端已退出。");
return 0;

sealed record LaunchOptions(string? ConfigPath, bool NoWindow, bool Hidden, TimeSpan ExitAfter, string? PrintToFile)
{
    /// <summary>解析启动参数。参数不对（缺值、不是数字、不认识）时返回 null，由调用方提示用法。</summary>
    public static LaunchOptions? Parse(string[] args)
    {
        string? configPath = null;
        string? printToFile = null;
        var noWindow = false;
        var hidden = false;
        var exitAfter = TimeSpan.Zero;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" or "--print-to-file" or "--exit-after" when i + 1 >= args.Length:
                    return null;
                case "--config": configPath = args[++i]; break;
                case "--print-to-file": printToFile = args[++i]; break;
                case "--exit-after":
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return null;
                    exitAfter = TimeSpan.FromSeconds(seconds);
                    break;
                case "--no-window": noWindow = true; break;
                case "--hidden": hidden = true; break;
                default: return null;
            }
        }
        // 无界面和托盘二选一
        if (noWindow && hidden) return null;
        return new LaunchOptions(configPath, noWindow, hidden, exitAfter, printToFile);
    }
}

/// <summary>设置窗口：填服务端地址和显示名称、选打印机、测试打印，并显示客户端当前的状态。关掉窗口只是把它收起，客户端继续在通知区域运行。</summary>
sealed class SettingsWindow
{
    const uint Child = 0x40000000, Visible = 0x10000000, TabStop = 0x00010000, Border = 0x00800000, VScroll = 0x00200000, ReadOnly = 0x00000800;
    const uint Command = 0x0111, Close = 0x0010, Destroy = 0x0002, Timer = 0x0113, SetFont = 0x0030, TestFinished = 0x8001;
    const uint ComboAddString = 0x0143, ComboGetCurSel = 0x0147, ComboGetText = 0x0148, ComboSetCurSel = 0x014E;
    // CBS_DROPDOWN 加 CBS_READONLY：只能选不能改，底色是白的。CBS_DROPDOWNLIST 同样只能选，但会被画成灰色，像是不可用
    const uint DropdownReadOnly = 0x0402;
    const int IdServer = 102, IdName = 104, IdPrinter = 106, IdTest = 107, IdDevice = 109, Save = 1, Cancel = 2;
    const int StatusTimer = 1;

    static readonly Win.WndProc Procedure = WindowProcedure; // 系统会反复回调，必须保持存活
    static SettingsWindow? _open;
    static int _classRegistered;

    readonly string _configPath;
    readonly Func<ClientConfig> _current;
    readonly Action<ClientConfig> _replace;
    readonly DeviceWorker _worker;
    readonly Action _onClosed;
    readonly double _scale;
    readonly nint _font;
    nint _window;
    string _lastStatus = "";

    /// <param name="onClosed">窗口被关掉（收起）之后调用，在界面线程上。</param>
    public SettingsWindow(string configPath, Func<ClientConfig> current, Action<ClientConfig> replace, DeviceWorker worker, Action onClosed)
    {
        _configPath = configPath;
        _current = current;
        _replace = replace;
        _worker = worker;
        _onClosed = onClosed;
        _scale = Win.GetDpiForSystem() / 96.0;

        // 用系统界面的默认字体，而不是控件自带的点阵字体
        var metrics = new Win.NONCLIENTMETRICS { cbSize = (uint)Marshal.SizeOf<Win.NONCLIENTMETRICS>() };
        Win.SystemParametersInfoW(0x0029, metrics.cbSize, ref metrics, 0);
        _font = Win.CreateFontIndirectW(ref metrics.lfMessageFont);
    }

    /// <summary>窗口句柄；窗口已经关掉之后是 0。</summary>
    public nint Handle => _window;

    public void Show()
    {
        var config = _current();
        nint instance = Win.GetModuleHandleW(null);
        // 窗口类只登记一次：之后每次打开都重新建窗口，显示的是最近保存的配置和当前的打印机列表
        if (Interlocked.Exchange(ref _classRegistered, 1) == 0)
        {
            using var large = TrayIcon.LoadIcon("tray-connected.ico", Win.GetSystemMetrics(TrayIcon.LargeIconMetric));
            using var small = TrayIcon.LoadIcon("tray-connected.ico", Win.GetSystemMetrics(TrayIcon.SmallIconMetric));
            var windowClass = new Win.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win.WNDCLASSEX>(),
                lpfnWndProc = Procedure,
                hInstance = instance,
                hIcon = large.Handle,
                hCursor = Win.LoadCursorW(0, 32512),
                hbrBackground = 16, // 系统的窗口底色
                lpszClassName = "RemotePrintSettings",
                hIconSm = small.Handle,
            };
            Win.RegisterClassExW(ref windowClass);
        }

        const uint style = 0x00CA0000; // 标题栏、关闭按钮、最小化按钮，不可拉伸
        const uint exStyle = 0x00010000; // Tab 键在控件之间切换
        var frame = new Win.RECT { Right = S(424), Bottom = S(300) };
        Win.AdjustWindowRectEx(ref frame, style, false, exStyle);
        _window = Win.CreateWindowExW(exStyle, "RemotePrintSettings", "RemotePrint 客户端", style,
            int.MinValue, int.MinValue, frame.Right - frame.Left, frame.Bottom - frame.Top, 0, 0, instance, 0);
        if (_window == 0) throw new InvalidOperationException("窗口创建失败。");
        _open = this;

        Add(_window, "STATIC", "", 0, IdDevice + 1, 20, 16, 384, 20);
        Add(_window, "STATIC", "服务端地址", 0, 0, 20, 54, 80, 20);
        Add(_window, "EDIT", config.ServerUrl, Border | 0x80, IdServer, 104, 50, 300, 24);
        Add(_window, "STATIC", "显示名称", 0, 0, 20, 94, 80, 20);
        Add(_window, "EDIT", config.DisplayName, Border | 0x80, IdName, 104, 90, 300, 24);
        Add(_window, "STATIC", "打印机", 0, 0, 20, 134, 80, 20);
        var printers = Add(_window, "COMBOBOX", "", VScroll | DropdownReadOnly, IdPrinter, 104, 130, 300, 220);
        var selected = -1;
        var index = 0;
        foreach (string printer in PrinterSettings.InstalledPrinters)
        {
            Win.SendMessageText(printers, ComboAddString, 0, printer);
            if (printer == config.PrinterName) selected = index;
            index++;
        }
        // 没有保存过打印机时不预选：替使用者挑一台，存错了要等出纸才发现
        Win.SendMessage(printers, ComboSetCurSel, selected, 0);
        Add(_window, "STATIC", "设备 ID", 0, 0, 20, 174, 80, 20);
        Add(_window, "EDIT", config.DeviceId, Border | 0x80 | ReadOnly, IdDevice, 104, 170, 300, 24);
        Add(_window, "BUTTON", "测试打印", TabStop, IdTest, 20, 212, 110, 30);
        Add(_window, "BUTTON", "保存", TabStop, Save, 326, 212, 78, 30);
        Add(_window, "STATIC", "设备 ID 取自电脑名。关掉窗口后客户端在托盘里继续运行。", 0, 0, 20, 262, 384, 20);

        Win.ShowWindow(_window, 5);
        Win.UpdateWindow(_window);
        Win.SetTimer(_window, StatusTimer, 500, 0);
        RefreshStatus();
    }

    /// <summary>窗口已经开着时把它拿到前面；最小化着的先还原。</summary>
    public void Activate()
    {
        Win.ShowWindow(_window, 9);
        Win.SetForegroundWindow(_window);
    }

    nint Add(nint parent, string className, string text, uint style, int id, int x, int y, int width, int height)
    {
        var control = Win.CreateWindowExW(0, className, text, Child | Visible | TabStop | style, S(x), S(y), S(width), S(height), parent, id, 0, 0);
        Win.SendMessage(control, SetFont, _font, 1);
        return control;
    }

    int S(int value) => (int)Math.Round(value * _scale);

    /// <summary>按窗口里的内容生成新配置。有问题时返回 null 并弹出说明。</summary>
    ClientConfig? ReadForm()
    {
        var config = _current();
        var printerIndex = (int)Win.SendMessage(Win.GetDlgItem(_window, IdPrinter), ComboGetCurSel, 0, 0);
        if (printerIndex < 0)
        {
            Win.MessageBoxW(_window, "请先选择一台打印机。", "还没有保存", 0x30);
            return null;
        }
        var printer = new StringBuilder(256);
        Win.SendMessageBuffer(Win.GetDlgItem(_window, IdPrinter), ComboGetText, (nint)printerIndex, printer);

        var updated = new ClientConfig
        {
            DeviceId = config.DeviceId,
            Dpi = config.Dpi,
            ServerUrl = Win.GetText(Win.GetDlgItem(_window, IdServer)),
            DisplayName = Win.GetText(Win.GetDlgItem(_window, IdName)),
            PrinterName = printer.ToString(),
        };
        updated.Normalize();
        if (!ClientConfig.IsHttpUrl(updated.ServerUrl))
        {
            Win.MessageBoxW(_window, "服务端地址要写成 http://主机:端口 的形式，例如 http://192.168.1.10:53980。", "还没有保存", 0x30);
            return null;
        }
        if (updated.DisplayName.Length > 200)
        {
            Win.MessageBoxW(_window, "显示名称最多 200 个字符。", "还没有保存", 0x30);
            return null;
        }
        return updated;
    }

    void SaveConfig(ClientConfig config)
    {
        try
        {
            ClientConfigStore.Save(_configPath, config);
        }
        catch (Exception ex)
        {
            Win.MessageBoxW(_window, "配置没有写入文件：" + ex.Message, "还没有保存", 0x30);
            return;
        }
        // 交给外面换配置对象，由它通知主循环按新配置重新登记
        _replace(config);
        Win.MessageBoxW(_window, "已保存。客户端会按新的设置重新连接服务端。", "已保存", 0x40);
    }

    async void TestPrint()
    {
        var config = ReadFormForTest();
        if (config is null) return;
        var button = Win.GetDlgItem(_window, IdTest);
        Win.EnableWindow(button, false);
        string result;
        var printed = true;
        try
        {
            await _worker.PrintTestPageAsync(config);
            result = "测试页已经送入打印队列，请到打印机上取纸。";
        }
        catch (Exception ex)
        {
            printed = false;
            result = "测试页没有打印成功：" + ex.Message;
        }
        Win.PostMessageW(_window, TestFinished, 0, 0);
        Win.MessageBoxW(_window, result, "测试打印", printed ? 0x40u : 0x30u);
        Win.EnableWindow(button, true);
    }

    // 测试打印只需要打印机：服务端地址可以先不填
    ClientConfig? ReadFormForTest()
    {
        var printerIndex = (int)Win.SendMessage(Win.GetDlgItem(_window, IdPrinter), ComboGetCurSel, 0, 0);
        if (printerIndex < 0)
        {
            Win.MessageBoxW(_window, "请先选择一台打印机。", "测试打印", 0x30);
            return null;
        }
        var printer = new StringBuilder(256);
        Win.SendMessageBuffer(Win.GetDlgItem(_window, IdPrinter), ComboGetText, (nint)printerIndex, printer);
        return new ClientConfig { DeviceId = _current().DeviceId, DisplayName = _current().DisplayName, PrinterName = printer.ToString() };
    }

    void RefreshStatus()
    {
        var status = _worker.Status;
        var text = status.State switch
        {
            DeviceState.Online => "● 已连接 " + status.Message.Substring("已连接 ".Length),
            DeviceState.Printing => "● " + status.Message,
            DeviceState.Connecting => "○ 正在连接…",
            DeviceState.Offline => "○ " + status.Message,
            _ => "○ " + status.Message,
        };
        if (status.LastJobAt is { } at && status.State is DeviceState.Online) text += "　上次打印 " + at.ToString("HH:mm:ss");
        if (text == _lastStatus) return;
        _lastStatus = text;
        Win.SendMessageText(Win.GetDlgItem(_window, IdDevice + 1), 0x000C, 0, text);
    }

    static nint WindowProcedure(nint window, uint msg, nint wParam, nint lParam)
    {
        if (_open is null || window != _open._window) return Win.DefWindowProcW(window, msg, wParam, lParam);
        switch (msg)
        {
            case Command:
                switch ((int)(wParam & 0xFFFF))
                {
                    case IdTest:
                        _open.TestPrint();
                        return 0;
                    case Save when _open.ReadForm() is { } config:
                        _open.SaveConfig(config);
                        return 0;
                    case Cancel:
                        Win.DestroyWindow(window);
                        return 0;
                }
                break;
            case TestFinished:
                _open.RefreshStatus();
                return 0;
            case Timer:
                _open.RefreshStatus();
                return 0;
            case Destroy:
                Win.KillTimer(window, StatusTimer);
                // 关掉只是收起：通知外面把引用放掉，下次再打开时重新建窗口
                var self = _open;
                _open = null;
                Win.DeleteObject(self._font);
                self._onClosed();
                return 0;
        }
        return Win.DefWindowProcW(window, msg, wParam, lParam);
    }
}
