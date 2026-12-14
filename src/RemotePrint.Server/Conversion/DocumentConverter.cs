using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RemotePrint.Server.Conversion;

/// <summary>一次转换的结果。失败时 <see cref="Reason"/> 是写给业务系统看的原因。</summary>
public sealed record ConversionOutcome(byte[]? Pdf, string? Reason);

/// <summary>一个配置目录的预热结果。</summary>
public sealed record WarmUpRecord(int Slot, bool Success, string? Reason, TimeSpan Elapsed, DateTimeOffset FinishedAt);

/// <summary>文档转换：并发槽位、排队、超时、临时文件和预热。</summary>
public sealed class DocumentConverter(
    ServerOptions options, ILibreOffice libreoffice, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<DocumentConverter> logger)
{
    /// <summary>预热用的输入：一行字的文本，转换出来的东西随手扔掉。</summary>
    static readonly byte[] WarmUpInput = "RemotePrint warm-up\n"u8.ToArray();

    // 不变量：名额与配置目录一样多，先拿到名额才拿得到配置目录，所以同时进行的转换不会共用配置目录
    readonly SemaphoreSlim _capacity = new(options.Conversion.Concurrency, options.Conversion.Concurrency);
    readonly SemaphoreSlim[] _profiles = Enumerable.Range(0, options.Conversion.Concurrency).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    readonly object _gate = new();
    readonly InFlight _inFlight = new();
    readonly List<WarmUpRecord> _warmUps = [];
    int _next;
    Task _warmUp = Task.CompletedTask;

    public int SlotCount => _profiles.Length;
    public string RootDirectory { get; } = Path.Combine(Path.GetFullPath(options.DataDir), "libreoffice");
    public string WorkDirectory => Path.Combine(RootDirectory, "work");

    /// <summary>预热什么时候结束。服务启动完成之前它是已完成的状态。</summary>
    public Task WarmUp => _warmUp;

    public IReadOnlyList<WarmUpRecord> WarmUps
    {
        get { lock (_warmUps) return _warmUps.ToArray(); }
    }

    public string ProfileDirectory(int slot) => Path.Combine(RootDirectory, $"profile-{slot + 1}");

    /// <summary>服务启动时调用：清掉上次运行留下的工作文件，补建缺少的配置目录，把生效的参数写进日志。</summary>
    public void Prepare()
    {
        DeleteDirectory(WorkDirectory);
        Directory.CreateDirectory(WorkDirectory);
        foreach (var profile in ProfileDirectories()) Directory.CreateDirectory(profile);
        if (libreoffice.Exists)
        {
            logger.LogInformation("文档转换已就绪：LibreOffice 位于 {Location}，并发 {Slots} 个（CPU 逻辑核心 {Cores} 个），排队最多 {Queue}，单次最长 {Timeout}。",
                libreoffice.Location, SlotCount, Environment.ProcessorCount,
                Describe(options.Conversion.QueueTimeout), Describe(options.Conversion.Timeout));
        }
        else
        {
            logger.LogError("找不到 LibreOffice：{Location}。提交 PDF 不受影响，Word 和 Excel 文档的提交会失败。把它装到服务端上，或者用 --libreoffice 指定它的位置。",
                libreoffice.Location);
        }
    }

    /// <summary>在后台预热，不等待。服务启动完成之后调用一次。</summary>
    public void StartWarmUp(CancellationToken ct) => _warmUp = Task.Run(() => WarmUpAsync(ct));

    /// <summary>把 Word 或 Excel 文档转成 PDF。失败时带着原因返回，不抛异常；提交方不再等待时抛出取消。</summary>
    public async Task<ConversionOutcome> ConvertAsync(string jobId, byte[] document, DocumentFormat format, CancellationToken ct)
    {
        if (format is not (DocumentFormat.Word or DocumentFormat.Excel)) throw new ArgumentOutOfRangeException(nameof(format));
        if (!libreoffice.Exists)
        {
            return Fail(jobId, $"找不到 LibreOffice（{libreoffice.Location}）。把它装到服务端上，或者用 --libreoffice 指定它的位置。");
        }

        var started = Stopwatch.GetTimestamp();
        var slot = await AcquireAsync(options.Conversion.QueueTimeout, ct).ConfigureAwait(false);
        if (slot is null) return Fail(jobId, $"排队 {Describe(options.Conversion.QueueTimeout)} 也没排上：同时进行的转换已经占满。");
        try
        {
            var waited = Stopwatch.GetElapsedTime(started);
            var input = "input" + DocumentFormatDetector.InputExtension(format);
            var result = await RunAsync(slot.Value, jobId, input, document, lifetime.ApplicationStopping).ConfigureAwait(false);
            var reason = FailureReason(result);
            if (reason is not null) return Fail(jobId, reason, result.Detail);

            logger.LogInformation("作业 {JobId} 转换完成：{Format}，{Input} 字节 → {Output} 字节，等待 {Waited} ms，转换 {Elapsed} ms，配置目录 {Slot}。",
                jobId, format, document.Length, result.Pdf!.Length, (long)waited.TotalMilliseconds,
                (long)Stopwatch.GetElapsedTime(started).Subtract(waited).TotalMilliseconds, slot.Value + 1);
            return new ConversionOutcome(result.Pdf, null);
        }
        // 磁盘满、没有权限这类环境问题也是转换失败，原因里写明
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(jobId, "转换时读写临时文件失败：" + ex.Message);
        }
        finally
        {
            Release(slot.Value);
        }
    }

    ConversionOutcome Fail(string jobId, string reason, string? detail = null)
    {
        logger.LogError("作业 {JobId} 文档转换失败：{Reason}{Detail}", jobId, reason, detail is null ? "" : "（" + detail + "）");
        return new ConversionOutcome(null, reason);
    }

    string? FailureReason(LibreOfficeResult result) => result switch
    {
        { TimedOut: true } => $"转换超过了 {Describe(options.Conversion.Timeout)}，已经强制结束 LibreOffice。",
        { Pdf: not null } => null,
        { ExitCode: null } => result.Detail ?? "LibreOffice 没有运行起来。",
        { ExitCode: not 0 } => $"LibreOffice 转换文档没有成功（退出码 {result.ExitCode}），没有生成 PDF。",
        _ => "LibreOffice 没有生成 PDF。",
    };

    /// <summary>在一个槽位里跑一次转换：建工作目录，写入输入，交给 LibreOffice，最后删掉整个工作目录。</summary>
    async Task<LibreOfficeResult> RunAsync(int slot, string directoryName, string fileName, byte[] input, CancellationToken ct)
    {
        _inFlight.Enter();
        try
        {
            var work = Path.Combine(WorkDirectory, directoryName);
            var paths = new ConversionPaths(ProfileDirectory(slot), Path.Combine(work, fileName),
                Path.Combine(work, "out"), Path.Combine(work, "tmp"));
            Directory.CreateDirectory(paths.OutputDirectory);
            Directory.CreateDirectory(paths.TempDirectory);
            try
            {
                await File.WriteAllBytesAsync(paths.InputPath, input, ct).ConfigureAwait(false);
                return await libreoffice.RunAsync(paths, options.Conversion.Timeout, ct).ConfigureAwait(false);
            }
            finally
            {
                await DeleteDirectoryAsync(work).ConfigureAwait(false);
            }
        }
        finally
        {
            _inFlight.Leave();
        }
    }

    /// <summary>服务停止时调用：ApplicationStopping 已经让还在跑的 LibreOffice 进程被结束，这里等它们收场。最多等 timeout。</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        try
        {
            await Task.WhenAll(_warmUp, _inFlight.Idle).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("服务停止时还有文档转换没有收场，留下的文件下次启动时清理。");
        }
    }

    async Task WarmUpAsync(CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!libreoffice.Exists)
            {
                logger.LogWarning("找不到 LibreOffice，跳过预热。");
                return;
            }
            // 逐个来：同一时间只占一个配置目录，其余的留给作业
            for (var slot = 0; slot < SlotCount; slot++)
            {
                var slotStarted = Stopwatch.GetTimestamp();
                var taken = await AcquireAsync(slot, ct).ConfigureAwait(false);
                LibreOfficeResult result;
                try { result = await RunAsync(taken, $"warmup-{taken + 1}", "warmup.txt", WarmUpInput, ct).ConfigureAwait(false); }
                finally { Release(taken); }
                var elapsed = Stopwatch.GetElapsedTime(slotStarted);
                var reason = result.TimedOut ? "空转换超时。" : FailureReason(result);
                lock (_warmUps) _warmUps.Add(new WarmUpRecord(taken + 1, reason is null, reason, elapsed, time.GetUtcNow()));
                if (reason is null) logger.LogInformation("预热：配置目录 {Slot} 的空转换完成，{Elapsed} ms。", taken + 1, (long)elapsed.TotalMilliseconds);
                else logger.LogWarning("预热：配置目录 {Slot} 的空转换没有成功：{Reason}", taken + 1, reason);
            }
            logger.LogInformation("预热完成：{Count} 个配置目录，{Elapsed} ms。", SlotCount, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("预热被服务的停止打断。");
        }
        // 预热只是锦上添花：它出了问题不能影响服务
        catch (Exception ex)
        {
            logger.LogError(ex, "预热出错。");
        }
    }

    /// <summary>拿一个空闲的配置目录，都忙时最多等 queueTimeout。返回 null 表示没排上。</summary>
    async Task<int?> AcquireAsync(TimeSpan queueTimeout, CancellationToken ct)
    {
        if (!await _capacity.WaitAsync(queueTimeout, ct).ConfigureAwait(false)) return null;
        return await TakeAsync(-1, ct).ConfigureAwait(false);
    }

    /// <summary>拿指定的配置目录（预热用），等到它空出来为止。</summary>
    async Task<int> AcquireAsync(int slot, CancellationToken ct)
    {
        await _capacity.WaitAsync(ct).ConfigureAwait(false);
        return await TakeAsync(slot, ct).ConfigureAwait(false);
    }

    async Task<int> TakeAsync(int wanted, CancellationToken ct)
    {
        var index = wanted;
        lock (_gate)
        {
            if (index < 0)
            {
                // 不指定时轮着挑，让每个配置目录都轮得上
                for (var i = 0; i < _profiles.Length; i++)
                {
                    var candidate = (_next + i) % _profiles.Length;
                    if (!_profiles[candidate].Wait(0)) continue;
                    index = candidate;
                    _next = (index + 1) % _profiles.Length;
                    return index;
                }
                index = _next;
            }
            else if (_profiles[index].Wait(0)) return index;
        }
        // 预热拿着名额，等一个正被占用的配置目录空出来；等到一半服务停了，名额要还回去
        try { await _profiles[index].WaitAsync(ct).ConfigureAwait(false); }
        catch { _capacity.Release(); throw; }
        return index;
    }

    void Release(int slot)
    {
        _profiles[slot].Release();
        _capacity.Release();
    }

    /// <summary>删掉一个转换的工作目录。进程刚结束时文件可能还被占着，所以重试几次；仍删不掉的留给下次启动清理。</summary>
    async Task DeleteDirectoryAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 4)
                {
                    logger.LogWarning("目录 {Path} 没有删掉，下次启动时再清理：{Reason}", path, ex.Message);
                    return;
                }
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("目录 {Path} 里上次留下的文件没有清干净：{Reason}", path, ex.Message);
        }
    }

    public IReadOnlyList<string> ProfileDirectories() => Enumerable.Range(0, SlotCount).Select(ProfileDirectory).ToArray();

    static string Describe(TimeSpan value) => value.TotalSeconds >= 1
        ? $"{(long)value.TotalSeconds} 秒"
        : $"{(long)value.TotalMilliseconds} 毫秒";

    /// <summary>数着正在跑的转换，包括预热。没有转换在跑时 <see cref="Idle"/> 是已完成的状态。</summary>
    sealed class InFlight
    {
        readonly object _gate = new();
        int _count;
        TaskCompletionSource _idle = NewSignal();

        public Task Idle
        {
            get { lock (_gate) return _count == 0 ? Task.CompletedTask : _idle.Task; }
        }

        public void Enter()
        {
            lock (_gate) _count++;
        }

        public void Leave()
        {
            TaskCompletionSource? finished = null;
            lock (_gate)
            {
                if (--_count == 0)
                {
                    finished = _idle;
                    _idle = NewSignal();
                }
            }
            finished?.TrySetResult();
        }

        static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
