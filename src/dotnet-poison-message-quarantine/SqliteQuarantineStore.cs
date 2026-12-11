using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PoisonMessageQuarantine;

/// <summary>
/// <see cref="IQuarantineStore"/> backed by a single SQLite database file.
/// </summary>
public sealed class SqliteQuarantineStore : IQuarantineStore
{
    private const string Columns =
        "message_id, source, payload, headers, exception_chain, fingerprint, exception_type, kind, attempts, first_seen, last_seen, replay_count";

    private readonly string _connectionString;
    private readonly string? _ownerOnlyDatabasePath;
    private readonly Lock _initLock = new();
    private bool _initialized;

    /// <summary>Creates a store for the given database file path or full connection string.</summary>
    public SqliteQuarantineStore(string pathOrConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrConnectionString);
        _connectionString = BuildConnectionString(pathOrConnectionString, out _ownerOnlyDatabasePath);
    }

    /// <inheritdoc />
    public async Task UpsertAsync(QuarantinedMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO quarantined_messages ({Columns})
            VALUES ($id, $source, $payload, $headers, $chain, $fp, $type, $kind, $attempts, $first, $last, $replays)
            ON CONFLICT(message_id, source) DO UPDATE SET
                payload = excluded.payload,
                headers = excluded.headers,
                exception_chain = excluded.exception_chain,
                fingerprint = excluded.fingerprint,
                exception_type = excluded.exception_type,
                kind = excluded.kind,
                attempts = MAX(quarantined_messages.attempts, excluded.attempts),
                first_seen = MIN(quarantined_messages.first_seen, excluded.first_seen),
                last_seen = MAX(quarantined_messages.last_seen, excluded.last_seen);
            """;
        cmd.Parameters.AddWithValue("$id", message.MessageId);
        cmd.Parameters.AddWithValue("$source", message.Source);
        cmd.Parameters.AddWithValue("$payload", message.Payload);
        cmd.Parameters.AddWithValue("$headers", JsonSerializer.Serialize(message.Headers));
        cmd.Parameters.AddWithValue("$chain", JsonSerializer.Serialize(message.ExceptionChain));
        cmd.Parameters.AddWithValue("$fp", message.Fingerprint);
        cmd.Parameters.AddWithValue("$type", message.ExceptionChain.Count > 0 ? message.ExceptionChain[0].Type : string.Empty);
        cmd.Parameters.AddWithValue("$kind", message.Kind.ToString());
        cmd.Parameters.AddWithValue("$attempts", message.Attempts);
        cmd.Parameters.AddWithValue("$first", message.FirstSeen.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$last", message.LastSeen.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$replays", message.ReplayCount);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<QuarantinedMessage?> GetAsync(string messageId, string source, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM quarantined_messages WHERE message_id = $id AND source = $source";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$source", source);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<QuarantinedMessage>> ListAsync(QuarantineFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var where = BuildWhere(cmd, filter);
        cmd.CommandText = $"SELECT {Columns} FROM quarantined_messages {where} ORDER BY last_seen DESC, message_id";
        if (filter.Limit is int limit)
        {
            cmd.CommandText += " LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
        }

        var result = new List<QuarantinedMessage>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FingerprintGroup>> GroupAsync(QuarantineFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var where = BuildWhere(cmd, filter);
        cmd.CommandText = $"""
            SELECT fingerprint, MIN(exception_type), MIN(exception_chain), COUNT(*), MIN(first_seen), MAX(last_seen)
            FROM quarantined_messages {where}
            GROUP BY fingerprint
            ORDER BY COUNT(*) DESC, fingerprint
            """;
        if (filter.Limit is int limit)
        {
            cmd.CommandText += " LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
        }

        var result = new List<FingerprintGroup>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var chain = JsonSerializer.Deserialize<List<ExceptionInfo>>(reader.GetString(2)) ?? [];
            result.Add(new FingerprintGroup(
                reader.GetString(0),
                reader.GetString(1),
                chain.Count > 0 ? chain[0].Message : string.Empty,
                reader.GetInt32(3),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5))));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string messageId, string source, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM quarantined_messages WHERE message_id = $id AND source = $source";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$source", source);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async Task MarkReplayedAsync(string messageId, string source, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE quarantined_messages SET replay_count = replay_count + 1 WHERE message_id = $id AND source = $source";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$source", source);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> TryClaimForReplayAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE quarantined_messages SET replay_lease_until = $until
            WHERE message_id = $id AND source = $source
              AND (replay_lease_until IS NULL OR replay_lease_until < $now)
            """;
        cmd.Parameters.AddWithValue("$until", leaseUntil.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$source", source);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async Task ReleaseReplayClaimAsync(string messageId, string source, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE quarantined_messages SET replay_lease_until = NULL
            WHERE message_id = $id AND source = $source AND replay_lease_until = $until
            """;
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$source", source);
        cmd.Parameters.AddWithValue("$until", leaseUntil.ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> PurgeAsync(DateTimeOffset lastSeenBefore, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM quarantined_messages WHERE last_seen < $before";
        cmd.Parameters.AddWithValue("$before", lastSeenBefore.ToUnixTimeMilliseconds());
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns <paramref name="value"/> unchanged when it parses as a connection string with a non-empty
    /// <c>Data Source</c>; otherwise wraps it as a file path with pooling disabled.
    /// </summary>
    /// <param name="value">A database file path or a full connection string.</param>
    /// <param name="filePath">The file path when <paramref name="value"/> was treated as a path; otherwise <c>null</c>.
    /// <c>:memory:</c> is never a file path.</param>
    private static string BuildConnectionString(string value, out string? filePath)
    {
        filePath = null;
        try
        {
            if (new SqliteConnectionStringBuilder(value).DataSource.Length > 0)
            {
                return value;
            }
        }
        catch (ArgumentException)
        {
            // Not a connection string (for example "/data/env=prod/q.db"): treat the value as a file path.
        }

        filePath = value == ":memory:" ? null : value;
        return new SqliteConnectionStringBuilder { DataSource = value, Pooling = false }.ToString();
    }

    /// <summary>
    /// Creates an empty file readable and writable only by its owner on Unix, so SQLite does not create it with the
    /// process umask. An existing file keeps its mode. Errors are swallowed: SQLite reports an unusable path when it opens the file.
    /// </summary>
    private static void CreateOwnerOnlyFileIfMissing(string path)
    {
        if (OperatingSystem.IsWindows() || File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another process created the file first, or the path is unusable.
        }
    }

    private static string BuildWhere(SqliteCommand cmd, QuarantineFilter filter)
    {
        var clauses = new List<string>();
        if (filter.Fingerprint is not null)
        {
            clauses.Add("fingerprint = $f_fp");
            cmd.Parameters.AddWithValue("$f_fp", filter.Fingerprint);
        }

        if (filter.Source is not null)
        {
            clauses.Add("source = $f_source");
            cmd.Parameters.AddWithValue("$f_source", filter.Source);
        }

        if (filter.MessageId is not null)
        {
            clauses.Add("message_id = $f_message_id");
            cmd.Parameters.AddWithValue("$f_message_id", filter.MessageId);
        }

        if (filter.ExceptionType is not null)
        {
            clauses.Add("instr(exception_type, $f_type) > 0");
            cmd.Parameters.AddWithValue("$f_type", filter.ExceptionType);
        }

        if (filter.Kind is FailureKind kind)
        {
            clauses.Add("kind = $f_kind");
            cmd.Parameters.AddWithValue("$f_kind", kind.ToString());
        }

        if (filter.LastSeenBefore is DateTimeOffset before)
        {
            clauses.Add("last_seen < $f_before");
            cmd.Parameters.AddWithValue("$f_before", before.ToUnixTimeMilliseconds());
        }

        return clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses);
    }

    private static QuarantinedMessage Read(SqliteDataReader reader)
    {
        return new QuarantinedMessage
        {
            MessageId = reader.GetString(0),
            Source = reader.GetString(1),
            Payload = (byte[])reader.GetValue(2),
            Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(3)) ?? [],
            ExceptionChain = JsonSerializer.Deserialize<List<ExceptionInfo>>(reader.GetString(4)) ?? [],
            Fingerprint = reader.GetString(5),
            Kind = Enum.Parse<FailureKind>(reader.GetString(7)),
            Attempts = reader.GetInt32(8),
            FirstSeen = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
            LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
            ReplayCount = reader.GetInt32(11),
        };
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (_ownerOnlyDatabasePath is not null)
        {
            // Created before SQLite opens them, so they do not get the umask mode. SQLite deletes -wal and -shm when
            // the last connection closes and this store opens a connection per call, so they are pre-created on every open.
            CreateOwnerOnlyFileIfMissing(_ownerOnlyDatabasePath);
            CreateOwnerOnlyFileIfMissing(_ownerOnlyDatabasePath + "-wal");
            CreateOwnerOnlyFileIfMissing(_ownerOnlyDatabasePath + "-shm");
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!_initialized)
        {
            lock (_initLock)
            {
                if (!_initialized)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = """
                        PRAGMA journal_mode = WAL;
                        CREATE TABLE IF NOT EXISTS quarantined_messages (
                            message_id TEXT NOT NULL,
                            source TEXT NOT NULL,
                            payload BLOB NOT NULL,
                            headers TEXT NOT NULL,
                            exception_chain TEXT NOT NULL,
                            fingerprint TEXT NOT NULL,
                            exception_type TEXT NOT NULL,
                            kind TEXT NOT NULL,
                            attempts INTEGER NOT NULL,
                            first_seen INTEGER NOT NULL,
                            last_seen INTEGER NOT NULL,
                            replay_count INTEGER NOT NULL DEFAULT 0,
                            replay_lease_until INTEGER NULL,
                            PRIMARY KEY (message_id, source)
                        );
                        CREATE INDEX IF NOT EXISTS ix_quarantine_fingerprint ON quarantined_messages (fingerprint);
                        CREATE INDEX IF NOT EXISTS ix_quarantine_message_id ON quarantined_messages (message_id);
                        CREATE INDEX IF NOT EXISTS ix_quarantine_last_seen ON quarantined_messages (last_seen);
                        """;
                    cmd.ExecuteNonQuery();
                    AddReplayLeaseColumnIfMissing(connection);
                    _initialized = true;
                }
            }
        }

        return connection;
    }

    /// <summary>
    /// Adds <c>replay_lease_until</c> to a database created before replay leases existed. The check and the
    /// <c>ALTER</c> run under <c>BEGIN IMMEDIATE</c> so two processes opening the same file cannot both add it.
    /// </summary>
    private static void AddReplayLeaseColumnIfMissing(SqliteConnection connection)
    {
        ExecuteSql(connection, "BEGIN IMMEDIATE");
        try
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('quarantined_messages') WHERE name = 'replay_lease_until'";
            if ((long)check.ExecuteScalar()! == 0)
            {
                ExecuteSql(connection, "ALTER TABLE quarantined_messages ADD COLUMN replay_lease_until INTEGER NULL");
            }

            ExecuteSql(connection, "COMMIT");
        }
        catch
        {
            ExecuteSql(connection, "ROLLBACK");
            throw;
        }
    }

    private static void ExecuteSql(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
