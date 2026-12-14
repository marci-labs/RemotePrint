using System.Globalization;
using Microsoft.Data.Sqlite;
using RemotePrint.Contracts;

namespace RemotePrint.Server.Storage;

/// <summary>作业在数据库里的一行。PDF 本身不入库，只记大小。</summary>
public sealed record JobRow(
    string JobId,
    string RequestId,
    string DeviceId,
    JobState State,
    int Copies,
    long PdfSize,
    string? CallbackUrl,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? FinishedAt,
    string? Error,
    string Response)
{
    public JobInfo ToInfo() => new(JobId, RequestId, DeviceId, State, Copies, CreatedAt, ExpiresAt, FinishedAt, Error);
}

/// <summary>SQLite 里的问题记录：登记过的设备，以及每个作业从受理到结束的情况。</summary>
public sealed class Store : IDisposable
{
    const string TimeFormat = "O";

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly SqliteConnection _connection;

    public Store(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        // 连接按需初始化底层库；放在这里，免得依赖包的自动初始化时机
        SQLitePCL.Batteries_V2.Init();
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullPath, Pooling = false }.ToString());
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS devices (
                device_id    TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                first_seen   TEXT NOT NULL,
                last_seen    TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS jobs (
                job_id       TEXT PRIMARY KEY,
                request_id   TEXT NOT NULL,
                device_id    TEXT NOT NULL,
                state        TEXT NOT NULL,
                copies       INTEGER NOT NULL,
                pdf_size     INTEGER NOT NULL,
                callback_url TEXT NULL,
                created_at   TEXT NOT NULL,
                expires_at   TEXT NOT NULL,
                delivered_at TEXT NULL,
                finished_at  TEXT NULL,
                error        TEXT NULL,
                response     TEXT NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_jobs_request_id ON jobs(request_id);
            """;
        command.ExecuteNonQuery();
    }

    public Task<JobRow?> FindJobAsync(string jobId, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "SELECT * FROM jobs WHERE job_id = @id";
            command.Parameters.AddWithValue("@id", jobId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadJob(reader) : null;
        }, ct);

    public Task<JobRow?> FindJobByRequestIdAsync(string requestId, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "SELECT * FROM jobs WHERE request_id = @id";
            command.Parameters.AddWithValue("@id", requestId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadJob(reader) : null;
        }, ct);

    /// <summary>按请求 ID 去重的插入：同一个请求 ID 已经有作业时返回 false。</summary>
    public Task<bool> TryInsertJobAsync(JobRow row, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = """
                INSERT OR IGNORE INTO jobs (job_id, request_id, device_id, state, copies, pdf_size, callback_url,
                                            created_at, expires_at, delivered_at, finished_at, error, response)
                VALUES (@jobId, @requestId, @deviceId, @state, @copies, @pdfSize, @callbackUrl,
                        @createdAt, @expiresAt, @deliveredAt, @finishedAt, @error, @response)
                """;
            FillJob(command, row);
            return command.ExecuteNonQuery() == 1;
        }, ct);

    public Task MarkDeliveryStartedAsync(string jobId, DateTimeOffset at, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "UPDATE jobs SET delivered_at = @at WHERE job_id = @jobId";
            command.Parameters.AddWithValue("@at", Stamp(at));
            command.Parameters.AddWithValue("@jobId", jobId);
            command.ExecuteNonQuery();
            return true;
        }, ct);

    /// <summary>把还没有结束的作业置为终态。作业已经结束时返回 false。</summary>
    public Task<bool> TryFinishAsync(string jobId, JobState state, string? error, DateTimeOffset at, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "UPDATE jobs SET state = @state, error = @error, finished_at = @at WHERE job_id = @jobId AND state = 'Pending'";
            command.Parameters.AddWithValue("@state", state.ToString());
            command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
            command.Parameters.AddWithValue("@at", Stamp(at));
            command.Parameters.AddWithValue("@jobId", jobId);
            return command.ExecuteNonQuery() == 1;
        }, ct);

    /// <summary>服务启动时调用：上次运行留下的未完成作业不再处理，因为 PDF 没有保存。</summary>
    public Task<int> ExpirePendingAsync(string reason, DateTimeOffset at, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "UPDATE jobs SET state = 'Expired', error = @error, finished_at = @at WHERE state = 'Pending'";
            command.Parameters.AddWithValue("@error", reason);
            command.Parameters.AddWithValue("@at", Stamp(at));
            return command.ExecuteNonQuery();
        }, ct);

    public Task UpsertDeviceAsync(string deviceId, string displayName, DateTimeOffset at, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = """
                INSERT INTO devices (device_id, display_name, first_seen, last_seen) VALUES (@id, @name, @at, @at)
                ON CONFLICT(device_id) DO UPDATE SET display_name = excluded.display_name, last_seen = excluded.last_seen
                """;
            command.Parameters.AddWithValue("@id", deviceId);
            command.Parameters.AddWithValue("@name", displayName);
            command.Parameters.AddWithValue("@at", Stamp(at));
            command.ExecuteNonQuery();
            return true;
        }, ct);

    public Task TouchDeviceAsync(string deviceId, DateTimeOffset at, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "UPDATE devices SET last_seen = @at WHERE device_id = @id";
            command.Parameters.AddWithValue("@at", Stamp(at));
            command.Parameters.AddWithValue("@id", deviceId);
            command.ExecuteNonQuery();
            return true;
        }, ct);

    async Task<T> UseAsync<T>(Func<SqliteCommand, T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = _connection.CreateCommand();
            return work(command);
        }
        finally
        {
            _gate.Release();
        }
    }

    static void FillJob(SqliteCommand command, JobRow row)
    {
        command.Parameters.AddWithValue("@jobId", row.JobId);
        command.Parameters.AddWithValue("@requestId", row.RequestId);
        command.Parameters.AddWithValue("@deviceId", row.DeviceId);
        command.Parameters.AddWithValue("@state", row.State.ToString());
        command.Parameters.AddWithValue("@copies", row.Copies);
        command.Parameters.AddWithValue("@pdfSize", row.PdfSize);
        command.Parameters.AddWithValue("@callbackUrl", (object?)row.CallbackUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@createdAt", Stamp(row.CreatedAt));
        command.Parameters.AddWithValue("@expiresAt", Stamp(row.ExpiresAt));
        command.Parameters.AddWithValue("@deliveredAt", Optional(row.DeliveredAt));
        command.Parameters.AddWithValue("@finishedAt", Optional(row.FinishedAt));
        command.Parameters.AddWithValue("@error", (object?)row.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("@response", row.Response);
    }

    static JobRow ReadJob(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("job_id")),
        reader.GetString(reader.GetOrdinal("request_id")),
        reader.GetString(reader.GetOrdinal("device_id")),
        Enum.Parse<JobState>(reader.GetString(reader.GetOrdinal("state"))),
        (int)reader.GetInt64(reader.GetOrdinal("copies")),
        reader.GetInt64(reader.GetOrdinal("pdf_size")),
        OptionalText(reader, "callback_url"),
        Parse(reader.GetString(reader.GetOrdinal("created_at"))),
        Parse(reader.GetString(reader.GetOrdinal("expires_at"))),
        Optional(reader, "delivered_at"),
        Optional(reader, "finished_at"),
        OptionalText(reader, "error"),
        reader.GetString(reader.GetOrdinal("response")));

    static string Stamp(DateTimeOffset value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);

    static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    static object Optional(DateTimeOffset? value) => value is null ? (object)DBNull.Value : Stamp(value.Value);

    static DateTimeOffset? Optional(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : Parse(reader.GetString(ordinal));
    }

    static string? OptionalText(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    // 同步释放：宿主停掉时只做同步释放，只实现 IAsyncDisposable 的服务不会被释放
    public void Dispose()
    {
        _connection.Dispose();
        _gate.Dispose();
    }
}
