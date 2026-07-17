using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using System.ClientModel;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using OpenAI;
using Anthropic.SDK;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using Dapper;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5080");
var allowedOrigins = builder.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>()
    ?? ["http://127.0.0.1:5173", "http://localhost:5173"];
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddAiAbuseProtection(builder.Configuration);
var protectionKeyDirectory = builder.Configuration["Security:DataProtection:KeyDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "security-keys");
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("FinanceAnalysisSystem")
    .PersistKeysToFileSystem(new DirectoryInfo(protectionKeyDirectory));
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi();
builder.Services.AddSingleton<ModelKeyProtector>();

var connStr = builder.Configuration.GetConnectionString("Pg")
    ?? "Host=127.0.0.1;Port=5433;Database=postgres;Username=postgres;Password=postgres";
var slowRequestMs = builder.Configuration.GetValue("Monitoring:SlowRequestMs", 800);
var slowSqlMs = builder.Configuration.GetValue("Monitoring:SlowSqlMs", 500);
var maxMonitorEvents = builder.Configuration.GetValue("Monitoring:MaxMemoryEvents", 2000);
var sessionHours = Math.Clamp(builder.Configuration.GetValue("Security:SessionHours", 12), 1, 168);
var secureCookies = builder.Configuration.GetValue("Security:Cookies:Secure", false);
var knownDefaultPasswords = builder.Configuration.GetSection("Security:PasswordPolicy:KnownDefaults").Get<string[]>() ?? ["123456"];
var minimumPasswordLength = Math.Clamp(builder.Configuration.GetValue("Security:PasswordPolicy:MinimumLength", 12), 10, 128);
var systemMonitor = new SystemMonitor(Path.Combine(builder.Environment.ContentRootPath, "logs"), slowRequestMs, slowSqlMs, maxMonitorEvents);
builder.Services.AddSingleton(systemMonitor);
builder.Services.AddHostedService(sp => new SqlMonitorWorker(connStr, sp.GetRequiredService<SystemMonitor>()));
var backupOptions = new BackupOptions(
    builder.Configuration.GetValue("Backup:Enabled", true),
    builder.Configuration.GetValue("Backup:DailyAt", "02:00") ?? "02:00",
    builder.Configuration.GetValue("Backup:RetentionDays", 30),
    builder.Configuration.GetValue("Backup:MaxFiles", 30),
    builder.Configuration.GetValue("Backup:Directory", "backups") ?? "backups",
    builder.Configuration.GetValue("Backup:ToolDirectory", "") ?? "",
    builder.Configuration.GetValue("Backup:CommandTimeoutMinutes", 15));
var databaseBackup = new DatabaseBackupService(connStr, backupOptions, builder.Environment.ContentRootPath);
builder.Services.AddSingleton(databaseBackup);
builder.Services.AddHostedService(sp => new DatabaseBackupWorker(
    sp.GetRequiredService<DatabaseBackupService>(), sp.GetRequiredService<SystemMonitor>()));
var aiInsightService = new AiInsightService(connStr);
builder.Services.AddSingleton(aiInsightService);
var aiAbuseGuard = new AiAbuseGuard(connStr, builder.Configuration);
builder.Services.AddSingleton(aiAbuseGuard);
var dataScopeGuard = new DataScopeGuard(connStr, builder.Configuration);
builder.Services.AddSingleton(dataScopeGuard);
// 技能目录随项目部署；相对路径以 backend 内容根目录解析，运行时逐请求读取，改规则无需重新编译。
var configuredSkillPath = builder.Configuration["Skill:Path"] ?? @"..\skills\mfg-cost-data";
var skillDir = Path.GetFullPath(Path.IsPathRooted(configuredSkillPath)
    ? configuredSkillPath
    : Path.Combine(builder.Environment.ContentRootPath, configuredSkillPath));
// 设计技能同样随项目部署并逐请求读取；相对路径以 backend 内容根目录解析。
var configuredDesignSkillFile = builder.Configuration["Design:SkillFile"] ?? @"..\skills\slide-design\SKILL.md";
var designSkillFile = Path.GetFullPath(Path.IsPathRooted(configuredDesignSkillFile)
    ? configuredDesignSkillFile
    : Path.Combine(builder.Environment.ContentRootPath, configuredDesignSkillFile));
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var app = builder.Build();
var modelKeyProtector = app.Services.GetRequiredService<ModelKeyProtector>();
app.UseCors();
app.UseSystemExceptionHandling(systemMonitor);
app.UseServerSessionAuthentication(connStr);
dataScopeGuard.UseMiddleware(app);
aiAbuseGuard.UseMiddleware(app);
app.UseRateLimiter();
app.UseRequestMonitoring(systemMonitor);
NpgsqlConnection Db() => new(connStr);
var httpRaw = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 原生流式：超时由请求取消令牌控制

// 启动迁移：模型配置、服务端会话、密码哈希与 AI 会话所有权
using (var initDb = Db())
    try
    {
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS llm_config(
            id serial PRIMARY KEY,
            provider text NOT NULL DEFAULT '',
            model text NOT NULL DEFAULT '',
            base_url text NOT NULL DEFAULT '',
            api_key text NOT NULL DEFAULT '',
            is_default boolean NOT NULL DEFAULT false,
            enabled boolean NOT NULL DEFAULT false,
            status text NOT NULL DEFAULT '未测试',
            created_at timestamp DEFAULT now()
        )");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS enabled boolean NOT NULL DEFAULT false");
        // 多角色模型：分析角色(A) / 设计角色(B) 可各自指向不同模型服务商
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS is_analyst boolean NOT NULL DEFAULT false");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS is_designer boolean NOT NULL DEFAULT false");
        // 每模型调用参数（NULL/留空=用模型默认，不下发该字段）；thinking: auto(不下发)/enabled/disabled
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS temperature double precision");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS max_tokens integer");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS top_p double precision");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS thinking text NOT NULL DEFAULT 'auto'");
        var migratedModelKeys = await modelKeyProtector.MigratePlaintextKeysAsync(initDb);
        if (migratedModelKeys > 0) Console.WriteLine($"[startup migration] protected {migratedModelKeys} model provider key(s)");
        await initDb.ExecuteAsync("ALTER TABLE app_user ADD COLUMN IF NOT EXISTS password text NOT NULL DEFAULT '123456'");
        var passwordRows = await initDb.QueryAsync<PasswordMigrationRow>("SELECT id AS Id, password AS Password FROM app_user");
        foreach (var row in passwordRows.Where(row => !SecurityGuard.IsPasswordHash(row.Password)))
            await initDb.ExecuteAsync("UPDATE app_user SET password=@password WHERE id=@id",
                new { id = row.Id, password = SecurityGuard.HashPassword(row.Password ?? "123456") });
        await initDb.ExecuteAsync("ALTER TABLE app_user ALTER COLUMN password DROP DEFAULT");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS app_session(
            token_hash char(64) PRIMARY KEY,
            user_id int NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
            created_at timestamptz NOT NULL DEFAULT now(),
            expires_at timestamptz NOT NULL,
            revoked_at timestamptz)");
        await initDb.ExecuteAsync("ALTER TABLE app_session ADD COLUMN IF NOT EXISTS csrf_hash text NOT NULL DEFAULT ''");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_app_session_user_expiry ON app_session(user_id, expires_at DESC)");
        await initDb.ExecuteAsync("DELETE FROM app_session WHERE expires_at<=now() OR revoked_at IS NOT NULL");
        // AI 历史对话：会话表(含滚动摘要) + 消息表(全量保留，evicted 标记是否已挤出窗口)
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_conversation(
            id serial PRIMARY KEY, title text DEFAULT '新对话', summary text DEFAULT '',
            created_at timestamp DEFAULT now(), updated_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync("ALTER TABLE ai_conversation ADD COLUMN IF NOT EXISTS owner_user_id int REFERENCES app_user(id)");
        await initDb.ExecuteAsync("ALTER TABLE ai_conversation ADD COLUMN IF NOT EXISTS data_scope text NOT NULL DEFAULT ''");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_conversation_owner_time ON ai_conversation(owner_user_id, updated_at DESC)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_message(
            id serial PRIMARY KEY, conversation_id int, role text, content text,
            evicted boolean DEFAULT false, created_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_message_conv ON ai_message(conversation_id, id)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_report(
            id serial PRIMARY KEY, title text, question text, content text, kind text,
            created_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync("ALTER TABLE ai_report ADD COLUMN IF NOT EXISTS owner_user_id int REFERENCES app_user(id)");
        await initDb.ExecuteAsync("ALTER TABLE ai_report ADD COLUMN IF NOT EXISTS data_scope text NOT NULL DEFAULT ''");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_report_owner_time ON ai_report(owner_user_id, created_at DESC)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_usage_daily(
            user_id int NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
            usage_date date NOT NULL,
            request_count int NOT NULL DEFAULT 0,
            input_chars bigint NOT NULL DEFAULT 0,
            output_chars bigint NOT NULL DEFAULT 0,
            updated_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY(user_id,usage_date))");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_security_event(
            id bigserial PRIMARY KEY,
            occurred_at timestamptz NOT NULL DEFAULT now(),
            request_id text NOT NULL,
            user_id int NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
            session_hash text NOT NULL DEFAULT '',
            ip_hash char(64) NOT NULL,
            user_agent_hash char(64) NOT NULL,
            endpoint text NOT NULL,
            method text NOT NULL,
            prompt_hmac char(64) NOT NULL,
            template_hmac char(64) NOT NULL,
            input_chars int NOT NULL DEFAULT 0,
            output_chars bigint NOT NULL DEFAULT 0,
            velocity_signal smallint NOT NULL DEFAULT 0,
            coverage_signal smallint NOT NULL DEFAULT 0,
            similarity_signal smallint NOT NULL DEFAULT 0,
            automation_signal smallint NOT NULL DEFAULT 0,
            extraction_signal smallint NOT NULL DEFAULT 0,
            risk_score smallint NOT NULL DEFAULT 0,
            reason_codes text[] NOT NULL DEFAULT '{}',
            decision text NOT NULL DEFAULT 'allow',
            status_code int,
            duration_ms bigint)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_security_user_time ON ai_security_event(user_id,occurred_at DESC)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_security_decision_time ON ai_security_event(decision,occurred_at DESC)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS data_scope_security_event(
            id bigserial PRIMARY KEY,
            occurred_at timestamptz NOT NULL DEFAULT now(),
            user_id int NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
            data_scope text NOT NULL,
            endpoint text NOT NULL,
            method text NOT NULL,
            reason_code text NOT NULL)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_data_scope_security_time ON data_scope_security_event(user_id,occurred_at DESC)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS app_data_import_log(
            id bigserial PRIMARY KEY,
            table_name text NOT NULL,
            file_name text NOT NULL,
            file_sha256 text NOT NULL,
            import_mode text NOT NULL,
            previous_rows bigint NOT NULL DEFAULT 0,
            imported_rows bigint NOT NULL DEFAULT 0,
            final_rows bigint NOT NULL DEFAULT 0,
            imported_by text NOT NULL DEFAULT '',
            backup_file text NOT NULL DEFAULT '',
            imported_at timestamptz NOT NULL DEFAULT now())");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_data_import_log_table_time ON app_data_import_log(table_name, imported_at DESC)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_data_import_log_hash ON app_data_import_log(table_name, file_sha256)");
        // 新版库龄导入模板在首列提供盘点日期；保留为文本以兼容 YYYY-M-D 与 YYYY-MM-DD。
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_inventory_aging ADD COLUMN IF NOT EXISTS \"日期\" text");
        // 薪资用工性质用于区分正式员工、劳务派遣等来源；历史数据按正式员工兼容。
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_payroll ADD COLUMN IF NOT EXISTS \"用工性质\" text NOT NULL DEFAULT '正式员工'");
        await initDb.ExecuteAsync("UPDATE fact_payroll SET \"用工性质\"='正式员工' WHERE COALESCE(btrim(\"用工性质\"),'')=''");
        await initDb.ExecuteAsync("UPDATE fact_payroll SET \"用工性质\"='劳务派遣' WHERE btrim(\"用工性质\") IN ('派遣用工','派遣员工')");
        // 人工工时分摊：把机加正常生产、包装支援、打样等实际工时去向单独维护。
        // 生产成本和 AI 分析仅使用逐池勾稽完整的分摊；未维护或待核对池按薪资旧口径整池回退。
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS dim_labor_activity (
            ""工时去向编码"" text PRIMARY KEY,
            ""工时去向"" text NOT NULL,
            ""成本归属"" text NOT NULL,
            ""计入机加作业效率分母"" boolean NOT NULL DEFAULT false,
            ""直接产出"" boolean NOT NULL DEFAULT false,
            ""排序"" integer NOT NULL DEFAULT 0,
            ""说明"" text NOT NULL DEFAULT '')");
        await initDb.ExecuteAsync(@"INSERT INTO dim_labor_activity(
            ""工时去向编码"",""工时去向"",""成本归属"",""计入机加作业效率分母"",""直接产出"",""排序"",""说明"") VALUES
            ('MACHINING_NORMAL','机加正常生产','半成品机加人工',true,true,10,'正常机加生产工时'),
            ('PACKAGING_NORMAL','包装组本组正常生产','成品包装人工',false,true,15,'包装组正常生产工时，归入成品包装人工'),
            ('MACHINING_REWORK','机加返工','半成品机加人工',true,false,20,'返工、返修等机加工时'),
            ('PACKAGING_SUPPORT','包装支援','成品包装人工',false,false,30,'机加组支援包装组的直接人工工时'),
            ('SAMPLE_TRIAL','打样/试制','试制打样',false,false,40,'样品、试制等没有当期直接入库产出的工时'),
            ('EQUIPMENT_SETUP','换型/调机','机加间接工时',false,false,50,'换型、调机、工装准备工时'),
            ('IDLE_WAIT','待料/待机','机加间接工时',false,false,60,'待料、设备停机等等待工时'),
            ('TRAINING','培训','机加间接工时',false,false,70,'培训及技能提升工时'),
            ('OTHER','其他','其他人工',false,false,80,'无法归入既有类别的工时'),
            ('UNALLOCATED','未分摊','待分摊人工',false,false,90,'用于补齐当月出勤工时的未分摊部分')
            ON CONFLICT (""工时去向编码"") DO UPDATE SET
              ""工时去向""=EXCLUDED.""工时去向"", ""成本归属""=EXCLUDED.""成本归属"",
              ""计入机加作业效率分母""=EXCLUDED.""计入机加作业效率分母"",
              ""直接产出""=EXCLUDED.""直接产出"", ""排序""=EXCLUDED.""排序"", ""说明""=EXCLUDED.""说明""");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS fact_labor_allocation (
            ""月份"" text NOT NULL CHECK (""月份"" ~ '^\d{4}-(0[1-9]|1[0-2])$'),
            ""来源分组"" text NOT NULL CHECK (btrim(""来源分组"")<>''),
            ""来源岗位"" text NOT NULL DEFAULT '全部岗位' CHECK (btrim(""来源岗位"")<>''),
            ""用工性质"" text NOT NULL DEFAULT '正式员工' CHECK (btrim(""用工性质"")<>''),
            ""来源归集"" text NOT NULL DEFAULT '生产-直接人工' CHECK (btrim(""来源归集"")<>''),
            ""工时去向编码"" text NOT NULL REFERENCES dim_labor_activity(""工时去向编码""),
            ""去向班组/项目"" text NOT NULL DEFAULT '' CHECK (btrim(""去向班组/项目"")<>''),
            ""SKU/工单/样品项目"" text,
            ""分摊工时"" numeric(14,2) NOT NULL CHECK (""分摊工时"">0),
            ""备注"" text, ""来源单据"" text, ""录入人"" text, ""更新时间"" text)");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_labor_allocation ADD COLUMN IF NOT EXISTS \"用工性质\" text NOT NULL DEFAULT '正式员工'");
        await initDb.ExecuteAsync("UPDATE fact_labor_allocation SET \"用工性质\"='正式员工' WHERE COALESCE(btrim(\"用工性质\"),'')=''");
        await initDb.ExecuteAsync("UPDATE fact_labor_allocation SET \"用工性质\"='劳务派遣' WHERE btrim(\"用工性质\") IN ('派遣用工','派遣员工')");
        await initDb.ExecuteAsync("UPDATE fact_labor_allocation SET \"工时去向编码\"='PACKAGING_NORMAL' WHERE btrim(\"来源分组\")='包装组' AND \"工时去向编码\"='MACHINING_NORMAL'");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_labor_allocation_month_source ON fact_labor_allocation(\"月份\",\"来源分组\",\"来源归集\")");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_labor_allocation_activity ON fact_labor_allocation(\"工时去向编码\")");
        // ── 预算引擎 4 表 ──
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_template(
            id serial PRIMARY KEY, name text NOT NULL, scope text NOT NULL DEFAULT 'expense',
            period text NOT NULL DEFAULT 'month', dims jsonb NOT NULL DEFAULT '[]', measures jsonb NOT NULL DEFAULT '[]',
            actual_map jsonb, budget_io jsonb, pnl_map jsonb, source_type text,
            ai_rationale text, builtin boolean NOT NULL DEFAULT false, published boolean NOT NULL DEFAULT false,
            status text NOT NULL DEFAULT 'active', created_by text, updated_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_entry(
            template_id int NOT NULL, year int NOT NULL, version text NOT NULL,
            dim_values jsonb NOT NULL DEFAULT '{}', period text NOT NULL, measure text NOT NULL,
            amount numeric, updated_at timestamp DEFAULT now(),
            UNIQUE(template_id, year, version, dim_values, period, measure))");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_budget_entry_lk ON budget_entry(template_id, year, version)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_batch(
            template_id int NOT NULL, year int NOT NULL, version text NOT NULL,
            slice text NOT NULL DEFAULT '', status text NOT NULL DEFAULT 'draft',
            owner text, submitted_by text, approved_by text, comment text,
            submitted_at timestamp, approved_at timestamp, updated_at timestamp DEFAULT now(),
            UNIQUE(template_id, year, version, slice))");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_assignment(
            template_id int NOT NULL, dim_key text NOT NULL, dim_value text NOT NULL, username text NOT NULL,
            UNIQUE(template_id, dim_key, dim_value, username))");
        // AI 预算填表/协同设计会话表
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_fill_session(
            id serial PRIMARY KEY, template_id int NOT NULL, year int NOT NULL,
            version text NOT NULL, slice text NOT NULL DEFAULT '', username text,
            created_at timestamp DEFAULT now(), updated_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_fill_message(
            id serial PRIMARY KEY, session_id int NOT NULL, role text NOT NULL, content text,
            created_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_design_session(
            id serial PRIMARY KEY, scope text, username text,
            created_at timestamp DEFAULT now(), updated_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS budget_design_message(
            id serial PRIMARY KEY, session_id int NOT NULL, role text NOT NULL, content text,
            created_at timestamp DEFAULT now())");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[startup migration] {ex}");
    }

// ── 装配共享状态 + 启动种子模板 ──
var state = AppState.Build(app);
await BudgetEndpoints.SeedManufacturingTemplates(state);

static string NormPeriod(string? p)
{
    if (string.IsNullOrWhiteSpace(p)) return "all";
    if (p.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return "none";
    var values = p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal)
        .ToList();
    if (values.Count == 0 || values.Contains("all", StringComparer.OrdinalIgnoreCase)) return "all";
    if (values.Count > 120 || values.Any(value => !Regex.IsMatch(value, @"^\d{4}(-\d{2})?$"))) return "all";
    return string.Join(',', values);
}
static List<string> PeriodParts(string? period)
    => string.IsNullOrWhiteSpace(period) || period == "all" || period == "none"
        ? []
        : period.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => Regex.IsMatch(value, @"^\d{4}(-\d{2})?$"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
static bool PeriodIncludes(string period, string month)
    => period == "all" || PeriodParts(period).Any(value => value.Length == 4 ? month.StartsWith(value + "-", StringComparison.Ordinal) : month == value);
static string Where(string period, string col)
{
    if (period == "all") return "1=1";
    if (period == "none") return "1=0";
    var q = QuoteIdent(col);
    var clauses = PeriodParts(period).Select(value => value.Length == 4
        ? $"substring({q},1,4)='{value}'"
        : $"{YmExpr(col)}='{value}'");
    return $"({string.Join(" OR ", clauses)})";
}
static string YmExpr(string col)
{
    var q = QuoteIdent(col);
    return $@"CASE
        WHEN {q} ~ '^\d{{6}}$' THEN substring({q},1,4)||'-'||substring({q},5,2)
        WHEN {q} ~ '^\d{{4}}-\d{{1,2}}(-\d{{1,2}})?$' THEN to_char(to_date(CASE WHEN {q} ~ '^\d{{4}}-\d{{1,2}}$' THEN {q}||'-01' ELSE {q} END, 'YYYY-MM-DD'), 'YYYY-MM')
        ELSE substring({q},1,7)
    END";
}
static string NormCompany(string? c) => string.IsNullOrWhiteSpace(c) || c == "all" ? "all" : c.Trim();
// 公司过滤片段：返回 " AND \"公司\"='X'"（单引号转义防注入），全部时返回空
static string CompanyAnd(string company, string col = "公司")
    => company == "all" ? "" : $" AND \"{col}\"='{company.Replace("'", "''")}'";

app.MapGet("/", () => Results.Ok(new { ok = true, service = "FinanceApi v0.6.1" }));
app.MapGet("/api/health", async () =>
{
    try { using var db = Db(); await db.ExecuteScalarAsync<int>("SELECT 1"); return Results.Ok(new { db = "ok" }); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
});
app.MapGet("/api/overview/periods", async () =>
{
    using var db = Db();
    // 取所有事实表日期列的并集，覆盖完整数据区间（销售只到 2026-04，但费用等到 2026-12）
    return Results.Ok(await db.QueryAsync<string>($@"
        SELECT DISTINCT ym FROM (
            SELECT {YmExpr("订单时间")} ym FROM fact_sales WHERE ""订单时间"" IS NOT NULL
            UNION SELECT {YmExpr("月份")} FROM fact_expense WHERE ""月份"" IS NOT NULL
            UNION SELECT {YmExpr("日期")} FROM fact_finished_goods_receipt WHERE ""日期"" IS NOT NULL
            UNION SELECT {YmExpr("日期")} FROM fact_semi_finished_receipt WHERE ""日期"" IS NOT NULL
            UNION SELECT {YmExpr("验收/退货日")} FROM fact_outsourcing_receipt WHERE ""验收/退货日"" IS NOT NULL
            UNION SELECT {YmExpr("月份")} FROM fact_payroll WHERE ""月份"" IS NOT NULL
        ) t WHERE ym ~ '^\d{{4}}-\d{{2}}$' ORDER BY ym DESC"));
});
// 公司/事业部切片器选项（取实际有数据的公司）
app.MapGet("/api/overview/companies", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync<string>(@"
        SELECT DISTINCT c FROM (
            SELECT ""公司"" c FROM dim_company WHERE COALESCE(""公司"",'')<>''
            UNION SELECT ""公司"" FROM fact_sales WHERE COALESCE(""公司"",'')<>''
            UNION SELECT ""公司"" FROM fact_expense WHERE COALESCE(""公司"",'')<>''
            UNION SELECT ""公司"" FROM fact_cash_flow WHERE COALESCE(""公司"",'')<>''
        ) t ORDER BY c"));
});

static string QuoteIdent(string ident) => "\"" + (ident ?? "").Replace("\"", "\"\"") + "\"";
static string CashAmount(string col) => $"NULLIF(regexp_replace(COALESCE({QuoteIdent(col)}::text,''), ',', '', 'g'), '')::numeric";
static string NormalizeCsvColumnName(string name) => Regex.Replace((name ?? "").Trim().TrimStart('\uFEFF'), @"[\s*＊]+", "");
static string NormalizeLaborAllocationWorkbookColumnName(string name) =>
    NormalizeCsvColumnName(name).Replace("（自动）", "", StringComparison.Ordinal).Replace("(自动)", "", StringComparison.Ordinal);
static string NormalizeEmploymentType(string? value)
{
    var kind = string.IsNullOrWhiteSpace(value) ? "正式员工" : value.Trim();
    return kind is "派遣用工" or "派遣员工" ? "劳务派遣" : kind;
}
static string LaborActivityCodeFromName(string? name, string? sourceGroup = null)
{
    var activityName = (name ?? "").Trim();
    var group = (sourceGroup ?? "").Trim();
    if (activityName == "本组正常生产" && group == "包装组") return "PACKAGING_NORMAL";
    return activityName switch
    {
        "包装组本组正常生产" or "包装正常生产" => "PACKAGING_NORMAL",
        "本组正常生产" or "机加正常生产" or "机加组本组正常生产" => "MACHINING_NORMAL",
        "返工" or "机加返工" => "MACHINING_REWORK",
        "支援包装" or "包装支援" => "PACKAGING_SUPPORT",
        "打样/试制" => "SAMPLE_TRIAL",
        "设备调试" or "换型/调机" or "换型调机" => "EQUIPMENT_SETUP",
        "停工待料" or "待料/待机" or "待料待机" => "IDLE_WAIT",
        "培训" => "TRAINING",
        "其他" => "OTHER",
        "待分摊" or "未分摊" => "UNALLOCATED",
        _ => ""
    };
}
static string NormalizeLaborActivityCodeForImport(string? code, string? name, string? sourceGroup)
{
    var activityCode = (code ?? "").Trim();
    var group = (sourceGroup ?? "").Trim();
    if (group == "包装组" && activityCode == "MACHINING_NORMAL") return "PACKAGING_NORMAL";
    return string.IsNullOrWhiteSpace(activityCode)
        ? LaborActivityCodeFromName(name, group)
        : activityCode;
}
static IReadOnlyList<string> LaborAllocationImportColumns() =>
[
    "月份", "来源分组", "来源岗位", "用工性质", "来源归集", "工时去向编码", "去向班组/项目",
    "SKU/工单/样品项目", "分摊工时", "备注", "来源单据", "录入人", "更新时间"
];
static string CsvCell(string? value)
{
    var text = value ?? "";
    return text.IndexOfAny([',', '"', '\r', '\n']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
}
static int ExcelColumnIndex(string reference)
{
    var index = 0;
    foreach (var ch in reference.TakeWhile(char.IsLetter))
        index = index * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
    return index;
}
static string ExcelCellText(XElement cell, IReadOnlyList<string> sharedStrings, XNamespace spreadsheetNs)
{
    var type = (string?)cell.Attribute("t") ?? "";
    if (type == "inlineStr") return string.Concat(cell.Descendants(spreadsheetNs + "t").Select(x => x.Value));
    var raw = cell.Element(spreadsheetNs + "v")?.Value ?? "";
    if (type == "s" && int.TryParse(raw, out var sharedIndex) && sharedIndex >= 0 && sharedIndex < sharedStrings.Count)
        return sharedStrings[sharedIndex];
    if (type == "b") return raw == "1" ? "TRUE" : "FALSE";
    return raw;
}
static string NormalizeLaborAllocationMonth(string raw)
{
    var value = (raw ?? "").Trim();
    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is >= 30000 and <= 70000)
    {
        try { return DateTime.FromOADate(serial).ToString("yyyy-MM", CultureInfo.InvariantCulture); }
        catch { }
    }
    string[] englishMonthFormats = ["MMM-yy", "MMMM-yy", "MMM-yyyy", "MMMM-yyyy", "yy-MMM", "yyyy-MMM"];
    if (DateTime.TryParseExact(value, englishMonthFormats, CultureInfo.InvariantCulture,
        DateTimeStyles.AllowWhiteSpaces, out var englishMonth))
        return englishMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    var match = Regex.Match(value, @"^(?<year>20\d{2})[-/年](?<month>\d{1,2})(?:[-/月].*)?$");
    if (match.Success) return $"{match.Groups["year"].Value}-{int.Parse(match.Groups["month"].Value):00}";
    var compact = Regex.Match(value, @"^(?<year>20\d{2})(?<month>\d{2})$");
    return compact.Success ? $"{compact.Groups["year"].Value}-{compact.Groups["month"].Value}" : value;
}
static string ConvertLaborAllocationWorkbookToCsv(byte[] bytes)
{
    using var memory = new MemoryStream(bytes, writable: false);
    using var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
    var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml")
        ?? throw new InvalidDataException("Excel 模板缺少“月度工时分摊”工作表");
    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    var sharedStrings = new List<string>();
    var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
    if (sharedEntry != null)
    {
        using var sharedStream = sharedEntry.Open();
        var sharedDoc = XDocument.Load(sharedStream);
        sharedStrings.AddRange(sharedDoc.Descendants(ns + "si")
            .Select(item => string.Concat(item.Descendants(ns + "t").Select(text => text.Value))));
    }

    XDocument sheet;
    using (var sheetStream = sheetEntry.Open()) sheet = XDocument.Load(sheetStream);
    var rows = sheet.Descendants(ns + "row").ToList();
    Dictionary<int, string>? headerByColumn = null;
    var headerRowNumber = 0;
    foreach (var row in rows.Take(30))
    {
        var values = row.Elements(ns + "c").ToDictionary(
            cell => ExcelColumnIndex((string?)cell.Attribute("r") ?? ""),
            cell => NormalizeLaborAllocationWorkbookColumnName(ExcelCellText(cell, sharedStrings, ns)));
        if (values.Values.Contains("月份") && values.Values.Contains("分摊工时")
            && (values.Values.Contains("工时去向编码") || values.Values.Contains("工时去向")))
        {
            headerByColumn = values;
            headerRowNumber = (int?)row.Attribute("r") ?? 0;
            break;
        }
    }
    if (headerByColumn == null) throw new InvalidDataException("未找到分摊模板表头，请使用系统提供的人工工时分摊导入模板");

    var wanted = LaborAllocationImportColumns();
    var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
    wantedSet.Add("工时去向");
    var sourceColumns = headerByColumn
        .Where(pair => wantedSet.Contains(pair.Value))
        .ToDictionary(pair => pair.Key, pair => pair.Value);
    string[] required = ["月份", "来源分组", "来源岗位", "来源归集", "去向班组/项目", "分摊工时"];
    var missing = required.Where(column => !sourceColumns.Values.Contains(column, StringComparer.Ordinal)).ToList();
    if (!sourceColumns.Values.Contains("工时去向编码", StringComparer.Ordinal)
        && !sourceColumns.Values.Contains("工时去向", StringComparer.Ordinal))
        missing.Add("工时去向（或工时去向编码）");
    if (missing.Count > 0) throw new InvalidDataException("分摊模板缺少必需列：" + string.Join("、", missing));

    var output = new StringBuilder();
    output.AppendLine(string.Join(',', wanted.Select(CsvCell)));
    foreach (var row in rows.Where(row => ((int?)row.Attribute("r") ?? 0) > headerRowNumber))
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cell in row.Elements(ns + "c"))
        {
            var column = ExcelColumnIndex((string?)cell.Attribute("r") ?? "");
            if (sourceColumns.TryGetValue(column, out var name))
                values[name] = ExcelCellText(cell, sharedStrings, ns).Trim();
        }
        var activityName = values.GetValueOrDefault("工时去向") ?? "";
        var activityCode = NormalizeLaborActivityCodeForImport(
            values.GetValueOrDefault("工时去向编码"), activityName, values.GetValueOrDefault("来源分组"));
        if (string.IsNullOrWhiteSpace(activityCode) && !string.IsNullOrWhiteSpace(activityName))
            throw new InvalidDataException($"第 {(int?)row.Attribute("r") ?? 0} 行工时去向“{activityName}”无法识别，请从模板下拉选项中选择");
        if (!string.IsNullOrWhiteSpace(activityCode)) values["工时去向编码"] = activityCode;
        // 模板的“更新时间”列预置了自动公式；只有业务维护字段出现内容时才视为数据行。
        if (wanted.Where(column => column is not ("更新时间" or "用工性质"))
            .All(column => string.IsNullOrWhiteSpace(values.GetValueOrDefault(column)))) continue;
        values["月份"] = NormalizeLaborAllocationMonth(values.GetValueOrDefault("月份") ?? "");
        values["用工性质"] = NormalizeEmploymentType(values.GetValueOrDefault("用工性质"));
        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("来源岗位"))) values["来源岗位"] = "全部岗位";
        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("来源归集"))) values["来源归集"] = "生产-直接人工";
        if (values.TryGetValue("分摊工时", out var hours)) values["分摊工时"] = hours.Replace(",", "");
        output.AppendLine(string.Join(',', wanted.Select(column => CsvCell(values.GetValueOrDefault(column)))));
    }
    return output.ToString();
}
static string ConvertLaborAllocationCsvToCsv(string csvText)
{
    var rows = ParseCsvRecords(csvText).ToList();
    Dictionary<int, string>? headerByColumn = null;
    var headerRowIndex = -1;
    for (var rowIndex = 0; rowIndex < Math.Min(rows.Count, 30); rowIndex++)
    {
        var values = rows[rowIndex]
            .Select((value, column) => new { column, name = NormalizeLaborAllocationWorkbookColumnName(value) })
            .Where(item => !string.IsNullOrWhiteSpace(item.name))
            .ToDictionary(item => item.column, item => item.name);
        if (values.Values.Contains("月份") && values.Values.Contains("分摊工时")
            && (values.Values.Contains("工时去向编码") || values.Values.Contains("工时去向")))
        {
            headerByColumn = values;
            headerRowIndex = rowIndex;
            break;
        }
    }
    if (headerByColumn == null)
        throw new InvalidDataException("未找到人工工时分摊 CSV 表头；请保留月份、来源分组、工时去向、去向班组/项目和分摊工时列");

    var wanted = LaborAllocationImportColumns();
    var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
    wantedSet.Add("工时去向");
    var sourceColumns = headerByColumn
        .Where(pair => wantedSet.Contains(pair.Value))
        .ToDictionary(pair => pair.Key, pair => pair.Value);
    string[] required = ["月份", "来源分组", "去向班组/项目", "分摊工时"];
    var missing = required.Where(column => !sourceColumns.Values.Contains(column, StringComparer.Ordinal)).ToList();
    if (!sourceColumns.Values.Contains("工时去向编码", StringComparer.Ordinal)
        && !sourceColumns.Values.Contains("工时去向", StringComparer.Ordinal))
        missing.Add("工时去向（或工时去向编码）");
    if (missing.Count > 0) throw new InvalidDataException("人工工时分摊 CSV 缺少必需列：" + string.Join("、", missing));

    var output = new StringBuilder();
    output.AppendLine(string.Join(',', wanted.Select(CsvCell)));
    for (var rowIndex = headerRowIndex + 1; rowIndex < rows.Count; rowIndex++)
    {
        var row = rows[rowIndex];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in sourceColumns)
            if (pair.Key < row.Count) values[pair.Value] = row[pair.Key].Trim();

        var activityName = values.GetValueOrDefault("工时去向") ?? "";
        var activityCode = NormalizeLaborActivityCodeForImport(
            values.GetValueOrDefault("工时去向编码"), activityName, values.GetValueOrDefault("来源分组"));
        if (string.IsNullOrWhiteSpace(activityCode) && !string.IsNullOrWhiteSpace(activityName))
            throw new InvalidDataException($"CSV 第 {rowIndex + 1} 行工时去向“{activityName}”无法识别，请使用模板下拉选项中的名称");
        if (!string.IsNullOrWhiteSpace(activityCode)) values["工时去向编码"] = activityCode;
        if (wanted.Where(column => column is not ("更新时间" or "用工性质"))
            .All(column => string.IsNullOrWhiteSpace(values.GetValueOrDefault(column)))) continue;
        values["月份"] = NormalizeLaborAllocationMonth(values.GetValueOrDefault("月份") ?? "");
        values["用工性质"] = NormalizeEmploymentType(values.GetValueOrDefault("用工性质"));
        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("来源岗位"))) values["来源岗位"] = "全部岗位";
        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("来源归集"))) values["来源归集"] = "生产-直接人工";
        if (values.TryGetValue("分摊工时", out var hours)) values["分摊工时"] = hours.Replace(",", "");
        output.AppendLine(string.Join(',', wanted.Select(column => CsvCell(values.GetValueOrDefault(column)))));
    }
    return output.ToString();
}
static List<string>? ResolveCsvImportColumns(string table, IReadOnlyList<string> targetColumns, IReadOnlyList<string> csvColumns)
{
    var optionalColumns = table.ToLowerInvariant() switch
    {
        "fact_cash_flow" => new HashSet<string>(["来源文件"], StringComparer.Ordinal),
        "fact_inventory_aging" => new HashSet<string>(["日期"], StringComparer.Ordinal),
        "fact_payroll" => new HashSet<string>(["用工性质"], StringComparer.Ordinal),
        "fact_labor_allocation" => new HashSet<string>(["用工性质", "SKU/工单/样品项目", "备注", "来源单据", "录入人", "更新时间"], StringComparer.Ordinal),
        _ => new HashSet<string>(StringComparer.Ordinal)
    };
    var targetByNormalized = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var column in targetColumns)
        if (!targetByNormalized.TryAdd(NormalizeCsvColumnName(column), column)) return null;

    var resolved = new List<string>();
    var supplied = new HashSet<string>(StringComparer.Ordinal);
    foreach (var csvColumn in csvColumns)
    {
        var normalized = NormalizeCsvColumnName(csvColumn);
        if (!targetByNormalized.TryGetValue(normalized, out var targetColumn) || !supplied.Add(normalized)) return null;
        resolved.Add(targetColumn);
    }

    var missingRequired = targetColumns
        .Select(NormalizeCsvColumnName)
        .Any(column => !optionalColumns.Contains(column) && !supplied.Contains(column));
    return missingRequired ? null : resolved;
}
static string DecodeCsvBytes(byte[] bytes)
{
    try { return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes); }
    catch (DecoderFallbackException) { return Encoding.GetEncoding("GB18030").GetString(bytes); }
}
static List<string> ParseCsvLine(string line)
{
    var result = new List<string>();
    var cell = new StringBuilder();
    var quoted = false;
    for (var i = 0; i < line.Length; i++)
    {
        var ch = line[i];
        if (quoted)
        {
            if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
            else if (ch == '"') quoted = false;
            else cell.Append(ch);
        }
        else
        {
            if (ch == '"') quoted = true;
            else if (ch == ',') { result.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(ch);
        }
    }
    result.Add(cell.ToString());
    return result;
}
static IEnumerable<List<string>> ParseCsvRecords(string text)
{
    var row = new List<string>();
    var cell = new StringBuilder();
    var quoted = false;
    for (var i = 0; i < text.Length; i++)
    {
        var ch = text[i];
        if (quoted)
        {
            if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
            else if (ch == '"') quoted = false;
            else cell.Append(ch);
            continue;
        }
        if (ch == '"') quoted = true;
        else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
        else if (ch is '\r' or '\n')
        {
            row.Add(cell.ToString());
            cell.Clear();
            yield return row;
            row = new List<string>();
            if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
        }
        else cell.Append(ch);
    }
    if (quoted) throw new InvalidDataException("CSV 中存在未闭合的双引号");
    if (cell.Length > 0 || row.Count > 0)
    {
        row.Add(cell.ToString());
        yield return row;
    }
}
static async Task<long> SimulateCsvImportAsync(NpgsqlConnection db, string table, IReadOnlyList<string> columns,
    string csvText, string mode, CancellationToken cancellationToken)
{
    await using var tx = await db.BeginTransactionAsync(cancellationToken);
    var existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
        $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
    if (mode == "replace")
        await db.ExecuteAsync(new CommandDefinition($"TRUNCATE TABLE {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
    var quotedColumns = string.Join(",", columns.Select(QuoteIdent));
    await using (var writer = await db.BeginTextImportAsync(
        $"COPY {QuoteIdent(table)} ({quotedColumns}) FROM STDIN WITH (FORMAT csv, HEADER true, NULL '')", cancellationToken))
    {
        await writer.WriteAsync(csvText.AsMemory(), cancellationToken);
    }
    var finalRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
        $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
    await tx.RollbackAsync(cancellationToken);
    return mode == "append" ? Math.Max(0, finalRows - existingRows) : finalRows;
}
static async Task<ImportBackupInfo> CreateImportBackupAsync(NpgsqlConnection db, NpgsqlTransaction tx,
    string table, IReadOnlyList<string> columns, string backupDirectory, string sourceFile, string user,
    long rowCount, CancellationToken cancellationToken)
{
    Directory.CreateDirectory(backupDirectory);
    var safeTable = Regex.Replace(table, @"[^A-Za-z0-9_.-]", "_");
    var createdAt = DateTime.Now;
    var fileName = $"{safeTable}_{createdAt:yyyyMMdd_HHmmss_fff}.csv";
    var finalPath = Path.Combine(backupDirectory, fileName);
    var temporaryPath = finalPath + ".tmp";
    try
    {
        var quotedColumns = string.Join(",", columns.Select(QuoteIdent));
        using (var reader = await db.BeginTextExportAsync(
            $"COPY {QuoteIdent(table)} ({quotedColumns}) TO STDOUT WITH (FORMAT csv, HEADER true)", cancellationToken))
        await using (var writer = new StreamWriter(temporaryPath, false, new UTF8Encoding(true)))
        {
            var buffer = new char[81920];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        File.Move(temporaryPath, finalPath, true);
        await using var stream = File.OpenRead(finalPath);
        var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        var info = new ImportBackupInfo(fileName, Path.Combine("import-backups", fileName).Replace('\\', '/'),
            rowCount, sha256, createdAt);
        var metadata = new { table, sourceFile, user, rowCount, sha256, createdAt, backupFile = fileName };
        await File.WriteAllTextAsync(finalPath + ".json", JsonSerializer.Serialize(metadata, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), cancellationToken);

        var snapshots = Directory.EnumerateFiles(backupDirectory, safeTable + "_*.csv", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc).ToList();
        foreach (var old in snapshots.Skip(10))
        {
            try { File.Delete(old); } catch { }
            try { File.Delete(old + ".json"); } catch { }
        }
        return info;
    }
    catch
    {
        try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
        throw;
    }
}
static string TableCnName(string table) => table switch
{
    "fact_sales" => "销售明细",
    "fact_standard_cost" => "标准成本",
    "fact_finished_goods_receipt" => "成品入库(实际)",
    "fact_semi_finished_receipt" => "半成品入库",
    "fact_semi_finished_cost" => "半成品成本BOM",
    "fact_outsourcing_receipt" => "委外进货",
    "fact_payroll" => "薪资明细",
    "fact_labor_allocation" => "人工工时分摊",
    "fact_expense" => "期间费用",
    "fact_cash_flow" => "资金流水",
    "fact_inventory_aging" => "存货库龄",
    "fact_raw_material_inventory" => "原材料进销存",
    "fact_semi_finished_inventory" => "半成品进销存",
    "fact_finished_goods_inventory" => "成品进销存",
    "dim_date" => "日期维度",
    "dim_company" => "事业部",
    "dim_warehouse" => "仓库",
    "dim_inventory_category" => "存货类别",
    "dim_product" => "成品SKU",
    "dim_standard_hours" => "半成品单位工时",
    "dim_outsourcing_price" => "委外工艺单价",
    "dim_outsourcing_weight" => "委外子件重量",
    "dim_labor_activity" => "工时去向字典",
    "dim_expense_structure" => "费用结构",
    "app_metric_target" => "经营指标目标",
    "app_budget" => "预算",
    "app_user" => "账号",
    "ai_conversation" => "AI会话",
    "ai_message" => "AI消息",
    "llm_config" => "大模型配置",
    "ai_report" => "AI报告",
    "budget_assignment" => "预算分配",
    "budget_batch" => "预算批次",
    "budget_design_message" => "预算设计消息",
    "budget_design_session" => "预算设计会话",
    "budget_entry" => "预算填报明细",
    "budget_fill_message" => "预算填报消息",
    "budget_fill_session" => "预算填报会话",
    "budget_template" => "预算模板",
    _ => ""
};
static string TableCategory(string table) =>
    table.StartsWith("fact_", StringComparison.OrdinalIgnoreCase) ? "事实表" :
    table.StartsWith("dim_", StringComparison.OrdinalIgnoreCase) ? "维度表" :
    table.StartsWith("app_", StringComparison.OrdinalIgnoreCase) ? "业务表" :
    table.StartsWith("ai_", StringComparison.OrdinalIgnoreCase) ? "AI表" :
    table.StartsWith("llm_", StringComparison.OrdinalIgnoreCase) ? "配置表" :
    "其他";

// 明细查询和覆盖导入只面向原始业务数据。应用、账号、AI、预算和模型配置表
// 必须通过各自的专用接口维护，避免泄露密码/API Key 或误清空系统配置。
static bool IsDetailDataTable(string table) =>
    table.StartsWith("fact_", StringComparison.OrdinalIgnoreCase) ||
    table.StartsWith("dim_", StringComparison.OrdinalIgnoreCase);

app.MapGet("/api/detail/tables", async () =>
{
    using var db = Db();
    var rows = await db.QueryAsync(@"
        SELECT
            t.table_name AS name,
            COALESCE(obj_description(c.oid, 'pg_class'), '') AS comment,
            GREATEST(COALESCE(s.n_live_tup, 0), COALESCE(c.reltuples, 0))::bigint AS row_count,
            COUNT(cols.column_name)::int AS column_count,
            to_char(il.imported_at AT TIME ZONE 'Asia/Shanghai','YYYY-MM-DD HH24:MI:SS') AS latest_import_at,
            il.file_name AS latest_import_file,
            il.import_mode AS latest_import_mode,
            il.imported_rows AS latest_import_rows,
            il.imported_by AS latest_import_by
        FROM information_schema.tables t
        JOIN pg_namespace n ON n.nspname = t.table_schema
        JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = t.table_name
        LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
        LEFT JOIN information_schema.columns cols
            ON cols.table_schema = t.table_schema
           AND cols.table_name = t.table_name
        LEFT JOIN LATERAL (
            SELECT imported_at, file_name, import_mode, imported_rows, imported_by
            FROM app_data_import_log
            WHERE table_name=t.table_name
            ORDER BY imported_at DESC, id DESC
            LIMIT 1
        ) il ON true
        WHERE t.table_schema = 'public'
          AND t.table_type = 'BASE TABLE'
          AND (t.table_name LIKE 'fact\_%' ESCAPE '\' OR t.table_name LIKE 'dim\_%' ESCAPE '\')
        GROUP BY t.table_name, c.oid, s.n_live_tup, c.reltuples,
                 il.imported_at, il.file_name, il.import_mode, il.imported_rows, il.imported_by
        ORDER BY
            CASE
                WHEN t.table_name LIKE 'fact_%' THEN 1
                WHEN t.table_name LIKE 'dim_%' THEN 2
                WHEN t.table_name LIKE 'app_%' THEN 3
                WHEN t.table_name LIKE 'ai_%' THEN 4
                WHEN t.table_name LIKE 'llm_%' THEN 5
                ELSE 9
            END,
            t.table_name");

    var result = rows.Select(r =>
    {
        string name = r.name;
        string cnName = TableCnName(name);
        return new
        {
            name,
            cnName,
            displayName = string.IsNullOrWhiteSpace(cnName) ? name : $"{cnName} ({name})",
            comment = (string?)r.comment ?? "",
            rowCount = (long)r.row_count,
            columnCount = (int)r.column_count,
            category = TableCategory(name),
            latestImportAt = (string?)r.latest_import_at,
            latestImportFile = (string?)r.latest_import_file,
            latestImportMode = (string?)r.latest_import_mode,
            latestImportRows = r.latest_import_rows == null ? (long?)null : (long)r.latest_import_rows,
            latestImportBy = (string?)r.latest_import_by
        };
    });

    return Results.Ok(result);
});

app.MapGet("/api/detail/preview", async (string table, int? page, int? pageSize) =>
{
    if (string.IsNullOrWhiteSpace(table)) return Results.BadRequest(new { message = "请选择数据表" });
    if (!IsDetailDataTable(table)) return Results.NotFound(new { message = $"未找到可查询的数据表：{table}" });

    using var db = Db();
    var publicTables = (await db.QueryAsync<string>(@"
        SELECT table_name
        FROM information_schema.tables
        WHERE table_schema = 'public' AND table_type = 'BASE TABLE'"))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    if (!publicTables.Contains(table)) return Results.NotFound(new { message = $"未找到数据表：{table}" });

    int currentPage = Math.Max(page ?? 1, 1);
    int size = Math.Clamp(pageSize ?? 100, 20, 200);
    int offset = (currentPage - 1) * size;
    string quotedTable = QuoteIdent(table);

    var columns = (await db.QueryAsync(@"
        SELECT
            column_name AS name,
            data_type AS dataType,
            is_nullable AS nullable,
            COALESCE(col_description(format('public.%I', table_name)::regclass, ordinal_position), '') AS comment
        FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = @table
        ORDER BY CASE WHEN @table='fact_inventory_aging' AND column_name='日期' THEN 0 ELSE ordinal_position END,
                 ordinal_position", new { table }))
        .ToList();

    long total = await db.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {quotedTable}");
    var rows = (await db.QueryAsync($"SELECT * FROM {quotedTable} LIMIT @size OFFSET @offset", new { size, offset })).ToList();

    return Results.Ok(new
    {
        table,
        cnName = TableCnName(table),
        category = TableCategory(table),
        page = currentPage,
        pageSize = size,
        total,
        columns,
        rows
    });
});

app.MapGet("/api/detail/import-template", (HttpContext ctx, string table) =>
{
    var isLaborAllocation = string.Equals(table, "fact_labor_allocation", StringComparison.OrdinalIgnoreCase);
    var isPayroll = string.Equals(table, "fact_payroll", StringComparison.OrdinalIgnoreCase);
    if (!isLaborAllocation && !isPayroll)
        return Results.NotFound(new { message = "该数据表暂未配置导入模板" });
    var fileName = isLaborAllocation ? "人工工时分摊导入模板.xlsx" : "薪资明细导入模板.csv";
    var templatePath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "templates", fileName));
    // WPS/Excel may keep the canonical workbook locked while the template
    // generator has already produced its atomically saved replacement.
    // Serve the verified pending workbook immediately under the canonical
    // download name; once the lock is released and replacement succeeds,
    // the pending file disappears and this naturally falls back to the final path.
    if (isLaborAllocation)
    {
        var pendingTemplatePath = Path.ChangeExtension(templatePath, ".tmp.xlsx");
        if (File.Exists(pendingTemplatePath)) templatePath = pendingTemplatePath;
    }
    if (!File.Exists(templatePath)) return Results.NotFound(new { message = $"{TableCnName(table)}导入模板文件不存在" });
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    ctx.Response.Headers.Pragma = "no-cache";
    ctx.Response.Headers.Expires = "0";
    return Results.File(templatePath,
        isLaborAllocation ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" : "text/csv; charset=utf-8",
        fileName);
});

app.MapPost("/api/detail/import", async (HttpContext ctx) =>
{
    try
    {
        if (!ctx.User.IsInRole("admin") && !ctx.User.IsInRole("成本会计"))
            return Results.Json(new { message = "无权导入数据" }, statusCode: 403);
        var form = await ctx.Request.ReadFormAsync();
        var table = form["table"].FirstOrDefault()?.Trim();
        var mode = form["mode"].FirstOrDefault()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode) && string.Equals(form["overwrite"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase)) mode = "replace";
        var confirmed = string.Equals(form["confirm"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
        var file = form.Files.GetFile("file");

        if (string.IsNullOrWhiteSpace(table)) return Results.BadRequest(new { message = "请选择目标数据表" });
        if (!IsDetailDataTable(table)) return Results.BadRequest(new { message = "仅允许导入事实表和维度表" });
        if (mode is not ("replace" or "append")) return Results.BadRequest(new { message = "导入模式必须为覆盖或追加" });
        if (file == null || file.Length == 0) return Results.BadRequest(new { message = "请选择要导入的数据文件" });
        var isCsv = file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
        var isLaborAllocation = string.Equals(table, "fact_labor_allocation", StringComparison.OrdinalIgnoreCase);
        var isLaborWorkbook = isLaborAllocation
            && file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);
        if (!isCsv && !isLaborWorkbook)
            return Results.BadRequest(new { message = table == "fact_labor_allocation" ? "人工工时分摊支持 XLSX 模板或 CSV 文件" : "当前仅支持 CSV 文件导入" });
        if (file.Length > 50L * 1024 * 1024)
            return Results.BadRequest(new { message = "导入文件不能超过 50 MB" });

        using var db = Db();
        await db.OpenAsync();

        var tableExists = await db.ExecuteScalarAsync<int>(@"
            SELECT COUNT(*)
            FROM information_schema.tables
            WHERE table_schema='public' AND table_type='BASE TABLE' AND table_name=@table", new { table });
        if (tableExists == 0) return Results.NotFound(new { message = $"未找到数据表：{table}" });

        var columns = (await db.QueryAsync<string>(@"
            SELECT column_name
            FROM information_schema.columns
            WHERE table_schema='public' AND table_name=@table
            ORDER BY CASE WHEN @table='fact_inventory_aging' AND column_name='日期' THEN 0 ELSE ordinal_position END,
                     ordinal_position", new { table })).ToList();
        if (columns.Count == 0) return Results.BadRequest(new { message = $"数据表 {table} 没有可导入字段" });

        byte[] fileBytes;
        await using (var upload = file.OpenReadStream())
        await using (var ms = new MemoryStream())
        {
            await upload.CopyToAsync(ms);
            fileBytes = ms.ToArray();
        }
        var decodedText = isLaborWorkbook ? "" : DecodeCsvBytes(fileBytes);
        var csvText = isLaborWorkbook
            ? ConvertLaborAllocationWorkbookToCsv(fileBytes)
            : isLaborAllocation && isCsv
                ? ConvertLaborAllocationCsvToCsv(decodedText)
                : decodedText;
        var fileSha256 = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(csvText)) return Results.BadRequest(new { message = "导入文件内容为空" });

        var firstLineEnd = csvText.IndexOfAny(new[] { '\r', '\n' });
        var headerLine = (firstLineEnd >= 0 ? csvText[..firstLineEnd] : csvText).TrimStart('\uFEFF');
        var csvColumns = ParseCsvLine(headerLine);
        var normalizedCsvColumns = csvColumns.Select(NormalizeCsvColumnName).ToList();
        var importColumns = ResolveCsvImportColumns(table, columns, csvColumns);
        if (importColumns == null)
        {
            return Results.BadRequest(new
            {
                message = "文件表头和目标表字段不一致，请确认选择了正确的数据表",
                expected = columns,
                actual = csvColumns,
                normalizedActual = normalizedCsvColumns
            });
        }
        var omittedColumns = columns.Except(importColumns, StringComparer.Ordinal).ToList();

        var duplicate = await db.QueryFirstOrDefaultAsync<ImportDuplicateRow>(@"
            SELECT file_name AS FileName,
                   to_char(imported_at AT TIME ZONE 'Asia/Shanghai','YYYY-MM-DD HH24:MI:SS') AS ImportedAt,
                   imported_by AS ImportedBy
            FROM app_data_import_log
            WHERE table_name=@table AND file_sha256=@fileSha256
            ORDER BY imported_at DESC, id DESC LIMIT 1", new { table, fileSha256 });

        var cancellationToken = ctx.RequestAborted;
        var existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {QuoteIdent(table)}", cancellationToken: cancellationToken));
        if (!confirmed)
        {
            var importedRows = await SimulateCsvImportAsync(db, table, importColumns, csvText, mode, cancellationToken);
            return Results.Ok(new
            {
                ok = true,
                validated = true,
                requiresConfirmation = true,
                table,
                cnName = TableCnName(table),
                fileName = file.FileName,
                mode,
                existingRows,
                importedRows,
                finalRows = mode == "replace" ? importedRows : existingRows + importedRows,
                columns = importColumns.Count,
                omittedColumns,
                duplicateFile = duplicate != null,
                previousImport = duplicate,
                message = duplicate != null
                    ? $"检测到相同内容曾于 {duplicate.ImportedAt} 导入（文件：{duplicate.FileName}）"
                    : mode == "replace"
                    ? $"校验通过；确认后将用 {importedRows:N0} 条数据覆盖现有 {existingRows:N0} 条数据"
                    : $"校验通过；确认后将在现有 {existingRows:N0} 条数据后追加 {importedRows:N0} 条数据"
            });
        }

        await using var tx = await db.BeginTransactionAsync(cancellationToken);
        await db.ExecuteAsync(new CommandDefinition($"LOCK TABLE {QuoteIdent(table)} IN ACCESS EXCLUSIVE MODE", transaction: tx, cancellationToken: cancellationToken));
        existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var backupDirectory = Path.Combine(builder.Environment.ContentRootPath, "import-backups");
        var backup = await CreateImportBackupAsync(db, tx, table, columns, backupDirectory, file.FileName,
            ctx.User.Identity?.Name ?? "", existingRows, cancellationToken);
        if (mode == "replace")
            await db.ExecuteAsync(new CommandDefinition($"TRUNCATE TABLE {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var quotedColumns = string.Join(",", importColumns.Select(QuoteIdent));
        await using (var writer = await db.BeginTextImportAsync(
            $"COPY {QuoteIdent(table)} ({quotedColumns}) FROM STDIN WITH (FORMAT csv, HEADER true, NULL '')", cancellationToken))
        {
            await writer.WriteAsync(csvText.AsMemory(), cancellationToken);
        }
        var rowCount = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var importedCount = mode == "replace" ? rowCount : Math.Max(0, rowCount - existingRows);
        await db.ExecuteAsync(new CommandDefinition(@"
            INSERT INTO app_data_import_log(
                table_name,file_name,file_sha256,import_mode,previous_rows,imported_rows,final_rows,imported_by,backup_file)
            VALUES(@table,@fileName,@fileSha256,@mode,@existingRows,@importedCount,@rowCount,@importedBy,@backupFile)",
            new
            {
                table,
                fileName = file.FileName,
                fileSha256,
                mode,
                existingRows,
                importedCount,
                rowCount,
                importedBy = ctx.User.Identity?.Name ?? "",
                backupFile = backup.RelativePath
            }, transaction: tx, cancellationToken: cancellationToken));
        await tx.CommitAsync(cancellationToken);

        return Results.Ok(new
        {
            ok = true,
            validated = true,
            requiresConfirmation = false,
            table,
            cnName = TableCnName(table),
            fileName = file.FileName,
            mode,
            existingRows,
            importedRows = importedCount,
            rows = rowCount,
            columns = importColumns.Count,
            omittedColumns,
            importedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            backup
        });
    }
    catch (PostgresException ex)
    {
        return Results.BadRequest(new { message = "数据库导入失败：" + ex.MessageText, detail = ex.Detail });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.ToString());
    }
});

// ============ 经营概览 ============
Dictionary<string, MetricTarget> DefaultMetricTargets() => new()
{
    ["gross_margin"] = new("gross_margin", "毛利率", 0.10, "gte", 30),
    ["net_margin"] = new("net_margin", "净利率", 0.04, "gte", 30),
    ["expense_ratio"] = new("expense_ratio", "费用率", 0.08, "lte", 20),
    ["outsourcing_ratio"] = new("outsourcing_ratio", "委外占比", 0.18, "lte", 20)
};

async Task<Dictionary<string, MetricTarget>> LoadMetricTargets(NpgsqlConnection db, string period, string company)
{
    var result = DefaultMetricTargets();
    try
    {
        var selectedPeriods = PeriodParts(period);
        var selectedYears = selectedPeriods.Select(value => value[..4]).Distinct(StringComparer.Ordinal).ToList();
        var year = selectedYears.Count == 1 ? selectedYears[0] : "all";
        var targetPeriod = selectedPeriods.Count == 1 ? selectedPeriods[0] : "__multi__";
        var rows = await db.QueryAsync<MetricTarget>($@"
            SELECT
                ""指标编码"" Code,
                ""指标名称"" Name,
                ""目标值"" Target,
                ""比较方向"" Direction,
                ""权重分"" MaxScore
            FROM app_metric_target
            WHERE ""指标编码"" IN ('gross_margin','net_margin','expense_ratio','outsourcing_ratio')
              AND ""适用公司"" IN ('all', @company)
              AND ""适用期间"" IN ('all', @year, @period)
            ORDER BY
                CASE WHEN ""适用公司"" = @company THEN 1 ELSE 0 END DESC,
                CASE WHEN ""适用期间"" = @period THEN 2 WHEN ""适用期间"" = @year THEN 1 ELSE 0 END DESC",
            new { company, year, period = targetPeriod });

        foreach (var row in rows)
            if (!string.IsNullOrWhiteSpace(row.Code) && !result.ContainsKey(row.Code + ":locked"))
            {
                result[row.Code] = row;
                result[row.Code + ":locked"] = row;
            }

        foreach (var key in result.Keys.Where(k => k.EndsWith(":locked")).ToList()) result.Remove(key);
    }
    catch
    {
        // 目标表不存在或暂不可用时使用默认目标，避免经营概览不可用。
    }
    return result;
}

double MetricScore(double value, MetricTarget target)
{
    var maxScore = Math.Max(0, target.MaxScore);
    var goal = Math.Max(0.000001, target.Target);
    if (target.Direction == "lte")
    {
        if (value <= goal) return maxScore;
        var zeroAt = Math.Min(1.0, Math.Max(goal * 2.5, goal + 0.01));
        return Math.Max(0, (zeroAt - Math.Min(value, zeroAt)) / (zeroAt - goal) * maxScore);
    }
    if (value >= goal) return maxScore;
    return value > 0 ? Math.Max(0, value / goal * maxScore) : 0;
}

async Task<Dictionary<string, object>> ComputeOverview(NpgsqlConnection db, string period, string company)
{
    var sw = Where(period, "订单时间"); var ew = Where(period, "月份");
    var sc = CompanyAnd(company); var ec = CompanyAnd(company);   // fact_sales / fact_expense 均有「公司」列
    var s = await db.QuerySingleAsync($@"SELECT
        COALESCE(SUM(""销售价格""),0)::float8 revenue, COALESCE(SUM(""直接材料""),0)::float8 material,
        COALESCE(SUM(""委外加工""),0)::float8 outsourcing, COALESCE(SUM(""机加人工""),0)::float8 machining,
        COALESCE(SUM(""包装人工""),0)::float8 packaging, COALESCE(SUM(""数量""),0)::bigint qty
        FROM fact_sales WHERE {sw}{sc}");
    double rev = s.revenue, mat = s.material, os = s.outsourcing, mac = s.machining, pak = s.packaging;
    double salesDirectCost = mat + os + mac + pak;
    var exp = (await db.QueryAsync<ExpRow>($@"SELECT COALESCE(""一级科目"",'其他') Cat, COALESCE(SUM(""金额""),0)::float8 Amt FROM fact_expense WHERE {ew}{ec} GROUP BY ""一级科目""")).ToList();
    var expDetail = (await db.QueryAsync<ExpDetailRow>($@"
        SELECT
            COALESCE(""一级科目"",'其他') Cat,
            COALESCE(NULLIF(""二级科目"",''),'其他') SubCat,
            COALESCE(SUM(""金额""),0)::float8 Amt
        FROM fact_expense
        WHERE {ew}{ec}
        GROUP BY ""一级科目"", ""二级科目""
        ORDER BY ""一级科目"", COALESCE(SUM(""金额""),0)::float8 DESC, COALESCE(NULLIF(""二级科目"",''),'其他')
    ")).ToList();
    double E(string c) => exp.Where(x => x.Cat == c).Sum(x => x.Amt);
    // 管理用利润表口径：制造费用归入营业成本；税金及附加、管理、销售、财务费用均在营业利润前扣减。
    double mfg = E("制造费用"), tax = E("营业税金及附加"), adm = E("管理费用"), sell = E("销售费用"), fin = E("财务费用");
    double cost = salesDirectCost + mfg, gross = rev - cost, expTot = tax + adm + sell + fin;
    double impair = E("资产减值损失"), nonOpIncome = E("营业外收入"), nonOpExpense = E("营业外支出");
    double op = gross - expTot;
    double net = op - impair + nonOpIncome - nonOpExpense;
    double grossMargin = rev == 0 ? 0 : gross / rev;
    double operatingMargin = rev == 0 ? 0 : op / rev;
    double netMargin = rev == 0 ? 0 : net / rev;
    double expenseRatio = rev == 0 ? 0 : expTot / rev;
    double outsourcingRatio = rev == 0 ? 0 : os / rev;
    var targets = await LoadMetricTargets(db, period, company);
    var grossTarget = targets["gross_margin"];
    var netTarget = targets["net_margin"];
    var expenseTarget = targets["expense_ratio"];
    var outsourcingTarget = targets["outsourcing_ratio"];
    double grossScore = MetricScore(grossMargin, grossTarget);
    double netScore = MetricScore(netMargin, netTarget);
    double expenseScore = MetricScore(expenseRatio, expenseTarget);
    double outsourcingScore = MetricScore(outsourcingRatio, outsourcingTarget);
    double healthScore = grossScore + netScore + expenseScore + outsourcingScore;
    var pl = (await db.QueryAsync<NameVal>($@"SELECT COALESCE(NULLIF(""产品类别"",''),'未分类') Name, COALESCE(SUM(""销售价格""),0)::float8 Value FROM fact_sales WHERE {sw}{sc} GROUP BY ""产品类别"" ORDER BY Value DESC")).Select(r => new { name = r.Name, value = r.Value });
    var co = (await db.QueryAsync<NameVal>($@"SELECT COALESCE(NULLIF(""公司"",''),'未分类') Name, COALESCE(SUM(""销售价格""),0)::float8 Value FROM fact_sales WHERE {sw}{sc} GROUP BY ""公司"" ORDER BY Value DESC")).Select(r => new { name = r.Name, value = r.Value });
    var expenseBreakdown = expDetail
        .GroupBy(x => x.Cat)
        .ToDictionary(
            g => g.Key,
            g => g.Select(x => new { name = x.SubCat, amount = x.Amt }).ToArray()
        );
    var belowOperating = new object[]
    {
        new { label = "资产减值损失", amount = impair, polarity = "down" },
        new { label = "营业外收入", amount = nonOpIncome, polarity = "up" },
        new { label = "营业外支出", amount = nonOpExpense, polarity = "down" },
        new { label = "净利润", amount = net, polarity = net >= 0 ? "up" : "down", subtotal = true }
    };
    return new()
    {
        ["period"] = period, ["revenue"] = rev, ["qty"] = (long)s.qty,
        ["cost"] = new { material = mat, outsourcing = os, machining = mac, packaging = pak, manufacturing = mfg, directTotal = salesDirectCost, total = cost },
        ["grossProfit"] = gross, ["grossMargin"] = grossMargin,
        ["expense"] = new Dictionary<string, double> { ["制造费用"] = mfg, ["营业税金及附加"] = tax, ["管理费用"] = adm, ["销售费用"] = sell, ["财务费用"] = fin, ["资产减值损失"] = impair, ["营业外收入"] = nonOpIncome, ["营业外支出"] = nonOpExpense, ["total"] = expTot },
        ["expenseBreakdown"] = expenseBreakdown,
        ["belowOperating"] = belowOperating,
        ["operatingProfit"] = op, ["operatingMargin"] = operatingMargin,
        ["netProfit"] = net, ["netMargin"] = netMargin,
        ["expenseRatio"] = expenseRatio,
        ["outsourcingRatio"] = outsourcingRatio,
        ["healthScore"] = Math.Round(Math.Max(0, Math.Min(100, healthScore)), 1),
        ["healthBreakdown"] = new
        {
            grossMargin = new { label = grossTarget.Name, score = Math.Round(grossScore, 1), max = grossTarget.MaxScore, ratio = grossMargin, target = grossTarget.Target },
            netMargin = new { label = netTarget.Name, score = Math.Round(netScore, 1), max = netTarget.MaxScore, ratio = netMargin, target = netTarget.Target },
            expenseRatio = new
            {
                label = expenseTarget.Name,
                score = Math.Round(expenseScore, 1),
                max = expenseTarget.MaxScore,
                ratio = expenseRatio,
                target = expenseTarget.Target,
                amount = expTot,
                items = new[]
                {
                    new { label = "营业税金及附加", amount = tax },
                    new { label = "管理费用", amount = adm },
                    new { label = "销售费用", amount = sell },
                    new { label = "财务费用", amount = fin }
                }
            },
            outsourcingRatio = new { label = outsourcingTarget.Name, score = Math.Round(outsourcingScore, 1), max = outsourcingTarget.MaxScore, ratio = outsourcingRatio, target = outsourcingTarget.Target, amount = os }
        },
        ["productLine"] = pl, ["company"] = co
    };
}
app.MapGet("/api/overview", async (string? period, string? company) =>
{
    try { using var db = Db(); return Results.Ok(await ComputeOverview(db, NormPeriod(period), NormCompany(company))); }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 现金流量分析 ============
app.MapGet("/api/cashflow", async (string? period, string? company) =>
{
    try
    {
        period = NormPeriod(period);
        var company2 = NormCompany(company);
        using var db = Db();

        var where = Where(period, "月") + CompanyAnd(company2);
        var income = CashAmount("收入金额（元）");
        var payment = CashAmount("付款金额(元)");
        var exTax = CashAmount("不含税");
        var net = $"(COALESCE({income},0)-COALESCE({payment},0))";

        var summary = await db.QuerySingleAsync<CashSummary>($@"
            SELECT
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COALESCE(SUM({exTax}),0)::float8 ExTax,
                COALESCE(SUM(CASE WHEN COALESCE(""现金流量大类"",'') LIKE '%经营%' THEN {net} ELSE 0 END),0)::float8 OperatingNet,
                COUNT(*)::bigint Rows
            FROM fact_cash_flow
            WHERE {where}");

        var trend = (await db.QueryAsync<CashTrendRow>($@"
            SELECT
                substring(""月"",1,7) Ym,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net
            FROM fact_cash_flow
            WHERE {where} AND ""月"" IS NOT NULL
            GROUP BY substring(""月"",1,7)
            HAVING substring(""月"",1,7) ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY Ym")).ToList();

        var categories = (await db.QueryAsync<CashBreakdownRow>($@"
            SELECT
                COALESCE(NULLIF(""现金流量大类"",''),'未分类') Name,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COUNT(*)::bigint RowCount
            FROM fact_cash_flow
            WHERE {where}
            GROUP BY COALESCE(NULLIF(""现金流量大类"",''),'未分类')
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();

        var companies = (await db.QueryAsync<CashBreakdownRow>($@"
            SELECT
                COALESCE(NULLIF(""公司"",''),'未分类') Name,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COUNT(*)::bigint RowCount
            FROM fact_cash_flow
            WHERE {where}
            GROUP BY COALESCE(NULLIF(""公司"",''),'未分类')
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();

        var items = (await db.QueryAsync<CashItemRow>($@"
            SELECT
                COALESCE(NULLIF(""现金流量明细"",''),'未分类') Name,
                COALESCE(NULLIF(""现金流量大类"",''),'未分类') Category,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COUNT(*)::bigint RowCount
            FROM fact_cash_flow
            WHERE {where}
            GROUP BY COALESCE(NULLIF(""现金流量明细"",''),'未分类'), COALESCE(NULLIF(""现金流量大类"",''),'未分类')
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC
            LIMIT 80")).ToList();

        var latestCashMonth = await db.ExecuteScalarAsync<string?>($@"
            SELECT MAX(substring(""月"",1,7))
            FROM fact_cash_flow
            WHERE substring(""月"",1,7) ~ '^\d{{4}}-\d{{2}}$'{CompanyAnd(company2)}");
        var selectedPeriods = PeriodParts(period);
        var selectedMonths = selectedPeriods.Where(value => value.Length == 7).OrderBy(value => value, StringComparer.Ordinal).ToList();
        var selectedYears = selectedPeriods.Select(value => value[..4]).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        var ytdEnd = selectedMonths.LastOrDefault()
            ?? (selectedYears.Count > 0 ? selectedYears[^1] + "-12" : latestCashMonth);
        ytdEnd = Regex.IsMatch(ytdEnd ?? "", @"^\d{4}-\d{2}$") ? ytdEnd : DateTime.Now.ToString("yyyy-MM");
        var ytdStart = ytdEnd![..4] + "-01";
        var ytdWhere = period == "none"
            ? "1=0"
            : $"substring(\"月\",1,7) BETWEEN '{ytdStart}' AND '{ytdEnd}'" + CompanyAnd(company2);
        var ytdSummary = await db.QuerySingleAsync<CashSummary>($@"
            SELECT
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COALESCE(SUM({exTax}),0)::float8 ExTax,
                COALESCE(SUM(CASE WHEN COALESCE(""现金流量大类"",'') LIKE '%经营%' THEN {net} ELSE 0 END),0)::float8 OperatingNet,
                COUNT(*)::bigint Rows
            FROM fact_cash_flow WHERE {ytdWhere}");
        var ytdCategories = (await db.QueryAsync<CashBreakdownRow>($@"
            SELECT COALESCE(NULLIF(""现金流量大类"",''),'未分类') Name,
                   COALESCE(SUM({income}),0)::float8 Income,
                   COALESCE(SUM({payment}),0)::float8 Payment,
                   COALESCE(SUM({net}),0)::float8 Net,
                   COUNT(*)::bigint RowCount
            FROM fact_cash_flow WHERE {ytdWhere}
            GROUP BY COALESCE(NULLIF(""现金流量大类"",''),'未分类')
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();
        var ytdItems = (await db.QueryAsync<CashItemRow>($@"
            SELECT COALESCE(NULLIF(""现金流量明细"",''),'未分类') Name,
                   COALESCE(NULLIF(""现金流量大类"",''),'未分类') Category,
                   COALESCE(SUM({income}),0)::float8 Income,
                   COALESCE(SUM({payment}),0)::float8 Payment,
                   COALESCE(SUM({net}),0)::float8 Net,
                   COUNT(*)::bigint RowCount
            FROM fact_cash_flow WHERE {ytdWhere}
            GROUP BY COALESCE(NULLIF(""现金流量明细"",''),'未分类'), COALESCE(NULLIF(""现金流量大类"",''),'未分类')
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();

        var rows = (await db.QueryAsync<CashDetailRow>($@"
            SELECT
                ""月"" AS ""Month"",
                COALESCE(NULLIF(""公司"",''),'未分类') AS ""Company"",
                COALESCE(NULLIF(""现金流量大类"",''),'未分类') AS ""Category"",
                COALESCE(NULLIF(""现金流量明细"",''),'未分类') AS ""Item"",
                COALESCE(""对方账户"",'') AS ""Counterparty"",
                COALESCE(""摘要"",'') AS ""Summary"",
                COALESCE({income},0)::float8 AS ""Income"",
                COALESCE({payment},0)::float8 AS ""Payment"",
                COALESCE({net},0)::float8 AS ""Net""
            FROM fact_cash_flow
            WHERE {where}
            ORDER BY substring(""月"",1,7) DESC, ABS({net}) DESC
            LIMIT 2000")).ToList();

        return Results.Ok(new
        {
            period,
            company = company2,
            summary = new
            {
                income = summary.Income,
                payment = summary.Payment,
                net = summary.Net,
                exTax = summary.ExTax,
                operatingNet = summary.OperatingNet,
                rows = summary.Rows,
                receiptPaymentRatio = summary.Payment == 0 ? 0 : summary.Income / summary.Payment,
                operatingShare = summary.Net == 0 ? 0 : summary.OperatingNet / summary.Net
            },
            trend,
            categories,
            companies,
            items,
            ytd = new
            {
                start = ytdStart,
                end = ytdEnd,
                summary = new
                {
                    income = ytdSummary.Income,
                    payment = ytdSummary.Payment,
                    net = ytdSummary.Net,
                    operatingNet = ytdSummary.OperatingNet,
                    rows = ytdSummary.Rows
                },
                categories = ytdCategories,
                items = ytdItems
            },
            rows
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 库存分析（快照，无期间；按仓库切片）============
app.MapGet("/api/inventory/warehouses", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync<string>("SELECT DISTINCT \"仓库名称\" FROM fact_inventory_aging WHERE COALESCE(\"仓库名称\",'')<>'' ORDER BY 1"));
});
app.MapGet("/api/inventory", async (string? wh) =>
{
    try
    {
        using var db = Db();
        var w = NormCompany(wh);   // 复用：'all' 或去空白
        var whf = w == "all" ? "1=1" : $"\"仓库名称\"='{w.Replace("'", "''")}'";
        var rows = (await db.QueryAsync<InvRow>($@"
            SELECT CASE WHEN ""仓库名称"" LIKE '%原材料%' THEN '原材料'
                        WHEN ""仓库名称"" LIKE '%半成品%' THEN '半成品'
                        WHEN ""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END AS Type,
                   SUM(""30日以内库存金额"")::float8 B30,
                   SUM(""30 至 60日库存金额""+""60 至 90日库存金额"")::float8 B3090,
                   SUM(""90 至 180日库存金额"")::float8 B90180,
                   SUM(""180 至 360日库存金额"")::float8 B180360,
                   SUM(""360日以上库存金额"")::float8 B360
            FROM fact_inventory_aging WHERE {whf} GROUP BY 1")).ToList();
        double Tot(InvRow r) => r.B30 + r.B3090 + r.B90180 + r.B180360 + r.B360;
        double total = rows.Sum(Tot);
        double stale = rows.Sum(r => r.B180360 + r.B360);
        var byType = rows.Where(r => r.Type != "其他").Select(r => new { type = r.Type, amount = Tot(r) });
        var aging = rows.Select(r => new
        {
            type = r.Type,
            buckets = new[] {
                new{name="30日内",value=r.B30}, new{name="30-90日",value=r.B3090},
                new{name="90-180日",value=r.B90180}, new{name="180-360日",value=r.B180360}, new{name="360日以上",value=r.B360}
            }
        });
        var st021 = (await db.QueryAsync<StaleRow>($@"
            SELECT ""品号"" Code, ""品名"" Name, ""仓库名称"" Wh,
                   CASE WHEN ""仓库名称"" LIKE '%原材料%' THEN '原材料'
                        WHEN ""仓库名称"" LIKE '%半成品%' THEN '半成品'
                        WHEN ""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END AS Type,
                   ""30日以内库存数量""::float8 Q30,
                   (""30 至 60日库存数量""+""60 至 90日库存数量"")::float8 Q3090,
                   ""90 至 180日库存数量""::float8 Q90180,
                   ""180 至 360日库存数量""::float8 Q180360,
                   ""360日以上库存数量""::float8 Q360,
                   ""30日以内库存金额""::float8 B30,
                   (""30 至 60日库存金额""+""60 至 90日库存金额"")::float8 B3090,
                   ""90 至 180日库存金额""::float8 B90180,
                   ""180 至 360日库存金额""::float8 B180360,
                   ""360日以上库存金额""::float8 B360,
                   (""30日以内库存数量""+""30 至 60日库存数量""+""60 至 90日库存数量""+""90 至 180日库存数量""+""180 至 360日库存数量""+""360日以上库存数量"")::float8 Qty,
                   (""30日以内库存金额""+""30 至 60日库存金额""+""60 至 90日库存金额""+""90 至 180日库存金额""+""180 至 360日库存金额""+""360日以上库存金额"")::float8 Amt
            FROM fact_inventory_aging
            WHERE {whf}
            ORDER BY Amt DESC")).Select(r => new { code = r.Code, name = r.Name, wh = r.Wh, type = r.Type, q30 = r.Q30, q3090 = r.Q3090, q90180 = r.Q90180, q180360 = r.Q180360, q360 = r.Q360, qty = r.Qty, b30 = r.B30, b3090 = r.B3090, b90180 = r.B90180, b180360 = r.B180360, b360 = r.B360, amt = r.Amt });
        return Results.Ok(new { total, stale, staleRatio = total == 0 ? 0 : stale / total, byType, aging, agingDetails = st021, staleTop = st021 });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 本量利分析 ============
app.MapGet("/api/inventory2", async (string? period, string? wh) =>
{
    try
    {
        using var db = Db();
        var p = NormPeriod(period);
        var w = NormCompany(wh);
        var whf = w == "all" ? "1=1" : $"\"仓库名称\"='{w.Replace("'", "''")}'";
        if (p == "none")
            return Results.Ok(new
            {
                period = "none",
                agingPeriod = (string?)null,
                agingLegacy = false,
                comparison = new
                {
                    current = (object?)null,
                    mom = (object?)null,
                    yearStart = (object?)null,
                    momPeriod = (string?)null,
                    yearStartPeriod = (string?)null
                },
                total = 0d,
                stale = 0d,
                staleRatio = 0d,
                byType = Array.Empty<object>(),
                aging = Array.Empty<object>(),
                agingDetails = Array.Empty<object>(),
                staleTop = Array.Empty<object>()
            });
        var invPeriods = (await db.QueryAsync<string>(@"
            SELECT DISTINCT ym FROM (
                SELECT substring(""日期"",1,7) ym FROM fact_raw_material_inventory WHERE ""日期"" IS NOT NULL
                UNION
                SELECT substring(""日期"",1,7) ym FROM fact_semi_finished_inventory WHERE ""日期"" IS NOT NULL
                UNION
                SELECT substring(""日期"",1,7) ym FROM fact_finished_goods_inventory WHERE ""日期"" IS NOT NULL
            ) t
            WHERE ym ~ '^\d{4}-\d{2}$'
            ORDER BY ym")).ToList();
        if (invPeriods.Count == 0)
            return Results.Ok(new { total = 0d, stale = 0d, staleRatio = 0d, byType = Array.Empty<object>(), aging = Array.Empty<object>(), staleTop = Array.Empty<object>() });

        static string? ResolveAvailablePeriod(IReadOnlyList<string> availablePeriods, string requested)
        {
            if (requested == "all") return availablePeriods.LastOrDefault();
            var requestedValues = PeriodParts(requested);
            if (requestedValues.Count > 1)
            {
                var selected = availablePeriods
                    .Where(month => requestedValues.Any(value => value.Length == 4
                        ? month.StartsWith(value + "-", StringComparison.Ordinal)
                        : month == value))
                    .ToList();
                if (selected.Count > 0) return selected[^1];
                var latestRequestedMonth = requestedValues.Where(value => value.Length == 7).OrderBy(value => value, StringComparer.Ordinal).LastOrDefault();
                if (latestRequestedMonth != null)
                    return availablePeriods.Where(x => string.CompareOrdinal(x, latestRequestedMonth) <= 0).LastOrDefault();
            }
            if (Regex.IsMatch(requested, @"^\d{4}$"))
                return availablePeriods.Where(x => x.StartsWith(requested + "-")).LastOrDefault();
            if (Regex.IsMatch(requested, @"^\d{4}-\d{2}$"))
            {
                if (availablePeriods.Contains(requested)) return requested;
                return availablePeriods.Where(x => string.CompareOrdinal(x, requested) <= 0).LastOrDefault();
            }
            return availablePeriods.LastOrDefault();
        }

        DateTime ParseYm(string ym) => DateTime.Parse(ym + "-01");
        string PrevMonth(string ym) => ParseYm(ym).AddMonths(-1).ToString("yyyy-MM");
        int PeriodDays(string ym)
        {
            var dt = ParseYm(ym);
            return DateTime.DaysInMonth(dt.Year, dt.Month);
        }

        async Task<dynamic> BuildInventorySnapshot(string ym)
        {
            async Task<double> SumInventory(string table)
            {
                return await db.ExecuteScalarAsync<double>($@"
                    SELECT COALESCE(SUM(""期末库存额""),0)::float8
                    FROM {table}
                    WHERE substring(""日期"",1,7)=@ym
                      AND {(w == "all" ? "1=1" : @"""仓库名称""=@wh")}",
                    new { ym, wh = w });
            }

            async Task<(double opening, double closing, double outbound)> LoadTurnover(string table, string outboundColumn)
            {
                var row = await db.QuerySingleAsync($@"
                    SELECT
                        COALESCE(SUM(""期初库存额""),0)::float8 opening,
                        COALESCE(SUM(""期末库存额""),0)::float8 closing,
                        COALESCE(SUM(""{outboundColumn}""),0)::float8 outbound
                    FROM {table}
                    WHERE substring(""日期"",1,7)=@ym
                      AND {(w == "all" ? "1=1" : @"""仓库名称""=@wh")}",
                    new { ym, wh = w });
                return ((double)row.opening, (double)row.closing, (double)row.outbound);
            }

            object CalcTurnover((double opening, double closing, double outbound) row, int days)
            {
                var averageInventory = (row.opening + row.closing) / 2d;
                var rate = averageInventory <= 0 ? 0d : row.outbound / averageInventory;
                var turnoverDays = rate <= 0 ? 0d : days / rate;
                return new { rate, days = turnoverDays };
            }

            var periodDays = PeriodDays(ym);
            var raw = await SumInventory("fact_raw_material_inventory");
            var semi = await SumInventory("fact_semi_finished_inventory");
            var finished = await SumInventory("fact_finished_goods_inventory");
            // Inventory turnover follows the shared analysis-skill rules:
            // raw/semi use current-period issue net amount, finished goods use sales net amount.
            var rawTurnover = CalcTurnover(await LoadTurnover("fact_raw_material_inventory", "本期领料净额"), periodDays);
            var semiTurnover = CalcTurnover(await LoadTurnover("fact_semi_finished_inventory", "本期领料净额"), periodDays);
            var finishedTurnover = CalcTurnover(await LoadTurnover("fact_finished_goods_inventory", "本期销货净额"), periodDays);
            return new
            {
                period = ym,
                raw,
                semi,
                finished,
                total = raw + semi + finished,
                rawTurnover,
                semiTurnover,
                finishedTurnover
            };
        }

        var anchor = ResolveAvailablePeriod(invPeriods, p) ?? invPeriods.Last();
        var momPeriod = ResolveAvailablePeriod(invPeriods, PrevMonth(anchor));
        var yearStartPeriod = invPeriods.FirstOrDefault(x => x.StartsWith(anchor[..4] + "-"));
        var currentSnapshot = await BuildInventorySnapshot(anchor);
        var momSnapshot = string.IsNullOrWhiteSpace(momPeriod) ? null : await BuildInventorySnapshot(momPeriod);
        var yearStartSnapshot = string.IsNullOrWhiteSpace(yearStartPeriod) ? null : await BuildInventorySnapshot(yearStartPeriod);
        var agingYmExpr = YmExpr("日期");
        var agingPeriods = (await db.QueryAsync<string>($@"
            SELECT DISTINCT {agingYmExpr} ym
            FROM fact_inventory_aging
            WHERE COALESCE(""日期"",'')<>'' AND ({agingYmExpr}) ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY ym")).ToList();
        var agingLegacy = agingPeriods.Count == 0;
        var agingPeriod = agingLegacy ? null : ResolveAvailablePeriod(agingPeriods, p);
        var agingDateFilter = agingLegacy ? "1=1" : agingPeriod == null ? "1=0" : $"({agingYmExpr})=@agingPeriod";
        var agingWhere = $"({whf}) AND ({agingDateFilter})";
        var rows = (await db.QueryAsync<InvRow>($@"
            SELECT CASE WHEN ""仓库名称"" LIKE '%原材料%' THEN '原材料'
                        WHEN ""仓库名称"" LIKE '%半成品%' THEN '半成品'
                        WHEN ""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END AS Type,
                   SUM(""30日以内库存金额"")::float8 B30,
                   SUM(""30 至 60日库存金额""+""60 至 90日库存金额"")::float8 B3090,
                   SUM(""90 至 180日库存金额"")::float8 B90180,
                   SUM(""180 至 360日库存金额"")::float8 B180360,
                   SUM(""360日以上库存金额"")::float8 B360
            FROM fact_inventory_aging WHERE {agingWhere} GROUP BY 1", new { agingPeriod })).ToList();
        double Tot(InvRow r) => r.B30 + r.B3090 + r.B90180 + r.B180360 + r.B360;
        double total = rows.Sum(Tot);
        double stale = rows.Sum(r => r.B180360 + r.B360);
        var byType = new[]
        {
            new { type = "原材料", amount = (double)currentSnapshot.raw },
            new { type = "半成品", amount = (double)currentSnapshot.semi },
            new { type = "成品", amount = (double)currentSnapshot.finished }
        };
        var aging = rows.Select(r => new
        {
            type = r.Type,
            buckets = new[] {
                new{name="30日内",value=r.B30}, new{name="30-90日",value=r.B3090},
                new{name="90-180日",value=r.B90180}, new{name="180-360日",value=r.B180360}, new{name="360日以上",value=r.B360}
            }
        });
        var staleTop = (await db.QueryAsync<StaleRow>($@"
            SELECT ""品号"" Code, ""品名"" Name, ""仓库名称"" Wh,
                   CASE WHEN ""仓库名称"" LIKE '%原材料%' THEN '原材料'
                        WHEN ""仓库名称"" LIKE '%半成品%' THEN '半成品'
                        WHEN ""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END AS Type,
                   ""30日以内库存数量""::float8 Q30,
                   (""30 至 60日库存数量""+""60 至 90日库存数量"")::float8 Q3090,
                   ""90 至 180日库存数量""::float8 Q90180,
                   ""180 至 360日库存数量""::float8 Q180360,
                   ""360日以上库存数量""::float8 Q360,
                   ""30日以内库存金额""::float8 B30,
                   (""30 至 60日库存金额""+""60 至 90日库存金额"")::float8 B3090,
                   ""90 至 180日库存金额""::float8 B90180,
                   ""180 至 360日库存金额""::float8 B180360,
                   ""360日以上库存金额""::float8 B360,
                   (""30日以内库存数量""+""30 至 60日库存数量""+""60 至 90日库存数量""+""90 至 180日库存数量""+""180 至 360日库存数量""+""360日以上库存数量"")::float8 Qty,
                   (""30日以内库存金额""+""30 至 60日库存金额""+""60 至 90日库存金额""+""90 至 180日库存金额""+""180 至 360日库存金额""+""360日以上库存金额"")::float8 Amt
            FROM fact_inventory_aging
            WHERE {agingWhere}
            ORDER BY Amt DESC", new { agingPeriod })).Select(r => new { code = r.Code, name = r.Name, wh = r.Wh, type = r.Type, q30 = r.Q30, q3090 = r.Q3090, q90180 = r.Q90180, q180360 = r.Q180360, q360 = r.Q360, qty = r.Qty, b30 = r.B30, b3090 = r.B3090, b90180 = r.B90180, b180360 = r.B180360, b360 = r.B360, amt = r.Amt }).ToList();
        return Results.Ok(new
        {
            period = anchor,
            agingPeriod,
            agingLegacy,
            comparison = new
            {
                current = currentSnapshot,
                mom = momSnapshot,
                yearStart = yearStartSnapshot,
                momPeriod,
                yearStartPeriod
            },
            total = (double)currentSnapshot.total,
            stale,
            staleRatio = total == 0 ? 0 : stale / total,
            byType,
            aging,
            agingDetails = staleTop,
            staleTop = staleTop.Take(20)
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

async Task<CvpResult> ComputeCvp(NpgsqlConnection db, string? requestedPeriod, string? requestedCompany)
{
    var period = NormPeriod(requestedPeriod);
    var company = NormCompany(requestedCompany);
    var sw = Where(period, "订单时间"); var ew = Where(period, "月份");
    var sc = CompanyAnd(company); var ec = CompanyAnd(company);
    var expenseWhere = ew.Replace("\"月份\"", "e.\"月份\"") + ec.Replace("\"公司\"", "e.\"公司\"");
    var s = await db.QuerySingleAsync($@"SELECT COALESCE(SUM(""销售价格""),0)::float8 rev,
        COALESCE(SUM(""直接材料""+""委外加工""+""包装人工""+""机加人工""),0)::float8 var, COALESCE(SUM(""数量""),0)::bigint qty
        FROM fact_sales WHERE {sw}{sc}");
    double rev = s.rev, salesVar = s.var; long qty = s.qty;
    var costSplit = await db.QuerySingleAsync<CvpCostSplit>($@"
        SELECT
            COALESCE(SUM(CASE WHEN ds.""费用类别"" IN ('固定成本','固定费用') THEN e.""金额"" ELSE 0 END),0)::float8 FixedCost,
            COALESCE(SUM(CASE WHEN ds.""费用类别"" IN ('变动成本','变动费用') THEN e.""金额"" ELSE 0 END),0)::float8 VariableExpense
        FROM fact_expense e
        LEFT JOIN dim_expense_structure ds
          ON e.""一级科目"" = ds.""一级科目"" AND e.""二级科目"" = ds.""二级科目""
        WHERE {expenseWhere}");
    double fixedCost = costSplit.FixedCost, variableExpense = costSplit.VariableExpense, varc = salesVar + variableExpense;
    double contrib = rev - varc, cmR = rev == 0 ? 0 : contrib / rev;
    double beRev = cmR == 0 ? 0 : fixedCost / cmR;
    double price = qty == 0 ? 0 : rev / qty, uVar = qty == 0 ? 0 : varc / qty, uCm = price - uVar;
    double beQty = uCm == 0 ? 0 : fixedCost / uCm;
    double op = contrib - fixedCost;
    var skus = (await db.QueryAsync<SkuRow>($@"SELECT ""SKU2"" Sku2, SUM(""数量"")::bigint Qty,
        SUM(""销售价格"")::float8 Rev, SUM(""直接材料""+""委外加工""+""包装人工""+""机加人工"")::float8 Var
        FROM fact_sales WHERE {sw}{sc} GROUP BY ""SKU2"" ORDER BY Rev DESC LIMIT 12"))
        .Select(r =>
        {
            var allocatedVarExpense = rev == 0 ? 0 : variableExpense * r.Rev / rev;
            var skuVar = r.Var + allocatedVarExpense;
            return new CvpSkuMetric(r.Sku2, r.Qty, r.Rev, skuVar, r.Rev - skuVar,
                r.Rev == 0 ? 0 : (r.Rev - skuVar) / r.Rev);
        }).ToList();
    return new CvpResult(
        period, company, rev, varc, salesVar, variableExpense, fixedCost, qty, contrib, cmR,
        beRev, beQty, rev == 0 ? 0 : (rev - beRev) / rev, price, uVar, uCm,
        op == 0 ? 0 : contrib / op, op, skus,
        "边际贡献率=(销售收入-销售四项成本-变动费用池)/销售收入；变动费用池来自 fact_expense 关联 dim_expense_structure 后的变动成本/变动费用",
        ["fact_sales", "fact_expense", "dim_expense_structure"]);
}

app.MapGet("/api/cvp", async (string? period, string? company) =>
{
    try
    {
        using var db = Db();
        return Results.Ok(await ComputeCvp(db, period, company));
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ SKU 盈利分析 ============
// 管理口径：销售直接成本取销售表四项成本；制造费用按直接成本占比分摊；
// 营业税金及附加、管理、销售、财务费用按收入占比分摊。既保留直接贡献，也展示分摊后的经营利润。
app.MapGet("/api/sku-profitability", async (string? period, string? company) =>
{
    try
    {
        period = NormPeriod(period);
        var company2 = NormCompany(company);
        using var db = Db();
        var sw = Where(period, "订单时间");
        var ew = Where(period, "月份");
        var sc = CompanyAnd(company2);
        var ec = CompanyAnd(company2);

        var baseRows = (await db.QueryAsync<SkuProfitBase>($@"
            WITH product AS (
                SELECT
                    ""SKU2"",
                    MAX(NULLIF(NULLIF(TRIM(""中文名""),''),'#REF!')) AS product_name,
                    MAX(NULLIF(NULLIF(TRIM(""产品类别""),''),'#REF!')) AS product_category
                FROM dim_product
                GROUP BY ""SKU2""
            ), standard AS (
                SELECT ""SKU2"", MAX(""单位成本"")::float8 AS standard_unit_cost
                FROM fact_standard_cost
                GROUP BY ""SKU2""
            ), sales AS (
                SELECT
                    COALESCE(NULLIF(""SKU2"",''), NULLIF(""SKU"",''), '未编码') AS sku,
                    MAX(NULLIF(NULLIF(TRIM(""产品类别""),''),'#REF!')) AS category,
                    SUM(COALESCE(""数量"",0))::float8 AS qty,
                    SUM(COALESCE(""销售价格"",0))::float8 AS revenue,
                    SUM(COALESCE(""原单价"",0) * COALESCE(""数量"",0))::float8 AS original_revenue,
                    SUM(COALESCE(""直接材料"",0))::float8 AS material,
                    SUM(COALESCE(""委外加工"",0))::float8 AS outsourcing,
                    SUM(COALESCE(""机加人工"",0))::float8 AS machining,
                    SUM(COALESCE(""包装人工"",0))::float8 AS packaging,
                    MIN(COALESCE(""销售单价"",0))::float8 AS min_price,
                    MAX(COALESCE(""销售单价"",0))::float8 AS max_price,
                    COUNT(*)::bigint AS row_count,
                    COUNT(DISTINCT {YmExpr("订单时间")})::int AS active_months
                FROM fact_sales
                WHERE {sw}{sc}
                GROUP BY COALESCE(NULLIF(""SKU2"",''), NULLIF(""SKU"",''), '未编码')
            )
            SELECT
                s.sku AS Sku,
                COALESCE(p.product_name, s.sku) AS Name,
                COALESCE(s.category, p.product_category, '未分类') AS Category,
                s.qty AS Qty,
                s.revenue AS Revenue,
                s.original_revenue AS OriginalRevenue,
                s.material AS Material,
                s.outsourcing AS Outsourcing,
                s.machining AS Machining,
                s.packaging AS Packaging,
                s.min_price AS MinPrice,
                s.max_price AS MaxPrice,
                st.standard_unit_cost AS StandardUnitCost,
                s.row_count AS RowCount,
                s.active_months AS ActiveMonths
            FROM sales s
            LEFT JOIN product p ON p.""SKU2"" = s.sku
            LEFT JOIN standard st ON st.""SKU2"" = s.sku
            ORDER BY s.revenue DESC")).ToList();

        var expense = await db.QuerySingleAsync<SkuProfitExpense>($@"
            SELECT
                COALESCE(SUM(CASE WHEN ""一级科目""='制造费用' THEN ""金额"" ELSE 0 END),0)::float8 Manufacturing,
                COALESCE(SUM(CASE WHEN ""一级科目"" IN ('营业税金及附加','管理费用','销售费用','财务费用') THEN ""金额"" ELSE 0 END),0)::float8 PeriodExpense
            FROM fact_expense
            WHERE {ew}{ec}");

        var totalRevenue = baseRows.Sum(x => x.Revenue);
        var totalQty = baseRows.Sum(x => x.Qty);
        var totalDirectCost = baseRows.Sum(x => x.Material + x.Outsourcing + x.Machining + x.Packaging);

        var rows = baseRows.Select(x =>
        {
            var directCost = x.Material + x.Outsourcing + x.Machining + x.Packaging;
            var revenueShare = totalRevenue == 0 ? 0 : x.Revenue / totalRevenue;
            var costShare = totalDirectCost == 0 ? revenueShare : directCost / totalDirectCost;
            var allocatedManufacturing = expense.Manufacturing * costShare;
            var allocatedPeriodExpense = expense.PeriodExpense * revenueShare;
            var directContribution = x.Revenue - directCost;
            var grossProfit = directContribution - allocatedManufacturing;
            var operatingProfit = grossProfit - allocatedPeriodExpense;
            var unitRevenue = x.Qty == 0 ? 0 : x.Revenue / x.Qty;
            var unitDirectCost = x.Qty == 0 ? 0 : directCost / x.Qty;
            var standardVariance = x.StandardUnitCost.HasValue ? unitDirectCost - x.StandardUnitCost.Value : (double?)null;
            return new
            {
                sku = x.Sku,
                name = x.Name,
                category = x.Category,
                qty = x.Qty,
                revenue = x.Revenue,
                originalRevenue = x.OriginalRevenue,
                discountImpact = x.OriginalRevenue - x.Revenue,
                directCost,
                material = x.Material,
                outsourcing = x.Outsourcing,
                machining = x.Machining,
                packaging = x.Packaging,
                allocatedManufacturing,
                allocatedPeriodExpense,
                directContribution,
                directMargin = x.Revenue == 0 ? 0 : directContribution / x.Revenue,
                grossProfit,
                grossMargin = x.Revenue == 0 ? 0 : grossProfit / x.Revenue,
                operatingProfit,
                operatingMargin = x.Revenue == 0 ? 0 : operatingProfit / x.Revenue,
                unitRevenue,
                unitDirectCost,
                standardUnitCost = x.StandardUnitCost,
                standardVariance,
                standardVarianceRate = !x.StandardUnitCost.HasValue || x.StandardUnitCost.Value == 0 ? (double?)null : standardVariance / x.StandardUnitCost.Value,
                minPrice = x.MinPrice,
                maxPrice = x.MaxPrice,
                rowCount = x.RowCount,
                activeMonths = x.ActiveMonths,
                status = operatingProfit < 0 ? "亏损" : (x.Revenue == 0 || operatingProfit / x.Revenue < 0.05 ? "低利润" : "盈利")
            };
        }).OrderByDescending(x => x.operatingProfit).ToList();

        var monthlySales = (await db.QueryAsync<SkuProfitMonthlyBase>($@"
            SELECT
                {YmExpr("订单时间")} AS Ym,
                SUM(COALESCE(""销售价格"",0))::float8 AS Revenue,
                SUM(COALESCE(""数量"",0))::float8 AS Qty,
                SUM(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0))::float8 AS DirectCost,
                COUNT(DISTINCT COALESCE(NULLIF(""SKU2"",''), NULLIF(""SKU"",'')))::int AS SkuCount
            FROM fact_sales
            WHERE {sw}{sc}
            GROUP BY {YmExpr("订单时间")}
            HAVING {YmExpr("订单时间")} ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY Ym")).ToList();
        var monthlyExpenses = (await db.QueryAsync<SkuProfitMonthlyExpense>($@"
            SELECT
                {YmExpr("月份")} AS Ym,
                COALESCE(SUM(CASE WHEN ""一级科目""='制造费用' THEN ""金额"" ELSE 0 END),0)::float8 AS Manufacturing,
                COALESCE(SUM(CASE WHEN ""一级科目"" IN ('营业税金及附加','管理费用','销售费用','财务费用') THEN ""金额"" ELSE 0 END),0)::float8 AS PeriodExpense
            FROM fact_expense
            WHERE {ew}{ec}
            GROUP BY {YmExpr("月份")}")).ToDictionary(x => x.Ym, StringComparer.OrdinalIgnoreCase);
        var trend = monthlySales.Select(x =>
        {
            monthlyExpenses.TryGetValue(x.Ym, out var e);
            var manufacturing = e?.Manufacturing ?? 0;
            var periodExpense = e?.PeriodExpense ?? 0;
            var operatingProfit = x.Revenue - x.DirectCost - manufacturing - periodExpense;
            return new
            {
                ym = x.Ym,
                revenue = x.Revenue,
                qty = x.Qty,
                directCost = x.DirectCost,
                manufacturing,
                periodExpense,
                operatingProfit,
                operatingMargin = x.Revenue == 0 ? 0 : operatingProfit / x.Revenue,
                skuCount = x.SkuCount
            };
        }).ToList();

        var allocatedManufacturingTotal = rows.Sum(x => x.allocatedManufacturing);
        var allocatedPeriodExpenseTotal = rows.Sum(x => x.allocatedPeriodExpense);
        var totalDirectContribution = totalRevenue - totalDirectCost;
        var totalGrossProfit = rows.Sum(x => x.grossProfit);
        var totalOperatingProfit = rows.Sum(x => x.operatingProfit);
        var positiveProfit = rows.Where(x => x.operatingProfit > 0).Sum(x => x.operatingProfit);
        var top10Positive = rows.Where(x => x.operatingProfit > 0).Take(10).Sum(x => x.operatingProfit);
        return Results.Ok(new
        {
            period,
            company = company2,
            allocation = new
            {
                manufacturing = "制造费用按SKU直接成本占比分摊",
                periodExpense = "营业税金及附加、管理费用、销售费用、财务费用按SKU收入占比分摊"
            },
            summary = new
            {
                skuCount = rows.Count,
                profitableSkuCount = rows.Count(x => x.operatingProfit >= 0),
                lossSkuCount = rows.Count(x => x.operatingProfit < 0),
                revenue = totalRevenue,
                qty = totalQty,
                directCost = totalDirectCost,
                directContribution = totalDirectContribution,
                directMargin = totalRevenue == 0 ? 0 : totalDirectContribution / totalRevenue,
                manufacturing = allocatedManufacturingTotal,
                sourceManufacturing = expense.Manufacturing,
                unallocatedManufacturing = expense.Manufacturing - allocatedManufacturingTotal,
                grossProfit = totalGrossProfit,
                grossMargin = totalRevenue == 0 ? 0 : totalGrossProfit / totalRevenue,
                periodExpense = allocatedPeriodExpenseTotal,
                sourcePeriodExpense = expense.PeriodExpense,
                unallocatedPeriodExpense = expense.PeriodExpense - allocatedPeriodExpenseTotal,
                operatingProfit = totalOperatingProfit,
                operatingMargin = totalRevenue == 0 ? 0 : totalOperatingProfit / totalRevenue,
                lossAmount = -rows.Where(x => x.operatingProfit < 0).Sum(x => x.operatingProfit),
                top10ProfitConcentration = positiveProfit == 0 ? 0 : top10Positive / positiveProfit
            },
            rows,
            trend
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 生产成本分析 ============
app.MapGet("/api/production", async (string? period) =>
{
    try
    {
        period = NormPeriod(period); using var db = Db();
        var fw = Where(period, "日期");
        var payrollProductionRows = (await db.QueryAsync<PayrollProductionRow>(@"
            SELECT ""月份"" AS Month,
                   COALESCE(NULLIF(btrim(""用工性质""),''),'正式员工') AS EmploymentType,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='包装组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""应发工资"",0) + COALESCE(""单位社保"",0) + COALESCE(""单位公积金"",0)
                     ELSE 0 END),0)::float8 AS PackagingAmount,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='机加组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""应发工资"",0) + COALESCE(""单位社保"",0) + COALESCE(""单位公积金"",0)
                     ELSE 0 END),0)::float8 AS MachiningAmount,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='机加组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""总工时"",0)
                     ELSE 0 END),0)::float8 AS MachiningAttendanceHours,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='包装组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""总工时"",0)
                     ELSE 0 END),0)::float8 AS PackagingAttendanceHours
            FROM fact_payroll
            GROUP BY ""月份"", COALESCE(NULLIF(btrim(""用工性质""),''),'正式员工')")).ToList();
        var selectedPayrollYears = PeriodParts(period).Select(value => value[..4]).Distinct(StringComparer.Ordinal).ToList();
        string? payrollFallbackYear = selectedPayrollYears.Count == 1 ? selectedPayrollYears[0] : null;
        if (string.IsNullOrEmpty(payrollFallbackYear) && period == "all")
        {
            var receiptYears = (await db.QueryAsync<string>(@"
                SELECT DISTINCT substring(""日期"",1,4)
                FROM fact_finished_goods_receipt
                WHERE ""日期"" ~ '^\d{4}'
                ORDER BY 1")).ToList();
            if (receiptYears.Count == 1) payrollFallbackYear = receiptYears[0];
        }
        string? PayrollMonth(string? raw)
        {
            var value = (raw ?? "").Trim();
            var full = Regex.Match(value, @"^(?<year>20\d{2})[-/](?<month>\d{1,2})");
            if (full.Success) return $"{full.Groups["year"].Value}-{int.Parse(full.Groups["month"].Value):00}";
            var compact = Regex.Match(value, @"^(?<year>20\d{2})(?<month>\d{2})$");
            if (compact.Success) return $"{compact.Groups["year"].Value}-{compact.Groups["month"].Value}";
            var monthOnly = Regex.Match(value, @"^(?<month>\d{1,2})月$");
            if (monthOnly.Success && !string.IsNullOrEmpty(payrollFallbackYear))
                return $"{payrollFallbackYear}-{int.Parse(monthOnly.Groups["month"].Value):00}";
            return null;
        }
        var packagingByMonth = payrollProductionRows
            .Select(x => new { Ym = PayrollMonth(x.Month), Amount = x.PackagingAmount })
            .Where(x => x.Ym != null)
            .GroupBy(x => x.Ym!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.Ordinal);
        var payrollPools = payrollProductionRows
            .Select(x => new
            {
                Ym = PayrollMonth(x.Month),
                EmploymentType = NormalizeEmploymentType(x.EmploymentType),
                x.MachiningAmount,
                x.MachiningAttendanceHours
            })
            .Where(x => x.Ym != null)
            .GroupBy(x => (Month: x.Ym!, x.EmploymentType))
            .ToDictionary(
                g => g.Key,
                g => new PayrollLaborPool(g.Sum(x => x.MachiningAmount), g.Sum(x => x.MachiningAttendanceHours)));
        var packagingPayrollPools = payrollProductionRows
            .Select(x => new
            {
                Ym = PayrollMonth(x.Month),
                EmploymentType = NormalizeEmploymentType(x.EmploymentType),
                x.PackagingAmount,
                x.PackagingAttendanceHours
            })
            .Where(x => x.Ym != null)
            .GroupBy(x => (Month: x.Ym!, x.EmploymentType))
            .ToDictionary(
                g => g.Key,
                g => new PayrollLaborPool(g.Sum(x => x.PackagingAmount), g.Sum(x => x.PackagingAttendanceHours)));
        var machiningAttendanceByMonth = payrollPools
            .GroupBy(pair => pair.Key.Month, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(pair => pair.Value.AttendanceHours), StringComparer.Ordinal);
        var laborAllocationRows = (await db.QueryAsync<LaborAllocationRow>(@"
            SELECT f.""月份"" AS Month,
                   btrim(f.""来源分组"") AS SourceGroup,
                   COALESCE(NULLIF(btrim(f.""用工性质""),''),'正式员工') AS EmploymentType,
                   f.""工时去向编码"" AS ActivityCode,
                   d.""工时去向"" AS ActivityName,
                   d.""成本归属"" AS CostDestination,
                   d.""计入机加作业效率分母"" AS IncludeInMachining,
                   COALESCE(SUM(f.""分摊工时""),0)::float8 AS Hours
            FROM fact_labor_allocation f
            JOIN dim_labor_activity d ON d.""工时去向编码""=f.""工时去向编码""
            WHERE btrim(f.""来源归集"")='生产-直接人工'
              AND (btrim(f.""来源分组"")='机加组'
                   OR (btrim(f.""来源分组"")='包装组' AND f.""工时去向编码""='PACKAGING_NORMAL'))
            GROUP BY f.""月份"", btrim(f.""来源分组""), COALESCE(NULLIF(btrim(f.""用工性质""),''),'正式员工'), f.""工时去向编码"", d.""工时去向"", d.""成本归属"", d.""计入机加作业效率分母""
            ORDER BY f.""月份"", btrim(f.""来源分组""), COALESCE(NULLIF(btrim(f.""用工性质""),''),'正式员工'), MIN(d.""排序"")")).
            Select(row => row with { EmploymentType = NormalizeEmploymentType(row.EmploymentType) }).ToList();
        var machiningAllocationRows = laborAllocationRows.Where(x => x.SourceGroup == "机加组").ToList();
        var packagingNormalRows = laborAllocationRows
            .Where(x => x.SourceGroup == "包装组" && x.ActivityCode == "PACKAGING_NORMAL")
            .ToList();
        var allocationByPool = machiningAllocationRows
            .GroupBy(x => (x.Month, x.EmploymentType))
            .ToDictionary(g => g.Key, g => g.ToList());
        var packagingAllocationByPool = packagingNormalRows
            .GroupBy(x => (x.Month, x.EmploymentType))
            .ToDictionary(g => g.Key, g => g.ToList());
        static bool LaborPoolReconciled(PayrollLaborPool? payrollPool, double allocatedHours)
        {
            var attendance = payrollPool?.AttendanceHours ?? 0;
            return payrollPool != null
                && attendance > 0
                && Math.Abs(allocatedHours - attendance) <= Math.Max(1, attendance * 0.02);
        }
        var allocationHoursByPool = allocationByPool
            .ToDictionary(pair => pair.Key, pair => pair.Value.Sum(x => x.Hours));
        var packagingAllocationHoursByPool = packagingAllocationByPool
            .ToDictionary(pair => pair.Key, pair => pair.Value.Sum(x => x.Hours));
        var reconciledAllocationPools = allocationHoursByPool
            .Where(pair => LaborPoolReconciled(payrollPools.GetValueOrDefault(pair.Key), pair.Value))
            .Select(pair => pair.Key)
            .ToHashSet();
        var reconciledPackagingAllocationPools = packagingAllocationHoursByPool
            .Where(pair => LaborPoolReconciled(packagingPayrollPools.GetValueOrDefault(pair.Key), pair.Value))
            .Select(pair => pair.Key)
            .ToHashSet();
        double SumSelected(IReadOnlyDictionary<string, double> values) => values
            .Where(pair => period == "all" || PeriodIncludes(period, pair.Key))
            .Sum(pair => pair.Value);
        static void AddMonth(IDictionary<string, double> values, string month, double amount) =>
            values[month] = values.TryGetValue(month, out var current) ? current + amount : amount;
        var directMachiningHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var packagingSupportHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var sampleHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var otherHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var allocatedHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var adjustedMachiningLaborByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var packagingSupportCostByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var sampleCostByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var otherCostByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var packagingNormalHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var appliedPackagingNormalHoursByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var packagingNormalCostByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var directMachiningHoursByPool = new Dictionary<(string Month, string EmploymentType), double>();
        foreach (var pair in allocationByPool)
        {
            var month = pair.Key.Month;
            var rows = pair.Value;
            var payrollPool = payrollPools.GetValueOrDefault(pair.Key);
            var attendance = payrollPool?.AttendanceHours ?? 0;
            var hourlyCost = attendance > 0 ? (payrollPool?.Amount ?? 0) / attendance : 0;
            var directHours = rows.Where(x => x.IncludeInMachining).Sum(x => x.Hours);
            var supportHours = rows.Where(x => x.ActivityCode == "PACKAGING_SUPPORT").Sum(x => x.Hours);
            var sampleHoursForMonth = rows.Where(x => x.CostDestination == "试制打样").Sum(x => x.Hours);
            var totalHours = rows.Sum(x => x.Hours);
            var otherHoursForMonth = Math.Max(0, totalHours - directHours - supportHours - sampleHoursForMonth);
            directMachiningHoursByPool[pair.Key] = directHours;
            AddMonth(allocatedHoursByMonth, month, totalHours);
            if (!reconciledAllocationPools.Contains(pair.Key)) continue;
            AddMonth(directMachiningHoursByMonth, month, directHours);
            AddMonth(packagingSupportHoursByMonth, month, supportHours);
            AddMonth(sampleHoursByMonth, month, sampleHoursForMonth);
            AddMonth(otherHoursByMonth, month, otherHoursForMonth);
            AddMonth(adjustedMachiningLaborByMonth, month, directHours * hourlyCost);
            AddMonth(packagingSupportCostByMonth, month, supportHours * hourlyCost);
            AddMonth(sampleCostByMonth, month, sampleHoursForMonth * hourlyCost);
            AddMonth(otherCostByMonth, month, otherHoursForMonth * hourlyCost);
        }
        foreach (var pair in payrollPools)
            if (!reconciledAllocationPools.Contains(pair.Key)) AddMonth(adjustedMachiningLaborByMonth, pair.Key.Month, pair.Value.Amount);
        foreach (var pair in packagingAllocationByPool)
        {
            var payrollPool = packagingPayrollPools.GetValueOrDefault(pair.Key);
            var attendance = payrollPool?.AttendanceHours ?? 0;
            var hourlyCost = attendance > 0 ? (payrollPool?.Amount ?? 0) / attendance : 0;
            var hours = pair.Value.Sum(x => x.Hours);
            AddMonth(packagingNormalHoursByMonth, pair.Key.Month, hours);
            if (!reconciledPackagingAllocationPools.Contains(pair.Key)) continue;
            AddMonth(appliedPackagingNormalHoursByMonth, pair.Key.Month, hours);
            AddMonth(packagingNormalCostByMonth, pair.Key.Month, hours * hourlyCost);
        }

        var packagingLabor = SumSelected(packagingByMonth) + SumSelected(packagingSupportCostByMonth);
        var machiningLabor = SumSelected(adjustedMachiningLaborByMonth);
        var machiningAttendanceHours = SumSelected(machiningAttendanceByMonth);
        var selectedAllocationPools = allocationByPool.Keys
            .Where(key => period == "all" || PeriodIncludes(period, key.Month))
            .ToHashSet();
        var selectedPayrollPools = payrollPools
            .Where(pair => (pair.Value.AttendanceHours > 0 || Math.Abs(pair.Value.Amount) > 0.000001)
                && (period == "all" || PeriodIncludes(period, pair.Key.Month)))
            .Select(pair => pair.Key)
            .ToHashSet();
        var selectedReconciledAllocationPools = reconciledAllocationPools
            .Where(key => period == "all" || PeriodIncludes(period, key.Month))
            .ToHashSet();
        var selectedAllocationMonths = selectedAllocationPools
            .Select(key => key.Month)
            .ToHashSet(StringComparer.Ordinal);
        var allocationPoolReconciliation = selectedPayrollPools
            .Union(selectedAllocationPools)
            .OrderBy(key => key.Month, StringComparer.Ordinal)
            .ThenBy(key => key.EmploymentType, StringComparer.Ordinal)
            .Select(key =>
            {
                var attendance = payrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0;
                var poolAllocatedHours = allocationHoursByPool.GetValueOrDefault(key);
                return new
                {
                    month = key.Month,
                    employmentType = key.EmploymentType,
                    hasPayroll = selectedPayrollPools.Contains(key),
                    configured = selectedAllocationPools.Contains(key),
                    reconciled = selectedReconciledAllocationPools.Contains(key),
                    attendanceHours = attendance,
                    allocatedHours = poolAllocatedHours,
                    gapHours = poolAllocatedHours - attendance,
                    toleranceHours = attendance <= 0 ? 0 : Math.Max(1, attendance * 0.02)
                };
            })
            .ToList();
        var allocationApplied = selectedReconciledAllocationPools.Count > 0;
        var fallbackMonths = selectedPayrollPools
            .Where(key => !selectedReconciledAllocationPools.Contains(key))
            .Select(key => key.Month)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var coveredAttendanceHours = selectedPayrollPools.Sum(key => payrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0);
        var allocatedHours = SumSelected(allocatedHoursByMonth);
        var directMachiningHours = SumSelected(directMachiningHoursByMonth);
        var packagingSupportHours = SumSelected(packagingSupportHoursByMonth);
        var sampleHours = SumSelected(sampleHoursByMonth);
        var otherHours = SumSelected(otherHoursByMonth);
        var effectiveMachiningHours = selectedPayrollPools
            .Sum(key => selectedReconciledAllocationPools.Contains(key)
                ? directMachiningHoursByPool.GetValueOrDefault(key)
                : payrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0);
        var allocationGapHours = allocatedHours - coveredAttendanceHours;
        var allocationCoverageRate = coveredAttendanceHours <= 0 ? (double?)null : allocatedHours / coveredAttendanceHours;
        var allocationComplete = selectedAllocationPools.Count > 0
            && allocationPoolReconciliation.Count > 0
            && allocationPoolReconciliation.All(pool => pool.reconciled);
        var sourceMachiningPayrollCost = selectedPayrollPools
            .Sum(key => payrollPools.GetValueOrDefault(key)?.Amount ?? 0);
        var fallbackMachiningPayrollCost = selectedPayrollPools
            .Where(key => !selectedReconciledAllocationPools.Contains(key))
            .Sum(key => payrollPools.GetValueOrDefault(key)?.Amount ?? 0);
        var selectedPackagingAllocationPools = packagingAllocationByPool.Keys
            .Where(key => period == "all" || PeriodIncludes(period, key.Month))
            .ToHashSet();
        var selectedPackagingPayrollPools = packagingPayrollPools
            .Where(pair => (pair.Value.AttendanceHours > 0 || Math.Abs(pair.Value.Amount) > 0.000001)
                && (period == "all" || PeriodIncludes(period, pair.Key.Month)))
            .Select(pair => pair.Key)
            .ToHashSet();
        var selectedReconciledPackagingAllocationPools = reconciledPackagingAllocationPools
            .Where(key => period == "all" || PeriodIncludes(period, key.Month))
            .ToHashSet();
        var packagingPoolReconciliation = selectedPackagingPayrollPools
            .Union(selectedPackagingAllocationPools)
            .OrderBy(key => key.Month, StringComparer.Ordinal)
            .ThenBy(key => key.EmploymentType, StringComparer.Ordinal)
            .Select(key =>
            {
                var attendance = packagingPayrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0;
                var poolAllocatedHours = packagingAllocationHoursByPool.GetValueOrDefault(key);
                return new
                {
                    month = key.Month,
                    employmentType = key.EmploymentType,
                    hasPayroll = selectedPackagingPayrollPools.Contains(key),
                    configured = selectedPackagingAllocationPools.Contains(key),
                    reconciled = selectedReconciledPackagingAllocationPools.Contains(key),
                    attendanceHours = attendance,
                    allocatedHours = poolAllocatedHours,
                    gapHours = poolAllocatedHours - attendance,
                    toleranceHours = attendance <= 0 ? 0 : Math.Max(1, attendance * 0.02)
                };
            })
            .ToList();
        var packagingCoveredAttendanceHours = selectedPackagingPayrollPools
            .Sum(key => packagingPayrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0);
        var packagingAllocatedHours = SumSelected(packagingNormalHoursByMonth);
        var appliedPackagingNormalHours = SumSelected(appliedPackagingNormalHoursByMonth);
        var packagingGapHours = packagingAllocatedHours - packagingCoveredAttendanceHours;
        var packagingFallbackMonths = selectedPackagingPayrollPools
            .Where(key => !selectedReconciledPackagingAllocationPools.Contains(key))
            .Select(key => key.Month)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var packagingCoverageRate = packagingCoveredAttendanceHours <= 0
            ? (double?)null
            : packagingAllocatedHours / packagingCoveredAttendanceHours;
        var packagingAllocationComplete = selectedPackagingAllocationPools.Count > 0
            && packagingPoolReconciliation.Count > 0
            && packagingPoolReconciliation.All(pool => pool.reconciled);
        var payrollMonthYearAmbiguous = string.IsNullOrEmpty(payrollFallbackYear)
            && payrollProductionRows.Any(x => Regex.IsMatch((x.Month ?? "").Trim(), @"^\d{1,2}月$"));
        const string share = @"CASE
            WHEN COALESCE(""生产入库"",0) + COALESCE(""委外进货"",0) > 0
            THEN COALESCE(""生产入库"",0)::float8 / (COALESCE(""生产入库"",0) + COALESCE(""委外进货"",0))
            ELSE 0 END";
        const string productPriceCtes = @"
            product_by_sku AS (
                SELECT ""SKU"", MAX(""未税单价"")::float8 UnitPrice
                FROM dim_product WHERE COALESCE(""SKU"",'')<>'' GROUP BY ""SKU""
            ), product_by_code AS (
                SELECT ""品号"", MAX(""未税单价"")::float8 UnitPrice
                FROM dim_product WHERE COALESCE(""品号"",'')<>'' GROUP BY ""品号""
            ), product_by_sku2 AS (
                SELECT ""SKU2"", MAX(""未税单价"")::float8 UnitPrice
                FROM dim_product WHERE COALESCE(""SKU2"",'')<>'' GROUP BY ""SKU2""
            )";

        var finished = await db.QuerySingleAsync<ProductionReceiptSummary>($@"
            WITH {productPriceCtes}, priced AS (
                SELECT r.*,
                       COALESCE(ps.UnitPrice, pc.UnitPrice, ps2.UnitPrice) AS TaxExclusivePrice
                FROM fact_finished_goods_receipt r
                LEFT JOIN product_by_sku ps ON r.""品名""=ps.""SKU""
                LEFT JOIN product_by_code pc ON r.""产品品号""=pc.""品号""
                LEFT JOIN product_by_sku2 ps2 ON r.""SKU2""=ps2.""SKU2""
                WHERE {fw.Replace("\"日期\"", "r.\"日期\"")}
            )
            SELECT
                COALESCE(SUM(COALESCE(""生产入库"",0) * COALESCE(TaxExclusivePrice,0)),0)::float8 OutputValue,
                COALESCE(SUM(""生产入库""),0)::float8 ReceiptQty,
                COALESCE(SUM(COALESCE(""材料成本"",0) * ({share})),0)::float8 DirectMaterial,
                COALESCE(SUM(COALESCE(""加工费用"",0) * ({share})),0)::float8 Outsourcing,
                0::float8 PackagingLabor,
                0::float8 MachiningLabor,
                COALESCE(SUM(CASE WHEN TaxExclusivePrice IS NOT NULL THEN ""生产入库"" ELSE 0 END),0)::float8 PriceMatchedQty,
                COALESCE(SUM(CASE WHEN TaxExclusivePrice IS NULL THEN ""生产入库"" ELSE 0 END),0)::float8 PriceUnmatchedQty
            FROM priced");

        var semiFinished = await db.QuerySingleAsync<ProductionReceiptSummary>($@"
            SELECT
                COALESCE(SUM(COALESCE(""生产入库"",0) * COALESCE(""单位生产成本"",0)),0)::float8 OutputValue,
                COALESCE(SUM(""生产入库""),0)::float8 ReceiptQty,
                COALESCE(SUM(COALESCE(""材料成本"",0) * ({share})),0)::float8 DirectMaterial,
                0::float8 Outsourcing,
                0::float8 PackagingLabor,
                0::float8 MachiningLabor,
                0::float8 PriceMatchedQty,
                0::float8 PriceUnmatchedQty
            FROM fact_semi_finished_receipt WHERE {fw}");

        var efficiencyBase = (await db.QueryAsync<ProductionEfficiencyBase>($@"
            WITH unit_hours AS (
                SELECT btrim(""元件品号"") ComponentCode,
                       COALESCE(SUM(COALESCE(""单位工时"",0)),0)::float8 UnitHours
                FROM dim_standard_hours
                WHERE COALESCE(btrim(""元件品号""),'')<>''
                GROUP BY btrim(""元件品号"")
            )
            SELECT {YmExpr("日期").Replace("\"日期\"", "r.\"日期\"")} Ym,
                   COALESCE(SUM(COALESCE(r.""生产入库"",0)::float8 * COALESCE(h.UnitHours,0)),0)::float8 StandardHours,
                   COALESCE(SUM(CASE WHEN h.ComponentCode IS NOT NULL THEN COALESCE(r.""生产入库"",0) ELSE 0 END),0)::float8 MatchedQty,
                   COALESCE(SUM(CASE WHEN h.ComponentCode IS NULL THEN COALESCE(r.""生产入库"",0) ELSE 0 END),0)::float8 UnmatchedQty
            FROM fact_semi_finished_receipt r
            LEFT JOIN unit_hours h ON btrim(r.""产品品号"")=h.ComponentCode
            WHERE {fw.Replace("\"日期\"", "r.\"日期\"")}
              AND COALESCE(r.""生产入库"",0)>0
            GROUP BY 1
            ORDER BY 1")).ToList();
        var standardHours = efficiencyBase.Sum(x => x.StandardHours);
        var standardMatchedQty = efficiencyBase.Sum(x => x.MatchedQty);
        var standardUnmatchedQty = efficiencyBase.Sum(x => x.UnmatchedQty);
        var overallEfficiencyRate = machiningAttendanceHours <= 0 ? (double?)null : standardHours / machiningAttendanceHours;
        var efficiencyRate = effectiveMachiningHours <= 0 ? (double?)null : standardHours / effectiveMachiningHours;
        var efficiencyPeriods = efficiencyBase.Select(x => x.Ym)
            .Concat(machiningAttendanceByMonth.Keys.Where(ym => PeriodIncludes(period, ym)))
            .Concat(selectedAllocationMonths)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(ym => ym, StringComparer.Ordinal)
            .ToList();
        var efficiencyTrend = efficiencyPeriods.Select(ym =>
        {
            var standard = efficiencyBase.FirstOrDefault(x => x.Ym == ym)?.StandardHours ?? 0;
            var attendance = machiningAttendanceByMonth.GetValueOrDefault(ym);
            var monthAllocationPools = allocationByPool.Keys.Where(key => key.Month == ym).ToHashSet();
            var monthPayrollPools = payrollPools
                .Where(pair => pair.Key.Month == ym
                    && (pair.Value.AttendanceHours > 0 || Math.Abs(pair.Value.Amount) > 0.000001))
                .Select(pair => pair.Key)
                .ToHashSet();
            var monthReconciledPools = reconciledAllocationPools
                .Where(key => key.Month == ym)
                .ToHashSet();
            var monthAllocationApplied = monthReconciledPools.Count > 0;
            var productionHours = monthPayrollPools
                .Sum(key => monthReconciledPools.Contains(key)
                    ? directMachiningHoursByPool.GetValueOrDefault(key)
                    : payrollPools.GetValueOrDefault(key)?.AttendanceHours ?? 0);
            return new
            {
                ym,
                standardHours = standard,
                attendanceHours = attendance,
                productionHours,
                allocationConfigured = monthAllocationPools.Count > 0,
                allocationApplied = monthAllocationApplied,
                efficiencyRate = productionHours <= 0 ? (double?)null : standard / productionHours,
                overallEfficiencyRate = attendance <= 0 ? (double?)null : standard / attendance
            };
        }).ToList();
        var allocationBreakdown = machiningAllocationRows
            .Where(x => period == "all" || PeriodIncludes(period, x.Month))
            .Where(x => reconciledAllocationPools.Contains((x.Month, x.EmploymentType)))
            .GroupBy(x => new { x.EmploymentType, x.ActivityCode, x.ActivityName, x.CostDestination, x.IncludeInMachining })
            .Select(group => new
            {
                employmentType = group.Key.EmploymentType,
                activityCode = group.Key.ActivityCode,
                activityName = group.Key.ActivityName,
                costDestination = group.Key.CostDestination,
                includeInMachining = group.Key.IncludeInMachining,
                hours = group.Sum(x => x.Hours),
                laborCost = group.Sum(x =>
                {
                    var payrollPool = payrollPools.GetValueOrDefault((x.Month, x.EmploymentType));
                    var attendance = payrollPool?.AttendanceHours ?? 0;
                    return attendance <= 0 ? 0 : x.Hours * (payrollPool?.Amount ?? 0) / attendance;
                })
            })
            .OrderByDescending(x => x.hours)
            .ToList();
        var packagingAllocationBreakdown = packagingNormalRows
            .Where(x => period == "all" || PeriodIncludes(period, x.Month))
            .Where(x => reconciledPackagingAllocationPools.Contains((x.Month, x.EmploymentType)))
            .GroupBy(x => new { x.SourceGroup, x.EmploymentType, x.ActivityCode, x.ActivityName, x.CostDestination })
            .Select(group => new
            {
                sourceGroup = group.Key.SourceGroup,
                employmentType = group.Key.EmploymentType,
                activityCode = group.Key.ActivityCode,
                activityName = group.Key.ActivityName,
                costDestination = group.Key.CostDestination,
                hours = group.Sum(x => x.Hours),
                laborCost = group.Sum(x =>
                {
                    var payrollPool = packagingPayrollPools.GetValueOrDefault((x.Month, x.EmploymentType));
                    var attendance = payrollPool?.AttendanceHours ?? 0;
                    return attendance <= 0 ? 0 : x.Hours * (payrollPool?.Amount ?? 0) / attendance;
                })
            })
            .OrderByDescending(x => x.hours)
            .ToList();

        var trendBase = (await db.QueryAsync<ProductionValueTrend>($@"
            WITH {productPriceCtes}, priced_finished AS (
                SELECT r.*,
                       COALESCE(ps.UnitPrice, pc.UnitPrice, ps2.UnitPrice) AS TaxExclusivePrice
                FROM fact_finished_goods_receipt r
                LEFT JOIN product_by_sku ps ON r.""品名""=ps.""SKU""
                LEFT JOIN product_by_code pc ON r.""产品品号""=pc.""品号""
                LEFT JOIN product_by_sku2 ps2 ON r.""SKU2""=ps2.""SKU2""
                WHERE {fw.Replace("\"日期\"", "r.\"日期\"")}
            ), finished AS (
                SELECT {YmExpr("日期")} Ym,
                       SUM(COALESCE(""生产入库"",0) * COALESCE(TaxExclusivePrice,0))::float8 FinishedOutputValue,
                       SUM(COALESCE(""材料成本"",0) * ({share}))::float8 FinishedDirectMaterial,
                       SUM(COALESCE(""加工费用"",0) * ({share}))::float8 FinishedOutsourcing,
                       0::float8 FinishedPackagingLabor
                FROM priced_finished GROUP BY 1
            ), semi AS (
                SELECT {YmExpr("日期")} Ym,
                       SUM(COALESCE(""生产入库"",0) * COALESCE(""单位生产成本"",0))::float8 SemiOutputValue,
                       SUM(COALESCE(""材料成本"",0) * ({share}))::float8 SemiDirectMaterial,
                       0::float8 SemiMachiningLabor
                FROM fact_semi_finished_receipt WHERE {fw} GROUP BY 1
            )
            SELECT COALESCE(f.Ym,s.Ym) Ym,
                   COALESCE(f.FinishedOutputValue,0)::float8 FinishedOutputValue,
                   COALESCE(f.FinishedDirectMaterial,0)::float8 FinishedDirectMaterial,
                   COALESCE(f.FinishedOutsourcing,0)::float8 FinishedOutsourcing,
                   COALESCE(f.FinishedPackagingLabor,0)::float8 FinishedPackagingLabor,
                   COALESCE(s.SemiOutputValue,0)::float8 SemiOutputValue,
                   COALESCE(s.SemiDirectMaterial,0)::float8 SemiDirectMaterial,
                   COALESCE(s.SemiMachiningLabor,0)::float8 SemiMachiningLabor
            FROM finished f FULL JOIN semi s ON f.Ym=s.Ym
            WHERE COALESCE(f.Ym,s.Ym) IS NOT NULL ORDER BY Ym")).ToList();
        var trend = trendBase.Select(x => new ProductionValueTrend(
            x.Ym,
            x.FinishedOutputValue,
            x.FinishedDirectMaterial,
            x.FinishedOutsourcing,
            packagingByMonth.GetValueOrDefault(x.Ym) + packagingSupportCostByMonth.GetValueOrDefault(x.Ym),
            x.SemiOutputValue,
            x.SemiDirectMaterial,
            adjustedMachiningLaborByMonth.GetValueOrDefault(x.Ym))).ToList();

        return Results.Ok(new
        {
            period,
            finishedGoods = new
            {
                outputValue = finished.OutputValue,
                receiptQty = finished.ReceiptQty,
                directMaterial = finished.DirectMaterial,
                outsourcing = finished.Outsourcing,
                packagingLabor,
                priceMatchedQty = finished.PriceMatchedQty,
                priceUnmatchedQty = finished.PriceUnmatchedQty,
                priceMatchRate = finished.ReceiptQty == 0 ? 0 : finished.PriceMatchedQty / finished.ReceiptQty
            },
            semiFinished = new
            {
                outputValue = semiFinished.OutputValue,
                receiptQty = semiFinished.ReceiptQty,
                directMaterial = semiFinished.DirectMaterial,
                machiningLabor
            },
            efficiency = new
            {
                standardHours,
                attendanceHours = machiningAttendanceHours,
                productionHours = effectiveMachiningHours,
                efficiencyRate,
                overallEfficiencyRate,
                hoursGap = standardHours - effectiveMachiningHours,
                attendanceGap = standardHours - machiningAttendanceHours,
                matchedReceiptQty = standardMatchedQty,
                unmatchedReceiptQty = standardUnmatchedQty,
                standardMatchRate = semiFinished.ReceiptQty == 0 ? 0 : standardMatchedQty / semiFinished.ReceiptQty,
                trend = efficiencyTrend
            },
            laborAllocation = new
            {
                configured = selectedAllocationPools.Count > 0,
                applied = allocationApplied,
                complete = allocationComplete,
                configuredMonths = selectedAllocationMonths.Count,
                coveredMonths = selectedReconciledAllocationPools.Select(key => key.Month).Distinct(StringComparer.Ordinal).Count(),
                configuredPools = selectedAllocationPools.Count,
                reconciledPools = selectedReconciledAllocationPools.Count,
                pendingPools = allocationPoolReconciliation.Count(pool => !pool.reconciled),
                fallbackMonths,
                allocatedHours,
                coveredAttendanceHours,
                gapHours = allocationGapHours,
                coverageRate = allocationCoverageRate,
                directMachiningHours,
                packagingSupportHours,
                sampleHours,
                otherHours,
                packagingSupportCost = SumSelected(packagingSupportCostByMonth),
                sampleCost = SumSelected(sampleCostByMonth),
                otherCost = SumSelected(otherCostByMonth),
                sourcePayrollCost = sourceMachiningPayrollCost,
                fallbackPayrollCost = fallbackMachiningPayrollCost,
                pools = allocationPoolReconciliation,
                breakdown = allocationBreakdown
            },
            packagingAllocation = new
            {
                configured = selectedPackagingAllocationPools.Count > 0,
                applied = selectedReconciledPackagingAllocationPools.Count > 0,
                complete = packagingAllocationComplete,
                configuredMonths = selectedPackagingAllocationPools.Select(key => key.Month).Distinct(StringComparer.Ordinal).Count(),
                coveredMonths = selectedReconciledPackagingAllocationPools.Select(key => key.Month).Distinct(StringComparer.Ordinal).Count(),
                configuredPools = selectedPackagingAllocationPools.Count,
                reconciledPools = selectedReconciledPackagingAllocationPools.Count,
                pendingPools = packagingPoolReconciliation.Count(pool => !pool.reconciled),
                fallbackMonths = packagingFallbackMonths,
                allocatedHours = packagingAllocatedHours,
                coveredAttendanceHours = packagingCoveredAttendanceHours,
                gapHours = packagingGapHours,
                coverageRate = packagingCoverageRate,
                normalProductionHours = appliedPackagingNormalHours,
                normalProductionCost = SumSelected(packagingNormalCostByMonth),
                includedInPackagingLabor = true,
                addedAgainToPackagingLabor = false,
                pools = packagingPoolReconciliation,
                breakdown = packagingAllocationBreakdown
            },
            trend,
            payrollMonthYearAmbiguous,
            calculation = "成品与半成品入库数量均只取生产入库列，委外进货不计入；机加人工先取薪资表中机加组、生产-直接人工的企业负担总额。人工工时分摊按月份＋用工性质逐池勾稽，只有分摊工时与同池薪资出勤工时差异不超过 MAX(1小时,2%) 的池才生效并按小时人工成本重分配：机加正常生产/返工计入半成品机加人工，机加组包装支援转入成品包装人工，打样及其他工时单独披露；未维护、未勾稽完整或缺少薪资的池整池回退旧口径，不允许跨月份或用工性质抵消。包装组本组正常生产使用 PACKAGING_NORMAL，成本属于包装组薪资基础额，仅作去向与逐池勾稽展示，不重复增加包装人工。生产效率=标准应耗工时÷已勾稽分摊池的机加作业工时加回退池的薪资出勤工时。材料/加工等入库成本按生产入库数量占生产入库+委外进货的比例归集"
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 委外付款 ============
app.MapGet("/api/outsourcing-payment", async (HttpContext httpCtx, string? period, bool? includeDetails) =>
{
    try
    {
        period = NormPeriod(period);
        using var db = Db();
        var scopePolicy = DataScopeGuard.Current(httpCtx);
        var sitePrefix = scopePolicy.Kind == DataScopeKind.Site ? scopePolicy.Value + "%" : null;
        var siteAnd = sitePrefix == null ? "" : " AND o.\"仓库名称\" LIKE @sitePrefix";
        var scopeParams = new { sitePrefix };
        var ow = Where(period, "验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"") + siteAnd;

        var rows = (await db.QueryAsync($@"
            WITH cost AS (
                SELECT ""元件品号"", MAX(""合计"")::float8 unit_cost
                FROM fact_semi_finished_cost
                GROUP BY ""元件品号""
            ),
            unit_weights AS (
                SELECT ""品名"", MAX(""重量"")::float8 AS unit_weight
                FROM dim_outsourcing_weight
                GROUP BY ""品名""
            ),
            process_names AS (
                SELECT DISTINCT ON (""工艺编号"")
                    ""工艺编号"",
                    ""项目名称""
                FROM dim_outsourcing_price
                WHERE NULLIF(""项目名称"", '') IS NOT NULL
                ORDER BY ""工艺编号"", to_date(""生效日期"", 'YYYY-MM-DD') DESC
            ),
            priced AS (
                SELECT
                    {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ym,
                    o.""委外供应商"" AS supplier_code,
                    COALESCE(NULLIF(o.""供应商简称"", ''), o.""委外供应商"") AS supplier_name,
                    o.""工艺""::text AS process_code,
                    COALESCE(pn.""项目名称"", p.""项目名称"", o.""工艺""::text) AS process_name,
                    COALESCE(p.""单价"", o.""委外单价"", 0)::float8 AS effective_price,
                    o.""委外单价""::float8 AS document_price,
                    COALESCE(o.""计价数量"", 0)::float8 AS bill_qty,
                    COALESCE(o.""验收/退货数量"", 0)::float8 AS receipt_qty,
                    COALESCE(o.""原币金额合计"", 0)::float8 AS original_amount_with_tax,
                    COALESCE(w.unit_weight, 0)::float8 AS unit_weight,
                    COALESCE(o.""报废数量"", 0)::float8 AS scrap_qty,
                    COALESCE(c.unit_cost, 0)::float8 AS scrap_unit_cost,
                    CASE WHEN o.""异动别""='退货' THEN -1 ELSE 1 END AS sign
                FROM fact_outsourcing_receipt o
                LEFT JOIN LATERAL (
                    SELECT p.""项目名称"", p.""单价"", p.""生效日期""
                    FROM dim_outsourcing_price p
                    WHERE p.""工艺编号"" = o.""工艺""
                      AND p.""委外供应商"" = o.""委外供应商""
                      AND to_date(p.""生效日期"", 'YYYY-MM-DD') <= to_date(o.""验收/退货日"", 'YYYY-MM-DD')
                    ORDER BY to_date(p.""生效日期"", 'YYYY-MM-DD') DESC
                    LIMIT 1
                ) p ON true
                LEFT JOIN process_names pn ON pn.""工艺编号"" = o.""工艺""
                LEFT JOIN unit_weights w ON w.""品名"" = o.""品名""
                LEFT JOIN cost c ON o.""品号"" = c.""元件品号""
                WHERE {ow}
            )
            SELECT
                ym,
                supplier_code AS ""supplierCode"",
                supplier_name AS ""supplierName"",
                process_code AS ""processCode"",
                process_name AS ""processName"",
                COALESCE(SUM(sign * bill_qty),0)::float8 AS ""billQty"",
                COALESCE(SUM(sign * receipt_qty),0)::float8 AS ""receiptQty"",
                COALESCE(SUM(sign * unit_weight * receipt_qty),0)::float8 AS ""chargeWeight"",
                COALESCE(SUM(scrap_qty),0)::float8 AS ""scrapQty"",
                COALESCE(SUM(sign * unit_weight * effective_price * receipt_qty),0)::float8 AS ""payable"",
                COALESCE(SUM(sign * original_amount_with_tax),0)::float8 AS ""originalAmountWithTax"",
                COALESCE(SUM(scrap_qty * scrap_unit_cost),0)::float8 AS ""deduct"",
                COALESCE(SUM(sign * unit_weight * effective_price * receipt_qty) - SUM(scrap_qty * scrap_unit_cost),0)::float8 AS ""netPayable"",
                COALESCE(AVG(NULLIF(effective_price,0)),0)::float8 AS ""avgEffectivePrice"",
                COALESCE(AVG(NULLIF(document_price,0)),0)::float8 AS ""avgDocumentPrice"",
                COUNT(*)::int AS ""rowCount""
            FROM priced
            GROUP BY ym, supplier_code, supplier_name, process_code, process_name
            ORDER BY ym DESC, ""payable"" DESC, supplier_name, process_name", scopeParams)).ToList();

        var unmatchedPrices = (await db.QueryAsync($@"
            WITH process_names AS (
                SELECT DISTINCT ON (""工艺编号"")
                    ""工艺编号"",
                    ""项目名称""
                FROM dim_outsourcing_price
                WHERE NULLIF(""项目名称"", '') IS NOT NULL
                ORDER BY ""工艺编号"", to_date(""生效日期"", 'YYYY-MM-DD') DESC
            ),
            unit_weights AS (
                SELECT ""品名"", MAX(""重量"")::float8 AS unit_weight
                FROM dim_outsourcing_weight
                GROUP BY ""品名""
            ),
            unmatched AS (
                SELECT
                    {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ym,
                    o.""品号"" AS sku_code,
                    COALESCE(NULLIF(o.""品名"", ''), o.""品号"") AS sku_name,
                    COALESCE(NULLIF(o.""规格"", ''), '') AS spec,
                    o.""委外供应商"" AS supplier_code,
                    COALESCE(NULLIF(o.""供应商简称"", ''), o.""委外供应商"") AS supplier_name,
                    o.""工艺""::text AS process_code,
                    COALESCE(pn.""项目名称"", o.""工艺""::text) AS process_name,
                    o.""验收/退货日"" AS receipt_date,
                    COALESCE(o.""计价数量"", 0)::float8 AS bill_qty,
                    COALESCE(o.""验收/退货数量"", 0)::float8 AS receipt_qty,
                    COALESCE(w.unit_weight, 0)::float8 AS unit_weight,
                    CASE WHEN w.unit_weight IS NULL THEN 1 ELSE 0 END AS missing_weight,
                    COALESCE(o.""委外单价"", 0)::float8 AS document_price,
                    CASE WHEN o.""异动别""='退货' THEN -1 ELSE 1 END AS sign,
                    COALESCE(catalog.catalog_count, 0) AS catalog_count,
                    catalog.next_effective_date
                FROM fact_outsourcing_receipt o
                LEFT JOIN LATERAL (
                    SELECT p.""单价""
                    FROM dim_outsourcing_price p
                    WHERE p.""工艺编号"" = o.""工艺""
                      AND p.""委外供应商"" = o.""委外供应商""
                      AND to_date(p.""生效日期"", 'YYYY-MM-DD') <= to_date(o.""验收/退货日"", 'YYYY-MM-DD')
                    ORDER BY to_date(p.""生效日期"", 'YYYY-MM-DD') DESC
                    LIMIT 1
                ) p ON true
                LEFT JOIN LATERAL (
                    SELECT
                        COUNT(*)::int AS catalog_count,
                        MIN(to_date(cp.""生效日期"", 'YYYY-MM-DD')) FILTER (
                            WHERE to_date(cp.""生效日期"", 'YYYY-MM-DD') > to_date(o.""验收/退货日"", 'YYYY-MM-DD')
                        ) AS next_effective_date
                    FROM dim_outsourcing_price cp
                    WHERE cp.""工艺编号"" = o.""工艺""
                      AND cp.""委外供应商"" = o.""委外供应商""
                ) catalog ON true
                LEFT JOIN process_names pn ON pn.""工艺编号"" = o.""工艺""
                LEFT JOIN unit_weights w ON w.""品名"" = o.""品名""
                WHERE {ow}
                  AND (p.""单价"" IS NULL OR w.unit_weight IS NULL)
            )
            SELECT
                ym,
                sku_code AS ""skuCode"",
                sku_name AS ""skuName"",
                spec AS ""spec"",
                supplier_code AS ""supplierCode"",
                supplier_name AS ""supplierName"",
                process_code AS ""processCode"",
                process_name AS ""processName"",
                COALESCE(SUM(sign * bill_qty),0)::float8 AS ""billQty"",
                COALESCE(SUM(sign * receipt_qty),0)::float8 AS ""receiptQty"",
                COALESCE(AVG(NULLIF(unit_weight,0)),0)::float8 AS ""unitWeight"",
                COALESCE(SUM(sign * unit_weight * receipt_qty),0)::float8 AS ""chargeWeight"",
                COALESCE(AVG(NULLIF(document_price,0)),0)::float8 AS ""avgDocumentPrice"",
                COALESCE(SUM(sign * unit_weight * document_price * receipt_qty),0)::float8 AS ""documentAmount"",
                COUNT(*)::int AS ""rowCount"",
                MIN(receipt_date) AS ""minReceiptDate"",
                MAX(receipt_date) AS ""maxReceiptDate"",
                CASE
                    WHEN MAX(missing_weight) = 1 AND MAX(catalog_count) = 0 THEN '缺少SKU单位重量；价格表缺少该供应商工艺'
                    WHEN MAX(missing_weight) = 1 AND MIN(next_effective_date) IS NOT NULL THEN '缺少SKU单位重量；价格生效日晚于验收日'
                    WHEN MAX(missing_weight) = 1 THEN '缺少SKU单位重量'
                    WHEN MAX(catalog_count) = 0 THEN '价格表缺少该供应商工艺'
                    WHEN MIN(next_effective_date) IS NOT NULL THEN '价格生效日晚于验收日'
                    ELSE '缺少验收日前有效价'
                END AS ""reason""
            FROM unmatched
            GROUP BY ym, sku_code, sku_name, spec, supplier_code, supplier_name, process_code, process_name
            ORDER BY ym DESC, ""documentAmount"" DESC, supplier_name, process_name, sku_code
            LIMIT 200", scopeParams)).ToList();

        var supplierSkuDetails = includeDetails == true ? (await db.QueryAsync($@"
            WITH process_names AS (
                SELECT DISTINCT ON (""工艺编号"")
                    ""工艺编号"",
                    ""项目名称""
                FROM dim_outsourcing_price
                WHERE NULLIF(""项目名称"", '') IS NOT NULL
                ORDER BY ""工艺编号"", to_date(""生效日期"", 'YYYY-MM-DD') DESC
            ),
            unit_weights AS (
                SELECT ""品名"", MAX(""重量"")::float8 AS unit_weight
                FROM dim_outsourcing_weight
                GROUP BY ""品名""
            ),
            priced AS (
                SELECT
                    {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ym,
                    o.""品号"" AS sku_code,
                    COALESCE(NULLIF(o.""品名"", ''), o.""品号"") AS sku_name,
                    COALESCE(NULLIF(o.""规格"", ''), '') AS spec,
                    o.""委外供应商"" AS supplier_code,
                    COALESCE(NULLIF(o.""供应商简称"", ''), o.""委外供应商"") AS supplier_name,
                    o.""工艺""::text AS process_code,
                    COALESCE(pn.""项目名称"", p.""项目名称"", o.""工艺""::text) AS process_name,
                    o.""验收/退货日"" AS receipt_date,
                    o.""进货/退货单号"" AS document_no,
                    o.""工单单号"" AS work_order_no,
                    o.""异动别"" AS movement_type,
                    COALESCE(o.""计价数量"", 0)::float8 AS bill_qty,
                    COALESCE(o.""验收/退货数量"", 0)::float8 AS receipt_qty,
                    COALESCE(o.""原币金额合计"", 0)::float8 AS original_amount_with_tax,
                    COALESCE(w.unit_weight, 0)::float8 AS unit_weight,
                    COALESCE(p.""单价"", o.""委外单价"", 0)::float8 AS effective_price,
                    COALESCE(o.""委外单价"", 0)::float8 AS document_price,
                    p.""生效日期"" AS matched_effective_date,
                    CASE WHEN p.""单价"" IS NULL THEN '单据价兜底' ELSE '价格表有效价' END AS price_source,
                    CASE WHEN o.""异动别""='退货' THEN -1 ELSE 1 END AS sign
                FROM fact_outsourcing_receipt o
                LEFT JOIN LATERAL (
                    SELECT p.""项目名称"", p.""单价"", p.""生效日期""
                    FROM dim_outsourcing_price p
                    WHERE p.""工艺编号"" = o.""工艺""
                      AND p.""委外供应商"" = o.""委外供应商""
                      AND to_date(p.""生效日期"", 'YYYY-MM-DD') <= to_date(o.""验收/退货日"", 'YYYY-MM-DD')
                    ORDER BY to_date(p.""生效日期"", 'YYYY-MM-DD') DESC
                    LIMIT 1
                ) p ON true
                LEFT JOIN process_names pn ON pn.""工艺编号"" = o.""工艺""
                LEFT JOIN unit_weights w ON w.""品名"" = o.""品名""
                WHERE {ow}
            )
            SELECT
                ym,
                supplier_code AS ""supplierCode"",
                supplier_name AS ""supplierName"",
                process_code AS ""processCode"",
                process_name AS ""processName"",
                sku_code AS ""skuCode"",
                sku_name AS ""skuName"",
                spec AS ""spec"",
                receipt_date AS ""receiptDate"",
                document_no AS ""documentNo"",
                work_order_no AS ""workOrderNo"",
                movement_type AS ""movementType"",
                unit_weight AS ""unitWeight"",
                effective_price AS ""effectivePrice"",
                document_price AS ""documentPrice"",
                matched_effective_date AS ""matchedEffectiveDate"",
                price_source AS ""priceSource"",
                (sign * bill_qty)::float8 AS ""billQty"",
                (sign * receipt_qty)::float8 AS ""receiptQty"",
                (sign * unit_weight * receipt_qty)::float8 AS ""chargeWeight"",
                (sign * unit_weight * effective_price * receipt_qty)::float8 AS ""payable"",
                (sign * original_amount_with_tax)::float8 AS ""originalAmountWithTax"",
                1::int AS ""rowCount""
            FROM priced
            ORDER BY ym DESC, supplier_name, process_name, sku_code, to_date(receipt_date, 'YYYY-MM-DD'), document_no", scopeParams)).ToList() : new List<dynamic>();

        var monthly = rows
            .GroupBy(r => (string)r.ym)
            .Select(g => new
            {
                ym = g.Key,
                payable = g.Sum(x => (double)x.payable),
                deduct = g.Sum(x => (double)x.deduct),
                netPayable = g.Sum(x => (double)x.netPayable),
                scrapQty = g.Sum(x => (double)x.scrapQty)
            })
            .OrderBy(x => x.ym)
            .ToList();

        var bySupplier = rows
            .GroupBy(r => new { code = (string)r.supplierCode, name = (string)r.supplierName })
            .Select(g => new
            {
                supplierCode = g.Key.code,
                supplierName = g.Key.name,
                payable = g.Sum(x => (double)x.payable),
                originalAmountWithTax = g.Sum(x => (double)x.originalAmountWithTax),
                deduct = g.Sum(x => (double)x.deduct),
                netPayable = g.Sum(x => (double)x.netPayable)
            })
            .OrderByDescending(x => x.payable)
            .Take(10)
            .ToList();

        var byProcess = rows
            .GroupBy(r => new { code = (string)r.processCode, name = (string)r.processName })
            .Select(g => new
            {
                processCode = g.Key.code,
                processName = g.Key.name,
                payable = g.Sum(x => (double)x.payable),
                deduct = g.Sum(x => (double)x.deduct),
                netPayable = g.Sum(x => (double)x.netPayable)
            })
            .OrderByDescending(x => x.payable)
            .ToList();

        var totalPayable = rows.Sum(r => (double)r.payable);
        var totalDeduct = rows.Sum(r => (double)r.deduct);
        var totalNet = rows.Sum(r => (double)r.netPayable);
        var totalScrap = rows.Sum(r => (double)r.scrapQty);
        var totalReceipt = rows.Sum(r => Math.Abs((double)r.receiptQty));

        return Results.Ok(new
        {
            period,
            payable = totalPayable,
            deduct = totalDeduct,
            netPayable = totalNet,
            scrapQty = totalScrap,
            scrapRate = totalReceipt == 0 ? 0 : totalScrap / totalReceipt,
            rows,
            monthly,
            bySupplier,
            byProcess,
            unmatchedPrices,
            supplierSkuDetails
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 大模型配置 ============
app.MapGet("/api/llm", async (HttpContext ctx) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可管理模型" }, statusCode: 403);
    using var db = Db();
    return Results.Ok(await db.QueryAsync("SELECT id, provider, model, base_url, CASE WHEN api_key='' THEN '' ELSE '****' END api_key_masked, is_default, is_analyst, is_designer, enabled, status, temperature, max_tokens, top_p, thinking FROM llm_config ORDER BY id"));
});
app.MapPost("/api/llm", async (HttpContext ctx, LlmDto d) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可管理模型" }, statusCode: 403);
    using var db = Db();
    var th = d.Thinking == "enabled" || d.Thinking == "disabled" ? d.Thinking : "auto";
    var encryptedApiKey = modelKeyProtector.Protect(d.ApiKey);
    var p = new { d.Id, d.Provider, d.Model, d.BaseUrl, ApiKey = encryptedApiKey, d.Temperature, d.MaxTokens, d.TopP, Thinking = th };
    if (d.Id > 0) await db.ExecuteAsync("UPDATE llm_config SET provider=@Provider,model=@Model,base_url=@BaseUrl,api_key=CASE WHEN @ApiKey='' THEN api_key ELSE @ApiKey END,temperature=@Temperature,max_tokens=@MaxTokens,top_p=@TopP,thinking=@Thinking,status='未测试' WHERE id=@Id", p);
    else await db.ExecuteAsync("INSERT INTO llm_config(provider,model,base_url,api_key,temperature,max_tokens,top_p,thinking) VALUES(@Provider,@Model,@BaseUrl,@ApiKey,@Temperature,@MaxTokens,@TopP,@Thinking)", p);
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/llm/{id}/default", async (HttpContext ctx, int id) => { if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403); using var db = Db(); await db.ExecuteAsync("UPDATE llm_config SET is_default=(id=@id), enabled=CASE WHEN id=@id THEN true ELSE enabled END", new { id }); return Results.Ok(new { ok = true }); });
// 指派角色模型：role=analyst(分析A) / designer(设计B)，独占设置并自动启用
app.MapPost("/api/llm/{id}/role", async (HttpContext ctx, int id, RoleDto d) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403);
    var col = d.Role == "designer" ? "is_designer" : d.Role == "analyst" ? "is_analyst" : null;
    if (col == null) return Results.BadRequest(new { ok = false, message = "role 必须为 analyst 或 designer" });
    using var db = Db();
    await db.ExecuteAsync($"UPDATE llm_config SET {col}=(id=@id), enabled=CASE WHEN id=@id THEN true ELSE enabled END", new { id });
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/llm/{id}/enabled", async (HttpContext ctx, int id, EnabledDto d) => { if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403); using var db = Db(); await db.ExecuteAsync("UPDATE llm_config SET enabled=@v WHERE id=@id", new { id, v = d.Value }); return Results.Ok(new { ok = true }); });
app.MapDelete("/api/llm/{id}", async (HttpContext ctx, int id) => { if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403); using var db = Db(); await db.ExecuteAsync("DELETE FROM llm_config WHERE id=@id", new { id }); return Results.Ok(new { ok = true }); });
app.MapPost("/api/llm/{id}/test", async (HttpContext ctx, int id) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403);
    using var db = Db();
    var c = await db.QueryFirstOrDefaultAsync("SELECT base_url, api_key, model FROM llm_config WHERE id=@id", new { id });
    if (c == null) return Results.NotFound(new { ok = false, message = "模型不存在" });
    if (string.IsNullOrWhiteSpace((string)c.api_key))
    { await db.ExecuteAsync("UPDATE llm_config SET status='未配置Key' WHERE id=@id", new { id }); return Results.Ok(new { ok = false, status = "未配置Key", message = "请先填写 API Key" }); }
    try
    {
        var apiKey = modelKeyProtector.Unprotect((string)c.api_key);
        using var client = BuildChatClient((string)c.base_url, apiKey, (string)c.model);
        var r = await client.GetResponseAsync(new List<ChatMessage> { new(ChatRole.User, "请只回复两个字：正常") }, new ChatOptions { ModelId = (string)c.model, MaxOutputTokens = 32 });
        await db.ExecuteAsync("UPDATE llm_config SET status='正常' WHERE id=@id", new { id });
        return Results.Ok(new { ok = true, status = "正常", message = "连通正常", reply = Trunc(r.Text, 80) });
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[llm-test] provider connection failed for config {id}: {ex.GetType().Name}");
        await db.ExecuteAsync("UPDATE llm_config SET status='连接失败' WHERE id=@id", new { id });
        return Results.Ok(new { ok = false, status = "连接失败", message = "模型连接测试失败，请检查地址、模型名和密钥。" });
    }
});

// ============ AI 分析 ============
// ===== 技能(Skill)渐进披露：业务知识全部存于 SKILL.md + reference/*.md，运行时按需读取；改规则只改文件、无需重新编译 =====
string SkillFile(params string[] parts) => Path.Combine(new[] { skillDir }.Concat(parts).ToArray());
// 每次 AI 请求都从磁盘重新读取：L1 元数据 + L2 正文 + 内容哈希版本。
SkillSnapshot LoadSkill()
{
    try
    {
        var path = SkillFile("SKILL.md");
        var md = File.ReadAllText(path);
        var m = Regex.Match(md, @"^﻿?---\s*\r?\n(.*?)\r?\n---\s*\r?\n(.*)$", RegexOptions.Singleline);
        var fm = m.Success ? m.Groups[1].Value : "";
        var body = (m.Success ? m.Groups[2].Value : md).Trim();
        string name = Regex.Match(fm, @"(?m)^name:\s*(.+?)\s*$").Groups[1].Value.Trim();
        string desc = Regex.Match(fm, @"(?m)^description:\s*(.+?)\s*$").Groups[1].Value.Trim();
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(md))).ToLowerInvariant()[..16];
        return new SkillSnapshot(
            string.IsNullOrEmpty(name) ? "mfg-cost-data" : name,
            desc,
            body,
            version,
            File.GetLastWriteTimeUtc(path),
            null);
    }
    catch (Exception ex)
    {
        return new SkillSnapshot("mfg-cost-data", "", "", "unavailable", DateTime.MinValue, ex.Message);
    }
}
// L2：返回 SKILL.md 完整正文
string ReadSkillBody()
{
    var skill = LoadSkill();
    return string.IsNullOrWhiteSpace(skill.Body)
        ? "ERROR: SKILL.md 正文为空或读取失败: " + skill.Error
        : skill.Body;
}
// L3：列出 / 读取字段级数据字典 reference/*.md
string ListSkillRefs()
{
    try
    {
        var dir = SkillFile("reference");
        if (!Directory.Exists(dir)) return JsonSerializer.Serialize(Array.Empty<string>());
        return JsonSerializer.Serialize(Directory.GetFiles(dir, "*.md").Select(Path.GetFileName));
    }
    catch (Exception ex) { return "ERROR: " + ex.Message; }
}
string ReadSkillRef(string file)
{
    if (string.IsNullOrWhiteSpace(file)) return "ERROR: 请提供文件名(如 facts.md)，可先用 list_skill_references 查看";
    try
    {
        var safe = Path.GetFileName(file.Trim());   // 仅取文件名，防目录穿越
        var path = SkillFile("reference", safe);
        if (!File.Exists(path)) return $"ERROR: 未找到参考文件 {safe}（用 list_skill_references 查看可用文件）";
        return File.ReadAllText(path);
    }
    catch (Exception ex) { return "ERROR: " + ex.Message; }
}
// 代码层只保留执行纪律和安全边界；所有业务身份、口径、公式、判断标尺与输出范式均来自 SKILL。
string AiSys(SkillSnapshot skill)
{
    return $@"你是一个使用项目技能执行经营分析的 AI 助手。
当前技能：{skill.Name}
技能简介：{skill.Description}
技能版本：{skill.Version}

【渐进披露 · 使用纪律】
1. 宿主已在本轮强制读取并注入完整 SKILL.md 正文；它是本轮业务方法论、业务公式和输出要求的唯一依据，不得用模型记忆替代。
2. 需要字段含义、取值或关联键时，用 list_skill_references 和 read_skill_reference(file) 按需读取 L3 参考文档。
3. 按 SKILL 的指示选择业务工具；通用探索工具为 list_tables / get_table_schema / run_sql，且只允许只读查询。
4. 可拆分的复杂任务可用 dispatch_subagents；每个子代理也会由宿主强制加载同一技能版本。
5. 不得编造数据；需要数字时必须用工具求证，并遵守当前账号的数据权限范围。";
}

string SkillBootstrap(SkillSnapshot skill) => $@"【宿主强制加载的 SKILL L2 正文】
名称：{skill.Name}
版本：{skill.Version}
最后修改(UTC)：{skill.LastWriteUtc:O}

以下正文是本轮唯一的业务知识、公式、口径、判断标尺与输出规范来源：

{skill.Body}";

// 组装最终发给模型的消息：系统提示 + 历史摘要 + 最近完整轮次 + 本轮(问题+实时数据)
List<ChatMessage> BuildMsgsH(string summaryNote, List<ChatMessage> turns, string question, string ctx, SkillSnapshot skill)
{
    var list = new List<ChatMessage>
    {
        new(ChatRole.System, AiSys(skill)),
        new(ChatRole.System, SkillBootstrap(skill))
    };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new ChatMessage(ChatRole.System, summaryNote));
    list.AddRange(turns);
    list.Add(new ChatMessage(ChatRole.User, question + "\n\n【当前请求上下文】\n" + ctx));
    return list;
}

// 确保会话属于当前用户（新会话按首个问题建标题）
async Task<int?> EnsureConversation(NpgsqlConnection db, int convId, string question, int ownerUserId, string dataScope, bool isAdmin)
{
    if (convId > 0)
        return await db.ExecuteScalarAsync<int?>(
            "SELECT id FROM ai_conversation WHERE id=@convId AND owner_user_id=@ownerUserId AND (@isAdmin OR data_scope=@dataScope)",
            new { convId, ownerUserId, dataScope, isAdmin });
    string title = Regex.Replace(question ?? "", @"\s+", " ").Trim();
    title = title.Length == 0 ? "新对话" : (title.Length > 30 ? title.Substring(0, 30) : title);
    return await db.ExecuteScalarAsync<int>(
        "INSERT INTO ai_conversation(title,owner_user_id,data_scope) VALUES(@title,@ownerUserId,@dataScope) RETURNING id",
        new { title, ownerUserId, dataScope });
}

// 窗口上下文管理：从最新往回累计 ≤80000 字符；超额老轮挤出、压成 ≤200 字并入摘要（成本恒定、不硬忘）
async Task<(string summaryNote, List<ChatMessage> turns)> BuildHistory(NpgsqlConnection db, int convId, int ownerUserId)
{
    const int BUDGET = 80000, DIGEST = 200;
    if (convId <= 0) return ("", new List<ChatMessage>());
    var conv = await db.QueryFirstOrDefaultAsync(
        "SELECT summary FROM ai_conversation WHERE id=@convId AND owner_user_id=@ownerUserId",
        new { convId, ownerUserId });
    if (conv == null) return ("", new List<ChatMessage>());
    string summary = (string)(conv.summary ?? "");
    var msgs = (await db.QueryAsync("SELECT id, role, content FROM ai_message WHERE conversation_id=@convId AND evicted=false ORDER BY id", new { convId })).ToList();
    int cap = Math.Max(2000, BUDGET - summary.Length);   // 摘要也占预算
    int acc = 0, keepFrom = msgs.Count;
    for (int i = msgs.Count - 1; i >= 0; i--)            // 从最新往回累计
    {
        int len = ((string)msgs[i].content).Length + 8;
        if (acc + len <= cap) { acc += len; keepFrom = i; } else break;
    }
    if (keepFrom < msgs.Count && (string)msgs[keepFrom].role == "assistant") keepFrom++; // 对齐轮边界，避免留半轮
    var evict = msgs.Take(keepFrom).ToList();
    var kept = msgs.Skip(keepFrom).ToList();
    if (evict.Count > 0)
    {
        var sb = new StringBuilder(summary);
        foreach (var m in evict)
        {
            string one = Regex.Replace((string)m.content, @"\s+", " ").Trim();
            if (one.Length > DIGEST - 2) one = one.Substring(0, DIGEST - 3) + "…";
            if (sb.Length > 0) sb.Append('\n');
            sb.Append((string)m.role == "user" ? "问:" : "答:").Append(one);
        }
        summary = sb.ToString();
        var ids = evict.Select(m => (int)m.id).ToArray();
        await db.ExecuteAsync("UPDATE ai_message SET evicted=true WHERE id = ANY(@ids)", new { ids });
        await db.ExecuteAsync("UPDATE ai_conversation SET summary=@summary WHERE id=@convId", new { summary, convId });
    }
    var turns = kept.Select(m => new ChatMessage((string)m.role == "user" ? ChatRole.User : ChatRole.Assistant, (string)m.content)).ToList();
    string note = string.IsNullOrEmpty(summary) ? "" : "【历史会话摘要（更早轮次已压缩，仅供延续上下文）】\n" + summary;
    return (note, turns);
}

// 只存最终问答文本（不含工具调用过程），并更新会话时间
async Task StoreTurn(NpgsqlConnection db, int convId, string question, string answer)
{
    await db.ExecuteAsync("INSERT INTO ai_message(conversation_id, role, content) VALUES(@convId,'user',@q),(@convId,'assistant',@a)",
        new { convId, q = question ?? "", a = answer ?? "" });
    await db.ExecuteAsync("UPDATE ai_conversation SET updated_at=now() WHERE id=@convId", new { convId });
}

// ===== 原生工具层：让大模型只读、自由探索数据库 =====
var TableCn = new Dictionary<string, string>
{
    ["fact_sales"] = "销售明细", ["fact_standard_cost"] = "标准成本", ["fact_finished_goods_receipt"] = "成品入库(实际)",
    ["fact_semi_finished_receipt"] = "半成品入库", ["fact_semi_finished_cost"] = "半成品成本BOM", ["fact_outsourcing_receipt"] = "委外进货",
    ["fact_payroll"] = "薪资明细", ["fact_labor_allocation"] = "人工工时分摊", ["fact_expense"] = "期间费用", ["fact_cash_flow"] = "资金流水", ["fact_inventory_aging"] = "存货库龄",
    ["fact_raw_material_inventory"] = "原材料进销存", ["fact_semi_finished_inventory"] = "半成品进销存", ["fact_finished_goods_inventory"] = "成品进销存",
    ["dim_date"] = "日期维度", ["dim_company"] = "事业部", ["dim_warehouse"] = "仓库", ["dim_inventory_category"] = "存货类别",
    ["dim_product"] = "成品SKU", ["dim_standard_hours"] = "半成品单位工时", ["dim_outsourcing_price"] = "委外工艺单价", ["dim_outsourcing_weight"] = "委外子件重量", ["dim_expense_structure"] = "费用结构", ["dim_labor_activity"] = "工时去向字典",
    ["app_budget"] = "预算", ["app_user"] = "账号", ["llm_config"] = "大模型配置", ["ai_report"] = "AI报告",
};
async Task<string> ToolListTables()
{
    using var db = Db();
    var tbls = (await db.QueryAsync<string>("SELECT table_name FROM information_schema.tables WHERE table_schema='public' ORDER BY table_name")).ToList();
    return JsonSerializer.Serialize(tbls.Select(t => new { table = t, 中文 = TableCn.GetValueOrDefault(t, "") }));
}
async Task<string> ToolGetSchema(string tables)
{
    var arr = (tables ?? "").Split(new[] { ',', '，', ' ', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (arr.Length == 0) return "ERROR: 请提供表名(逗号分隔)";
    using var db = Db();
    var cols = await db.QueryAsync(@"
        SELECT table_name AS 表, column_name AS 列, data_type AS 类型,
               col_description(format('public.%I', table_name)::regclass, ordinal_position) AS 口径
        FROM information_schema.columns
        WHERE table_schema='public' AND table_name = ANY(@arr)
        ORDER BY table_name, ordinal_position", new { arr });
    return JsonSerializer.Serialize(cols);
}
async Task<string> ToolRunSql(string sql)
{
    if (string.IsNullOrWhiteSpace(sql)) return "ERROR: 空 SQL";
    var s = sql.Trim().TrimEnd(';');
    var low = s.ToLowerInvariant();
    if (!(low.StartsWith("select") || low.StartsWith("with"))) return "ERROR: 只允许 SELECT/WITH 只读查询";
    if (Regex.IsMatch(low, @"\b(insert|update|delete|drop|alter|create|truncate|grant|revoke|copy|merge|do|call|vacuum|reindex|comment|lock|set)\b"))
        return "ERROR: 检测到写/DDL 关键字，已拒绝（本层仅允许只读查询）";
    try
    {
        using var db = Db();
        await db.OpenAsync();
        using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("SET TRANSACTION READ ONLY", transaction: tx);
        await db.ExecuteAsync("SET LOCAL statement_timeout=8000", transaction: tx);
        var rows = (await db.QueryAsync($"SELECT * FROM (\n{s}\n) AS _wrap LIMIT 300", transaction: tx)).ToList();
        var data = JsonSerializer.Serialize(rows);
        if (data.Length > 9000) data = data.Substring(0, 9000) + "…(结果过长已截断，请用聚合或 LIMIT 收窄)";
        return $"{{\"rows\":{rows.Count},\"data\":{data}}}";
    }
    catch (Exception ex) { return "ERROR: " + ex.Message; }
}
async Task<string> ResolveAiCompany(NpgsqlConnection db, HttpContext httpCtx, string? question, string? selectedCompany)
{
    var policy = DataScopeGuard.Current(httpCtx);
    if (policy.Kind == DataScopeKind.Company && !string.IsNullOrWhiteSpace(policy.Value)) return policy.Value;

    var selected = NormCompany(selectedCompany);
    var companies = (await db.QueryAsync<string>(@"
        SELECT DISTINCT ""公司"" FROM fact_sales WHERE COALESCE(""公司"",'')<>''
        UNION
        SELECT DISTINCT ""公司"" FROM fact_expense WHERE COALESCE(""公司"",'')<>''"))
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .OrderByDescending(x => x.Length)
        .ToList();
    var mentioned = companies.Where(x => (question ?? "").Contains(x, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
    return mentioned.Count == 1 ? mentioned[0] : selected;
}

var aiTools = new List<AITool>
{
    AIFunctionFactory.Create(ReadSkillBody, "read_skill", "重新读取当前 SKILL.md 正文。宿主已在每轮自动加载；需要确认磁盘上的最新内容时可再次调用。"),
    AIFunctionFactory.Create(ListSkillRefs, "list_skill_references", "列出技能可用的字段级数据字典文件(reference/*.md)。"),
    AIFunctionFactory.Create((string file) => ReadSkillRef(file), "read_skill_reference", "读取某个字段字典文件(如 dimensions.md / facts.md)，含各表字段含义/类型/取值/关联键。参数 file 为文件名。"),
    AIFunctionFactory.Create(ToolListTables, "list_tables", "列出数据库所有表及中文名。探索第一步。"),
    AIFunctionFactory.Create(ToolGetSchema, "get_table_schema", "查看一张或多张表的列名/类型/口径注释；参数 tables 为逗号分隔的表名。"),
    AIFunctionFactory.Create(ToolRunSql, "run_sql", "执行只读 SQL(仅 SELECT/WITH) 并返回结果(最多300行)。中文列名必须加双引号；金额单位元。"),
};
ChatOptions AgentOpts(string model) => new() { ModelId = model, Temperature = 0.3f, MaxOutputTokens = 2048, Tools = aiTools };
IChatClient BuildAgentClient(string baseUrl, string apiKey, string model)
    => BuildChatClient(baseUrl, apiKey, model).AsBuilder().UseFunctionInvocation().Build();

// 思考开关 → 各厂商真实字段的准确映射（字段不统一，按 base_url/model 识别）
static void AddThinking(Dictionary<string, object?> d, string thinking, string baseUrl, string model)
{
    if (thinking != "enabled" && thinking != "disabled") return; // auto：不下发，用模型默认
    bool on = thinking == "enabled";
    var url = (baseUrl ?? "").ToLowerInvariant();
    var m = (model ?? "").ToLowerInvariant();
    if (url.Contains("dashscope") || url.Contains("aliyun"))            // 阿里通义 qwen：enable_thinking
        d["enable_thinking"] = on;
    else if (url.Contains("11434") || url.Contains("ollama"))           // 本地 Ollama：think
        d["think"] = on;
    else if (url.Contains("openai.com") || url.Contains("azure"))       // OpenAI o系/gpt-5：reasoning_effort（4o 等无推理则不下发）
    { if (m.Contains("o1") || m.Contains("o3") || m.Contains("o4") || m.Contains("gpt-5") || m.Contains("gpt5")) d["reasoning_effort"] = on ? "high" : "minimal"; }
    else                                                                // Kimi/Moonshot、DeepSeek、智谱GLM 等：thinking.type（统一格式）
        d["thinking"] = new Dictionary<string, object?> { ["type"] = on ? "enabled" : "disabled" };
}
// 从模型配置行取出调用参数（留空=不下发）合并进 OpenAI 兼容 payload 的附加字段
Dictionary<string, object?> OaiExtra(dynamic c)
{
    var d = new Dictionary<string, object?>();
    if (c.temperature != null) d["temperature"] = (double)c.temperature;
    if (c.top_p != null) d["top_p"] = (double)c.top_p;
    if (c.max_tokens != null) d["max_tokens"] = (int)c.max_tokens;
    AddThinking(d, (string)(c.thinking ?? "auto"), (string)c.base_url, (string)c.model);
    return d;
}
Dictionary<string, object?> DesignOaiExtra(dynamic c)
{
    var d = OaiExtra(c);
    var thinking = (string)(c.thinking ?? "auto");
    var url = ((string)c.base_url ?? "").ToLowerInvariant();
    var model = ((string)c.model ?? "").ToLowerInvariant();
    if (thinking == "auto" && (url.Contains("moonshot") || model.Contains("kimi")))
        d["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
    return d;
}

// 组装原生 OpenAI 兼容消息列表（系统+摘要+历史+本轮）
List<Dictionary<string, object?>> RawMsgs(string summaryNote, List<ChatMessage> turns, string question, string ctx, SkillSnapshot skill)
{
    var list = new List<Dictionary<string, object?>>
    {
        new() { ["role"] = "system", ["content"] = AiSys(skill) },
        new() { ["role"] = "system", ["content"] = SkillBootstrap(skill) }
    };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new() { ["role"] = "system", ["content"] = summaryNote });
    foreach (var t in turns) list.Add(new() { ["role"] = t.Role == ChatRole.User ? "user" : "assistant", ["content"] = t.Text });
    list.Add(new() { ["role"] = "user", ["content"] = question + "\n\n【当前请求上下文】\n" + ctx });
    return list;
}

// 工具定义（主代理与子代理共用）：技能、权威指标与只读数据库工具
object[] DbToolDefs() => new object[]
{
    new { type = "function", function = new { name = "read_skill", description = "重新读取磁盘上的当前 SKILL.md 正文；宿主已在每轮自动加载", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "list_skill_references", description = "列出技能可用的字段级数据字典文件(reference/*.md)", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "read_skill_reference", description = "读取某字段字典文件(如 dimensions.md/facts.md)，含各表字段含义/类型/取值/关联键", parameters = new { type = "object", properties = new { file = new { type = "string", description = "文件名，如 facts.md" } }, required = new[] { "file" } } } },
    new { type = "function", function = new { name = "list_tables", description = "列出数据库所有表及中文名", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "get_table_schema", description = "查看表的列名/类型/口径，参数 tables 逗号分隔", parameters = new { type = "object", properties = new { tables = new { type = "string", description = "逗号分隔的表名" } }, required = new[] { "tables" } } } },
    new { type = "function", function = new { name = "run_sql", description = "执行只读 SQL(仅 SELECT/WITH) 取数", parameters = new { type = "object", properties = new { sql = new { type = "string", description = "SQL语句，中文列名加双引号" } }, required = new[] { "sql" } } } },
};
// 统一执行数据库工具
async Task<string> ExecDbTool(string name, string argStr)
{
    try
    {
        using var ad = JsonDocument.Parse(string.IsNullOrWhiteSpace(argStr) ? "{}" : argStr);
        return name switch
        {
            "read_skill" => ReadSkillBody(),
            "list_skill_references" => ListSkillRefs(),
            "read_skill_reference" => ReadSkillRef(ad.RootElement.TryGetProperty("file", out var rf) ? rf.GetString() ?? "" : ""),
            "list_tables" => await ToolListTables(),
            "get_table_schema" => await ToolGetSchema(ad.RootElement.TryGetProperty("tables", out var t) ? t.GetString() ?? "" : ""),
            "run_sql" => await ToolRunSql(ad.RootElement.TryGetProperty("sql", out var sq) ? sq.GetString() ?? "" : ""),
            _ => "ERROR: 未知工具 " + name
        };
    }
    catch (Exception ex) { return "ERROR: " + ex.Message; }
}

string SubSys(SkillSnapshot skill)
{
    return $@"你是经营分析子代理，独立完成主代理交给你的一个子任务。
宿主已加载技能「{skill.Name}」版本 {skill.Version} 的完整正文。所有业务口径、工具选择和输出要求以该正文为准。
需要字段含义时用 list_skill_references / read_skill_reference；数据库查询只能使用只读工具。
聚焦主代理分配的子任务，查实数据后返回可供主代理汇总的简明结论，不得臆断。";
}

// 子代理：非流式，拥有完整数据库工具(无 dispatch，不能再派子代理)，自主多轮取数后返回结论文本
async Task<string> RunSubagent(string baseUrl, string apiKey, string model, string task, string sharedCtx, Dictionary<string, object?> extra, CancellationToken ct)
{
    const int SUB_MAX = 20;
    var skill = LoadSkill();
    if (string.IsNullOrWhiteSpace(skill.Body))
        throw new InvalidOperationException("SKILL.md 加载失败，子代理已拒绝在无技能口径下运行: " + skill.Error);
    var subTools = DbToolDefs();
    var msgs = new List<Dictionary<string, object?>>
    {
        new() { ["role"] = "system", ["content"] = SubSys(skill) },
        new() { ["role"] = "system", ["content"] = SkillBootstrap(skill) },
        new() { ["role"] = "user", ["content"] = "子任务：" + task + "\n\n【共享经营数据摘要】\n" + sharedCtx }
    };
    async Task<(string content, JsonElement? tcs)> Call(bool withTools)
    {
        var payload = new Dictionary<string, object?> { ["model"] = model, ["stream"] = false, ["messages"] = msgs };
        foreach (var kv in extra) payload[kv.Key] = kv.Value;
        if (withTools) { payload["tools"] = subTools; payload["tool_choice"] = "auto"; }
        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions");
        req.Headers.Add("Authorization", "Bearer " + apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await httpRaw.SendAsync(req, ct);
        var txt = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode);
        using var doc = JsonDocument.Parse(txt);
        var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        string content = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        JsonElement? tcs = msg.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array && tc.GetArrayLength() > 0 ? tc.Clone() : null;
        return (content, tcs);
    }
    for (int round = 0; round < SUB_MAX; round++)
    {
        var (content, tcs) = await Call(true);
        if (tcs == null) return content;
        var calls = tcs.Value.EnumerateArray().Select(tc => (
            id: tc.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "",
            name: tc.TryGetProperty("function", out var fn) && fn.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            args: tc.TryGetProperty("function", out var fn2) && fn2.TryGetProperty("arguments", out var a) ? a.GetString() ?? "{}" : "{}"
        )).ToList();
        msgs.Add(new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = content.Length > 0 ? content : null,
            ["tool_calls"] = calls.Select(v => new { id = v.id, type = "function", function = new { name = v.name, arguments = v.args } }).ToArray()
        });
        foreach (var v in calls)
            msgs.Add(new Dictionary<string, object?> { ["role"] = "tool", ["tool_call_id"] = v.id, ["content"] = await ExecDbTool(v.name, v.args) });
    }
    msgs.Add(new Dictionary<string, object?> { ["role"] = "user", ["content"] = "请基于已查数据立即给出结论，不要再调用工具。" });
    var (fc, _) = await Call(false);
    return fc;
}

// 原生流式 Agent(OpenAI 兼容)：仅向客户端发送最终答案与安全的工具状态，不透出模型推理过程
async Task<string> StreamOpenAiAgent(string baseUrl, string apiKey, string model, List<Dictionary<string, object?>> msgs, string sharedCtx, Dictionary<string, object?> extra, Func<object, Task> send, CancellationToken ct)
{
    const int MAX_ROUNDS = 24;
    object tools = DbToolDefs().Append(
        new { type = "function", function = new { name = "dispatch_subagents", description = "复杂且可拆分为多个独立子分析的大任务时，一次派出最多8个子代理并行执行；每个子代理拥有完整数据库工具、独立取数并返回结论，最后由你汇总。简单问题请自己查、不要滥用。", parameters = new { type = "object", properties = new { tasks = new { type = "array", items = new { type = "string" }, description = "子任务描述列表(1-8条，每条独立、自包含)" } }, required = new[] { "tasks" } } } }
    ).ToArray();

    // 发一次流式请求：累积工具调用并发送最终答案；withTools=false 时强制收尾不再调工具
    async Task<(string content, SortedDictionary<int, (string id, string name, StringBuilder args)> tcs)> Once(bool withTools)
    {
        var payload = new Dictionary<string, object?> { ["model"] = model, ["stream"] = true, ["messages"] = msgs };
        foreach (var kv in extra) payload[kv.Key] = kv.Value;          // 用户设定的 temperature/top_p/max_tokens/思考字段
        if (withTools) { payload["tools"] = tools; payload["tool_choice"] = "auto"; }
        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions");
        req.Headers.Add("Authorization", "Bearer " + apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await httpRaw.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode + ": " + Trunc(await resp.Content.ReadAsStringAsync(ct), 200));
        var content = new StringBuilder();
        var tcs = new SortedDictionary<int, (string id, string name, StringBuilder args)>();
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (!line.StartsWith("data:")) continue;
            var data = line.Substring(5).Trim();
            if (data.Length == 0 || data == "[DONE]") { if (data == "[DONE]") break; continue; }
            JsonElement delta;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var chs = doc.RootElement.GetProperty("choices");
                if (chs.GetArrayLength() == 0 || !chs[0].TryGetProperty("delta", out var d)) continue;
                delta = d.Clone();
            }
            catch { continue; }
            if (delta.TryGetProperty("content", out var cc) && cc.ValueKind == JsonValueKind.String)
            { var s = cc.GetString(); if (!string.IsNullOrEmpty(s)) { content.Append(s); await send(new { delta = s }); } }
            if (withTools && delta.TryGetProperty("tool_calls", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var tc in arr.EnumerateArray())
                {
                    int idx = tc.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0;
                    if (!tcs.ContainsKey(idx)) tcs[idx] = ("", "", new StringBuilder());
                    var cur = tcs[idx];
                    if (tc.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.String) cur.id = idv.GetString() ?? cur.id;
                    if (tc.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String) cur.name = nm.GetString() ?? cur.name;
                        if (fn.TryGetProperty("arguments", out var ag) && ag.ValueKind == JsonValueKind.String) cur.args.Append(ag.GetString());
                    }
                    tcs[idx] = cur;
                }
        }
        return (content.ToString(), tcs);
    }

    for (int round = 0; round < MAX_ROUNDS; round++)
    {
        var (content, tcs) = await Once(true);
        if (tcs.Count == 0) return content;   // 模型给出最终答案
        // 追加 assistant(tool_calls) + 各 tool 结果，进入下一轮
        msgs.Add(new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = content.Length > 0 ? content.ToString() : null,
            ["tool_calls"] = tcs.Values.Select(v => new { id = v.id, type = "function", function = new { name = v.name, arguments = v.args.ToString() } }).ToArray()
        });
        foreach (var v in tcs.Values)
        {
            string result;
            if (v.name == "dispatch_subagents")
                result = await HandleDispatch(v.args.ToString());
            else
            {
                await send(new { tool = v.name });
                result = await ExecDbTool(v.name, v.args.ToString());
            }
            msgs.Add(new Dictionary<string, object?> { ["role"] = "tool", ["tool_call_id"] = v.id, ["content"] = result });
        }
    }

    // 派发子代理：解析 tasks(≤8) → 并行执行 → 完成进度串行回推前端 → 汇总结论返回主代理
    async Task<string> HandleDispatch(string argStr)
    {
        var tasks = new List<string>();
        try
        {
            using var ad = JsonDocument.Parse(string.IsNullOrWhiteSpace(argStr) ? "{}" : argStr);
            if (ad.RootElement.TryGetProperty("tasks", out var ts) && ts.ValueKind == JsonValueKind.Array)
                foreach (var x in ts.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())) tasks.Add(x.GetString()!.Trim());
        }
        catch { return "ERROR: tasks 解析失败"; }
        if (tasks.Count == 0) return "ERROR: 未提供子任务";
        bool capped = tasks.Count > 8;
        if (capped) tasks = tasks.Take(8).ToList();   // 最多同时 8 个
        await send(new { subagents = tasks });
        var results = new string[tasks.Count];
        var jobs = tasks.Select((t, idx) => Wrap(idx, t)).ToList();
        while (jobs.Count > 0)
        {
            var d = await Task.WhenAny(jobs); jobs.Remove(d);
            var (idx, res) = await d; results[idx] = res;
            await send(new { subDone = idx });
        }
        var sb = new StringBuilder();
        if (capped) sb.AppendLine("（注：子任务超过8个，仅执行前8个）");
        for (int i = 0; i < tasks.Count; i++)
            sb.AppendLine($"【子代理{i + 1}】任务：{tasks[i]}\n结论：{results[i]}\n");
        return sb.ToString();

        async Task<(int, string)> Wrap(int idx, string task)
        {
            try { return (idx, await RunSubagent(baseUrl, apiKey, model, task, sharedCtx, extra, ct)); }
            catch (Exception ex) { return (idx, "子代理执行失败：" + ex.Message); }
        }
    }
    // 轮次到顶仍在调工具 → 强制收尾：不带工具再要一次最终答案
    msgs.Add(new Dictionary<string, object?> { ["role"] = "user", ["content"] = "已掌握足够数据，请立即基于以上结果给出最终分析结论，不要再调用工具。" });
    var (finalContent, _) = await Once(false);
    return finalContent;
}

async Task<string> ResolveAiPeriod(NpgsqlConnection db, string? askPeriod)
{
    var periods = (await db.QueryAsync<string>("SELECT DISTINCT substring(\"订单时间\",1,7) ym FROM fact_sales WHERE \"订单时间\" IS NOT NULL ORDER BY ym DESC")).ToList();
    return string.IsNullOrEmpty(askPeriod) ? (periods.FirstOrDefault() ?? "all") : NormPeriod(askPeriod);
}

// 按角色挑选模型：analyst(分析A)/designer(设计B) 优先各自指派的模型，未指派则回退到默认模型
async Task<dynamic?> PickModel(NpgsqlConnection db, string role)
{
    string col = role == "designer" ? "is_designer" : "is_analyst";
    var row = await db.QueryFirstOrDefaultAsync($"SELECT * FROM llm_config WHERE {col}=true AND api_key<>'' LIMIT 1")
        ?? await db.QueryFirstOrDefaultAsync("SELECT * FROM llm_config WHERE is_default=true AND api_key<>'' LIMIT 1");
    if (row == null) return null;
    return new
    {
        provider = (string)row.provider,
        base_url = (string)row.base_url,
        api_key = modelKeyProtector.Unprotect((string)row.api_key),
        model = (string)row.model,
        temperature = row.temperature == null ? (double?)null : Convert.ToDouble(row.temperature),
        max_tokens = row.max_tokens == null ? (int?)null : Convert.ToInt32(row.max_tokens),
        top_p = row.top_p == null ? (double?)null : Convert.ToDouble(row.top_p),
        thinking = (string?)row.thinking ?? "auto"
    };
}

// 加载设计技能(slide-skill)正文：作为设计(B)角色的系统提示词，运行时读取、改文件即生效
SkillSnapshot LoadDesignSkill()
{
    try
    {
        var md = File.ReadAllText(designSkillFile);
        var body = md.Trim();
        if (string.IsNullOrWhiteSpace(body))
            return new SkillSnapshot("slide-design", "", "", "unavailable", File.GetLastWriteTimeUtc(designSkillFile), "设计 SKILL.md 为空");
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(md))).ToLowerInvariant()[..16];
        return new SkillSnapshot("slide-design", "研报幻灯片设计技能", body, version, File.GetLastWriteTimeUtc(designSkillFile), null);
    }
    catch (Exception ex) { return new SkillSnapshot("slide-design", "", "", "unavailable", DateTime.MinValue, ex.Message); }
}

app.MapPost("/api/ai/analyze", async (HttpContext httpCtx, AskDto ask) =>
{
    try
    {
        var skill = LoadSkill();
        if (string.IsNullOrWhiteSpace(skill.Body))
            return Results.Json(new { message = "SKILL.md 加载失败，已拒绝在无业务口径下调用 AI。", detail = skill.Error }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var ownerUserId = SecurityGuard.GetUserId(httpCtx.User);
        using var db = Db();
        var effectiveCompany = await ResolveAiCompany(db, httpCtx, ask.Question, ask.Company);
        var period = await ResolveAiPeriod(db, ask.Period);
        var insightReport = await aiInsightService.GenerateAsync(period, effectiveCompany);
        var analysisContext = $"筛选期间：{period}\n筛选公司/事业部：{effectiveCompany}\n请按本轮 SKILL 正文选择数据表、计算口径和只读查询工具。";
        var convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question, ownerUserId,
            SecurityGuard.GetDataScope(httpCtx.User), httpCtx.User.IsInRole("admin"));
        if (convId == null) return Results.NotFound(new { message = "会话不存在" });
        var (summaryNote, turns) = await BuildHistory(db, convId.Value, ownerUserId);
        var def = await PickModel(db, "analyst");
        string answer, model;
        if (def != null)
        {
            model = (string)def.provider + "/" + (string)def.model;
            try
            {
                using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
                var r = await client.GetResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, analysisContext, skill), AgentOpts((string)def.model));
                answer = string.IsNullOrWhiteSpace(r.Text) ? "(空)" : r.Text;
            }
            catch (Exception ex) { answer = "调用大模型失败，未生成业务结论。请检查模型配置后重试。\n\n(错误: " + ex.Message + ")"; }
        }
        else { model = "未配置分析模型"; answer = "未配置可用的大模型，未生成业务结论。请先在大模型配置中指定分析模型。"; }
        await StoreTurn(db, convId.Value, ask.Question, answer);
        return Results.Ok(new
        {
            period,
            company = effectiveCompany,
            model,
            answer,
            conversationId = convId.Value,
            insights = insightReport,
            skill = new { name = skill.Name, version = skill.Version, loaded = true, lastModifiedUtc = skill.LastWriteUtc }
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// 流式分析（SSE）：data: {meta|tool|delta|done}
app.MapPost("/api/ai/stream", async (HttpContext httpCtx, AskDto ask) =>
{
    var skill = LoadSkill();
    if (string.IsNullOrWhiteSpace(skill.Body))
    {
        httpCtx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpCtx.Response.WriteAsJsonAsync(new { message = "SKILL.md 加载失败，已拒绝在无业务口径下调用 AI。", detail = skill.Error });
        return;
    }
    using var db = Db();
    var effectiveCompany = await ResolveAiCompany(db, httpCtx, ask.Question, ask.Company);
    var period = await ResolveAiPeriod(db, ask.Period);
    var insightReport = await aiInsightService.GenerateAsync(period, effectiveCompany, httpCtx.RequestAborted);
    var analysisContext = $"筛选期间：{period}\n筛选公司/事业部：{effectiveCompany}\n请按本轮 SKILL 正文选择数据表、计算口径和只读查询工具。";
    var ownerUserId = SecurityGuard.GetUserId(httpCtx.User);
    var convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question, ownerUserId,
        SecurityGuard.GetDataScope(httpCtx.User), httpCtx.User.IsInRole("admin"));
    if (convId == null) { httpCtx.Response.StatusCode = StatusCodes.Status404NotFound; return; }
    var (summaryNote, turns) = await BuildHistory(db, convId.Value, ownerUserId);
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    var def = await PickModel(db, "analyst");
    string model = def == null ? "未配置分析模型" : (string)def.provider + "/" + (string)def.model;
    await Send(new { meta = new { period, company = effectiveCompany, model, conversationId = convId.Value, skill = new { name = skill.Name, version = skill.Version, loaded = true, lastModifiedUtc = skill.LastWriteUtc } } });
    await Send(new { tool = "read_skill", source = "host", version = skill.Version });
    await Send(new { insights = insightReport });

    if (def == null)
    {
        var ans = "未配置可用的大模型，未生成业务结论。请先在大模型配置中指定分析模型。";
        await Send(new { delta = ans });
        await StoreTurn(db, convId.Value, ask.Question, ans);
        await Send(new { done = true }); return;
    }
    bool anthropic = ((string)def.base_url ?? "").Contains("anthropic", StringComparison.OrdinalIgnoreCase);
    var full = new StringBuilder();   // 只累积最终答案文本（不含思考/工具过程）
    try
    {
        if (anthropic)
        {
            using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
            await foreach (var upd in client.GetStreamingResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, analysisContext, skill), AgentOpts((string)def.model), httpCtx.RequestAborted))
            {
                foreach (var content in upd.Contents)
                    if (content is Microsoft.Extensions.AI.FunctionCallContent fc) await Send(new { tool = fc.Name });
                if (!string.IsNullOrEmpty(upd.Text)) { full.Append(upd.Text); await Send(new { delta = upd.Text }); }
            }
        }
        else   // OpenAI 兼容(DeepSeek/通义/GLM/Ollama)：原生流式，只向浏览器发送最终答案
        {
            var ans = await StreamOpenAiAgent((string)def.base_url, (string)def.api_key, (string)def.model,
                RawMsgs(summaryNote, turns, ask.Question, analysisContext, skill), analysisContext, OaiExtra(def), Send, httpCtx.RequestAborted);
            full.Append(ans);
        }
        await StoreTurn(db, convId.Value, ask.Question, full.Length > 0 ? full.ToString() : "(空)");
        await Send(new { done = true });
    }
    catch (OperationCanceledException) { if (full.Length > 0) await StoreTurn(db, convId.Value, ask.Question, full.ToString()); }
    catch (Exception ex)
    {
        var fb = "调用大模型失败，未生成业务结论。请检查模型配置后重试。\n\n(错误: " + ex.Message + ")";
        try { await Send(new { delta = fb }); await StoreTurn(db, convId.Value, ask.Question, fb); await Send(new { done = true }); } catch { }
    }
});

// ============ AB 角色编排：设计(B)角色 —— 把 A 的分析结论排成研报幻灯片 ============
// SSE 流：data: {meta|delta|done}；系统提示词=slide-skill(仅此处注入)，模型=设计角色；不带数据库工具(铁律:数字照搬A)
app.MapPost("/api/ai/design", async (HttpContext httpCtx, DesignDto d) =>
{
    var skill = LoadDesignSkill();
    if (string.IsNullOrWhiteSpace(skill.Body))
    {
        httpCtx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpCtx.Response.WriteAsJsonAsync(new { message = "设计 SKILL.md 加载失败，已拒绝在无技能约束下调用 AI。", detail = skill.Error });
        return;
    }
    using var db = Db();
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    var dz = await PickModel(db, "designer");
    if (dz == null) { await Send(new { error = "未配置设计角色模型，请到「大模型配置」为设计角色指派一个已填 Key 的模型。" }); await Send(new { done = true }); return; }
    string model = (string)dz.provider + "/" + (string)dz.model;
    await Send(new { meta = new { model, skill = new { name = skill.Name, version = skill.Version, loaded = true, lastModifiedUtc = skill.LastWriteUtc } } });
    await Send(new { tool = "read_skill", source = "host", version = skill.Version });

    var sb = new StringBuilder();
    bool refine = d.Refine == true && !string.IsNullOrWhiteSpace(d.CurrentHtml);
    if (refine)
    {
        sb.AppendLine("【任务模式】微调");
        sb.AppendLine("\n【修改要求】\n" + (d.Instruction ?? "").Trim());
        sb.AppendLine("\n【当前幻灯片 HTML】\n" + d.CurrentHtml);
        sb.AppendLine("\n【原始分析问题】\n" + (d.Question ?? "").Trim());
        sb.AppendLine("\n【A 的分析结论原文】\n" + (d.Analysis ?? "").Trim());
    }
    else
    {
        sb.AppendLine("【任务模式】首次设计");
        sb.AppendLine("\n【分析问题】\n" + (d.Question ?? "").Trim());
        sb.AppendLine("\n【A 的分析结论原文】\n" + (d.Analysis ?? "").Trim());
    }

    string userText = sb.ToString();
    var ct = httpCtx.RequestAborted;
    bool anthropic = ((string)dz.base_url ?? "").Contains("anthropic", StringComparison.OrdinalIgnoreCase);
    try
    {
        if (anthropic)   // Anthropic：走官方 SDK；温度/Top-P/最大tokens 用户设了才下发（思考开关此分支暂不注入）
        {
            var opts = new ChatOptions { ModelId = (string)dz.model, MaxOutputTokens = dz.max_tokens != null ? (int)dz.max_tokens : 8192 };
            if (dz.temperature != null) opts.Temperature = (float)(double)dz.temperature;
            if (dz.top_p != null) opts.TopP = (float)(double)dz.top_p;
            using var client = BuildChatClient((string)dz.base_url, (string)dz.api_key, (string)dz.model);
            var cms = new List<ChatMessage> { new(ChatRole.System, skill.Body), new(ChatRole.User, userText) };
            await foreach (var upd in client.GetStreamingResponseAsync(cms, opts, ct))
                if (!string.IsNullOrEmpty(upd.Text)) await Send(new { delta = upd.Text });
        }
        else             // OpenAI 兼容：原生流式，可注入 thinking/enable_thinking/think 等真实字段
        {
            var extra = DesignOaiExtra(dz);
            if (!extra.ContainsKey("max_tokens")) extra["max_tokens"] = 8192;   // 研报输出较长，给足额度
            var rawMsgs = new List<Dictionary<string, object?>> {
                new() { ["role"] = "system", ["content"] = skill.Body },
                new() { ["role"] = "user", ["content"] = userText }
            };
            var payload = new Dictionary<string, object?> { ["model"] = (string)dz.model, ["stream"] = true, ["messages"] = rawMsgs };
            foreach (var kv in extra) payload[kv.Key] = kv.Value;
            var req = new HttpRequestMessage(HttpMethod.Post, ((string)dz.base_url).TrimEnd('/') + "/chat/completions");
            req.Headers.Add("Authorization", "Bearer " + (string)dz.api_key);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await httpRaw.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode + " " + Trunc(await resp.Content.ReadAsStringAsync(ct), 300));
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (!line.StartsWith("data:")) continue;
                var data = line.Substring(5).Trim();
                if (data.Length == 0 || data == "[DONE]") { if (data == "[DONE]") break; continue; }
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var chs = doc.RootElement.GetProperty("choices");
                    if (chs.GetArrayLength() == 0 || !chs[0].TryGetProperty("delta", out var del)) continue;
                    if (del.TryGetProperty("content", out var cc) && cc.ValueKind == JsonValueKind.String)
                    { var s = cc.GetString(); if (!string.IsNullOrEmpty(s)) await Send(new { delta = s }); }
                }
                catch { continue; }
            }
        }
        await Send(new { done = true });
    }
    catch (OperationCanceledException) { }
    catch (Exception ex) { try { await Send(new { error = "设计调用失败：" + ex.Message }); await Send(new { done = true }); } catch { } }
});

// ============ AI 历史对话 ============
app.MapGet("/api/ai/conversations", async (HttpContext ctx) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    var isAdmin = ctx.User.IsInRole("admin");
    using var db = Db();
    return Results.Ok(await db.QueryAsync(@"SELECT c.id, c.title, to_char(c.updated_at,'MM-DD HH24:MI') updated_at,
        (SELECT count(*) FROM ai_message m WHERE m.conversation_id=c.id) msg_count
        FROM ai_conversation c WHERE c.owner_user_id=@ownerUserId AND (@isAdmin OR c.data_scope=@dataScope)
        ORDER BY c.updated_at DESC", new { ownerUserId, dataScope, isAdmin }));
});
app.MapGet("/api/ai/conversations/{id}", async (HttpContext ctx, int id) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    var isAdmin = ctx.User.IsInRole("admin");
    using var db = Db();
    var conv = await db.QueryFirstOrDefaultAsync(
        "SELECT id, title FROM ai_conversation WHERE id=@id AND owner_user_id=@ownerUserId AND (@isAdmin OR data_scope=@dataScope)",
        new { id, ownerUserId, dataScope, isAdmin });
    if (conv == null) return Results.NotFound(new { message = "会话不存在" });
    var msgs = await db.QueryAsync("SELECT role, content FROM ai_message WHERE conversation_id=@id ORDER BY id", new { id });
    return Results.Ok(new { id = (int)conv.id, title = (string)conv.title, messages = msgs });
});
app.MapDelete("/api/ai/conversations/{id}", async (HttpContext ctx, int id) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    var isAdmin = ctx.User.IsInRole("admin");
    using var db = Db();
    await db.OpenAsync();
    await using var tx = await db.BeginTransactionAsync();
    var owned = await db.ExecuteScalarAsync<int?>(
        "SELECT id FROM ai_conversation WHERE id=@id AND owner_user_id=@ownerUserId AND (@isAdmin OR data_scope=@dataScope)",
        new { id, ownerUserId, dataScope, isAdmin }, tx);
    if (owned == null) return Results.NotFound(new { message = "会话不存在" });
    await db.ExecuteAsync("DELETE FROM ai_message WHERE conversation_id=@id", new { id }, tx);
    await db.ExecuteAsync("DELETE FROM ai_conversation WHERE id=@id AND owner_user_id=@ownerUserId", new { id, ownerUserId }, tx);
    await tx.CommitAsync();
    return Results.Ok(new { ok = true });
});

// 用官方 SDK 构造统一的 IChatClient：OpenAI 兼容(DeepSeek/通义/GLM/OpenAI/Ollama) 走 OpenAI 官方 SDK；含 anthropic 的 base_url 走 Anthropic.SDK
static IChatClient BuildChatClient(string baseUrl, string apiKey, string model)
{
    var b = (baseUrl ?? "").TrimEnd('/');
    if (b.Contains("anthropic", StringComparison.OrdinalIgnoreCase))
        return new AnthropicClient(apiKey).Messages;
    var opts = new OpenAIClientOptions();
    if (!string.IsNullOrWhiteSpace(b)) opts.Endpoint = new Uri(b);
    return new OpenAIClient(new ApiKeyCredential(apiKey), opts).GetChatClient(model).AsIChatClient();
}

static string Trunc(string? s, int n) => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

// ============ 报告中心（按当前用户隔离） ============
app.MapGet("/api/reports", async (HttpContext ctx) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    var isAdmin = ctx.User.IsInRole("admin");
    using var db = Db();
    return Results.Ok(await db.QueryAsync(@"
        SELECT id,title,question,content,kind,to_char(created_at,'YYYY-MM-DD HH24:MI') created_at
        FROM ai_report WHERE owner_user_id=@ownerUserId AND (@isAdmin OR data_scope=@dataScope)
        ORDER BY id DESC", new { ownerUserId, dataScope, isAdmin }));
});
app.MapPost("/api/reports", async (HttpContext ctx, ReportDto d) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    using var db = Db();
    var id = await db.ExecuteScalarAsync<int>(@"
        INSERT INTO ai_report(title,question,content,kind,owner_user_id,data_scope)
        VALUES(@Title,@Question,@Content,COALESCE(NULLIF(@Kind,''),'AI结论'),@ownerUserId,@dataScope) RETURNING id",
        new { d.Title, d.Question, d.Content, d.Kind, ownerUserId, dataScope });
    return Results.Ok(new { ok = true, id });
});
app.MapDelete("/api/reports/{id}", async (HttpContext ctx, int id) =>
{
    var ownerUserId = SecurityGuard.GetUserId(ctx.User);
    var dataScope = SecurityGuard.GetDataScope(ctx.User);
    var isAdmin = ctx.User.IsInRole("admin");
    using var db = Db();
    var deleted = await db.ExecuteAsync(
        "DELETE FROM ai_report WHERE id=@id AND owner_user_id=@ownerUserId AND (@isAdmin OR data_scope=@dataScope)",
        new { id, ownerUserId, dataScope, isAdmin });
    return deleted == 0 ? Results.NotFound(new { message = "报告不存在" }) : Results.Ok(new { ok = true });
});

// ============ 预算管理 ============
app.MapGet("/api/budget", async (string? period) => { using var db = Db(); return Results.Ok(await db.QueryAsync("SELECT id,company,account_l1,account_l2,period,amount,version,status,submitter FROM app_budget WHERE (@p='' OR period=@p) ORDER BY id", new { p = period ?? "" })); });
app.MapPost("/api/budget", async (BudgetDto d) =>
{
    using var db = Db();
    if (d.Id > 0) await db.ExecuteAsync("UPDATE app_budget SET company=@Company,account_l1=@AccountL1,account_l2=@AccountL2,period=@Period,amount=@Amount,updated_at=now() WHERE id=@Id", d);
    else await db.ExecuteAsync("INSERT INTO app_budget(company,account_l1,account_l2,period,amount,submitter,status) VALUES(@Company,@AccountL1,@AccountL2,@Period,@Amount,@Submitter,'草稿')", d);
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/budget/{id}/status", async (int id, StatusDto d) => { using var db = Db(); await db.ExecuteAsync("UPDATE app_budget SET status=@s WHERE id=@id", new { id, s = d.Status }); return Results.Ok(new { ok = true }); });

// ============ 登录 / 账号切换 ============
app.MapGet("/api/auth/accounts", async (HttpContext ctx) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可查看账号" }, statusCode: 403);
    using var db = Db();
    return Results.Ok(await db.QueryAsync("SELECT id,username,display_name,role FROM app_user WHERE status='启用' ORDER BY id"));
});
app.MapPost("/api/auth/login", async (HttpContext ctx, LoginDto d) =>
{
    using var db = Db();
    var u = await db.QueryFirstOrDefaultAsync<LoginUserRow>(@"
        SELECT id AS Id, username AS Username, COALESCE(display_name,username) AS DisplayName,
               COALESCE(role,'') AS Role, COALESCE(modules,'') AS Modules,
               COALESCE(data_scope,'') AS DataScope, status AS Status, password AS Password
        FROM app_user WHERE username=@Username", new { d.Username });
    if (u == null || !SecurityGuard.VerifyPassword(d.Password, u.Password, out var needsUpgrade))
        return Results.Json(new { ok = false, message = "用户名或密码错误" }, statusCode: 401);
    if (u.Status != "启用") return Results.Json(new { ok = false, message = "该账号已停用，请联系管理员" }, statusCode: 403);

    if (needsUpgrade)
        await db.ExecuteAsync("UPDATE app_user SET password=@password WHERE id=@id",
            new { id = u.Id, password = SecurityGuard.HashPassword(d.Password) });

    var token = SecurityGuard.CreateSessionToken();
    var tokenHash = SecurityGuard.HashToken(token);
    var csrfToken = SecurityGuard.CreateSessionToken();
    var csrfHash = SecurityGuard.HashToken(csrfToken);
    var expiresAt = DateTime.UtcNow.AddHours(sessionHours);
    await db.ExecuteAsync(@"
        INSERT INTO app_session(token_hash,user_id,expires_at,csrf_hash) VALUES(@tokenHash,@userId,@expiresAt,@csrfHash)
        ON CONFLICT(token_hash) DO NOTHING", new { tokenHash, userId = u.Id, expiresAt, csrfHash });
    await db.ExecuteAsync(@"
        DELETE FROM app_session
        WHERE user_id=@userId AND token_hash<>@tokenHash
          AND (expires_at<=now() OR created_at<now()-interval '30 days')", new { userId = u.Id, tokenHash });

    SecurityGuard.SetSessionCookies(ctx.Response, token, csrfToken, expiresAt, secureCookies || ctx.Request.IsHttps);
    return Results.Ok(new
    {
        ok = true,
        expiresAt,
        user = new
        {
            id = u.Id,
            username = u.Username,
            display_name = u.DisplayName,
            role = u.Role,
            modules = u.Modules,
            data_scope = u.DataScope,
            status = u.Status
        }
    });
});
app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
{
    if (ctx.Items[SecurityGuard.SessionTokenHashItem] is string tokenHash)
    {
        using var db = Db();
        await db.ExecuteAsync("UPDATE app_session SET revoked_at=now() WHERE token_hash=@tokenHash", new { tokenHash });
    }
    SecurityGuard.ClearSessionCookies(ctx.Response);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/auth/change-password", async (HttpContext ctx, ChangePasswordDto d) =>
{
    if (string.IsNullOrEmpty(d.NewPassword)
        || d.NewPassword.Length < minimumPasswordLength
        || knownDefaultPasswords.Contains(d.NewPassword))
        return Results.BadRequest(new
        {
            ok = false,
            code = "PASSWORD_POLICY",
            message = $"新密码至少需要 {minimumPasswordLength} 个字符，且不能使用已知默认密码"
        });

    var userId = SecurityGuard.GetUserId(ctx.User);
    using var db = Db();
    var stored = await db.ExecuteScalarAsync<string?>("SELECT password FROM app_user WHERE id=@userId", new { userId });
    if (!SecurityGuard.VerifyPassword(d.CurrentPassword, stored, out _))
        return Results.Json(new { ok = false, code = "CURRENT_PASSWORD_INVALID", message = "当前密码不正确" }, statusCode: 400);

    await using var tx = await db.BeginTransactionAsync();
    await db.ExecuteAsync("UPDATE app_user SET password=@password WHERE id=@userId",
        new { userId, password = SecurityGuard.HashPassword(d.NewPassword) }, tx);
    await db.ExecuteAsync("UPDATE app_session SET revoked_at=now() WHERE user_id=@userId AND revoked_at IS NULL",
        new { userId }, tx);
    await tx.CommitAsync();
    SecurityGuard.ClearSessionCookies(ctx.Response);
    return Results.Ok(new { ok = true, reauthenticationRequired = true });
});

app.MapGet("/api/security/ai-summary", async (HttpContext ctx, CancellationToken cancellationToken) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可查看 AI 安全审计" }, statusCode: 403);
    return Results.Ok(await aiAbuseGuard.GetSummaryAsync(cancellationToken));
});

app.MapGet("/api/security/readiness", async (HttpContext ctx) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可查看安全就绪状态" }, statusCode: 403);
    using var db = Db();
    var modelKeys = await db.QuerySingleAsync(@"
        SELECT count(*) FILTER (WHERE api_key<>'')::int total,
               count(*) FILTER (WHERE api_key<>'' AND api_key NOT LIKE 'enc:v1:%')::int plaintext
        FROM llm_config");
    var passwordRows = await db.QueryAsync<PasswordAuditRow>("SELECT id AS Id,password AS Password FROM app_user WHERE status='启用'");
    var defaultPasswordAccounts = passwordRows.Count(row => knownDefaultPasswords.Any(candidate =>
        SecurityGuard.VerifyPassword(candidate, row.Password, out _)));
    var originsUseHttps = allowedOrigins.Length > 0 && allowedOrigins.All(origin =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !uri.IsLoopback);
    var auditHmacPersistent = !string.IsNullOrWhiteSpace(builder.Configuration["Security:AuditHmacKey"]);
    var keyRingReady = Directory.Exists(protectionKeyDirectory) && OperatingSystem.IsWindows();
    var readyForUntrustedUsers = Convert.ToInt32(modelKeys.plaintext) == 0
        && defaultPasswordAccounts == 0
        && secureCookies
        && originsUseHttps
        && auditHmacPersistent
        && keyRingReady;
    return Results.Ok(new
    {
        readyForUntrustedUsers,
        modelKeys = new { configured = Convert.ToInt32(modelKeys.total), plaintext = Convert.ToInt32(modelKeys.plaintext), protectedAtRest = Convert.ToInt32(modelKeys.plaintext) == 0 },
        passwords = new { knownDefaultAccounts = defaultPasswordAccounts, minimumLength = minimumPasswordLength },
        transport = new { secureCookies, originsUseHttps },
        telemetry = new { auditHmacPersistent },
        keyProtection = new { persistentKeyRing = Directory.Exists(protectionKeyDirectory), protectedByWindowsDpapi = OperatingSystem.IsWindows() }
    });
});

// ============ 账号设置 ============
app.MapGet("/api/users", async (HttpContext ctx) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可管理账号" }, statusCode: 403);
    using var db = Db();
    return Results.Ok(await db.QueryAsync("SELECT id,username,display_name,role,modules,data_scope,status FROM app_user ORDER BY id"));
});
app.MapPost("/api/users", async (HttpContext ctx, UserDto d) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "仅财务总监可管理账号" }, statusCode: 403);
    using var db = Db();
    if (d.Id > 0)
    {
        if (!string.IsNullOrEmpty(d.Password) && (d.Password.Length < minimumPasswordLength || knownDefaultPasswords.Contains(d.Password)))
            return Results.BadRequest(new { message = $"新密码至少需要 {minimumPasswordLength} 个字符，且不能使用已知默认密码" });
        await db.ExecuteAsync("UPDATE app_user SET display_name=@DisplayName,role=@Role,modules=@Modules,data_scope=@DataScope,status=@Status WHERE id=@Id", d);
        if (!string.IsNullOrEmpty(d.Password))
        {
            await db.ExecuteAsync("UPDATE app_user SET password=@password WHERE id=@id",
                new { id = d.Id, password = SecurityGuard.HashPassword(d.Password) });
            await db.ExecuteAsync("UPDATE app_session SET revoked_at=now() WHERE user_id=@id", new { id = d.Id });
        }
        else if (d.Status != "启用")
            await db.ExecuteAsync("UPDATE app_session SET revoked_at=now() WHERE user_id=@id", new { id = d.Id });
    }
    else
    {
        if (string.IsNullOrEmpty(d.Password) || d.Password.Length < minimumPasswordLength || knownDefaultPasswords.Contains(d.Password))
            return Results.BadRequest(new { message = $"创建账号时密码至少需要 {minimumPasswordLength} 个字符，且不能使用已知默认密码" });
        await db.ExecuteAsync(@"
            INSERT INTO app_user(username,display_name,role,modules,data_scope,status,password)
            VALUES(@Username,@DisplayName,@Role,@Modules,@DataScope,COALESCE(NULLIF(@Status,''),'启用'),@password)",
            new { d.Username, d.DisplayName, d.Role, d.Modules, d.DataScope, d.Status, password = SecurityGuard.HashPassword(d.Password) });
    }
    return Results.Ok(new { ok = true });
});

// ── 挂载预算引擎端点 ──
app.MapBudgetEndpoints(state);
app.MapDataQualityEndpoints(connStr);
app.MapMonitoringEndpoints(connStr, systemMonitor);
app.MapDatabaseBackupEndpoints(databaseBackup);
app.MapAiInsightEndpoints(aiInsightService);

app.Run();

record ExpRow(string Cat, double Amt);
record ImportBackupInfo(string FileName, string RelativePath, long Rows, string Sha256, DateTime CreatedAt);
record SkillSnapshot(string Name, string Description, string Body, string Version, DateTime LastWriteUtc, string? Error);
record ImportDuplicateRow(string FileName, string ImportedAt, string ImportedBy);
record PasswordMigrationRow(int Id, string? Password);
record LoginUserRow(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string Status, string Password);
record PasswordAuditRow(int Id, string Password);
record ExpDetailRow(string Cat, string SubCat, double Amt);
record MetricTarget(string Code, string Name, double Target, string Direction, double MaxScore);
record NameVal(string Name, double Value);
record InvRow(string Type, double B30, double B3090, double B90180, double B180360, double B360);
record StaleRow(string Code, string Name, string Wh, string Type, double Q30, double Q3090, double Q90180, double Q180360, double Q360, double B30, double B3090, double B90180, double B180360, double B360, double Qty, double Amt);
record SkuRow(string Sku2, long Qty, double Rev, double Var);
record SkuProfitBase(string Sku, string Name, string Category, double Qty, double Revenue, double OriginalRevenue, double Material, double Outsourcing, double Machining, double Packaging, double MinPrice, double MaxPrice, double? StandardUnitCost, long RowCount, int ActiveMonths);
record SkuProfitExpense(double Manufacturing, double PeriodExpense);
record SkuProfitMonthlyBase(string Ym, double Revenue, double Qty, double DirectCost, int SkuCount);
record SkuProfitMonthlyExpense(string Ym, double Manufacturing, double PeriodExpense);
record TrendRow(string Ym, double StdH, double ActH);
record DiffRow(string Sku2, double Actual, double Standard);
record ProductionReceiptSummary(double OutputValue, double ReceiptQty, double DirectMaterial, double Outsourcing, double PackagingLabor, double MachiningLabor, double PriceMatchedQty, double PriceUnmatchedQty);
record PayrollProductionRow(string Month, string EmploymentType, double PackagingAmount, double MachiningAmount, double MachiningAttendanceHours, double PackagingAttendanceHours);
record PayrollLaborPool(double Amount, double AttendanceHours);
record LaborAllocationRow(string Month, string SourceGroup, string EmploymentType, string ActivityCode, string ActivityName, string CostDestination, bool IncludeInMachining, double Hours);
record ProductionEfficiencyBase(string Ym, double StandardHours, double MatchedQty, double UnmatchedQty);
record ProductionValueTrend(string Ym, double FinishedOutputValue, double FinishedDirectMaterial, double FinishedOutsourcing, double FinishedPackagingLabor, double SemiOutputValue, double SemiDirectMaterial, double SemiMachiningLabor);
record CashSummary(double Income, double Payment, double Net, double ExTax, double OperatingNet, long Rows);
record CashTrendRow(string Ym, double Income, double Payment, double Net);
record CashBreakdownRow(string Name, double Income, double Payment, double Net, long RowCount);
record CashItemRow(string Name, string Category, double Income, double Payment, double Net, long RowCount);
record CashDetailRow(string Month, string Company, string Category, string Item, string Counterparty, string Summary, double Income, double Payment, double Net);
record CvpCostSplit(double FixedCost, double VariableExpense);
record CvpSkuMetric(string Sku2, long Qty, double Rev, double VarCost, double Cm, double CmRatio);
record CvpResult(
    string Period, string Company, double Revenue, double VarCost, double SalesVariableCost, double VariableExpense,
    double FixedCost, long Qty, double Contribution, double CmRatio, double BreakevenRev, double BreakevenQty,
    double SafetyMargin, double UnitPrice, double UnitVar, double UnitCm, double OperatingLeverage,
    double OperatingProfit, IReadOnlyList<CvpSkuMetric> Skus, string Calculation, IReadOnlyList<string> DataSources);
record LlmDto(int Id, string Provider, string Model, string BaseUrl, string ApiKey, double? Temperature, int? MaxTokens, double? TopP, string? Thinking);
record EnabledDto(bool Value);
record RoleDto(string Role);
record DesignDto(string Question, string Analysis, bool? Refine, string? Instruction, string? CurrentHtml);
record LoginDto(string Username, string Password);
record ChangePasswordDto(string CurrentPassword, string NewPassword);
record AskDto(string Question, string? Period, string? Company, int? ConvId);
record ReportDto(string Title, string Question, string Content, string Kind);
record BudgetDto(int Id, string Company, string AccountL1, string AccountL2, string Period, double Amount, string Submitter);
record StatusDto(string Status);
record UserDto(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string Status, string? Password);
