using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using RemotePrint.Client;
using Xunit;

namespace RemotePrint.Client.Tests;

/// <summary>启动参数的解析。开关类参数排在最后一位是自启快捷方式的写法，必须能用。</summary>
public sealed class LaunchOptionsTests
{
    [Fact]
    public void No_arguments_means_the_settings_window_and_the_tray()
    {
        var options = LaunchOptions.Parse([]);

        Assert.NotNull(options);
        Assert.False(options.NoWindow);
        Assert.False(options.Hidden);
    }

    [Fact]
    public void Switches_may_come_last()
    {
        Assert.True(LaunchOptions.Parse(["--hidden"])!.Hidden);
        var headless = LaunchOptions.Parse(["--config", "client.json", "--no-window", "--exit-after", "1.5", "--print-to-file", "out.pdf"]);

        Assert.NotNull(headless);
        Assert.True(headless.NoWindow);
        Assert.False(headless.Hidden);
        Assert.Equal("client.json", headless.ConfigPath);
        Assert.Equal(TimeSpan.FromSeconds(1.5), headless.ExitAfter);
        Assert.Equal("out.pdf", headless.PrintToFile);
    }

    [Theory]
    [InlineData("--hidden", "--no-window")]
    [InlineData("--no-window", "--hidden")]
    [InlineData("--config")]
    [InlineData("--exit-after", "soon")]
    [InlineData("--nonsense")]
    [InlineData("--hidden", "extra")]
    public void Arguments_that_do_not_make_sense_are_rejected(params string[] args)
    {
        Assert.Null(LaunchOptions.Parse(args));
    }
}

/// <summary>托盘图标上的文字和图案。</summary>
public sealed class TrayTextTests
{
    [Theory]
    [InlineData(DeviceState.Online, true)]
    [InlineData(DeviceState.Printing, true)]
    [InlineData(DeviceState.NotConfigured, false)]
    [InlineData(DeviceState.Connecting, false)]
    [InlineData(DeviceState.Offline, false)]
    public void Only_a_client_that_reached_its_server_counts_as_connected(DeviceState state, bool expected)
    {
        Assert.Equal(expected, TrayText.IsConnected(new DeviceStatus(state, "状态", null)));
    }

    [Fact]
    public void The_tip_names_the_client_and_its_state()
    {
        var tip = TrayText.Tip(new DeviceStatus(DeviceState.Offline, "连不上服务端：服务端没有响应。", null));

        Assert.Equal("RemotePrint 客户端：连不上服务端：服务端没有响应。", tip);
    }

    [Fact]
    public void A_long_tip_is_cut_to_what_the_structure_holds()
    {
        var tip = TrayText.Tip(new DeviceStatus(DeviceState.Offline, new string('长', 300), null));

        Assert.Equal(TrayText.MaxTipLength, tip.Length);
        Assert.StartsWith(TrayText.Prefix, tip);
    }

    [Fact]
    public void Cutting_never_splits_a_surrogate_pair()
    {
        // 让截断的位置落在一对代理对中间：前缀之后放「上限减前缀长度再减一」个字，然后是这个表情
        var filler = TrayText.MaxTipLength - TrayText.Prefix.Length - 1;
        var tip = TrayText.Tip(new DeviceStatus(DeviceState.Offline, new string('长', filler) + "😀" + new string('长', 20), null));

        Assert.Equal(TrayText.MaxTipLength - 1, tip.Length);
        Assert.False(char.IsHighSurrogate(tip[^1]));
    }
}

/// <summary>通知区域图标的结构：系统按大小认版本，字段的偏移错了会读写到别处。</summary>
public sealed class NotifyIconDataTests
{
    [SkippableFact]
    public void The_layout_is_what_the_system_expects()
    {
        Skip.IfNot(Environment.Is64BitProcess, "只核对 64 位进程里的布局。");

        Assert.Equal(976, Marshal.SizeOf<Win.NOTIFYICONDATA>());
        Assert.Equal((nint)40, Marshal.OffsetOf<Win.NOTIFYICONDATA>(nameof(Win.NOTIFYICONDATA.szTip)));
        Assert.Equal((nint)304, Marshal.OffsetOf<Win.NOTIFYICONDATA>(nameof(Win.NOTIFYICONDATA.szInfo)));
    }
}

/// <summary>
/// 把客户端程序真正跑起来的用例，走托盘这条路径：隐藏启动、再次启动打开设置窗口、关掉窗口不退出、从托盘退出。
/// 每个用例启动的客户端都会在运行测试的桌面的通知区域里登记一个图标，几秒后随进程退出而消失。
/// 同一台电脑同一时间只能跑一个客户端：本机已经有客户端在运行时跳过并写明原因，不去碰它。
/// </summary>
public sealed class TrayProcessTests : IDisposable
{
    const uint Close = 0x0010;
    // 端口 1 上没有服务端：客户端连不上，但配置是完整的
    const string CompleteConfig = """{"deviceId":"TRAY-TEST","serverUrl":"http://127.0.0.1:1","displayName":"","printerName":"没有这台打印机","dpi":300}""";
    const string IncompleteConfig = """{"deviceId":"TRAY-TEST","serverUrl":"","displayName":"","printerName":"","dpi":300}""";

    readonly string _directory = ClientConfigTests.NewDirectory();
    readonly List<Process> _started = [];
    // 每个进程的错误输出：进程出了未处理异常时，异常就在这里面
    readonly Dictionary<int, Task<string>> _errors = [];

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
            process.Dispose();
        }
        ClientConfigTests.Delete(_directory);
    }

    static string WriteConfig(string directory, string json)
    {
        var path = Path.Combine(directory, "client.json");
        File.WriteAllText(path, json);
        return path;
    }

    // 从测试输出的 client 子目录启动（构建时复制过来的客户端自己的输出目录，依赖齐全）
    Process Start(string config, params string[] further)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "client", "RemotePrint.Client.exe"))
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "--config", config }.Concat(further)) start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        _started.Add(process);
        _errors[process.Id] = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEndAsync();
        return process;
    }

    // 进程已经结束时的错误输出（没结束就是空串）
    string OutputOf(Process process) => process.HasExited ? _errors[process.Id].GetAwaiter().GetResult() : "";

    static void SkipWhenAClientIsAlreadyRunning()
    {
        var running = Process.GetProcessesByName("RemotePrint.Client");
        Skip.If(running.Length > 0, $"本机已经有 {running.Length} 个 RemotePrint 客户端在运行，单实例的互斥会让这些用例连到它上面。");
    }

    nint Wait(string what, Process process, string windowClass, bool visibleOnly)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            var window = Find(process.Id, windowClass, visibleOnly);
            if (window != 0) return window;
            if (process.HasExited) throw new Xunit.Sdk.XunitException($"{what}：等 {windowClass} 窗口的时候客户端已经退出，退出码 {process.ExitCode}。{OutputOf(process)}");
            Thread.Sleep(100);
        }
        throw new Xunit.Sdk.XunitException($"{what}：30 秒内没有等到 {windowClass} 窗口。{OutputOf(process)}");
    }

    static void WaitGone(nint window)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10) && IsWindow(window)) Thread.Sleep(100);
        Assert.False(IsWindow(window), "窗口 10 秒内没有关掉。");
    }

    void ExitedWithCodeZero(Process process, string what)
    {
        Assert.True(process.WaitForExit(20000), $"{what}：20 秒内没有退出。");
        Assert.True(process.ExitCode == 0, $"{what}：退出码是 {process.ExitCode}，应该是 0。{OutputOf(process)}");
    }

    [SkippableFact]
    public void A_hidden_start_opens_no_window_and_ends_when_the_tray_window_is_closed()
    {
        SkipWhenAClientIsAlreadyRunning();
        using var client = Start(WriteConfig(_directory, CompleteConfig), "--hidden");

        var tray = Wait("隐藏启动", client, TrayIcon.WindowClass, visibleOnly: false);
        Thread.Sleep(1000);
        Assert.Equal(0, Find(client.Id, "RemotePrintSettings", visibleOnly: true));

        PostClose(tray);
        ExitedWithCodeZero(client, "关掉托盘窗口之后");
    }

    [SkippableFact]
    public void A_hidden_start_with_an_incomplete_configuration_opens_the_window()
    {
        SkipWhenAClientIsAlreadyRunning();
        using var client = Start(WriteConfig(_directory, IncompleteConfig), "--hidden");

        var tray = Wait("隐藏启动", client, TrayIcon.WindowClass, visibleOnly: false);
        Wait("配置不完整时的隐藏启动", client, "RemotePrintSettings", visibleOnly: true);

        PostClose(tray);
        ExitedWithCodeZero(client, "关掉托盘窗口之后");
    }

    [SkippableFact]
    public void A_second_start_opens_the_window_of_the_running_client()
    {
        SkipWhenAClientIsAlreadyRunning();
        var config = WriteConfig(_directory, CompleteConfig);
        using var client = Start(config, "--hidden");
        var tray = Wait("隐藏启动", client, TrayIcon.WindowClass, visibleOnly: false);

        // 不带 --hidden 再启动一次：它自己退出，正在运行的那个客户端打开设置窗口
        using var second = Start(config);
        ExitedWithCodeZero(second, "第二次启动的客户端");
        var window = Wait("再次启动", client, "RemotePrintSettings", visibleOnly: true);

        // 关掉窗口只是收起：进程和托盘窗口都还在
        PostClose(window);
        WaitGone(window);
        Assert.False(client.HasExited);
        Assert.True(IsWindow(tray));

        PostClose(tray);
        ExitedWithCodeZero(client, "关掉托盘窗口之后");
    }

    [SkippableFact]
    public void The_headless_mode_has_no_tray_window()
    {
        SkipWhenAClientIsAlreadyRunning();
        using var client = Start(WriteConfig(_directory, CompleteConfig), "--no-window", "--exit-after", "2");

        Thread.Sleep(1500);
        Assert.Equal(0, Find(client.Id, TrayIcon.WindowClass, visibleOnly: false));
        Assert.Equal(0, Find(client.Id, "RemotePrintSettings", visibleOnly: true));
        ExitedWithCodeZero(client, "无界面模式到时间之后");
    }

    // 用到的系统接口，共这一处声明。只按进程号找本用例启动的客户端自己的窗口，也只给它们发消息。
    delegate bool Enumerate(nint window, nint parameter);

    [DllImport("user32.dll")] static extern bool EnumWindows(Enumerate callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder text, int maximum);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    static nint Find(int processId, string windowClass, bool visibleOnly)
    {
        nint found = 0;
        Enumerate callback = (window, _) =>
        {
            var name = new StringBuilder(256);
            GetClassName(window, name, name.Capacity);
            GetWindowThreadProcessId(window, out var owner);
            if (owner == processId && name.ToString() == windowClass && (!visibleOnly || IsWindowVisible(window)))
            {
                found = window;
                return false;
            }
            return true;
        };
        EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    static void PostClose(nint window) => PostMessage(window, Close, 0, 0);
}
