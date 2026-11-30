using System.Diagnostics;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Npgsql;

public sealed record BackupOptions(
    bool Enabled,
    string DailyAt,
    int RetentionDays,
    int MaxFiles,
    string Directory,
    string ToolDirectory,
    int CommandTimeoutMinutes,
    string AdminRole = "",
    string AdminConnectionString = "",
    string RestoreTemplateDatabase = "template0");

public sealed record RestoreDrillResult(
    bool Success,
    DateTime CheckedAt,
    long DurationMs,
    int TableCount,
    long RowCount,
    string Message);

public sealed record BackupSnapshotManifest(
    int Version,
    DateTime CapturedAt,
    Dictionary<string, long> TableRowCounts);

public sealed record BackupMetadata(
    string FileName,
    DateTime CreatedAt,
    long SizeBytes,
    string Sha256,
    string SourceDatabase,
    string Reason,
    bool Success,
    string? Error,
    RestoreDrillResult? LastRestoreDrill,
    BackupSnapshotManifest? SnapshotManifest = null);

public sealed class BackupBusyException : Exception
{
    public BackupBusyException() : base("A database backup or restore drill is already running.") { }
}

public sealed class DatabaseBackupService
{
    const int MaxFailedMetadataFiles = 10;
    static readonly TimeSpan[] ScheduledRetryBackoff =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(4)
    ];

    readonly string _connectionString;
    readonly NpgsqlConnectionStringBuilder _connection;
    readonly string _host;
    readonly string _username;
    readonly string _sourceDatabase;
    readonly string? _adminConnectionString;
    readonly NpgsqlConnectionStringBuilder? _adminConnection;
    readonly BackupOptions _options;
    readonly string _backupDirectory;
    readonly SemaphoreSlim _operationLock = new(1, 1);
    readonly object _scheduleStateLock = new();
    readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    volatile string? _activeOperation;
    int _consecutiveScheduledFailures;
    DateOnly? _scheduledBackoffDate;
    DateTime? _nextScheduledRetryAt;

    public DatabaseBackupService(string connectionString, BackupOptions options, string contentRoot)
    {
        _connectionString = connectionString;
        _connection = new NpgsqlConnectionStringBuilder(connectionString);
        _host = string.IsNullOrWhiteSpace(_connection.Host) ? "localhost" : _connection.Host;
        _username = string.IsNullOrWhiteSpace(_connection.Username) ? Environment.UserName : _connection.Username;
        _sourceDatabase = string.IsNullOrWhiteSpace(_connection.Database) ? "postgres" : _connection.Database;
        _adminConnectionString = string.IsNullOrWhiteSpace(options.AdminConnectionString)
            ? null
            : options.AdminConnectionString.Trim();
        _adminConnection = _adminConnectionString == null
            ? null
            : new NpgsqlConnectionStringBuilder(_adminConnectionString);
        if (!string.IsNullOrWhiteSpace(options.AdminRole) && _adminConnection == null)
            throw new InvalidOperationException(
                "Backup:AdminConnectionString must use a dedicated login when Backup:AdminRole is configured.");
        if (_adminConnection != null
            && string.Equals(_adminConnection.Username, _connection.Username, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Backup:AdminConnectionString must not reuse the daily application database login.");
        _options = options with
        {
            RetentionDays = Math.Clamp(options.RetentionDays, 1, 3650),
            MaxFiles = Math.Clamp(options.MaxFiles, 1, 1000),
            CommandTimeoutMinutes = Math.Clamp(options.CommandTimeoutMinutes, 1, 180)
        };
        _backupDirectory = Path.GetFullPath(Path.IsPathRooted(options.Directory)
            ? options.Directory
            : Path.Combine(contentRoot, options.Directory));
        Directory.CreateDirectory(_backupDirectory);
    }

    public BackupOptions PublicOptions => _options with
    {
        Directory = _backupDirectory,
        ToolDirectory = string.IsNullOrWhiteSpace(_options.ToolDirectory) ? "PATH" : _options.ToolDirectory,
        AdminConnectionString = _adminConnection == null ? "" : "<configured>"
    };

    public async Task<object> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var backups = await ListAsync(cancellationToken);
        var latest = backups.FirstOrDefault(x => x.Success);
        var latestDrill = backups
            .Where(x => x.LastRestoreDrill != null)
            .OrderByDescending(x => x.LastRestoreDrill!.CheckedAt)
            .Select(x => new { x.FileName, Result = x.LastRestoreDrill })
            .FirstOrDefault();
        var totalBytes = backups.Where(x => x.Success).Sum(x => x.SizeBytes);
        var (consecutiveScheduledFailures, nextScheduledRetryAt) = GetScheduledBackoffSnapshot();
        return new
        {
            checkedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            enabled = _options.Enabled,
            schedule = _options.DailyAt,
            nextRunAt = GetNextRunAt(),
            nextScheduledRetryAt,
            consecutiveScheduledFailures,
            retentionDays = _options.RetentionDays,
            maxFiles = _options.MaxFiles,
            directory = _backupDirectory,
            activeOperation = _activeOperation,
            busy = _operationLock.CurrentCount == 0,
            totalBytes,
            successfulBackups = backups.Count(x => x.Success),
            latestBackup = latest,
            latestRestoreDrill = latestDrill,
            tools = new
            {
                pgDump = ResolveTool("pg_dump"),
                pgRestore = ResolveTool("pg_restore")
            },
            backups
        };
    }

    public async Task<IReadOnlyList<BackupMetadata>> ListAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<BackupMetadata>();
        foreach (var path in Directory.EnumerateFiles(_backupDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var metadata = JsonSerializer.Deserialize<BackupMetadata>(await File.ReadAllTextAsync(path, cancellationToken), _json);
                if (metadata != null)
                {
                    if (metadata.Success)
                    {
                        try
                        {
                            var backup = new FileInfo(SafeBackupPath(metadata.FileName));
                            if (!backup.Exists)
                                metadata = metadata with { Success = false, Error = "备份元数据存在，但实际备份文件已丢失。" };
                            else if (backup.Length != metadata.SizeBytes)
                                metadata = metadata with { Success = false, Error = "实际备份文件大小与元数据不一致，备份可能不完整。" };
                        }
                        catch (ArgumentException ex)
                        {
                            metadata = metadata with { Success = false, Error = ex.Message };
                        }
                    }
                    result.Add(metadata);
                }
            }
            catch (JsonException) { }
        }
        return result.OrderByDescending(x => x.CreatedAt).ToList();
    }

    public async Task<BackupMetadata> CreateBackupAsync(string reason, CancellationToken cancellationToken = default)
    {
        if (!await _operationLock.WaitAsync(0, cancellationToken)) throw new BackupBusyException();
        _activeOperation = reason == "scheduled" ? "scheduled-backup" : "manual-backup";
        var createdAt = DateTime.Now;
        var fileName = $"finance_{createdAt:yyyyMMdd_HHmmss_fff}.dump";
        var backupPath = SafeBackupPath(fileName);
        var metadataPath = backupPath + ".json";
        try
        {
            await using var snapshotConnection = new NpgsqlConnection(_connectionString);
            await snapshotConnection.OpenAsync(cancellationToken);
            await using var snapshotTransaction = await snapshotConnection.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, cancellationToken);
            await snapshotConnection.ExecuteAsync(new CommandDefinition(
                "SET TRANSACTION READ ONLY",
                transaction: snapshotTransaction,
                cancellationToken: cancellationToken));
            var snapshotId = await snapshotConnection.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT pg_export_snapshot()",
                transaction: snapshotTransaction,
                cancellationToken: cancellationToken));
            if (string.IsNullOrWhiteSpace(snapshotId))
                throw new InvalidOperationException("PostgreSQL did not export a backup snapshot.");
            var snapshotCapturedAt = DateTime.Now;
            var snapshotCounts = await ReadTableCountsAsync(
                snapshotConnection, snapshotTransaction, cancellationToken);

            var arguments = new[]
            {
                "-h", _host,
                "-p", _connection.Port.ToString(),
                "-U", _username,
                "-d", _sourceDatabase,
                "-Fc", "-Z", "6", "--no-owner", "--no-acl",
                "--snapshot", snapshotId,
                "-f", backupPath
            };
                await RunToolAsync("pg_dump", arguments, cancellationToken, _connection);
            await snapshotTransaction.CommitAsync(cancellationToken);
            var info = new FileInfo(backupPath);
            if (!info.Exists || info.Length == 0) throw new InvalidOperationException("pg_dump did not create a valid backup file.");
            var snapshotManifest = new BackupSnapshotManifest(
                1,
                snapshotCapturedAt,
                new Dictionary<string, long>(snapshotCounts, StringComparer.Ordinal));
            var metadata = new BackupMetadata(fileName, createdAt, info.Length,
                await ComputeSha256Async(backupPath, cancellationToken), _sourceDatabase, reason, true, null, null,
                snapshotManifest);
            await WriteMetadataAsync(metadataPath, metadata, cancellationToken);
            ResetScheduledBackoff();
            await ApplyRetentionAsync(fileName, cancellationToken);
            return metadata;
        }
        catch (Exception ex)
        {
            TryDelete(backupPath);
            var failed = new BackupMetadata(fileName, createdAt, 0, "", _sourceDatabase, reason, false, ex.Message, null);
            await WriteMetadataAsync(metadataPath, failed, CancellationToken.None);
            if (string.Equals(reason, "scheduled", StringComparison.OrdinalIgnoreCase))
                RecordScheduledFailure(createdAt);
            try { await PruneFailedMetadataAsync(fileName, CancellationToken.None); } catch { }
            throw;
        }
        finally
        {
            _activeOperation = null;
            _operationLock.Release();
        }
    }

    public async Task<RestoreDrillResult> RunRestoreDrillAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (!await _operationLock.WaitAsync(0, cancellationToken)) throw new BackupBusyException();
        _activeOperation = "restore-drill";
        var started = Stopwatch.StartNew();
        var backupPath = SafeBackupPath(fileName);
        var metadataPath = backupPath + ".json";
        BackupMetadata? metadata = null;
        string? drillDatabase = null;
        try
        {
            if (!File.Exists(backupPath)) throw new FileNotFoundException("Backup file was not found.", fileName);
            if (File.Exists(metadataPath))
                metadata = JsonSerializer.Deserialize<BackupMetadata>(await File.ReadAllTextAsync(metadataPath, cancellationToken), _json);
            if (metadata is not { Success: true }) throw new InvalidOperationException("Only a successful backup can be used for a restore drill.");
            var actualHash = await ComputeSha256Async(backupPath, cancellationToken);
            if (!actualHash.Equals(metadata.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Backup checksum validation failed; the file may be damaged.");

            drillDatabase = $"finance_restore_drill_{Guid.NewGuid():N}";
                await using (var admin = OpenAdminConnection())
            {
                await admin.OpenAsync(cancellationToken);
                await AssumeBackupAdminRoleAsync(admin, cancellationToken);
                var restoreTemplate = string.IsNullOrWhiteSpace(_options.RestoreTemplateDatabase)
                    ? "template0"
                    : _options.RestoreTemplateDatabase.Trim();
                var ownerClause = string.IsNullOrWhiteSpace(_options.AdminRole)
                    ? ""
                    : $" OWNER {QuoteIdentifier(_options.AdminRole.Trim())}";
                await admin.ExecuteAsync(new CommandDefinition(
                    $"CREATE DATABASE {QuoteIdentifier(drillDatabase)} TEMPLATE {QuoteIdentifier(restoreTemplate)}{ownerClause}",
                    cancellationToken: cancellationToken));
            }
            if (!string.IsNullOrWhiteSpace(_options.AdminRole))
            {
                var builder = BuildAdminConnection(drillDatabase);
                await using var drillAdmin = new NpgsqlConnection(builder.ConnectionString);
                await drillAdmin.OpenAsync(cancellationToken);
                await AssumeBackupAdminRoleAsync(drillAdmin, cancellationToken);
                await drillAdmin.ExecuteAsync(new CommandDefinition(
                    $"GRANT USAGE, CREATE ON SCHEMA public TO {QuoteIdentifier(_options.AdminRole.Trim())}",
                    cancellationToken: cancellationToken));
            }

            var restoreConnection = BuildAdminConnection(drillDatabase);
            var restoreUsername = string.IsNullOrWhiteSpace(restoreConnection.Username)
                ? throw new InvalidOperationException(
                    "The dedicated backup administration connection has no username.")
                : restoreConnection.Username;
            var restoreArguments = new List<string>
            {
                "-h", string.IsNullOrWhiteSpace(restoreConnection.Host) ? "localhost" : restoreConnection.Host,
                "-p", restoreConnection.Port.ToString(),
                "-U", restoreUsername,
                "-d", drillDatabase,
                "--exit-on-error", "--single-transaction", "--no-owner", "--no-acl",
                backupPath
            };
            if (!string.IsNullOrWhiteSpace(_options.AdminRole))
            {
                restoreArguments.Insert(8, "--role");
                restoreArguments.Insert(9, _options.AdminRole);
            }
            await RunToolAsync("pg_restore", restoreArguments, cancellationToken, restoreConnection);

            var restoredCounts = await ReadTableCountsAsync(drillDatabase, cancellationToken);
            string successMessage;
            if (metadata.SnapshotManifest is { } manifest)
            {
                if (manifest.Version != 1 || manifest.TableRowCounts == null)
                    throw new InvalidOperationException("Backup snapshot manifest is invalid or uses an unsupported version.");
                var expectedCounts = manifest.TableRowCounts;
                var mismatch = expectedCounts
                    .Where(item => !restoredCounts.TryGetValue(item.Key, out var count) || count != item.Value)
                    .Select(item => item.Key)
                    .Concat(restoredCounts.Keys.Where(key => !expectedCounts.ContainsKey(key)))
                    .Distinct(StringComparer.Ordinal)
                    .Take(10)
                    .ToList();
                if (mismatch.Count > 0)
                    throw new InvalidOperationException($"Restore data comparison failed for backup snapshot tables: {string.Join(", ", mismatch)}");
                successMessage = $"Checksum, schema and row counts match the backup snapshot captured at {manifest.CapturedAt:yyyy-MM-dd HH:mm:ss}.";
            }
            else
            {
                successMessage = "Checksum and restore completed successfully. This legacy backup has no snapshot manifest, so historical row-count equivalence could not be verified.";
            }

            started.Stop();
            var result = new RestoreDrillResult(true, DateTime.Now, started.ElapsedMilliseconds,
                restoredCounts.Count, restoredCounts.Values.Sum(), successMessage);
            await WriteMetadataAsync(metadataPath, metadata with { LastRestoreDrill = result }, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            started.Stop();
            var failed = new RestoreDrillResult(false, DateTime.Now, started.ElapsedMilliseconds, 0, 0, ex.Message);
            if (metadata != null)
                await WriteMetadataAsync(metadataPath, metadata with { LastRestoreDrill = failed }, CancellationToken.None);
            throw;
        }
        finally
        {
            if (drillDatabase != null) await DropDrillDatabaseAsync(drillDatabase);
            _activeOperation = null;
            _operationLock.Release();
        }
    }

    public async Task<bool> IsScheduledBackupDueAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled) return false;
        if (!TimeOnly.TryParse(_options.DailyAt, out var schedule)) schedule = new TimeOnly(2, 0);
        var now = DateTime.Now;
        if (TimeOnly.FromDateTime(now) < schedule) return false;

        var today = DateOnly.FromDateTime(now);
        lock (_scheduleStateLock)
        {
            if (_scheduledBackoffDate.HasValue && _scheduledBackoffDate.Value != today)
            {
                _consecutiveScheduledFailures = 0;
                _scheduledBackoffDate = null;
                _nextScheduledRetryAt = null;
            }
            if (_nextScheduledRetryAt is { } retryAt && now < retryAt)
                return false;
        }

        var backups = await ListAsync(cancellationToken);
        if (backups.Any(x => x.Success && x.CreatedAt.Date == now.Date))
        {
            ResetScheduledBackoff();
            return false;
        }

        // Cross-restart guard: if a scheduled backup already failed moments ago, wait at least one backoff window.
        var latestFailedScheduled = backups.FirstOrDefault(x =>
            !x.Success
            && x.CreatedAt.Date == now.Date
            && string.Equals(x.Reason, "scheduled", StringComparison.OrdinalIgnoreCase));
        if (latestFailedScheduled != null)
        {
            var earliestRetry = latestFailedScheduled.CreatedAt.Add(ScheduledRetryBackoff[0]);
            if (now < earliestRetry)
            {
                lock (_scheduleStateLock)
                {
                    if (_nextScheduledRetryAt == null || _nextScheduledRetryAt < earliestRetry)
                    {
                        _scheduledBackoffDate = today;
                        _nextScheduledRetryAt = earliestRetry;
                        if (_consecutiveScheduledFailures == 0) _consecutiveScheduledFailures = 1;
                    }
                }
                return false;
            }
        }

        return true;
    }

    public async Task CleanupFailedMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (!await _operationLock.WaitAsync(0, cancellationToken)) return;
        try
        {
            await PruneFailedMetadataAsync(null, cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    void RecordScheduledFailure(DateTime failedAt)
    {
        var today = DateOnly.FromDateTime(failedAt);
        lock (_scheduleStateLock)
        {
            if (_scheduledBackoffDate != today)
            {
                _scheduledBackoffDate = today;
                _consecutiveScheduledFailures = 0;
            }
            _consecutiveScheduledFailures++;
            var delay = ScheduledRetryBackoff[Math.Min(_consecutiveScheduledFailures - 1, ScheduledRetryBackoff.Length - 1)];
            _nextScheduledRetryAt = failedAt.Add(delay);
        }
    }

    void ResetScheduledBackoff()
    {
        lock (_scheduleStateLock)
        {
            _consecutiveScheduledFailures = 0;
            _scheduledBackoffDate = null;
            _nextScheduledRetryAt = null;
        }
    }

    (int ConsecutiveFailures, DateTime? NextRetryAt) GetScheduledBackoffSnapshot()
    {
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        lock (_scheduleStateLock)
        {
            if (_scheduledBackoffDate != today) return (0, null);
            var nextRetry = _nextScheduledRetryAt is { } retryAt && retryAt > now ? retryAt : (DateTime?)null;
            return (_consecutiveScheduledFailures, nextRetry);
        }
    }

    DateTime? GetNextRunAt()
    {
        if (!_options.Enabled) return null;
        if (!TimeOnly.TryParse(_options.DailyAt, out var time)) time = new TimeOnly(2, 0);
        var next = DateTime.Today.Add(time.ToTimeSpan());
        return next > DateTime.Now ? next : next.AddDays(1);
    }

    async Task<Dictionary<string, long>> ReadTableCountsAsync(string database, CancellationToken cancellationToken)
    {
        var builder = BuildAdminConnection(database);
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await AssumeBackupAdminRoleAsync(connection, cancellationToken);
        return await ReadTableCountsAsync(connection, null, cancellationToken);
    }

    static async Task<Dictionary<string, long>> ReadTableCountsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var tables = await connection.QueryAsync<(string SchemaName, string TableName)>(new CommandDefinition(@"
            SELECT schemaname AS SchemaName, tablename AS TableName
            FROM pg_tables
            WHERE schemaname NOT IN ('pg_catalog','information_schema')
            ORDER BY schemaname, tablename",
            transaction: transaction,
            cancellationToken: cancellationToken));
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            var count = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {QuoteIdentifier(table.SchemaName)}.{QuoteIdentifier(table.TableName)}",
                transaction: transaction,
                cancellationToken: cancellationToken));
            counts[$"{table.SchemaName}.{table.TableName}"] = count;
        }
        return counts;
    }

    async Task AssumeBackupAdminRoleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.AdminRole)) return;
        var role = _options.AdminRole.Trim();
        var state = await connection.QuerySingleOrDefaultAsync<BackupAdminRoleState>(new CommandDefinition(@"
            SELECT rolcanlogin AS ""CanLogin"",
                   rolsuper AS ""IsSuperuser"",
                   rolcreatedb AS ""CanCreateDatabase"",
                   rolcreaterole AS ""CanCreateRole"",
                   rolinherit AS ""InheritsPrivileges"",
                   rolreplication AS ""CanReplicate"",
                   rolbypassrls AS ""BypassesRowSecurity"",
                   pg_has_role(current_user, rolname, 'MEMBER') AS ""CanAssume""
            FROM pg_roles
            WHERE rolname = @role",
            new { role },
            cancellationToken: cancellationToken));
        if (state == null
            || state.CanLogin
            || state.IsSuperuser
            || !state.CanCreateDatabase
            || state.CanCreateRole
            || state.InheritsPrivileges
            || state.CanReplicate
            || state.BypassesRowSecurity
            || !state.CanAssume)
            throw new InvalidOperationException(
                $"Backup administration role {role} is missing, unsafe, or cannot be assumed by the application account.");
        await connection.ExecuteAsync(new CommandDefinition(
            $"SET ROLE {QuoteIdentifier(role)}",
            cancellationToken: cancellationToken));
    }

    async Task DropDrillDatabaseAsync(string database)
    {
        try
        {
            await using var admin = OpenAdminConnection();
            await admin.OpenAsync();
            await AssumeBackupAdminRoleAsync(admin, CancellationToken.None);
            await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {QuoteIdentifier(database)} WITH (FORCE)");
        }
        catch { }
    }

    async Task RunToolAsync(
        string tool,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        NpgsqlConnectionStringBuilder connection)
    {
        var start = new ProcessStartInfo
        {
            FileName = ResolveTool(tool),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(connection.Password)) start.Environment["PGPASSWORD"] = connection.Password;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Unable to start {tool}.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(_options.CommandTimeoutMinutes));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch
        {
            try { process.Kill(true); } catch { }
            throw;
        }
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{tool} exited with code {process.ExitCode}: {LimitMessage(error.Length > 0 ? error : output)}");
    }

    string ResolveTool(string name)
    {
        var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return string.IsNullOrWhiteSpace(_options.ToolDirectory)
            ? executable
            : Path.Combine(_options.ToolDirectory, executable);
    }

    NpgsqlConnection OpenAdminConnection()
        => new(_adminConnectionString
            ?? throw new InvalidOperationException(
                "A dedicated backup administration connection is not configured."));

    NpgsqlConnectionStringBuilder BuildAdminConnection(string database)
    {
        if (_adminConnectionString == null)
            throw new InvalidOperationException(
                "A dedicated backup administration connection is not configured.");
        return new NpgsqlConnectionStringBuilder(_adminConnectionString) { Database = database };
    }

    string SafeBackupPath(string fileName)
    {
        if (!fileName.EndsWith(".dump", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(fileName) != fileName)
            throw new ArgumentException("Invalid backup file name.", nameof(fileName));
        var path = Path.GetFullPath(Path.Combine(_backupDirectory, fileName));
        if (!path.StartsWith(_backupDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Backup path is outside the configured directory.", nameof(fileName));
        return path;
    }

    async Task ApplyRetentionAsync(string currentFile, CancellationToken cancellationToken)
    {
        var backups = (await ListAsync(cancellationToken)).Where(x => x.Success).OrderByDescending(x => x.CreatedAt).ToList();
        var cutoff = DateTime.Now.AddDays(-_options.RetentionDays);
        foreach (var backup in backups.Where((item, index) => item.CreatedAt < cutoff || index >= _options.MaxFiles))
        {
            if (backup.FileName.Equals(currentFile, StringComparison.OrdinalIgnoreCase)) continue;
            TryDelete(SafeBackupPath(backup.FileName));
            TryDelete(SafeBackupPath(backup.FileName) + ".json");
        }
        await PruneFailedMetadataAsync(null, cancellationToken);
    }

    async Task PruneFailedMetadataAsync(string? keepFileName, CancellationToken cancellationToken)
    {
        var failedEntries = new List<(string MetadataPath, BackupMetadata Metadata)>();
        foreach (var path in Directory.EnumerateFiles(_backupDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var metadata = JsonSerializer.Deserialize<BackupMetadata>(await File.ReadAllTextAsync(path, cancellationToken), _json);
                if (metadata is { Success: false })
                    failedEntries.Add((path, metadata));
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        if (failedEntries.Count > 0)
        {
            var ordered = failedEntries
                .OrderByDescending(x => keepFileName != null && x.Metadata.FileName.Equals(keepFileName, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Metadata.CreatedAt)
                .ToList();

            var cutoff = DateTime.Now.AddDays(-_options.RetentionDays);
            var seenScheduledDailyErrors = new HashSet<(DateTime Date, string Error)>();
            var keptCount = 0;

            foreach (var (metadataPath, metadata) in ordered)
            {
                var isKeepTarget = keepFileName != null
                    && metadata.FileName.Equals(keepFileName, StringComparison.OrdinalIgnoreCase);

                var isDuplicateScheduledDailyError = false;
                if (string.Equals(metadata.Reason, "scheduled", StringComparison.OrdinalIgnoreCase))
                {
                    var key = (metadata.CreatedAt.Date, (metadata.Error ?? "").Trim());
                    if (!seenScheduledDailyErrors.Add(key))
                        isDuplicateScheduledDailyError = true;
                }

                var shouldDelete = !isKeepTarget && (
                    isDuplicateScheduledDailyError
                    || metadata.CreatedAt < cutoff
                    || keptCount >= MaxFailedMetadataFiles);

                if (shouldDelete)
                {
                    TryDelete(metadataPath);
                    TryDeleteEmptyDump(metadata.FileName);
                }
                else
                {
                    keptCount++;
                }
            }
        }

        var staleTmpCutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var tmpPath in Directory.EnumerateFiles(_backupDirectory, "*.tmp", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(tmpPath) < staleTmpCutoff)
                    TryDelete(tmpPath);
            }
            catch { }
        }
    }

    void TryDeleteEmptyDump(string fileName)
    {
        try
        {
            var path = SafeBackupPath(fileName);
            var info = new FileInfo(path);
            if (info.Exists && info.Length == 0)
                info.Delete();
        }
        catch { }
    }

    async Task WriteMetadataAsync(string path, BackupMetadata metadata, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(metadata, _json), cancellationToken);
        File.Move(temporary, path, true);
    }

    static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
    static string LimitMessage(string value) => value.Length <= 2000 ? value.Trim() : value[..2000].Trim();
    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    sealed record BackupAdminRoleState(
        bool CanLogin,
        bool IsSuperuser,
        bool CanCreateDatabase,
        bool CanCreateRole,
        bool InheritsPrivileges,
        bool CanReplicate,
        bool BypassesRowSecurity,
        bool CanAssume);
}

public sealed class DatabaseBackupWorker : BackgroundService
{
    readonly DatabaseBackupService _backup;
    readonly SystemMonitor _monitor;

    public DatabaseBackupWorker(DatabaseBackupService backup, SystemMonitor monitor)
    {
        _backup = backup;
        _monitor = monitor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        try { await _backup.CleanupFailedMetadataAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch { }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                if (await _backup.IsScheduledBackupDueAsync(stoppingToken))
                    await _backup.CreateBackupAsync("scheduled", stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (BackupBusyException) { }
            catch (Exception ex)
            {
                await _monitor.RecordErrorAsync(new ErrorTrace(DateTime.Now, "background", "database_backup", ex.Message, ex.ToString()));
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

public static class DatabaseBackupEndpoints
{
    public static void MapDatabaseBackupEndpoints(this WebApplication app, DatabaseBackupService backup)
    {
        static IResult Forbidden() => Results.Json(new { message = "Only finance administrators can manage database backups." }, statusCode: 403);

        app.MapGet("/api/database-backups", async (HttpContext context, CancellationToken cancellationToken) =>
            !context.User.IsInRole("admin") ? Forbidden() : Results.Ok(await backup.GetStatusAsync(cancellationToken)));

        app.MapPost("/api/database-backups", async (HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!context.User.IsInRole("admin")) return Forbidden();
            try { return Results.Ok(await backup.CreateBackupAsync("manual", cancellationToken)); }
            catch (BackupBusyException ex) { return Results.Json(new { message = ex.Message }, statusCode: 409); }
        });

        app.MapPost("/api/database-backups/{fileName}/restore-drill", async (string fileName, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!context.User.IsInRole("admin")) return Forbidden();
            try { return Results.Ok(await backup.RunRestoreDrillAsync(fileName, cancellationToken)); }
            catch (BackupBusyException ex) { return Results.Json(new { message = ex.Message }, statusCode: 409); }
            catch (FileNotFoundException ex) { return Results.NotFound(new { message = ex.Message }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
        });
    }
}
