using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Options;
using RemotePrint.Contracts;
using RemotePrint.Server;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Storage;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>设备列表、参数校验和默认值：接口对外承诺的部分。</summary>
public sealed class ApiContractTests
{
    [Fact]
    public async Task Device_list_shows_only_devices_that_are_online()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");

        Assert.DoesNotContain(await DevicesAsync(server), d => d.DeviceId == "PC1");

        await device.RegisterAsync("车间电脑");
        var polling = device.PollAsync();
        await Wait.UntilAsync(() => DevicesAsync(server).GetAwaiter().GetResult().Any(d => d.DeviceId == "PC1"), TimeSpan.FromSeconds(5), "领作业中的设备应该在线。");
        var online = (await DevicesAsync(server)).Single(d => d.DeviceId == "PC1");
        Assert.Equal("车间电脑", online.DisplayName);

        Assert.Equal(HttpStatusCode.NoContent, (await polling).Status);
        // 领作业的请求结束之后，设备在一个在线判定窗口之内还算在线，过了就下线
        await Wait.ForAsync(async () => (await DevicesAsync(server)).Any(d => d.DeviceId == "PC1") ? null : "offline",
            TimeSpan.FromSeconds(10), "设备应该在一个在线判定窗口之后下线。");
    }

    [Theory]
    [InlineData("?requestId=v1")]
    [InlineData("?deviceId=PC1")]
    [InlineData("?deviceId=PC1&requestId=v2&copies=0")]
    [InlineData("?deviceId=PC1&requestId=v3&copies=101")]
    [InlineData("?deviceId=PC1&requestId=v4&copies=two")]
    [InlineData("?deviceId=PC1&requestId=v5&expiresInSeconds=0")]
    [InlineData("?deviceId=PC1&requestId=v6&expiresInSeconds=301")]
    [InlineData("?deviceId=PC1&requestId=v7&callbackUrl=ftp://host/callback")]
    [InlineData("?deviceId=PC1&requestId=v8&callbackUrl=not-a-url")]
    [InlineData("?deviceId=PC1&deviceId=PC2&requestId=v9")]
    public async Task Invalid_submits_are_rejected_and_create_no_job(string query)
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);

        using var response = await server.Http.PostAsync(Routes.Jobs + query, new ByteArrayContent(SamplePdf.Create()));
        var body = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.Validation, body!.Error);
        Assert.False(string.IsNullOrWhiteSpace(body.Message));
    }

    [Fact]
    public async Task A_body_that_is_not_a_supported_document_is_rejected()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var store = server.Service<Store>();

        using var text = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=t1", new ByteArrayContent("hello"u8.ToArray()));
        using var empty = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=t2", new ByteArrayContent([]));
        using var legacy = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=t3", new ByteArrayContent(SampleDocuments.LegacyOffice()));

        Assert.Equal(HttpStatusCode.BadRequest, text.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
        foreach (var requestId in new[] { "t1", "t2", "t3" })
        {
            Assert.Null(await store.FindJobByRequestIdAsync(requestId, CancellationToken.None));
        }
    }

    [Fact]
    public async Task An_oversized_body_is_rejected_with_413()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: [.. QuickWindows.Args, "--max-body-bytes", "1048576"]);
        var store = server.Service<Store>();

        using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=big",
            new ByteArrayContent(new byte[1024 * 1024 + 1]));
        var body = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(ErrorCodes.BodyTooLarge, body!.Error);
        Assert.Null(await store.FindJobByRequestIdAsync("big", CancellationToken.None));
    }

    [Fact]
    public async Task Defaults_follow_the_design()
    {
        var options = new ServerOptions();
        Assert.Equal(TimeSpan.FromSeconds(5), options.Windows.DeviceWait);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Windows.TransferIdle);
        Assert.Equal(TimeSpan.FromSeconds(60), options.Windows.DefaultValidity);
        Assert.Equal(TimeSpan.FromSeconds(300), options.Windows.MaxValidity);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Windows.Grace);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Windows.PollTimeout);
        Assert.Equal(100, options.MaxCopies);
        Assert.Equal(20L * 1024 * 1024, options.MaxBodyBytes);
        Assert.Equal(53980, ServerOptions.DefaultPort);
        Assert.Null(options.Conversion.LibreOfficePath);
        Assert.Equal(0, options.Conversion.MaxConversions);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Conversion.QueueTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), options.Conversion.Timeout);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(5, 2)]
    [InlineData(6, 3)]
    [InlineData(7, 3)]
    [InlineData(8, 4)]
    [InlineData(9, 4)]
    [InlineData(10, 5)]
    [InlineData(16, 5)]
    [InlineData(64, 5)]
    public void The_default_conversion_count_is_half_the_logical_cores_clamped_to_two_and_five(int cores, int expected)
    {
        Assert.Equal(expected, ConversionOptions.DefaultConcurrency(cores));
    }

    [Fact]
    public void The_libreoffice_location_defaults_to_the_standard_installation()
    {
        var located = LibreOfficeLocator.Resolve(null);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.com"), located);
        }
        else
        {
            Assert.Equal("/usr/bin/soffice", located);
        }

        // 指定了就用指定的；给的是 soffice.exe 时换同目录的 soffice.com，它不存在就原样返回
        Assert.Equal(Path.Combine(Path.GetTempPath(), "x", "soffice.com"), LibreOfficeLocator.Resolve(Path.Combine(Path.GetTempPath(), "x", "soffice.com")));
        Assert.Equal(Path.Combine(Path.GetTempPath(), "x", "soffice.exe"), LibreOfficeLocator.Resolve(Path.Combine(Path.GetTempPath(), "x", "soffice.exe")));
    }

    [Fact]
    public void Without_an_explicit_address_the_server_listens_on_every_network_card_at_the_default_port()
    {
        // 只看监听地址的配置：真的去占 53980 端口会和一个正在运行的服务端冲突，也会触发防火墙提示
        var directory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        using var @default = RemotePrintHost.Build(["--data-dir", directory]);
        using var explicitAddress = RemotePrintHost.Build(["--urls", "http://127.0.0.1:53980", "--data-dir", directory]);
        try
        {
            Assert.Equal("http://0.0.0.0:53980", @default.Configuration["urls"]);
            Assert.Equal("http://127.0.0.1:53980", explicitAddress.Configuration["urls"]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Invalid_windows_stop_the_server_from_starting()
    {
        var app = RemotePrintHost.Build(["--urls", "http://127.0.0.1:0", "--data-dir", Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N")), "--grace", "-00:00:01"]);
        try
        {
            await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Client_endpoints_reject_bad_input()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        using var emptyPoll = await server.Http.PostAsync(Routes.ClientPoll, new StringContent("{\"displayName\":\"x\"}", System.Text.Encoding.UTF8, "application/json"));
        using var badJson = await server.Http.PostAsync(Routes.ClientPoll, new StringContent("not json", System.Text.Encoding.UTF8, "application/json"));
        using var plainText = await server.Http.PostAsync(Routes.ClientPoll, new StringContent("{}"));
        using var pendingReport = await server.Http.PostAsJsonAsync(Routes.Report("none"), new ReportRequest("PC1", JobState.Pending, null), Json.Options);

        Assert.Equal(HttpStatusCode.BadRequest, emptyPoll.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, plainText.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, pendingReport.StatusCode);
    }

    static async Task<List<DeviceInfo>> DevicesAsync(ServerHarness server)
    {
        using var response = await server.Http.GetAsync(Routes.Devices);
        var list = await response.Content.ReadFromJsonAsync(Json.Context.DeviceListResponse);
        return list!.Devices.ToList();
    }
}
