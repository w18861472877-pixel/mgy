using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Dapper;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

public static class SecurityGuard
{
    public const string SessionTokenHashItem = "finance.session_token_hash";
    public const string SessionCookie = "finance_session";
    public const string CsrfCookie = "finance_csrf";
    const string CsrfHashItem = "finance.csrf_hash";
    const string CookieAuthItem = "finance.cookie_auth";
    const string PasswordPrefix = "pbkdf2-sha256";
    const int PasswordIterations = 210_000;

    public static IServiceCollection AddAiAbuseProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var burst = Math.Max(1, configuration.GetValue("Security:AiRateLimit:Burst", 30));
        var perMinute = Math.Max(1, configuration.GetValue("Security:AiRateLimit:PerMinute", 30));
        var loginPermitLimit = Math.Clamp(configuration.GetValue("Security:LoginProtection:IpPermitLimit", 10), 3, 100);
        var loginWindowMinutes = Math.Clamp(configuration.GetValue("Security:LoginProtection:IpWindowMinutes", 5), 1, 60);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (context.Request.Path == "/api/auth/login" && HttpMethods.IsPost(context.Request.Method))
                {
                    var loginNetwork = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    return RateLimitPartition.GetSlidingWindowLimiter("login-ip:" + loginNetwork, _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = loginPermitLimit,
                        Window = TimeSpan.FromMinutes(loginWindowMinutes),
                        SegmentsPerWindow = Math.Min(loginWindowMinutes, 5),
                        QueueLimit = 0,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        AutoReplenishment = true
                    });
                }
                if (!context.Request.Path.StartsWithSegments("/api/ai"))
                    return RateLimitPartition.GetNoLimiter("non-ai");

                var principal = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                var network = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var key = principal == null ? "ip:" + network : "user:" + principal;
                return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = burst,
                    TokensPerPeriod = perMinute,
                    ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                    AutoReplenishment = true,
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                });
            });
            options.OnRejected = async (context, cancellationToken) =>
            {
                var isLogin = context.HttpContext.Request.Path == "/api/auth/login";
                var retryAfterSeconds = isLogin ? loginWindowMinutes * 60 : 60;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
                await context.HttpContext.Response.WriteAsJsonAsync(new
                {
                    ok = false,
                    code = isLogin ? "LOGIN_RATE_LIMITED" : "AI_RATE_LIMITED",
                    message = isLogin ? "登录尝试过于频繁，请稍后再试。" : "AI 请求过于频繁，请稍后重试。",
                    retryAfterSeconds
                }, cancellationToken);
            };
        });

        return services;
    }

    public static WebApplication UseServerSessionAuthentication(this WebApplication app, string connectionString)
    {
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity());
            var bearer = ReadBearerToken(context.Request);
            var cookie = context.Request.Cookies[SessionCookie];
            var token = bearer ?? cookie;
            var cookieAuth = bearer == null && !string.IsNullOrEmpty(cookie);

            if (!string.IsNullOrEmpty(token))
            {
                var tokenHash = HashToken(token);
                await using var db = new NpgsqlConnection(connectionString);
                var user = await db.QueryFirstOrDefaultAsync<SessionUser>(@"
                    SELECT u.id AS Id,
                           u.username AS Username,
                           COALESCE(u.display_name,u.username) AS DisplayName,
                           COALESCE(u.role,'') AS Role,
                           COALESCE(u.modules,'') AS Modules,
                           COALESCE(u.data_scope,'') AS DataScope,
                           COALESCE(s.csrf_hash,'') AS CsrfHash
                    FROM app_session s
                    JOIN app_user u ON u.id=s.user_id
                    WHERE s.token_hash=@tokenHash
                      AND s.revoked_at IS NULL
                      AND s.expires_at>now()
                      AND u.status='启用'", new { tokenHash });

                if (user != null)
                {
                    var claims = new List<Claim>
                    {
                        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
                        new(ClaimTypes.Name, user.Username),
                        new("display_name", user.DisplayName),
                        new("modules", user.Modules),
                        new("data_scope", user.DataScope)
                    };
                    if (!string.IsNullOrWhiteSpace(user.Role)) claims.Add(new Claim(ClaimTypes.Role, user.Role));
                    if (user.Role == "财务总监") claims.Add(new Claim(ClaimTypes.Role, "admin"));
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        claims, "ServerSession", ClaimTypes.Name, ClaimTypes.Role));
                    context.Items[SessionTokenHashItem] = tokenHash;
                    context.Items[CsrfHashItem] = user.CsrfHash;
                    context.Items[CookieAuthItem] = cookieAuth;
                }
                else if (cookieAuth)
                {
                    ClearSessionCookies(context.Response);
                }
            }

            if (RequiresAuthentication(context.Request) && context.User.Identity?.IsAuthenticated != true)
            {
                await Reject(context, StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "登录已失效或尚未登录，请重新登录。");
                return;
            }

            if (context.User.Identity?.IsAuthenticated == true)
            {
                var requiredModule = RequiredModule(context.Request);
                if (requiredModule != null && !HasModule(context.User, requiredModule))
                {
                    await Reject(context, StatusCodes.Status403Forbidden, "MODULE_FORBIDDEN", "当前账号没有访问此模块的权限。");
                    return;
                }

                if (context.Items[CookieAuthItem] is true && RequiresCsrf(context.Request) && !ValidCsrf(context))
                {
                    await Reject(context, StatusCodes.Status403Forbidden, "CSRF_INVALID", "安全校验失败，请刷新页面后重试。");
                    return;
                }
            }

            await next();
        });

        return app;
    }

    public static void SetSessionCookies(HttpResponse response, string sessionToken, string csrfToken, DateTime expiresAt, bool secure)
    {
        var sameSite = SameSiteMode.Strict;
        response.Cookies.Append(SessionCookie, sessionToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = sameSite,
            IsEssential = true,
            Path = "/",
            Expires = expiresAt
        });
        response.Cookies.Append(CsrfCookie, csrfToken, new CookieOptions
        {
            HttpOnly = false,
            Secure = secure,
            SameSite = sameSite,
            IsEssential = true,
            Path = "/",
            Expires = expiresAt
        });
    }

    public static void ClearSessionCookies(HttpResponse response)
    {
        response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict });
        response.Cookies.Delete(CsrfCookie, new CookieOptions { Path = "/", SameSite = SameSiteMode.Strict });
    }

    static bool RequiresAuthentication(HttpRequest request)
    {
        if (HttpMethods.IsOptions(request.Method)) return false;
        if (!request.Path.StartsWithSegments("/api")) return false;
        return request.Path != "/api/health" && request.Path != "/api/auth/login";
    }

    static bool RequiresCsrf(HttpRequest request)
        => request.Path.StartsWithSegments("/api")
           && !HttpMethods.IsGet(request.Method)
           && !HttpMethods.IsHead(request.Method)
           && !HttpMethods.IsOptions(request.Method)
           && request.Path != "/api/auth/login";

    static bool ValidCsrf(HttpContext context)
    {
        var header = context.Request.Headers["X-CSRF-Token"].FirstOrDefault();
        var cookie = context.Request.Cookies[CsrfCookie];
        var storedHash = context.Items[CsrfHashItem] as string;
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(storedHash)) return false;
        if (!FixedTimeTextEquals(header, cookie)) return false;
        return FixedTimeTextEquals(HashToken(header), storedHash);
    }

    static string? RequiredModule(HttpRequest request)
    {
        var path = request.Path;
        if (path.StartsWithSegments("/api/ai") || path.StartsWithSegments("/api/reports")) return "ai";
        if (path.StartsWithSegments("/api/llm")) return "llm";
        if (path.StartsWithSegments("/api/budget")) return "budget";
        if (path.StartsWithSegments("/api/inventory") || path == "/api/inventory2") return "inv";
        if (path.StartsWithSegments("/api/cvp")) return "cvp";
        if (path.StartsWithSegments("/api/bom")) return HttpMethods.IsGet(request.Method) ? "detailview" : "dataio";
        if (path.StartsWithSegments("/api/production")) return "prod";
        if (path.StartsWithSegments("/api/outsourcing-payment")) return "outsourcing";
        if (path.StartsWithSegments("/api/purchase-analysis")) return "outsourcing";
        if (path == "/api/detail/import" || path == "/api/detail/batch-import" || path == "/api/detail/import-template" || path == "/api/detail/clear") return "dataio";
        if (path.StartsWithSegments("/api/expense-detail"))
            return HttpMethods.IsGet(request.Method) ? "detailview" : "dataio";
        if (path.StartsWithSegments("/api/detail")) return "detailview";
        if (path.StartsWithSegments("/api/sales-cost"))
            return HttpMethods.IsPost(request.Method) ? "dataio" : "detailview";
        if (path.StartsWithSegments("/api/users") || path.StartsWithSegments("/api/auth/accounts")
            || path.StartsWithSegments("/api/data-quality") || path.StartsWithSegments("/api/monitoring")
            || path.StartsWithSegments("/api/database-backups") || path.StartsWithSegments("/api/security")) return "acct";
        if (path.StartsWithSegments("/api/overview") || path.StartsWithSegments("/api/cashflow")
            || path.StartsWithSegments("/api/sales-analysis")
            || path.StartsWithSegments("/api/sku-profitability")) return "overview";
        return null;
    }

    static bool HasModule(ClaimsPrincipal principal, string required)
    {
        if (principal.IsInRole("admin")) return true;
        var modules = principal.FindFirstValue("modules") ?? "";
        return modules == "ALL" || modules.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(required, StringComparer.OrdinalIgnoreCase);
    }

    static async Task Reject(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { ok = false, code, message });
    }

    static string? ReadBearerToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header[7..].Trim();
        return token.Length is >= 32 and <= 512 ? token : null;
    }

    static bool FixedTimeTextEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static int GetUserId(ClaimsPrincipal principal)
        => int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    public static string GetDataScope(ClaimsPrincipal principal)
        => principal.FindFirstValue("data_scope")?.Trim() ?? "";

    public static bool IsPasswordHash(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(PasswordPrefix + "$", StringComparison.Ordinal);

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, 32);
        return $"{PasswordPrefix}${PasswordIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string? stored, out bool needsUpgrade)
    {
        needsUpgrade = false;
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(stored)) return false;

        if (!IsPasswordHash(stored))
        {
            needsUpgrade = true;
            var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(password));
            var legacy = SHA256.HashData(Encoding.UTF8.GetBytes(stored));
            return CryptographicOperations.FixedTimeEquals(supplied, legacy);
        }

        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations < 100_000)
                return false;
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (iterations > 1_000_000 || salt.Length < 16 || expected.Length < 32) return false;
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            needsUpgrade = iterations < PasswordIterations;
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    public static string CreateSessionToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashToken(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    sealed record SessionUser(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string CsrfHash);
}
