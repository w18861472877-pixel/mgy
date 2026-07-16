using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OpenAI;

// 共享状态：连接串、加载的配置、LLM 配置缓存、表释义
public class AppState
{
    public string ConnStr { get; set; } = "";
    public string SkillDir { get; set; } = "";
    public string SkillText { get; set; } = "";
    public PnlSpec? Pnl { get; set; }
    public Dictionary<string, string> TableCn { get; set; } = new();
    public Dictionary<string, string> TableDocs { get; set; } = new();
    public JsonObject? ImportRules { get; set; }
    public LlmCfg Llm { get; set; } = new("", "", "", 0.2, null, "auto");
    public LlmCfg? LlmAnalyst { get; set; }
    public LlmCfg? LlmDesigner { get; set; }
    public HttpClient HttpRaw { get; set; } = new() { Timeout = Timeout.InfiniteTimeSpan };

    // SK Kernel 缓存
    ConcurrentDictionary<int, Func<Kernel>> _kbCache = new();

    public Func<Kernel> KernelBuilder(int timeoutSeconds = 120)
    {
        return _kbCache.GetOrAdd(timeoutSeconds, ts =>
        {
            var cfg = LlmAnalyst ?? Llm;
            if (string.IsNullOrWhiteSpace(cfg.baseUrl) || string.IsNullOrWhiteSpace(cfg.apiKey))
                throw new InvalidOperationException("未配置 LLM");

            return () =>
            {
                var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(cfg.baseUrl), NetworkTimeout = TimeSpan.FromSeconds(ts) };
                var client = new OpenAIClient(new System.ClientModel.ApiKeyCredential(cfg.apiKey), clientOptions);
                var builder = Kernel.CreateBuilder();
                builder.Services.AddOpenAIChatCompletion(cfg.model, client);
                return builder.Build();
            };
        });
    }

    // 设计角色 KernelBuilder
    ConcurrentDictionary<int, Func<Kernel>> _designKbCache = new();
    public Func<Kernel> DesignKernelBuilder(int timeoutSeconds = 240)
    {
        return _designKbCache.GetOrAdd(timeoutSeconds, ts =>
        {
            var cfg = LlmDesigner ?? LlmAnalyst ?? Llm;
            if (string.IsNullOrWhiteSpace(cfg.baseUrl) || string.IsNullOrWhiteSpace(cfg.apiKey))
                throw new InvalidOperationException("未配置 LLM");

            return () =>
            {
                var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(cfg.baseUrl), NetworkTimeout = TimeSpan.FromSeconds(ts) };
                var client = new OpenAIClient(new System.ClientModel.ApiKeyCredential(cfg.apiKey), clientOptions);
                var builder = Kernel.CreateBuilder();
                builder.Services.AddOpenAIChatCompletion(cfg.model, client);
                return builder.Build();
            };
        });
    }

    // ── SQL 只读安全检查 ──
    static readonly Regex SelectRe = new(@"^\s*(select|with)\b", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    static readonly Regex DangerousRe = new(@"\b(insert|update|delete|drop|alter|create|truncate|grant|revoke|vacuum|reindex|execute|call|merge|replace)\b", RegexOptions.IgnoreCase);
    static readonly Regex DangerousFuncRe = new(@"\b(pg_read_file|pg_sleep|pg_terminate_backend|pg_cancel_backend|nextval|setval|lo_import|lo_export|dblink|pg_advisory_lock|pg_advisory_unlock)\b", RegexOptions.IgnoreCase);

    public static bool IsReadOnly(string sql)
    {
        var clean = StripComments(sql).Trim();
        if (!SelectRe.IsMatch(clean)) return false;
        if (clean.Contains(';')) return false;
        if (DangerousRe.IsMatch(clean)) return false;
        if (DangerousFuncRe.IsMatch(clean)) return false;
        return true;
    }

    static string StripComments(string sql)
    {
        sql = Regex.Replace(sql, @"--[^\n]*", "");
        sql = Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return sql;
    }

    // ── 从文件系统加载 ──
    public static AppState Build(WebApplication app)
    {
        var cfg = app.Configuration;
        var configuredSkillPath = cfg["Skill:Path"] ?? @"..\skills\mfg-cost-data";
        var state = new AppState
        {
            ConnStr = cfg.GetConnectionString("Pg") ?? "Host=127.0.0.1;Port=5433;Database=postgres;Username=postgres;Password=postgres",
            SkillDir = Path.GetFullPath(Path.IsPathRooted(configuredSkillPath)
                ? configuredSkillPath
                : Path.Combine(app.Environment.ContentRootPath, configuredSkillPath)),
        };

        var skillFile = Path.Combine(state.SkillDir, "SKILL.md");
        if (File.Exists(skillFile)) state.SkillText = File.ReadAllText(skillFile);

        var pnlFile = Path.Combine(state.SkillDir, "pnl.json");
        if (File.Exists(pnlFile))
        {
            try { state.Pnl = JsonSerializer.Deserialize<PnlSpec>(File.ReadAllText(pnlFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch (Exception ex) { Console.Error.WriteLine($"[AppState] pnl.json 加载失败: {ex.Message}"); }
        }

        foreach (var refFile in new[] { "dimensions.md", "facts.md" })
        {
            var path = Path.Combine(state.SkillDir, "reference", refFile);
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path);
                var sections = text.Split("## `");
                foreach (var sec in sections.Skip(1))
                {
                    var idx = sec.IndexOf('`');
                    if (idx < 0) continue;
                    var table = sec.Substring(0, idx).Trim();
                    state.TableDocs[table] = "## `" + sec;
                }
            }
            catch { }
        }

        var importFile = Path.Combine(state.SkillDir, "import_rules.json");
        if (File.Exists(importFile))
        {
            try { state.ImportRules = JsonNode.Parse(File.ReadAllText(importFile)) as JsonObject; }
            catch { }
        }

        if (state.ImportRules != null && state.ImportRules["tables"] is JsonArray tables)
        {
            foreach (var t in tables)
            {
                if (t is JsonObject jo && jo["name"]?.GetValue<string>() is string name && jo["cn"]?.GetValue<string>() is string cn)
                    state.TableCn[name] = cn;
            }
        }

        // LLM 兜底
        var baseUrl = cfg["AI:BaseUrl"] ?? "http://localhost:11434/v1";
        var apiKey = cfg["AI:ApiKey"] ?? "ollama";
        var model = cfg["AI:Model"] ?? "qwen2.5";
        state.Llm = new LlmCfg(baseUrl, apiKey, model, 0.2, null, "auto");

        return state;
    }
}

// ── P&L 配置类型 ──
public record PnlSection(string key, string title, string scope, string? catDim, string? catDefault, PnlJoin? catJoin);
public record PnlJoin(string table, string on, string col);
public record PnlActual(string table, string amount, string date, string? catCol, PnlJoin? join, PnlAmortize? amortize);
public record PnlAmortize(string endDate);
public record PnlLine(string section, string line, string cat, PnlActual actual);
public record PnlSpec(List<PnlSection> sections, List<PnlLine> lines);

public record LlmCfg(string baseUrl, string apiKey, string model, double? temperature = 0.2, int? maxTokens = null, string thinking = "auto");

public record BudgetCell(Dictionary<string, string>? dimValues, string? period, string? measure, decimal? amount);
public record BudgetSaveReq(int templateId, int year, string? version, List<BudgetCell>? cells, string? slice);
