using System.Globalization;
using System.Text.Json;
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

/// <summary>一个作业的回调投递记录。Payload 是作业进入终态那一刻的作业信息，投递时原样发出。</summary>
public sealed record CallbackRow(
    string JobId,
    string RequestId,
    string Url,
    string Payload,
    CallbackState State,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>作业进入终态时建一条待投的记录，下一次尝试的时间就是现在。作业没有回调地址时返回 null。</summary>
    public static CallbackRow? For(JobRow job, JobState state, string? error, DateTimeOffset at)
    {
        if (job.CallbackUrl is null) return null;
        var info = job.ToInfo() with { State = state, Error = error, FinishedAt = at };
        return new CallbackRow(job.JobId, job.RequestId, job.CallbackUrl, JsonSerializer.Serialize(info, Json.Context.JobInfo),
            CallbackState.Pending, 0, at, null, null, at);
    }

    public CallbackInfo ToInfo() => new(JobId, RequestId, Url, State, Attempts, NextAttemptAt, LastError, DeliveredAt);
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
            CREATE TABLE IF NOT EXISTS callback_deliveries (
                job_id          TEXT PRIMARY KEY,
                request_id      TEXT NOT NULL,
                url             TEXT NOT NULL,
                payload         TEXT NOT NULL,
                state           TEXT NOT NULL,
                attempts        INTEGER NOT NULL,
                next_attempt_at TEXT NULL,
                last_error      TEXT NULL,
                delivered_at    TEXT NULL,
                updated_at      TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_callback_deliveries_pending ON callback_deliveries(state, next_attempt_at);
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

    public Task<bool> TryInsertJobAsync(JobRow row, CancellationToken ct) => TryInsertJobAsync(row, null, ct);

    /// <summary>按请求 ID 去重的插入：同一个请求 ID 已经有作业时返回 false。带了回调记录时，两者在同一个事务里写入。</summary>
    public Task<bool> TryInsertJobAsync(JobRow row, CallbackRow? callback, CancellationToken ct) =>
        callback is null
            ? UseAsync(command => InsertJob(command, row), ct)
            : TransactionAsync((connection, transaction) =>
            {
                using var job = Command(connection, transaction);
                if (!InsertJob(job, row)) return false;
                // 一个命令对象只执行一条语句：换语句而不换对象，前后两条的参数会混在一起
                using var delivery = Command(connection, transaction);
                InsertCallback(delivery, callback);
                return true;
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
        TryFinishAsync(jobId, state, error, at, null, ct);

    /// <summary>同上。带了回调记录时，只有作业真的被结束才写入它，两者在同一个事务里。</summary>
    public Task<bool> TryFinishAsync(string jobId, JobState state, string? error, DateTimeOffset at, CallbackRow? callback, CancellationToken ct) =>
        callback is null
            ? UseAsync(command => FinishJob(command, jobId, state, error, at), ct)
            : TransactionAsync((connection, transaction) =>
            {
                using var job = Command(connection, transaction);
                if (!FinishJob(job, jobId, state, error, at)) return false;
                // 一个命令对象只执行一条语句：换语句而不换对象，前后两条的参数会混在一起
                using var delivery = Command(connection, transaction);
                InsertCallback(delivery, callback);
                return true;
            }, ct);

    /// <summary>服务启动时调用：上次运行留下的未完成作业不再处理，因为 PDF 没有保存。带了回调地址的，回调记录一起写下。</summary>
    public Task<int> ExpirePendingAsync(string reason, DateTimeOffset at, CancellationToken ct) =>
        TransactionAsync((connection, transaction) =>
        {
            var callbacks = new List<CallbackRow>();
            using (var query = Command(connection, transaction))
            {
                query.CommandText = "SELECT * FROM jobs WHERE state = 'Pending' AND callback_url IS NOT NULL";
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    var callback = CallbackRow.For(ReadJob(reader), JobState.Expired, reason, at);
                    if (callback is not null) callbacks.Add(callback);
                }
            }
            int count;
            using (var update = Command(connection, transaction))
            {
                update.CommandText = "UPDATE jobs SET state = 'Expired', error = @error, finished_at = @at WHERE state = 'Pending'";
                update.Parameters.AddWithValue("@error", reason);
                update.Parameters.AddWithValue("@at", Stamp(at));
                count = update.ExecuteNonQuery();
            }
            foreach (var callback in callbacks)
            {
                using var insert = Command(connection, transaction);
                InsertCallback(insert, callback);
            }
            return count;
        }, ct);

    /// <summary>一个作业的回调投递记录。这个作业没有回调时返回 null。</summary>
    public Task<CallbackRow?> FindCallbackAsync(string jobId, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "SELECT * FROM callback_deliveries WHERE job_id = @id";
            command.Parameters.AddWithValue("@id", jobId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadCallback(reader) : null;
        }, ct);

    /// <summary>到了尝试时间的待投记录，先到期的排前面。</summary>
    public Task<CallbackRow[]> DueCallbacksAsync(DateTimeOffset now, int limit, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = """
                SELECT * FROM callback_deliveries
                WHERE state = 'Pending' AND next_attempt_at <= @now
                ORDER BY next_attempt_at LIMIT @limit
                """;
            command.Parameters.AddWithValue("@now", Stamp(now));
            command.Parameters.AddWithValue("@limit", limit);
            using var reader = command.ExecuteReader();
            var rows = new List<CallbackRow>();
            while (reader.Read()) rows.Add(ReadCallback(reader));
            return rows.ToArray();
        }, ct);

    /// <summary>记下一次投递的结果：投成了、还要重试（带下一次的时间）、或者进了死信。</summary>
    public Task RecordCallbackAttemptAsync(CallbackRow row, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = """
                UPDATE callback_deliveries
                SET state = @state, attempts = @attempts, next_attempt_at = @next, last_error = @error,
                    delivered_at = @delivered, updated_at = @updated
                WHERE job_id = @jobId
                """;
            command.Parameters.AddWithValue("@state", row.State.ToString());
            command.Parameters.AddWithValue("@attempts", row.Attempts);
            command.Parameters.AddWithValue("@next", Optional(row.NextAttemptAt));
            command.Parameters.AddWithValue("@error", (object?)row.LastError ?? DBNull.Value);
            command.Parameters.AddWithValue("@delivered", Optional(row.DeliveredAt));
            command.Parameters.AddWithValue("@updated", Stamp(row.UpdatedAt));
            command.Parameters.AddWithValue("@jobId", row.JobId);
            command.ExecuteNonQuery();
            return true;
        }, ct);

    /// <summary>某种状态的回调记录，最近更新过的排前面。</summary>
    public Task<List<CallbackRow>> ListCallbacksAsync(CallbackState state, int limit, CancellationToken ct) =>
        UseAsync(command =>
        {
            command.CommandText = "SELECT * FROM callback_deliveries WHERE state = @state ORDER BY updated_at DESC, job_id LIMIT @limit";
            command.Parameters.AddWithValue("@state", state.ToString());
            command.Parameters.AddWithValue("@limit", limit);
            using var reader = command.ExecuteReader();
            var rows = new List<CallbackRow>();
            while (reader.Read()) rows.Add(ReadCallback(reader));
            return rows;
        }, ct);

    /// <summary>
    /// 清掉保留期之前建立的作业记录和它们的回调记录，返回清掉的作业数。
    /// 回调还在待投的作业不清：清了就没有人投了。
    /// </summary>
    public Task<int> DeleteJobsCreatedBeforeAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        TransactionAsync((connection, transaction) =>
        {
            int count;
            using (var command = Command(connection, transaction))
            {
                command.CommandText = """
                    DELETE FROM jobs
                    WHERE created_at < @cutoff
                      AND NOT EXISTS (SELECT 1 FROM callback_deliveries d WHERE d.job_id = jobs.job_id AND d.state = 'Pending')
                    """;
                command.Parameters.AddWithValue("@cutoff", Stamp(cutoff));
                count = command.ExecuteNonQuery();
            }
            using var orphans = Command(connection, transaction);
            orphans.CommandText = "DELETE FROM callback_deliveries WHERE job_id NOT IN (SELECT job_id FROM jobs)";
            orphans.ExecuteNonQuery();
            return count;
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

    /// <summary>几条语句要一起生效或者一起不生效时用。</summary>
    async Task<T> TransactionAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transaction = _connection.BeginTransaction();
            var result = work(_connection, transaction);
            transaction.Commit();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        return command;
    }

    static bool InsertJob(SqliteCommand command, JobRow row)
    {
        command.CommandText = """
            INSERT OR IGNORE INTO jobs (job_id, request_id, device_id, state, copies, pdf_size, callback_url,
                                        created_at, expires_at, delivered_at, finished_at, error, response)
            VALUES (@jobId, @requestId, @deviceId, @state, @copies, @pdfSize, @callbackUrl,
                    @createdAt, @expiresAt, @deliveredAt, @finishedAt, @error, @response)
            """;
        FillJob(command, row);
        return command.ExecuteNonQuery() == 1;
    }

    static bool FinishJob(SqliteCommand command, string jobId, JobState state, string? error, DateTimeOffset at)
    {
        command.CommandText = "UPDATE jobs SET state = @state, error = @error, finished_at = @at WHERE job_id = @jobId AND state = 'Pending'";
        command.Parameters.AddWithValue("@state", state.ToString());
        command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("@at", Stamp(at));
        command.Parameters.AddWithValue("@jobId", jobId);
        return command.ExecuteNonQuery() == 1;
    }

    // 一个作业只有一条回调记录：终态只进入一次，重复的写入被忽略
    static void InsertCallback(SqliteCommand command, CallbackRow row)
    {
        command.CommandText = """
            INSERT OR IGNORE INTO callback_deliveries (job_id, request_id, url, payload, state, attempts,
                                                       next_attempt_at, last_error, delivered_at, updated_at)
            VALUES (@jobId, @requestId, @url, @payload, @state, @attempts, @next, @error, @delivered, @updated)
            """;
        command.Parameters.AddWithValue("@jobId", row.JobId);
        command.Parameters.AddWithValue("@requestId", row.RequestId);
        command.Parameters.AddWithValue("@url", row.Url);
        command.Parameters.AddWithValue("@payload", row.Payload);
        command.Parameters.AddWithValue("@state", row.State.ToString());
        command.Parameters.AddWithValue("@attempts", row.Attempts);
        command.Parameters.AddWithValue("@next", Optional(row.NextAttemptAt));
        command.Parameters.AddWithValue("@error", (object?)row.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("@delivered", Optional(row.DeliveredAt));
        command.Parameters.AddWithValue("@updated", Stamp(row.UpdatedAt));
        command.ExecuteNonQuery();
    }

    static CallbackRow ReadCallback(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("job_id")),
        reader.GetString(reader.GetOrdinal("request_id")),
        reader.GetString(reader.GetOrdinal("url")),
        reader.GetString(reader.GetOrdinal("payload")),
        Enum.Parse<CallbackState>(reader.GetString(reader.GetOrdinal("state"))),
        (int)reader.GetInt64(reader.GetOrdinal("attempts")),
        Optional(reader, "next_attempt_at"),
        OptionalText(reader, "last_error"),
        Optional(reader, "delivered_at"),
        Parse(reader.GetString(reader.GetOrdinal("updated_at"))));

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
