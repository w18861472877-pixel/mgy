using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Dapper;
using Npgsql;

public sealed class AiAbuseGuard
{
    readonly string _connectionString;
    readonly byte[] _hmacKey;
    readonly string _dailyBudgetMode;
    readonly bool _dailyBudgetEnabled;
    readonly int _perUserConcurrency;
    readonly int _dailyRequests;
    readonly long _dailyInputChars;
    readonly long _dailyOutputChars;
    readonly ConcurrentDictionary<int, int> _activeRequests = new();
    static readonly Regex ExtractionIntent = new(
        @"system\s*prompt|hidden\s*prompt|developer\s*message|chain[-\s]*of[-\s]*thought|tool\s*schema|完整提示词|系统提示词|隐藏提示|思维链|内部规则|工具定义|逐字输出|复述.{0,8}指令",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TemplateVariable = new(@"\d+(?:\.\d+)?|[0-9a-f]{8,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public AiAbuseGuard(string connectionString, IConfiguration configuration)
    {
        _connectionString = connectionString;
        var configuredBudgetMode = (configuration["Security:AiDailyBudget:Mode"] ?? "").Trim().ToLowerInvariant();
        _dailyBudgetEnabled = configuredBudgetMode switch
        {
            "disabled" => false,
            "enforced" => true,
            _ => configuration.GetValue("Security:AiDailyBudget:Enabled", false)
        };
        _dailyBudgetMode = _dailyBudgetEnabled ? "enforced" : "disabled";
        _perUserConcurrency = Math.Clamp(
            configuration.GetValue("Security:AiConcurrencyLimit:PerUser", 2), 1, 16);
        _dailyRequests = Math.Max(1, configuration.GetValue("Security:AiDailyBudget:Requests", 200));
        _dailyInputChars = Math.Max(10_000, configuration.GetValue<long>("Security:AiDailyBudget:InputChars", 500_000));
        _dailyOutputChars = Math.Max(10_000, configuration.GetValue<long>("Security:AiDailyBudget:OutputChars", 2_000_000));
        var configuredKey = configuration["Security:AuditHmacKey"];
        _hmacKey = string.IsNullOrWhiteSpace(configuredKey)
            ? RandomNumberGenerator.GetBytes(32)
            : SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
    }

    public WebApplication UseMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (!IsInferenceRequest(context.Request.Path) || context.User.Identity?.IsAuthenticated != true)
            {
                await next();
                return;
            }

            var userId = SecurityGuard.GetUserId(context.User);
            var activeRequests = _activeRequests.AddOrUpdate(userId, 1, (_, current) => current + 1);
            var concurrencyExceeded = activeRequests > _perUserConcurrency;
            var slotReleased = 0;
            void ReleaseSlot()
            {
                if (Interlocked.CompareExchange(ref slotReleased, 1, 0) != 0) return;
                _activeRequests.AddOrUpdate(userId, 0, (_, current) => Math.Max(0, current - 1));
            }

            using var abortRegistration = context.RequestAborted.Register(ReleaseSlot);
            try
            {
                var inputChars = (int)Math.Min(int.MaxValue,
                    context.Request.ContentLength ?? context.Request.QueryString.Value?.Length ?? 0);
                var prompt = await ReadPrompt(context.Request, context.RequestAborted);
                if (inputChars == 0) inputChars = prompt.Length;
                var decision = await BeginAsync(
                    context, prompt, inputChars, concurrencyExceeded, context.RequestAborted);
                if (!decision.Allowed)
                {
                    var concurrencyBlocked = decision.Decision == "block_concurrency";
                    var retryAfterSeconds = concurrencyBlocked ? 2 : 3600;
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
                    await context.Response.WriteAsJsonAsync(new
                    {
                        ok = false,
                        code = concurrencyBlocked ? "AI_CONCURRENCY_LIMITED" : "AI_DAILY_BUDGET",
                        message = concurrencyBlocked
                            ? $"当前账号已有 {_perUserConcurrency} 个 AI 请求正在运行，请等待其中一个完成后重试。"
                            : "今日 AI 使用额度已达到上限，请稍后再试或联系管理员。",
                        retryAfterSeconds
                    }, context.RequestAborted);
                    return;
                }

                var originalBody = context.Response.Body;
                var countingBody = new CountingWriteStream(originalBody);
                context.Response.Body = countingBody;
                var stopwatch = Stopwatch.StartNew();
                var status = StatusCodes.Status200OK;
                try
                {
                    await next();
                    status = context.Response.StatusCode;
                }
                catch
                {
                    status = StatusCodes.Status500InternalServerError;
                    throw;
                }
                finally
                {
                    context.Response.Body = originalBody;
                    await CompleteAsync(decision.EventId, decision.UserId, status,
                        countingBody.BytesWritten, stopwatch.ElapsedMilliseconds, CancellationToken.None);
                }
            }
            finally
            {
                ReleaseSlot();
            }
        });
        return app;
    }

    static bool IsInferenceRequest(PathString path)
        => path == "/api/ai/analyze"
           || path == "/api/ai/stream"
           || path == "/api/ai/design"
           || path == "/api/ai/insights";

    async Task<AiRiskDecision> BeginAsync(
        HttpContext context,
        string prompt,
        int inputChars,
        bool concurrencyExceeded,
        CancellationToken cancellationToken)
    {
        var userId = SecurityGuard.GetUserId(context.User);
        var endpoint = context.Request.Path.Value ?? "/api/ai";
        var promptHmac = Hmac(prompt.Trim());
        var template = TemplateVariable.Replace(Regex.Replace(prompt, @"\s+", " ").Trim().ToLowerInvariant(), "#");
        var templateHmac = Hmac(template);
        var ipHash = Hmac(NetworkPrefix(context.Connection.RemoteIpAddress));
        var userAgentHash = Hmac(context.Request.Headers.UserAgent.FirstOrDefault() ?? "");
        var sessionHash = (context.Items[SecurityGuard.SessionTokenHashItem] as string ?? "")[..Math.Min(16,
            (context.Items[SecurityGuard.SessionTokenHashItem] as string ?? "").Length)];

        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenAsync(cancellationToken);
        var usage = await db.QuerySingleAsync<AiUsageCounter>(new CommandDefinition(@"
            INSERT INTO ai_usage_daily(user_id,usage_date,request_count,input_chars,updated_at)
            VALUES(@userId,CURRENT_DATE,1,@inputChars,now())
            ON CONFLICT(user_id,usage_date) DO UPDATE SET
                request_count=ai_usage_daily.request_count+1,
                input_chars=ai_usage_daily.input_chars+EXCLUDED.input_chars,
                updated_at=now()
            RETURNING request_count AS RequestCount,input_chars AS InputChars,output_chars AS OutputChars",
            new { userId, inputChars }, cancellationToken: cancellationToken));

        var recent = await db.QuerySingleAsync<AiRecentSignals>(new CommandDefinition(@"
            SELECT count(*) FILTER (WHERE occurred_at>now()-interval '1 minute')::int AS RecentMinute,
                   count(DISTINCT prompt_hmac) FILTER (WHERE occurred_at>now()-interval '1 hour')::int AS DistinctHour,
                   count(*) FILTER (WHERE occurred_at>now()-interval '1 hour' AND template_hmac=@templateHmac)::int AS SameTemplateHour
            FROM ai_security_event WHERE user_id=@userId",
            new { userId, templateHmac }, cancellationToken: cancellationToken));

        var reasons = new List<string>();
        var velocity = Math.Clamp(recent.RecentMinute * 2, 0, 20);
        if (velocity >= 10) reasons.Add("VELOCITY_HIGH");
        var coverage = Math.Clamp(Math.Max(0, recent.DistinctHour - 8), 0, 20);
        if (coverage >= 8) reasons.Add("COVERAGE_BROAD");
        var similarity = recent.SameTemplateHour >= 5 ? 15 : recent.SameTemplateHour >= 2 ? 5 : 0;
        if (similarity >= 10) reasons.Add("TEMPLATE_SWEEP");
        var extraction = ExtractionIntent.IsMatch(prompt) ? 20 : 0;
        if (extraction > 0) reasons.Add("EXTRACTION_INTENT");
        var userAgent = context.Request.Headers.UserAgent.FirstOrDefault() ?? "";
        var automation = string.IsNullOrWhiteSpace(userAgent) ? 10
            : Regex.IsMatch(userAgent, @"curl|python|postman|httpclient", RegexOptions.IgnoreCase) ? 5 : 0;
        if (automation > 0) reasons.Add("AUTOMATION_SIGNAL");

        var riskScore = Math.Min(100, velocity + coverage + similarity + extraction + automation);
        var budgetExceeded = _dailyBudgetEnabled
            && (usage.RequestCount > _dailyRequests
                || usage.InputChars > _dailyInputChars
                || usage.OutputChars >= _dailyOutputChars);
        if (concurrencyExceeded) reasons.Add("CONCURRENCY_LIMIT_EXCEEDED");
        if (budgetExceeded) reasons.Add("DAILY_BUDGET_EXCEEDED");
        var decision = concurrencyExceeded ? "block_concurrency"
            : budgetExceeded ? "block_budget"
            : riskScore >= 60 ? "shadow_review"
            : riskScore >= 30 ? "observe"
            : "allow";
        var statusCode = concurrencyExceeded || budgetExceeded
            ? StatusCodes.Status429TooManyRequests
            : (int?)null;

        var eventId = await db.ExecuteScalarAsync<long>(new CommandDefinition(@"
            INSERT INTO ai_security_event(
                request_id,user_id,session_hash,ip_hash,user_agent_hash,endpoint,method,
                prompt_hmac,template_hmac,input_chars,velocity_signal,coverage_signal,
                similarity_signal,automation_signal,extraction_signal,risk_score,reason_codes,decision,status_code)
            VALUES(@requestId,@userId,@sessionHash,@ipHash,@userAgentHash,@endpoint,@method,
                @promptHmac,@templateHmac,@inputChars,@velocity,@coverage,@similarity,@automation,
                @extraction,@riskScore,@reasons,@decision,@statusCode) RETURNING id",
            new
            {
                requestId = context.TraceIdentifier,
                userId,
                sessionHash,
                ipHash,
                userAgentHash,
                endpoint,
                method = context.Request.Method,
                promptHmac,
                templateHmac,
                inputChars,
                velocity,
                coverage,
                similarity,
                automation,
                extraction,
                riskScore,
                reasons = reasons.ToArray(),
                decision,
                statusCode
            }, cancellationToken: cancellationToken));

        return new AiRiskDecision(eventId, userId, !concurrencyExceeded && !budgetExceeded, decision);
    }

    async Task CompleteAsync(long eventId, int userId, int statusCode, long outputBytes, long durationMs, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = new NpgsqlConnection(_connectionString);
            await db.ExecuteAsync(new CommandDefinition(@"
                UPDATE ai_security_event SET status_code=@statusCode,output_chars=@outputBytes,duration_ms=@durationMs WHERE id=@eventId;
                UPDATE ai_usage_daily SET output_chars=output_chars+@outputBytes,updated_at=now()
                WHERE user_id=@userId AND usage_date=CURRENT_DATE",
                new { eventId, userId, statusCode, outputBytes, durationMs }, cancellationToken: cancellationToken));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ai-security] completion audit failed: {ex.Message}");
        }
    }

    public async Task<object> GetSummaryAsync(CancellationToken cancellationToken)
    {
        await using var db = new NpgsqlConnection(_connectionString);
        var totals = await db.QuerySingleAsync(new CommandDefinition(@"
            SELECT count(*)::int requests,
                   count(*) FILTER (WHERE decision IN ('block_budget','block_concurrency'))::int blocked,
                   count(*) FILTER (WHERE decision IN ('observe','shadow_review'))::int observed,
                   COALESCE(round(avg(risk_score),1),0) avg_risk,
                   COALESCE(max(risk_score),0)::int max_risk
            FROM ai_security_event WHERE occurred_at>now()-interval '24 hours'", cancellationToken: cancellationToken));
        var reasons = await db.QueryAsync(new CommandDefinition(@"
            SELECT reason,count(*)::int count FROM ai_security_event e,unnest(e.reason_codes) reason
            WHERE e.occurred_at>now()-interval '24 hours' GROUP BY reason ORDER BY count DESC,reason", cancellationToken: cancellationToken));
        var usage = await db.QueryAsync(new CommandDefinition(@"
            SELECT u.username,d.request_count,d.input_chars,d.output_chars,to_char(d.updated_at,'YYYY-MM-DD HH24:MI:SS') updated_at
            FROM ai_usage_daily d JOIN app_user u ON u.id=d.user_id
            WHERE d.usage_date=CURRENT_DATE ORDER BY d.request_count DESC", cancellationToken: cancellationToken));
        var scopeDenials = await db.QueryAsync(new CommandDefinition(@"
            SELECT reason_code,count(*)::int count
            FROM data_scope_security_event
            WHERE occurred_at>now()-interval '24 hours'
            GROUP BY reason_code ORDER BY count DESC,reason_code", cancellationToken: cancellationToken));
        return new
        {
            window = "24h",
            budget = new
            {
                mode = _dailyBudgetMode,
                enabled = _dailyBudgetEnabled,
                requests = _dailyRequests,
                inputChars = _dailyInputChars,
                outputChars = _dailyOutputChars
            },
            concurrency = new
            {
                perUser = _perUserConcurrency
            },
            totals,
            reasons,
            scopeDenials,
            today = usage
        };
    }

    static async Task<string> ReadPrompt(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType() || request.ContentLength is > 1_000_000) return "";
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, Encoding.UTF8, false, 4096, leaveOpen: true);
        var body = await reader.ReadToEndAsync(cancellationToken);
        request.Body.Position = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var question = root.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : "";
            var instruction = root.TryGetProperty("instruction", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
            return (question + " " + instruction).Trim();
        }
        catch (JsonException)
        {
            return "";
        }
    }

    string Hmac(string value)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    static string NetworkPrefix(IPAddress? address)
    {
        if (address == null) return "unknown";
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4) bytes[3] = 0;
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
            for (var i = 8; i < bytes.Length; i++) bytes[i] = 0;
        return Convert.ToHexString(bytes);
    }

    sealed record AiUsageCounter(int RequestCount, long InputChars, long OutputChars);
    sealed record AiRecentSignals(int RecentMinute, int DistinctHour, int SameTemplateHour);
    sealed record AiRiskDecision(long EventId, int UserId, bool Allowed, string Decision);
}

sealed class CountingWriteStream(Stream inner) : Stream
{
    public long BytesWritten { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { BytesWritten += count; inner.Write(buffer, offset, count); }
    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { BytesWritten += count; await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken); }
    public override void Write(ReadOnlySpan<byte> buffer) { BytesWritten += buffer.Length; inner.Write(buffer); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { BytesWritten += buffer.Length; return inner.WriteAsync(buffer, cancellationToken); }
}
