using System.Security.Claims;
using Dapper;
using Npgsql;

public enum DataScopeKind
{
    All,
    SummaryOnly,
    Company,
    Site,
    Unknown
}

public sealed record DataScopePolicy(DataScopeKind Kind, string Label, string? Value = null)
{
    public bool IsRestricted => Kind != DataScopeKind.All;
}

public sealed class DataScopeGuard
{
    public const string PolicyItem = "finance.data_scope_policy";
    readonly string _connectionString;
    readonly HashSet<string> _all;
    readonly HashSet<string> _summaryOnly;
    readonly Dictionary<string, string> _companies;
    readonly Dictionary<string, string> _sites;

    public DataScopeGuard(string connectionString, IConfiguration configuration)
    {
        _connectionString = connectionString;
        _all = ReadSet(configuration, "Security:DataScopes:All", ["全部厂区 / 全部事业部"]);
        _summaryOnly = ReadSet(configuration, "Security:DataScopes:SummaryOnly", ["仅查看汇总"]);
        _companies = configuration.GetSection("Security:DataScopes:Company").Get<Dictionary<string, string>>()
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["机加生产部"] = "机加生产部" };
        _sites = configuration.GetSection("Security:DataScopes:Site").Get<Dictionary<string, string>>()
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["丹阳厂区"] = "丹阳" };
    }

    public WebApplication UseMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true || !context.Request.Path.StartsWithSegments("/api"))
            {
                await next();
                return;
            }

            var policy = Resolve(context.User);
            context.Items[PolicyItem] = policy;
            if (context.User.IsInRole("admin") || policy.Kind == DataScopeKind.All)
            {
                await next();
                return;
            }

            var path = context.Request.Path;
            if (path.StartsWithSegments("/api/auth") || path.StartsWithSegments("/api/reports"))
            {
                await next();
                return;
            }

            if (path.StartsWithSegments("/api/bom"))
            {
                await Deny(context, policy, "DATA_SCOPE_UNSUPPORTED", "BOM 基础数据没有可验证的厂区或公司维度，请使用全部数据范围账号。", "BOM_DIMENSION_MISSING");
                return;
            }
            if (policy.Kind == DataScopeKind.Unknown)
            {
                await Deny(context, policy, "DATA_SCOPE_UNKNOWN", "当前账号的数据范围未配置，已拒绝访问。请联系管理员。", "UNKNOWN_SCOPE");
                return;
            }

            if (policy.Kind == DataScopeKind.SummaryOnly)
            {
                if (path.StartsWithSegments("/api/detail")
                    || path.StartsWithSegments("/api/expense-detail")
                    || path.StartsWithSegments("/api/overview/drilldown")
                    || path.StartsWithSegments("/api/cashflow")
                    || path.StartsWithSegments("/api/sales-analysis")
                    || path.StartsWithSegments("/api/purchase-analysis")
                    || path.StartsWithSegments("/api/sku-profitability")
                    || path.StartsWithSegments("/api/sales-cost")
                    || path.StartsWithSegments("/api/ai"))
                {
                    await Deny(context, policy, "DATA_SCOPE_DETAIL_FORBIDDEN", "当前账号仅可查看汇总数据。", "SUMMARY_ONLY");
                    return;
                }
                await next();
                return;
            }

            if (policy.Kind == DataScopeKind.Company)
            {
                if (path == "/api/overview/companies")
                {
                    await context.Response.WriteAsJsonAsync(new[] { policy.Value! });
                    return;
                }

                if (path.StartsWithSegments("/api/ai"))
                {
                    await next();
                    return;
                }

                if (IsCompanyScopedEndpoint(path))
                {
                    var requested = context.Request.Query["company"].FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(requested)
                        && !requested.Equals("all", StringComparison.OrdinalIgnoreCase)
                        && !requested.Equals(policy.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        await Deny(context, policy, "DATA_SCOPE_FORBIDDEN", "请求的公司超出当前账号的数据范围。", "COMPANY_MISMATCH");
                        return;
                    }
                    ReplaceQueryValue(context.Request, "company", policy.Value!);
                    await next();
                    return;
                }

                if (path.StartsWithSegments("/api/detail")
                    || path.StartsWithSegments("/api/expense-detail")
                    || path.StartsWithSegments("/api/inventory")
                    || path == "/api/inventory2"
                    || path.StartsWithSegments("/api/production")
                    || path.StartsWithSegments("/api/outsourcing-payment")
                    || path.StartsWithSegments("/api/purchase-analysis")
                    || path == "/api/budget"
                    || IsLegacyBudgetStatusEndpoint(path))
                {
                    await Deny(context, policy, "DATA_SCOPE_UNSUPPORTED", "该数据源没有可验证的公司维度，已拒绝跨范围访问。", "COMPANY_DIMENSION_MISSING");
                    return;
                }

                await next();
                return;
            }

            if (policy.Kind == DataScopeKind.Site)
            {
                if (path.StartsWithSegments("/api/ai"))
                {
                    await next();
                    return;
                }

                if (path.StartsWithSegments("/api/outsourcing-payment")
                    || path.StartsWithSegments("/api/purchase-analysis"))
                {
                    await next();
                    return;
                }

                if (path == "/api/overview/periods")
                {
                    await next();
                    return;
                }

                await Deny(context, policy, "DATA_SCOPE_UNSUPPORTED", "该接口无法按当前厂区可靠隔离，已拒绝访问。", "SITE_DIMENSION_MISSING");
                return;
            }

            await next();
        });
        return app;
    }

    public DataScopePolicy Resolve(ClaimsPrincipal principal)
    {
        var label = principal.FindFirstValue("data_scope")?.Trim() ?? "";
        if (principal.IsInRole("admin") || _all.Contains(label)) return new(DataScopeKind.All, label);
        if (_summaryOnly.Contains(label)) return new(DataScopeKind.SummaryOnly, label);
        if (_companies.TryGetValue(label, out var company)) return new(DataScopeKind.Company, label, company);
        if (_sites.TryGetValue(label, out var sitePrefix)) return new(DataScopeKind.Site, label, sitePrefix);
        return new(DataScopeKind.Unknown, label);
    }

    public static DataScopePolicy Current(HttpContext context)
        => context.Items[PolicyItem] as DataScopePolicy
           ?? new DataScopePolicy(DataScopeKind.Unknown, context.User.FindFirstValue("data_scope") ?? "");

    static bool IsCompanyScopedEndpoint(PathString path)
        => path == "/api/overview"
           || path.StartsWithSegments("/api/overview/drilldown")
           || path == "/api/cashflow"
           || path == "/api/cvp"
           || path.StartsWithSegments("/api/sales-analysis")
           || path.StartsWithSegments("/api/sku-profitability")
           || path.StartsWithSegments("/api/sales-cost");

    static bool IsLegacyBudgetStatusEndpoint(PathString path)
    {
        var parts = (path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 4
               && parts[0] == "api"
               && parts[1] == "budget"
               && int.TryParse(parts[2], out _)
               && parts[3] == "status";
    }

    static void ReplaceQueryValue(HttpRequest request, string key, string value)
    {
        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var item in request.Query)
        {
            if (item.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var existing in item.Value)
                pairs.Add(new KeyValuePair<string, string?>(item.Key, existing));
        }
        pairs.Add(new KeyValuePair<string, string?>(key, value));
        request.QueryString = QueryString.Create(pairs);
    }

    async Task Deny(HttpContext context, DataScopePolicy policy, string code, string message, string reason)
    {
        try
        {
            await using var db = new NpgsqlConnection(_connectionString);
            await db.ExecuteAsync(@"
                INSERT INTO data_scope_security_event(user_id,data_scope,endpoint,method,reason_code)
                VALUES(@userId,@scope,@endpoint,@method,@reason)", new
            {
                userId = SecurityGuard.GetUserId(context.User),
                scope = policy.Label,
                endpoint = context.Request.Path.Value ?? "",
                method = context.Request.Method,
                reason
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[data-scope] audit failed: {ex.Message}");
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { ok = false, code, message, dataScope = policy.Label });
    }

    static HashSet<string> ReadSet(IConfiguration configuration, string path, string[] fallback)
        => new(configuration.GetSection(path).Get<string[]>() ?? fallback, StringComparer.OrdinalIgnoreCase);
}
