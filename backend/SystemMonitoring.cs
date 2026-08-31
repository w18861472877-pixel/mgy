using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Diagnostics;
using Npgsql;

public sealed record RequestTrace(
    DateTime Timestamp,
    string RequestId,
    string Method,
    string Path,
    int Status,
    long DurationMs,
    string User,
    string? Error);

public sealed record SlowSqlTrace(
    DateTime Timestamp,
    int Pid,
    long DurationMs,
    string User,
    string Application,
    string? WaitType,
    string? WaitEvent,
    string Query);

public sealed record ErrorTrace(
    DateTime Timestamp,
    string RequestId,
    string Source,
    string Message,
    string? Detail);

public sealed class SystemMonitor
{
    readonly ConcurrentQueue<RequestTrace> _requests = new();
    readonly ConcurrentQueue<SlowSqlTrace> _slowSql = new();
    readonly ConcurrentQueue<ErrorTrace> _errors = new();
    readonly SemaphoreSlim _fileLock = new(1, 1);
    readonly string _logDirectory;
    readonly int _maxEvents;
    long _totalRequests;
    long _totalErrors;

    public int SlowRequestMs { get; }
    public int SlowSqlMs { get; }

    public SystemMonitor(string logDirectory, int slowRequestMs = 800, int slowSqlMs = 500, int maxEvents = 2000)
    {
        _logDirectory = logDirectory;
        SlowRequestMs = Math.Max(100, slowRequestMs);
        SlowSqlMs = Math.Max(100, slowSqlMs);
        _maxEvents = Math.Clamp(maxEvents, 200, 10000);
        Directory.CreateDirectory(_logDirectory);
    }

    static string NormalizePath(string path)
        => Regex.Replace(path, @"/(?<id>\d+)(?=/|$)", "/{id}");

    static bool IsExpectedLongRunning(RequestTrace trace)
        => trace.Path.Equals("/api/ai/stream", StringComparison.OrdinalIgnoreCase)
            || trace.Path.Equals("/api/ai/design", StringComparison.OrdinalIgnoreCase);

    static void Trim<T>(ConcurrentQueue<T> queue, int max)
    {
        while (queue.Count > max) queue.TryDequeue(out _);
    }

    async Task AppendAsync(string kind, object payload)
    {
        var entry = JsonSerializer.Serialize(new { timestamp = DateTime.Now, kind, payload });
        var path = Path.Combine(_logDirectory, $"finance-api-{DateTime.Now:yyyy-MM-dd}.jsonl");
        await _fileLock.WaitAsync();
        try { await File.AppendAllTextAsync(path, entry + Environment.NewLine); }
        finally { _fileLock.Release(); }
    }

    public async Task RecordRequestAsync(RequestTrace trace)
    {
        Interlocked.Increment(ref _totalRequests);
        if (trace.Status >= 500 || !string.IsNullOrWhiteSpace(trace.Error)) Interlocked.Increment(ref _totalErrors);
        _requests.Enqueue(trace with { Path = NormalizePath(trace.Path) });
        Trim(_requests, _maxEvents);
        await AppendAsync("request", trace);
    }

    public async Task RecordSlowSqlAsync(SlowSqlTrace trace)
    {
        _slowSql.Enqueue(trace);
        Trim(_slowSql, Math.Min(_maxEvents, 500));
        await AppendAsync("slow_sql", trace);
    }

    public async Task RecordErrorAsync(ErrorTrace trace)
    {
        _errors.Enqueue(trace);
        Trim(_errors, Math.Min(_maxEvents, 500));
        await AppendAsync("error", trace);
    }

    public object Snapshot()
    {
        var requests = _requests.ToArray();
        var businessRequests = requests.Where(x => !x.Path.StartsWith("/api/monitoring", StringComparison.OrdinalIgnoreCase)).ToArray();
        var expectedLongRunningRequests = businessRequests.Where(IsExpectedLongRunning).ToArray();
        var latencyRequests = businessRequests.Where(x => !IsExpectedLongRunning(x)).ToArray();
        var durations = latencyRequests.Select(x => x.DurationMs).OrderBy(x => x).ToArray();
        long Percentile(double percentile)
        {
            if (durations.Length == 0) return 0;
            var index = Math.Clamp((int)Math.Ceiling(durations.Length * percentile) - 1, 0, durations.Length - 1);
            return durations[index];
        }

        var endpoints = latencyRequests
            .GroupBy(x => $"{x.Method} {x.Path}")
            .Select(group => new
            {
                endpoint = group.Key,
                count = group.Count(),
                errors = group.Count(x => x.Status >= 500),
                avgMs = Math.Round(group.Average(x => x.DurationMs), 1),
                maxMs = group.Max(x => x.DurationMs),
                lastStatus = group.OrderByDescending(x => x.Timestamp).First().Status,
                lastAt = group.Max(x => x.Timestamp)
            })
            .OrderByDescending(x => x.maxMs)
            .ThenByDescending(x => x.count)
            .Take(50)
            .ToList();

        return new
        {
            summary = new
            {
                totalRequests = Interlocked.Read(ref _totalRequests),
                totalErrors = Interlocked.Read(ref _totalErrors),
                windowRequests = businessRequests.Length,
                latencyRequests = latencyRequests.Length,
                expectedLongRunningRequests = expectedLongRunningRequests.Length,
                errorRate = businessRequests.Length == 0 ? 0 : (double)businessRequests.Count(x => x.Status >= 500) / businessRequests.Length,
                avgMs = latencyRequests.Length == 0 ? 0 : Math.Round(latencyRequests.Average(x => x.DurationMs), 1),
                p50Ms = Percentile(.50),
                p95Ms = Percentile(.95),
                p99Ms = Percentile(.99),
                slowRequests = latencyRequests.Count(x => x.DurationMs >= SlowRequestMs),
                slowSql = _slowSql.Count,
                slowRequestThresholdMs = SlowRequestMs,
                slowSqlThresholdMs = SlowSqlMs
            },
            endpoints,
            slowRequests = latencyRequests.Where(x => x.DurationMs >= SlowRequestMs).OrderByDescending(x => x.Timestamp).Take(50),
            longRunningRequests = expectedLongRunningRequests.OrderByDescending(x => x.Timestamp).Take(50),
            slowSql = _slowSql.ToArray().OrderByDescending(x => x.Timestamp).Take(50),
            errors = _errors.ToArray().OrderByDescending(x => x.Timestamp).Take(50),
            recentRequests = businessRequests.OrderByDescending(x => x.Timestamp).Take(100)
        };
    }
}

public sealed class SqlMonitorWorker : BackgroundService
{
    readonly string _connStr;
    readonly SystemMonitor _monitor;
    readonly ConcurrentDictionary<string, DateTime> _seen = new();
    DateTime _lastFailureLog = DateTime.MinValue;

    public SqlMonitorWorker(string connStr, SystemMonitor monitor)
    {
        _connStr = connStr;
        _monitor = monitor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = new NpgsqlConnection(_connStr);
                var active = await db.QueryAsync<ActiveSqlRow>(new CommandDefinition(@"
                    SELECT
                        pid AS Pid,
                        (EXTRACT(EPOCH FROM (clock_timestamp()-query_start))*1000)::float8 AS DurationMs,
                        COALESCE(usename,'') AS UserName,
                        COALESCE(application_name,'') AS Application,
                        wait_event_type AS WaitType,
                        wait_event AS WaitEvent,
                        LEFT(query,1000) AS Query,
                        query_start AS QueryStart
                    FROM pg_stat_activity
                    WHERE datname=current_database()
                      AND state='active'
                      AND pid<>pg_backend_pid()
                      AND query_start IS NOT NULL
                      AND clock_timestamp()-query_start >= make_interval(secs => @seconds)",
                    new { seconds = _monitor.SlowSqlMs / 1000d }, cancellationToken: stoppingToken));
                foreach (var row in active)
                {
                    var key = $"{row.Pid}:{row.QueryStart:O}";
                    if (!_seen.TryAdd(key, DateTime.UtcNow)) continue;
                    await _monitor.RecordSlowSqlAsync(new SlowSqlTrace(DateTime.Now, row.Pid, (long)row.DurationMs,
                        row.UserName, row.Application, row.WaitType, row.WaitEvent, row.Query.Trim()));
                }
                foreach (var old in _seen.Where(x => DateTime.UtcNow - x.Value > TimeSpan.FromMinutes(30)).Select(x => x.Key).ToList())
                    _seen.TryRemove(old, out _);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (DateTime.UtcNow - _lastFailureLog < TimeSpan.FromMinutes(1)) continue;
                _lastFailureLog = DateTime.UtcNow;
                await _monitor.RecordErrorAsync(new ErrorTrace(DateTime.Now, "background", "sql_monitor", ex.Message, ex.ToString()));
            }
        }
    }

    sealed record ActiveSqlRow(int Pid, double DurationMs, string UserName, string Application,
        string? WaitType, string? WaitEvent, string Query, DateTime QueryStart);
}

public static class MonitoringExtensions
{
    public static void UseSystemExceptionHandling(this WebApplication app, SystemMonitor monitor)
    {
        app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
        {
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var requestId = context.TraceIdentifier;
            if (exception != null)
                await monitor.RecordErrorAsync(new ErrorTrace(DateTime.Now, requestId, "unhandled", exception.Message, exception.ToString()));
            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/problem+json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                type = "https://httpstatuses.com/500",
                title = "服务器处理请求失败",
                status = 500,
                detail = "请稍后重试；如问题持续，请在运行监控中按请求编号查询。",
                requestId
            });
        }));
    }

    public static void UseRequestMonitoring(this WebApplication app, SystemMonitor monitor)
    {
        app.Use(async (context, next) =>
        {
            var stopwatch = Stopwatch.StartNew();
            var requestId = context.Request.Headers["X-Request-ID"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(requestId)) requestId = context.TraceIdentifier;
            context.Response.Headers["X-Request-ID"] = requestId;
            Exception? failure = null;
            try { await next(); }
            catch (Exception ex)
            {
                failure = ex;
                context.Response.StatusCode = 500;
                throw;
            }
            finally
            {
                stopwatch.Stop();
                await monitor.RecordRequestAsync(new RequestTrace(DateTime.Now, requestId,
                    context.Request.Method, context.Request.Path.Value ?? "/", context.Response.StatusCode,
                    stopwatch.ElapsedMilliseconds, context.User.Identity?.Name ?? "", failure?.Message));
            }
        });
    }

    public static void MapMonitoringEndpoints(this WebApplication app, string connStr, SystemMonitor monitor)
    {
        app.MapGet("/api/monitoring", async (HttpContext context) =>
        {
            if (!context.User.IsInRole("admin"))
                return Results.Json(new { message = "仅财务总监可查看运行监控" }, statusCode: 403);
            await using var db = new NpgsqlConnection(connStr);
            var activity = await db.QuerySingleAsync<DbActivity>(@"
                SELECT
                    COUNT(*)::int AS Connections,
                    COUNT(*) FILTER (WHERE state='active')::int AS Active,
                    COUNT(*) FILTER (WHERE state='idle in transaction')::int AS IdleInTransaction,
                    COALESCE(MAX(EXTRACT(EPOCH FROM (clock_timestamp()-query_start))*1000)
                        FILTER (WHERE state='active' AND query_start IS NOT NULL),0)::float8 AS LongestActiveMs
                FROM pg_stat_activity WHERE datname=current_database()");
            var database = await db.QuerySingleAsync<DbStats>(@"
                SELECT
                    xact_commit AS Commits,
                    xact_rollback AS Rollbacks,
                    blks_read AS BlocksRead,
                    blks_hit AS BlocksHit,
                    temp_files AS TempFiles,
                    temp_bytes AS TempBytes,
                    deadlocks AS Deadlocks
                FROM pg_stat_database WHERE datname=current_database()");
            var tables = (await db.QueryAsync<DbTableStats>(@"
                SELECT
                    relname AS TableName,
                    COALESCE(n_live_tup,0)::bigint AS LiveRows,
                    COALESCE(n_dead_tup,0)::bigint AS DeadRows,
                    COALESCE(seq_scan,0)::bigint AS SeqScans,
                    COALESCE(idx_scan,0)::bigint AS IndexScans,
                    last_analyze AS LastAnalyze,
                    last_autoanalyze AS LastAutoAnalyze
                FROM pg_stat_user_tables
                ORDER BY n_dead_tup DESC, seq_scan DESC
                LIMIT 30")).ToList();
            var cacheTotal = database.BlocksRead + database.BlocksHit;
            return Results.Ok(new
            {
                checkedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                process = new
                {
                    startedAt = Process.GetCurrentProcess().StartTime,
                    uptimeSeconds = (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds,
                    memoryMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / 1024d / 1024d, 1),
                    threads = Process.GetCurrentProcess().Threads.Count
                },
                requests = monitor.Snapshot(),
                database = new
                {
                    activity.Connections,
                    activity.Active,
                    activity.IdleInTransaction,
                    activity.LongestActiveMs,
                    database.Commits,
                    database.Rollbacks,
                    rollbackRate = database.Commits + database.Rollbacks == 0 ? 0 : (double)database.Rollbacks / (database.Commits + database.Rollbacks),
                    cacheHitRate = cacheTotal == 0 ? 0 : (double)database.BlocksHit / cacheTotal,
                    database.TempFiles,
                    database.TempBytes,
                    database.Deadlocks,
                    tables
                }
            });
        });
    }

    sealed record DbActivity(int Connections, int Active, int IdleInTransaction, double LongestActiveMs);
    sealed record DbStats(long Commits, long Rollbacks, long BlocksRead, long BlocksHit, long TempFiles, long TempBytes, long Deadlocks);
    sealed record DbTableStats(string TableName, long LiveRows, long DeadRows, long SeqScans, long IndexScans, DateTime? LastAnalyze, DateTime? LastAutoAnalyze);
}
