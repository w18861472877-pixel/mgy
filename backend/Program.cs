using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using System.Net;
using System.ClientModel;
using Microsoft.AspNetCore.HttpOverrides;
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
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});
var protectionKeyDirectory = builder.Configuration["Security:DataProtection:KeyDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "security-keys");
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("FinanceAnalysisSystem")
    .PersistKeysToFileSystem(new DirectoryInfo(protectionKeyDirectory));
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi();
builder.Services.AddSingleton<ModelKeyProtector>();

var connStr = DatabaseConnectionResolver.Resolve(
    builder.Configuration.GetConnectionString("Pg"),
    builder.Configuration);
await DatabasePrivilegeGuard.EnsureLeastPrivilegeAsync(connStr);
var slowRequestMs = builder.Configuration.GetValue("Monitoring:SlowRequestMs", 800);
var slowSqlMs = builder.Configuration.GetValue("Monitoring:SlowSqlMs", 500);
var maxMonitorEvents = builder.Configuration.GetValue("Monitoring:MaxMemoryEvents", 2000);
var sessionHours = Math.Clamp(builder.Configuration.GetValue("Security:SessionHours", 12), 1, 168);
var secureCookies = builder.Configuration.GetValue("Security:Cookies:Secure", false);
var knownDefaultPasswords = builder.Configuration.GetSection("Security:PasswordPolicy:KnownDefaults").Get<string[]>() ?? ["123456"];
var minimumPasswordLength = Math.Clamp(builder.Configuration.GetValue("Security:PasswordPolicy:MinimumLength", 8), 8, 128);
var loginMaxFailures = Math.Clamp(builder.Configuration.GetValue("Security:LoginProtection:AccountMaxFailures", 5), 3, 20);
var loginFailureWindowMinutes = Math.Clamp(builder.Configuration.GetValue("Security:LoginProtection:AccountWindowMinutes", 15), 1, 120);
var loginLockMinutes = Math.Clamp(builder.Configuration.GetValue("Security:LoginProtection:AccountLockMinutes", 15), 1, 1440);
var dummyLoginPasswordHash = SecurityGuard.HashPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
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
    builder.Configuration.GetValue("Backup:CommandTimeoutMinutes", 15),
    builder.Configuration.GetValue("Backup:AdminRole", "") ?? "",
    builder.Configuration.GetValue("Backup:AdminConnectionString", "") ?? "",
    builder.Configuration.GetValue("Backup:RestoreTemplateDatabase", "template0") ?? "template0");
var databaseBackup = new DatabaseBackupService(connStr, backupOptions, builder.Environment.ContentRootPath);
builder.Services.AddSingleton(databaseBackup);
builder.Services.AddHostedService(sp => new DatabaseBackupWorker(
    sp.GetRequiredService<DatabaseBackupService>(), sp.GetRequiredService<SystemMonitor>()));
var aiInsightService = new AiInsightService(connStr);
builder.Services.AddSingleton(aiInsightService);
var aiScopedDataTools = new AiScopedDataTools(connStr);
await aiScopedDataTools.EnsureDatabaseSecurityAsync();
builder.Services.AddSingleton(aiScopedDataTools);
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
app.UseForwardedHeaders();
app.UseCors();
app.UseSystemExceptionHandling(systemMonitor);
app.UseServerSessionAuthentication(connStr);
dataScopeGuard.UseMiddleware(app);
aiAbuseGuard.UseMiddleware(app);
app.UseRateLimiter();
app.UseRequestMonitoring(systemMonitor);
app.Use(async (context, next) =>
{
    if (context.Request.Query.TryGetValue("period", out var queryPeriod)
        && !TryNormalizePeriod(queryPeriod.ToString(), out _, out var error))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new
        {
            code = "INVALID_PERIOD",
            message = error
        }, context.RequestAborted);
        return;
    }
    await next();
});
NpgsqlConnection Db() => new(connStr);
var httpRaw = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 原生流式：超时由请求取消令牌控制

// 数据库结构迁移必须由独立迁移管理员执行，运行账号默认不具备 DDL/对象所有权。
if (builder.Configuration.GetValue("Database:RunStartupMigrations", false))
{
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
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS app_login_security(
            user_id int PRIMARY KEY REFERENCES app_user(id) ON DELETE CASCADE,
            failed_count int NOT NULL DEFAULT 0 CHECK (failed_count>=0),
            window_started_at timestamptz NOT NULL DEFAULT now(),
            locked_until timestamptz,
            last_failed_at timestamptz,
            last_failed_ip text)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_app_login_security_locked ON app_login_security(locked_until) WHERE locked_until IS NOT NULL");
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
        await initDb.ExecuteAsync("ALTER TABLE ai_message ADD COLUMN IF NOT EXISTS images jsonb NOT NULL DEFAULT '[]'::jsonb");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_message_conv ON ai_message(conversation_id, id)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_report(
            id serial PRIMARY KEY, title text, question text, content text, kind text,
            created_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync("ALTER TABLE ai_report ADD COLUMN IF NOT EXISTS owner_user_id int REFERENCES app_user(id)");
        await initDb.ExecuteAsync("ALTER TABLE ai_report ADD COLUMN IF NOT EXISTS data_scope text NOT NULL DEFAULT ''");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_report_owner_time ON ai_report(owner_user_id, created_at DESC)");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_design_draft(
            owner_user_id int NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
            source_hash char(64) NOT NULL,
            data_scope text NOT NULL DEFAULT '',
            question text NOT NULL DEFAULT '',
            content text NOT NULL DEFAULT '',
            completed_batches int NOT NULL DEFAULT 0,
            total_batches int NOT NULL DEFAULT 0,
            source_units int NOT NULL DEFAULT 0,
            page_count int NOT NULL DEFAULT 0,
            status text NOT NULL DEFAULT 'draft',
            model text NOT NULL DEFAULT '',
            skill_version text NOT NULL DEFAULT '',
            created_at timestamptz NOT NULL DEFAULT now(),
            updated_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY(owner_user_id,source_hash))");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_design_draft_updated ON ai_design_draft(owner_user_id,updated_at DESC)");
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
        // 销售价格历史与销售收入快照：真实收入优先，缺失时才按生效价格表自动补价。
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS dim_product_price (
            ""SKU"" text NOT NULL,
            ""SKU2"" text,
            ""公司"" text NOT NULL DEFAULT '全部',
            ""未税单价"" numeric(18,6) NOT NULL CHECK (""未税单价"" >= 0),
            ""生效日期"" date NOT NULL,
            ""失效日期"" date,
            ""价格版本"" text NOT NULL DEFAULT '',
            ""状态"" text NOT NULL DEFAULT '启用',
            ""备注"" text,
            CONSTRAINT dim_product_price_pk PRIMARY KEY (""SKU"", ""公司"", ""生效日期""),
            CONSTRAINT dim_product_price_date_ck CHECK (""失效日期"" IS NULL OR ""失效日期"" > ""生效日期"")
        )");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_product_price_sku2_date ON dim_product_price(\"SKU2\",\"公司\",\"生效日期\" DESC)");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_product_price_active ON dim_product_price(\"SKU\",\"公司\",\"状态\",\"生效日期\" DESC)");
        // 仅在升级旧库时将成品主数据中的历史价格一次性迁入价格历史；迁移后主数据不再保存价格。
        var hasLegacyProductPrice = await initDb.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name='dim_product' AND column_name='未税单价'
            )");
        if (hasLegacyProductPrice)
            await initDb.ExecuteAsync(@"INSERT INTO dim_product_price(
                    ""SKU"",""SKU2"",""公司"",""未税单价"",""生效日期"",""价格版本"",""状态"",""备注"")
                SELECT btrim(""SKU""), NULLIF(btrim(""SKU2""),''), '全部', ""未税单价"", DATE '1900-01-01',
                       'PRODUCT-INIT', '启用', '由成品SKU原未税单价迁移；正式启用后请维护实际生效日期'
                FROM dim_product
                WHERE COALESCE(btrim(""SKU""),'')<>'' AND ""未税单价"" IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM dim_product_price)
                ON CONFLICT (""SKU"",""公司"",""生效日期"") DO NOTHING");
        await initDb.ExecuteAsync(@"ALTER TABLE IF EXISTS dim_product
            DROP COLUMN IF EXISTS ""未税单价"",
            DROP COLUMN IF EXISTS ""易飞含税价""");
        await initDb.ExecuteAsync(@"ALTER TABLE IF EXISTS dim_product ADD COLUMN IF NOT EXISTS ""品类"" text");
        await initDb.ExecuteAsync(@"ALTER TABLE IF EXISTS dim_standard_hours ADD COLUMN IF NOT EXISTS ""工序编号"" text");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_sales ADD COLUMN IF NOT EXISTS \"收入来源\" text NOT NULL DEFAULT '历史导入'");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_sales ADD COLUMN IF NOT EXISTS \"价格版本\" text");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_sales ADD COLUMN IF NOT EXISTS \"价格匹配状态\" text NOT NULL DEFAULT '历史数据未追溯'");
        // 标准成本按销售日期版本化；销售表继续保存四项成本快照，历史报表不随主数据改写。
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_standard_cost ADD COLUMN IF NOT EXISTS \"生效日期\" date NOT NULL DEFAULT DATE '1900-01-01'");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_standard_cost ADD COLUMN IF NOT EXISTS \"失效日期\" date");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_standard_cost ADD COLUMN IF NOT EXISTS \"成本版本\" text NOT NULL DEFAULT 'STANDARD-INIT'");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_standard_cost ADD COLUMN IF NOT EXISTS \"状态\" text NOT NULL DEFAULT '启用'");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_standard_cost ADD COLUMN IF NOT EXISTS \"备注\" text");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_sales ADD COLUMN IF NOT EXISTS \"成本版本\" text");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_sales ADD COLUMN IF NOT EXISTS \"成本匹配状态\" text NOT NULL DEFAULT '历史数据未追溯'");
        await initDb.ExecuteAsync(@"DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='fact_standard_cost_date_ck') THEN
                ALTER TABLE fact_standard_cost ADD CONSTRAINT fact_standard_cost_date_ck
                    CHECK (""失效日期"" IS NULL OR ""失效日期"">""生效日期"");
            END IF;
        END $$");
        await initDb.ExecuteAsync(@"CREATE UNIQUE INDEX IF NOT EXISTS idx_standard_cost_sku_date
            ON fact_standard_cost(""SKU2"",""生效日期"") WHERE COALESCE(TRIM(""SKU2""),'')<>''");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_standard_cost_active
            ON fact_standard_cost(""SKU2"",""状态"",""生效日期"" DESC)");
        // 半成品 BOM 成本同样按业务日期版本化；历史数据沿用初始化版本并长期有效。
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_semi_finished_cost ADD COLUMN IF NOT EXISTS \"生效日期\" date NOT NULL DEFAULT DATE '1900-01-01'");
        await initDb.ExecuteAsync("ALTER TABLE IF EXISTS fact_semi_finished_cost ADD COLUMN IF NOT EXISTS \"失效日期\" date");
        await initDb.ExecuteAsync(@"DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='fact_semi_finished_cost_date_ck') THEN
                ALTER TABLE fact_semi_finished_cost ADD CONSTRAINT fact_semi_finished_cost_date_ck
                    CHECK (""失效日期"" IS NULL OR ""失效日期"">""生效日期"");
            END IF;
        END $$");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_semi_finished_cost_effective
            ON fact_semi_finished_cost(""元件品号"",""生效日期"" DESC)");
        // ERP 品号主数据：“会计”来源列实际是品号类别编码，不是会计科目。
        // 无仓库库龄按品号关联本表判定存货分类；“主要仓库”只表示物理主仓。
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS dim_item_master (
            ""品号"" text PRIMARY KEY,
            ""品名"" text NOT NULL DEFAULT '',
            ""工时底数"" numeric,
            ""规格"" text,
            ""固定前置天数"" numeric,
            ""主要仓库"" text,
            ""品号类别编码"" text NOT NULL,
            ""品号类别名称"" text NOT NULL,
            ""存货分类"" text NOT NULL,
            ""品号属性"" text,
            CONSTRAINT dim_item_master_item_ck CHECK (btrim(""品号"")<>''),
            CONSTRAINT dim_item_master_category_ck CHECK (btrim(""品号类别编码"")<>''),
            CONSTRAINT dim_item_master_inventory_type_ck CHECK (""存货分类"" IN ('原材料','半成品','成品','其他'))
        )");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_item_master_inventory_type
            ON dim_item_master(""存货分类"",""品号"")");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_item_master_category_code
            ON dim_item_master(""品号类别编码"")");
        await initDb.ExecuteAsync(@"COMMENT ON TABLE dim_item_master IS
            'ERP品号主数据；品号类别编码来自ERP品号信息“会计”列，用于无仓库库龄分类'");
        // 库存标准成本映射：库存品号直接映射到成品 SKU2 或半成品元件品号。
        // 原材料不进入本表，继续使用来源表金额。
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS dim_inventory_cost_mapping (
            ""库存类别"" text NOT NULL,
            ""库存品号"" text NOT NULL,
            ""库存品名"" text,
            ""标准成本编码"" text NOT NULL,
            ""生效日期"" date NOT NULL,
            ""失效日期"" date,
            ""状态"" text NOT NULL DEFAULT '启用',
            ""备注"" text,
            CONSTRAINT dim_inventory_cost_mapping_category_ck CHECK (btrim(""库存类别"") IN ('成品','半成品')),
            CONSTRAINT dim_inventory_cost_mapping_item_ck CHECK (btrim(""库存品号"")<>''),
            CONSTRAINT dim_inventory_cost_mapping_cost_code_ck CHECK (btrim(""标准成本编码"")<>''),
            CONSTRAINT dim_inventory_cost_mapping_status_ck CHECK (btrim(""状态"") IN ('启用','停用')),
            CONSTRAINT dim_inventory_cost_mapping_date_ck CHECK (""失效日期"" IS NULL OR ""失效日期"">""生效日期"")
        )");
        // 云端表由受控迁移账号持有；应用账号只有业务 DML 权限，不能重复执行表级 DDL。
        // 仅当当前连接拥有该表时补建索引和注释，避免启动迁移中断并跳过后续兼容升级。
        var ownsInventoryCostMapping = await initDb.ExecuteScalarAsync<bool>(@"
            SELECT pg_get_userbyid(c.relowner)=current_user
            FROM pg_class c
            WHERE c.oid='dim_inventory_cost_mapping'::regclass");
        if (ownsInventoryCostMapping)
        {
            await initDb.ExecuteAsync(@"CREATE UNIQUE INDEX IF NOT EXISTS idx_inventory_cost_mapping_version
                ON dim_inventory_cost_mapping(""库存类别"",""库存品号"",""生效日期"")");
            await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_inventory_cost_mapping_lookup
                ON dim_inventory_cost_mapping(""库存类别"",""库存品号"",""状态"",""生效日期"" DESC)");
            await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_inventory_cost_mapping_cost_code
                ON dim_inventory_cost_mapping(""库存类别"",""标准成本编码"",""状态"")");
            await initDb.ExecuteAsync(@"COMMENT ON TABLE dim_inventory_cost_mapping IS
                '库存标准成本映射：只需覆盖实际库存事实品号；目标成本允许随后补齐，不要求映射表、成品 SKU 表和成本表数量一致'");
        }
        // 委外计价规则按委外进货品名匹配：空品名为工艺通用价，非空品名为品名专用价。
        // 旧数据按单位自动识别为按重量；按件规则不再依赖子件重量表。
        // 兼容上一版刚增加的“品号”字段：升级时原位改名，保留已经维护的值和字段顺序。
        await initDb.ExecuteAsync(@"DO $$
        BEGIN
            IF EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name='dim_outsourcing_price' AND column_name='品号'
            ) AND NOT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name='dim_outsourcing_price' AND column_name='品名'
            ) THEN
                ALTER TABLE dim_outsourcing_price RENAME COLUMN ""品号"" TO ""品名"";
            END IF;
        END $$");
        await initDb.ExecuteAsync(@"ALTER TABLE IF EXISTS dim_outsourcing_price
            ADD COLUMN IF NOT EXISTS ""品名"" text,
            ADD COLUMN IF NOT EXISTS ""计价方式"" text,
            ADD COLUMN IF NOT EXISTS ""失效日期"" text,
            ADD COLUMN IF NOT EXISTS ""价格版本"" text,
            ADD COLUMN IF NOT EXISTS ""状态"" text,
            ADD COLUMN IF NOT EXISTS ""备注"" text");
        await initDb.ExecuteAsync(@"UPDATE dim_outsourcing_price
            SET ""品名""=COALESCE(""品名"",''),
                ""计价方式""=CASE
                    WHEN COALESCE(btrim(""计价方式""),'')<>'' THEN btrim(""计价方式"")
                    WHEN upper(replace(COALESCE(""单位"",''),' ','')) IN ('KG','公斤','千克','元/KG') THEN '按重量'
                    WHEN upper(replace(COALESCE(""单位"",''),' ','')) IN ('件','PC','PCS','元/件') THEN '按件'
                    ELSE '待配置' END,
                ""价格版本""=COALESCE(NULLIF(btrim(""价格版本""),''),'OUTSOURCE-INIT'),
                ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')");
        await initDb.ExecuteAsync(@"ALTER TABLE dim_outsourcing_price
            ALTER COLUMN ""品名"" SET DEFAULT '',
            ALTER COLUMN ""计价方式"" SET DEFAULT '按重量', ALTER COLUMN ""计价方式"" SET NOT NULL,
            ALTER COLUMN ""价格版本"" SET DEFAULT 'OUTSOURCE-INIT', ALTER COLUMN ""价格版本"" SET NOT NULL,
            ALTER COLUMN ""状态"" SET DEFAULT '启用', ALTER COLUMN ""状态"" SET NOT NULL");
        await initDb.ExecuteAsync(@"ALTER TABLE IF EXISTS dim_outsourcing_weight
            ADD COLUMN IF NOT EXISTS ""品号"" text,
            ADD COLUMN IF NOT EXISTS ""状态"" text,
            ADD COLUMN IF NOT EXISTS ""备注"" text");
        await initDb.ExecuteAsync(@"UPDATE dim_outsourcing_weight
            SET ""品号""=COALESCE(""品号"",''),
                ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')");
        await initDb.ExecuteAsync(@"ALTER TABLE dim_outsourcing_weight
            ALTER COLUMN ""品号"" SET DEFAULT '',
            ALTER COLUMN ""状态"" SET DEFAULT '启用', ALTER COLUMN ""状态"" SET NOT NULL");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_outsourcing_price_match
            ON dim_outsourcing_price(""工艺编号"",""委外供应商"",""品名"",""状态"")");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_outsourcing_weight_sku
            ON dim_outsourcing_weight(""品号"",""状态"")");
        await initDb.ExecuteAsync(@"CREATE INDEX IF NOT EXISTS idx_outsourcing_weight_name
            ON dim_outsourcing_weight(""品名"",""状态"")");
        await initDb.ExecuteAsync(@"CREATE OR REPLACE VIEW vw_outsourcing_payment_base AS
            WITH receipt_base AS (
                SELECT o.*,
                       CASE
                         WHEN o.""验收/退货日"" ~ '^\d{8}$' THEN to_date(o.""验收/退货日"",'YYYYMMDD')
                         WHEN o.""验收/退货日"" ~ '^\d{4}-\d{1,2}-\d{1,2}' THEN to_date(substring(o.""验收/退货日"",1,10),'YYYY-MM-DD')
                         WHEN o.""验收/退货日"" ~ '^\d{4}/\d{1,2}/\d{1,2}' THEN to_date(substring(o.""验收/退货日"",1,10),'YYYY/MM/DD')
                         ELSE NULL END AS receipt_date
                FROM fact_outsourcing_receipt o
            ), process_names AS (
                SELECT DISTINCT ON (""工艺编号"") ""工艺编号"",""项目名称""
                FROM dim_outsourcing_price
                WHERE COALESCE(NULLIF(btrim(""项目名称""),''),'')<>''
                ORDER BY ""工艺编号"", to_date(""生效日期"",'YYYY-MM-DD') DESC
            ), matched AS (
                SELECT o.*,
                       p.""项目名称"" AS matched_process_name,
                       p.""单价""::float8 AS matched_price,
                       p.""单位"" AS matched_price_unit,
                       p.""计价方式"" AS matched_pricing_method,
                       p.""生效日期"" AS matched_effective_date,
                       p.""价格版本"" AS matched_price_version,
                       p.""品名"" AS matched_price_sku,
                       w.unit_weight,
                       c.unit_cost AS scrap_unit_cost,
                       pn.""项目名称"" AS latest_process_name,
                       COALESCE(catalog.catalog_count,0) AS catalog_count,
                       catalog.next_effective_date,
                       CASE WHEN o.""异动别""='退货' THEN -1 ELSE 1 END AS direction
                FROM receipt_base o
                LEFT JOIN LATERAL (
                    SELECT p.*
                    FROM dim_outsourcing_price p
                    WHERE p.""工艺编号""=o.""工艺""
                      AND p.""委外供应商""=o.""委外供应商""
                      AND COALESCE(p.""状态"",'启用')='启用'
                      AND (COALESCE(btrim(p.""品名""),'')='' OR btrim(p.""品名"")=btrim(o.""品名""))
                      AND o.receipt_date IS NOT NULL
                      AND to_date(p.""生效日期"",'YYYY-MM-DD')<=o.receipt_date
                      AND (COALESCE(btrim(p.""失效日期""),'')='' OR o.receipt_date<to_date(p.""失效日期"",'YYYY-MM-DD'))
                    ORDER BY (COALESCE(btrim(p.""品名""),'')<>'') DESC,
                             to_date(p.""生效日期"",'YYYY-MM-DD') DESC
                    LIMIT 1
                ) p ON true
                LEFT JOIN LATERAL (
                    SELECT w.""重量""::float8 AS unit_weight
                    FROM dim_outsourcing_weight w
                    WHERE COALESCE(w.""状态"",'启用')='启用'
                      AND ((COALESCE(btrim(w.""品号""),'')<>'' AND btrim(w.""品号"")=btrim(o.""品号""))
                        OR (COALESCE(btrim(w.""品号""),'')='' AND w.""品名""=o.""品名""))
                    ORDER BY (COALESCE(btrim(w.""品号""),'')<>'') DESC
                    LIMIT 1
                ) w ON true
                LEFT JOIN LATERAL (
                    SELECT COUNT(*)::int AS catalog_count,
                           MIN(to_date(cp.""生效日期"",'YYYY-MM-DD')) FILTER (
                               WHERE o.receipt_date IS NOT NULL AND to_date(cp.""生效日期"",'YYYY-MM-DD')>o.receipt_date) AS next_effective_date
                    FROM dim_outsourcing_price cp
                    WHERE cp.""工艺编号""=o.""工艺""
                      AND cp.""委外供应商""=o.""委外供应商""
                      AND COALESCE(cp.""状态"",'启用')='启用'
                      AND (COALESCE(btrim(cp.""品名""),'')='' OR btrim(cp.""品名"")=btrim(o.""品名""))
                ) catalog ON true
                LEFT JOIN process_names pn ON pn.""工艺编号""=o.""工艺""
                LEFT JOIN LATERAL (
                    SELECT CASE
                             WHEN COUNT(DISTINCT round(c.""合计""::numeric,6)) FILTER (WHERE c.""合计"" IS NOT NULL)<=1
                             THEN MAX(c.""合计"")::float8 ELSE NULL END AS unit_cost
                    FROM fact_semi_finished_cost c
                    WHERE btrim(c.""元件品号"")=btrim(o.""品号"")
                      AND o.receipt_date IS NOT NULL
                      AND c.""生效日期""<=o.receipt_date
                      AND (c.""失效日期"" IS NULL OR o.receipt_date<c.""失效日期"")
                      AND c.""生效日期""=(
                          SELECT MAX(x.""生效日期"")
                          FROM fact_semi_finished_cost x
                          WHERE btrim(x.""元件品号"")=btrim(o.""品号"")
                            AND x.""生效日期""<=o.receipt_date
                            AND (x.""失效日期"" IS NULL OR o.receipt_date<x.""失效日期""))
                ) c ON true
            ), normalized AS (
                SELECT matched.*,
                       COALESCE(NULLIF(btrim(matched_pricing_method),''),'按重量') AS pricing_method,
                       COALESCE(NULLIF(btrim(matched_price_unit),''),CASE WHEN matched_pricing_method='按件' THEN '件' ELSE 'KG' END) AS pricing_unit,
                       COALESCE(matched_price,""委外单价"",0)::float8 AS effective_price,
                       COALESCE(NULLIF(""计价数量"",0),""验收/退货数量"",0)::float8 AS billing_qty,
                       COALESCE(""验收/退货数量"",0)::float8 AS receipt_qty,
                       matched_price IS NOT NULL AS price_matched
                FROM matched
            )
            SELECT normalized.*,
                   COALESCE(matched_process_name,latest_process_name,""工艺""::text) AS process_name,
                   CASE WHEN matched_price IS NULL THEN '单据价兜底'
                        WHEN COALESCE(btrim(matched_price_sku),'')<>'' THEN '品名专用价格'
                        ELSE '工艺通用价格' END AS price_source,
                   CASE WHEN pricing_method='按件' THEN billing_qty
                        WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty
                        ELSE 0 END::float8 AS charge_quantity,
                   CASE WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty ELSE 0 END::float8 AS charge_weight,
                   (pricing_method='按重量') AS weight_required,
                   (pricing_method='按重量' AND unit_weight IS NULL) AS weight_missing,
                   (pricing_method IN ('按重量','按件')) AS method_supported,
                   (direction * CASE WHEN pricing_method='按件' THEN billing_qty
                                     WHEN pricing_method='按重量' THEN COALESCE(unit_weight,0)*billing_qty
                                     ELSE 0 END * effective_price)::float8 AS payable
            FROM normalized");
        // 经营概览、本量利和 SKU 盈利共用同一销售盈利底表。
        // 收入优先保留销售事实快照，仅在快照为空时使用成交单价或销售日期有效价格补算；
        // 四项成本始终使用销售事实中的版本快照，标准成本匹配仅用于完整性检查和追溯。
        await initDb.ExecuteAsync(@"CREATE OR REPLACE VIEW vw_sales_profit_base AS
            WITH sales_base AS (
                SELECT s.*,
                       CASE
                           WHEN s.""订单时间"" ~ '^\d{8}$' THEN to_date(s.""订单时间"",'YYYYMMDD')
                           WHEN s.""订单时间"" ~ '^\d{4}-\d{1,2}-\d{1,2}' THEN to_date(substring(s.""订单时间"",1,10),'YYYY-MM-DD')
                           WHEN s.""订单时间"" ~ '^\d{4}/\d{1,2}/\d{1,2}' THEN to_date(substring(s.""订单时间"",1,10),'YYYY/MM/DD')
                           WHEN s.""订单时间"" ~ '^\d{4}-\d{1,2}$' THEN to_date(s.""订单时间""||'-01','YYYY-MM-DD')
                           ELSE NULL
                       END AS sale_date
                FROM fact_sales s
            ), matched AS (
                SELECT b.*,
                       COALESCE(px.unit_price,p2.unit_price) AS baseline_price,
                       COALESCE(px.price_version,p2.price_version) AS baseline_price_version,
                       CASE WHEN px.unit_price IS NOT NULL THEN 'SKU'
                            WHEN p2.unit_price IS NOT NULL THEN 'SKU2'
                            ELSE NULL END AS baseline_match_level,
                       std.cost_version AS matched_standard_cost_version
                FROM sales_base b
                LEFT JOIN LATERAL (
                    SELECT p.""未税单价""::numeric AS unit_price,
                           COALESCE(p.""价格版本"",'') AS price_version
                    FROM dim_product_price p
                    WHERE p.""SKU""=b.""SKU""
                      AND p.""公司"" IN (b.""公司"",'全部','all')
                      AND COALESCE(p.""状态"",'启用')='启用'
                      AND b.sale_date IS NOT NULL
                      AND p.""生效日期""<=b.sale_date
                      AND (p.""失效日期"" IS NULL OR b.sale_date<p.""失效日期"")
                    ORDER BY CASE WHEN p.""公司""=b.""公司"" THEN 0 ELSE 1 END,
                             p.""生效日期"" DESC
                    LIMIT 1
                ) px ON true
                LEFT JOIN LATERAL (
                    SELECT p.""未税单价""::numeric AS unit_price,
                           COALESCE(p.""价格版本"",'') AS price_version
                    FROM dim_product_price p
                    WHERE px.unit_price IS NULL
                      AND COALESCE(NULLIF(btrim(b.""SKU2""),''),'')<>''
                      AND p.""SKU2""=b.""SKU2""
                      AND p.""公司"" IN (b.""公司"",'全部','all')
                      AND COALESCE(p.""状态"",'启用')='启用'
                      AND b.sale_date IS NOT NULL
                      AND p.""生效日期""<=b.sale_date
                      AND (p.""失效日期"" IS NULL OR b.sale_date<p.""失效日期"")
                      AND NOT EXISTS (
                          SELECT 1
                          FROM dim_product_price q
                          WHERE q.""SKU2""=b.""SKU2""
                            AND q.""公司"" IN (b.""公司"",'全部','all')
                            AND COALESCE(q.""状态"",'启用')='启用'
                            AND q.""生效日期""<=b.sale_date
                            AND (q.""失效日期"" IS NULL OR b.sale_date<q.""失效日期"")
                            AND q.""未税单价""<>p.""未税单价"")
                    ORDER BY CASE WHEN p.""公司""=b.""公司"" THEN 0 ELSE 1 END,
                             p.""生效日期"" DESC
                    LIMIT 1
                ) p2 ON true
                LEFT JOIN LATERAL (
                    SELECT COALESCE(c.""成本版本"",'') AS cost_version
                    FROM fact_standard_cost c
                    WHERE c.""SKU2""=b.""SKU2""
                      AND COALESCE(c.""状态"",'启用')='启用'
                      AND b.sale_date IS NOT NULL
                      AND c.""生效日期""<=b.sale_date
                      AND (c.""失效日期"" IS NULL OR b.sale_date<c.""失效日期"")
                    ORDER BY c.""生效日期"" DESC
                    LIMIT 1
                ) std ON true
            )
            SELECT
                ""订单时间"",""SKU"",""SKU2"",""产品类别"",""公司"",""数量"",
                ""原单价"",""折扣"",""销售单价"",""销售价格"",
                ""直接材料"",""委外加工"",""机加人工"",""包装人工"",
                ""收入来源"",""价格版本"",""价格匹配状态"",""成本版本"",""成本匹配状态"",
                sale_date AS ""销售日期"",
                CASE WHEN ""销售价格"" IS NOT NULL THEN ""销售价格""
                     WHEN ""销售单价"" IS NOT NULL AND ""数量"" IS NOT NULL THEN ""销售单价""*""数量""
                     WHEN baseline_price IS NOT NULL AND ""数量"" IS NOT NULL THEN baseline_price*""数量""
                     ELSE NULL END AS ""有效销售收入"",
                CASE WHEN ""销售价格"" IS NOT NULL AND COALESCE(""数量"",0)<>0 THEN ""销售价格""/""数量""
                     WHEN ""销售价格"" IS NOT NULL THEN COALESCE(""销售单价"",0)
                     WHEN ""销售单价"" IS NOT NULL THEN ""销售单价""
                     ELSE baseline_price END AS ""有效销售单价"",
                CASE WHEN ""销售价格"" IS NOT NULL THEN COALESCE(NULLIF(btrim(""收入来源""),''),'历史导入')
                     WHEN ""销售单价"" IS NOT NULL AND ""数量"" IS NOT NULL THEN '成交单价运行时补算'
                     WHEN baseline_price IS NOT NULL AND ""数量"" IS NOT NULL THEN '价格表运行时补算'
                     ELSE '未定价' END AS ""有效收入来源"",
                CASE WHEN ""销售价格"" IS NOT NULL AND COALESCE(""数量"",0)<>0 AND ""销售价格""=0 THEN '零收入待核对'
                     WHEN ""销售价格"" IS NOT NULL THEN '有效收入快照'
                     WHEN ""销售单价"" IS NOT NULL AND ""数量"" IS NOT NULL THEN '成交单价运行时补算'
                     WHEN baseline_price IS NOT NULL AND ""数量"" IS NOT NULL THEN '价格表运行时补算'
                     ELSE '未定价' END AS ""收入计算状态"",
                baseline_price AS ""收入基准价格"",
                baseline_price_version AS ""收入价格版本"",
                COALESCE(baseline_match_level,'未匹配') AS ""收入价格匹配层级"",
                ""直接材料"" AS ""利润直接材料"",
                ""委外加工"" AS ""利润委外加工"",
                ""机加人工"" AS ""利润机加人工"",
                ""包装人工"" AS ""利润包装人工"",
                CASE WHEN ""直接材料"" IS NULL OR ""委外加工"" IS NULL OR ""机加人工"" IS NULL OR ""包装人工"" IS NULL
                     THEN NULL ELSE ""直接材料""+""委外加工""+""机加人工""+""包装人工"" END AS ""利润直接成本"",
                CASE WHEN ""直接材料"" IS NULL OR ""委外加工"" IS NULL OR ""机加人工"" IS NULL OR ""包装人工"" IS NULL
                     THEN '成本快照缺失' ELSE '有效成本快照' END AS ""成本快照状态"",
                matched_standard_cost_version AS ""匹配标准成本版本"",
                CASE WHEN matched_standard_cost_version IS NULL THEN '未匹配标准成本' ELSE '已匹配标准成本' END AS ""标准成本匹配状态""
            FROM matched");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS app_sales_cost_recalculation_log (
            id bigserial PRIMARY KEY,
            period text NOT NULL,
            company text NOT NULL,
            matched_rows bigint NOT NULL DEFAULT 0,
            unmatched_rows bigint NOT NULL DEFAULT 0,
            previous_cost numeric NOT NULL DEFAULT 0,
            recalculated_cost numeric NOT NULL DEFAULT 0,
            performed_by text NOT NULL DEFAULT '',
            backup_file text NOT NULL DEFAULT '',
            performed_at timestamptz NOT NULL DEFAULT now())");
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
}
else
{
    Console.WriteLine("[database-security] startup DDL migrations are disabled for the runtime role");
}

// ── 装配共享状态 + 启动种子模板 ──
var state = AppState.Build(app, connStr);
await BudgetEndpoints.SeedManufacturingTemplates(state);

static bool TryNormalizePeriod(string? p, out string normalized, out string error)
{
    normalized = "all";
    error = "";
    if (string.IsNullOrWhiteSpace(p)) return true;

    var raw = p.Trim();
    if (raw.Equals("all", StringComparison.OrdinalIgnoreCase))
    {
        normalized = "all";
        return true;
    }
    if (raw.Equals("none", StringComparison.OrdinalIgnoreCase))
    {
        normalized = "none";
        return true;
    }

    var values = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.Ordinal)
        .ToList();
    if (values.Count == 0)
    {
        error = "期间参数不能为空；请使用 all、none、YYYY 或 YYYY-MM。";
        return false;
    }
    if (values.Count > 120)
    {
        error = "一次最多选择 120 个期间。";
        return false;
    }
    if (values.Any(value => value.Equals("all", StringComparison.OrdinalIgnoreCase)
                            || value.Equals("none", StringComparison.OrdinalIgnoreCase)))
    {
        error = "all 或 none 不能与其他期间混合使用。";
        return false;
    }
    if (values.Any(value => !Regex.IsMatch(value, @"^\d{4}(-(0[1-9]|1[0-2]))?$")))
    {
        error = "期间格式无效；请使用 YYYY 或 YYYY-MM，月份必须为 01-12。";
        return false;
    }

    normalized = string.Join(',', values);
    return true;
}
static string NormPeriod(string? p)
    => TryNormalizePeriod(p, out var normalized, out _) ? normalized : "none";
static List<string> PeriodParts(string? period)
    => string.IsNullOrWhiteSpace(period) || period == "all" || period == "none"
        ? []
        : period.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => Regex.IsMatch(value, @"^\d{4}(-\d{2})?$"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
static bool PeriodIncludes(string period, string month)
    => period == "all" || PeriodParts(period).Any(value => value.Length == 4 ? month.StartsWith(value + "-", StringComparison.Ordinal) : month == value);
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
        var latestRequestedMonth = requestedValues.Where(value => value.Length == 7)
            .OrderBy(value => value, StringComparer.Ordinal)
            .LastOrDefault();
        if (latestRequestedMonth != null)
            return availablePeriods.Where(x => string.CompareOrdinal(x, latestRequestedMonth) <= 0).LastOrDefault();
    }
    if (Regex.IsMatch(requested, @"^\d{4}$"))
        return availablePeriods.Where(x => x.StartsWith(requested + "-", StringComparison.Ordinal)).LastOrDefault();
    if (Regex.IsMatch(requested, @"^\d{4}-\d{2}$"))
    {
        if (availablePeriods.Contains(requested)) return requested;
        return availablePeriods.Where(x => string.CompareOrdinal(x, requested) <= 0).LastOrDefault();
    }
    return availablePeriods.LastOrDefault();
}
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
        WHEN {q} ~ '^\d{{4}}-\d{{1,2}}([ T-].*)?$'
            THEN substring({q},1,4)||'-'||lpad(substring({q} from '^\d{{4}}-(\d{{1,2}})'),2,'0')
        ELSE substring({q},1,7)
    END";
}
static string NormCompany(string? c) => string.IsNullOrWhiteSpace(c) || c == "all" ? "all" : c.Trim();
// 公司过滤片段：返回 " AND \"公司\"='X'"（单引号转义防注入），全部时返回空
static string CompanyAnd(string company, string col = "公司")
    => company == "all" ? "" : $" AND \"{col}\"='{company.Replace("'", "''")}'";

app.MapGet("/", () => Results.Ok(new { ok = true, service = "FinanceApi v0.9.0" }));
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
            UNION SELECT {YmExpr("验收/退货日")} FROM fact_purchase_detail WHERE ""验收/退货日"" IS NOT NULL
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
static string NormalizeCsvColumnName(string name)
{
    var normalized = Regex.Replace((name ?? "").Trim().TrimStart('\uFEFF'), @"[\s*＊]+", "");
    return Regex.Replace(normalized, @"(?:（[hH]）|\([hH]\))$", "");
}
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
static string NormalizeZipEntryPath(string path)
{
    var parts = new List<string>();
    foreach (var part in (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
        if (part == ".") continue;
        if (part == "..")
        {
            if (parts.Count == 0) throw new InvalidDataException("Excel 工作表路径无效");
            parts.RemoveAt(parts.Count - 1);
            continue;
        }
        parts.Add(part);
    }
    return string.Join('/', parts);
}
static ZipArchiveEntry FindWorkbookSheetEntry(ZipArchive archive, string sheetName)
{
    var workbookEntry = archive.GetEntry("xl/workbook.xml")
        ?? throw new InvalidDataException("Excel 文件缺少工作簿定义");
    var relationshipsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels")
        ?? throw new InvalidDataException("Excel 文件缺少工作表关系定义");
    XNamespace spreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    XNamespace officeRelationshipNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    XNamespace packageRelationshipNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    XDocument workbook;
    using (var stream = workbookEntry.Open()) workbook = XDocument.Load(stream);
    var sheet = workbook.Descendants(spreadsheetNs + "sheet")
        .FirstOrDefault(item => string.Equals((string?)item.Attribute("name"), sheetName, StringComparison.Ordinal));
    if (sheet == null) throw new InvalidDataException($"Excel 文件中未找到“{sheetName}”工作表，请使用系统下载的映射模板");
    var relationshipId = (string?)sheet.Attribute(officeRelationshipNs + "id");
    if (string.IsNullOrWhiteSpace(relationshipId)) throw new InvalidDataException($"“{sheetName}”工作表缺少关系标识");

    XDocument relationships;
    using (var stream = relationshipsEntry.Open()) relationships = XDocument.Load(stream);
    var relationship = relationships.Descendants(packageRelationshipNs + "Relationship")
        .FirstOrDefault(item => string.Equals((string?)item.Attribute("Id"), relationshipId, StringComparison.Ordinal));
    var target = (string?)relationship?.Attribute("Target");
    if (string.IsNullOrWhiteSpace(target)) throw new InvalidDataException($"无法定位“{sheetName}”工作表内容");
    var entryPath = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
    entryPath = NormalizeZipEntryPath(entryPath);
    return archive.GetEntry(entryPath)
        ?? throw new InvalidDataException($"Excel 文件缺少“{sheetName}”工作表内容");
}
static List<(int RowNumber, List<string> Cells)> ReadWorkbookSheetRows(byte[] bytes, string sheetName)
{
    using var memory = new MemoryStream(bytes, writable: false);
    using var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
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

    var sheetEntry = FindWorkbookSheetEntry(archive, sheetName);
    XDocument sheet;
    using (var sheetStream = sheetEntry.Open()) sheet = XDocument.Load(sheetStream);
    var result = new List<(int RowNumber, List<string> Cells)>();
    foreach (var row in sheet.Descendants(ns + "row"))
    {
        var cellsByColumn = row.Elements(ns + "c")
            .Select(cell => new
            {
                Column = ExcelColumnIndex((string?)cell.Attribute("r") ?? ""),
                Value = ExcelCellText(cell, sharedStrings, ns)
            })
            .Where(cell => cell.Column > 0)
            .ToList();
        if (cellsByColumn.Count == 0) continue;
        var values = Enumerable.Repeat("", cellsByColumn.Max(cell => cell.Column)).ToList();
        foreach (var cell in cellsByColumn) values[cell.Column - 1] = cell.Value;
        result.Add(((int?)row.Attribute("r") ?? result.Count + 1, values));
    }
    return result;
}
static IReadOnlyList<string> InventoryCostMappingImportColumns() =>
[
    "库存类别", "库存品号", "库存品名", "标准成本编码", "生效日期", "失效日期", "状态", "备注"
];
static string NormalizeInventoryCostMappingColumnName(string name)
{
    var normalized = NormalizeCsvColumnName(name);
    return normalized switch
    {
        "库存类型" => "库存类别",
        "标准成本关联键" => "标准成本编码",
        _ => normalized
    };
}
static string NormalizeInventoryCostMappingDate(string raw, int rowNumber, string columnName)
{
    var value = (raw ?? "").Trim();
    if (string.IsNullOrWhiteSpace(value)) return "";
    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
        && serial is >= 1 and <= 2958465)
    {
        try { return DateTime.FromOADate(serial).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        catch { }
    }
    string[] formats = ["yyyy-M-d", "yyyy/M/d", "yyyy.MM.dd", "yyyyMMdd", "M/d/yyyy"];
    if (DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture,
        DateTimeStyles.AllowWhiteSpaces, out var exact))
        return exact.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    if (DateTime.TryParse(value, CultureInfo.GetCultureInfo("zh-CN"),
        DateTimeStyles.AllowWhiteSpaces, out var parsed))
        return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    throw new InvalidDataException($"第 {rowNumber} 行“{columnName}”无法识别为日期：{value}");
}
static string ConvertInventoryCostMappingRowsToCsv(
    IReadOnlyList<(int RowNumber, List<string> Cells)> rows, string sourceLabel)
{
    Dictionary<int, string>? headerByColumn = null;
    var headerRowNumber = 0;
    foreach (var row in rows.Take(30))
    {
        var values = row.Cells
            .Select((value, column) => new { column, name = NormalizeInventoryCostMappingColumnName(value) })
            .Where(item => !string.IsNullOrWhiteSpace(item.name))
            .ToDictionary(item => item.column, item => item.name);
        if (values.Values.Contains("库存类别") && values.Values.Contains("库存品号")
            && values.Values.Contains("标准成本编码"))
        {
            headerByColumn = values;
            headerRowNumber = row.RowNumber;
            break;
        }
    }
    if (headerByColumn == null)
        throw new InvalidDataException($"{sourceLabel}未找到映射表头；请使用“映射导入”模板并保留库存类别、库存品号、标准成本编码等列");

    var wanted = InventoryCostMappingImportColumns();
    string[] required = ["库存类别", "库存品号", "标准成本编码", "生效日期"];
    var missing = required.Where(column => !headerByColumn.Values.Contains(column, StringComparer.Ordinal)).ToList();
    if (missing.Count > 0)
        throw new InvalidDataException($"{sourceLabel}缺少必需列：" + string.Join("、", missing));

    var sourceColumns = headerByColumn
        .Where(pair => wanted.Contains(pair.Value, StringComparer.Ordinal))
        .ToDictionary(pair => pair.Key, pair => pair.Value);
    var output = new StringBuilder();
    output.AppendLine(string.Join(',', wanted.Select(CsvCell)));
    var uniqueRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var importedRows = 0;
    foreach (var row in rows.Where(row => row.RowNumber > headerRowNumber))
    {
        var values = wanted.ToDictionary(column => column, _ => "", StringComparer.Ordinal);
        foreach (var pair in sourceColumns)
            if (pair.Key < row.Cells.Count) values[pair.Value] = row.Cells[pair.Key].Trim();
        if (values.Values.All(string.IsNullOrWhiteSpace)) continue;

        var category = values["库存类别"].Trim();
        if (category is not ("成品" or "半成品"))
            throw new InvalidDataException($"第 {row.RowNumber} 行库存类别必须为“成品”或“半成品”");
        values["库存类别"] = category;
        values["库存品号"] = values["库存品号"].Trim();
        values["库存品名"] = values["库存品名"].Trim();
        values["标准成本编码"] = values["标准成本编码"].Trim();
        values["状态"] = string.IsNullOrWhiteSpace(values["状态"]) ? "启用" : values["状态"].Trim();
        values["备注"] = values["备注"].Trim();
        if (string.IsNullOrWhiteSpace(values["库存品号"]))
            throw new InvalidDataException($"第 {row.RowNumber} 行库存品号为空");
        if (string.IsNullOrWhiteSpace(values["标准成本编码"]))
            throw new InvalidDataException($"第 {row.RowNumber} 行标准成本编码为空");
        if (values["状态"] is not ("启用" or "停用"))
            throw new InvalidDataException($"第 {row.RowNumber} 行状态必须为“启用”或“停用”");

        values["生效日期"] = NormalizeInventoryCostMappingDate(values["生效日期"], row.RowNumber, "生效日期");
        if (string.IsNullOrWhiteSpace(values["生效日期"]))
            throw new InvalidDataException($"第 {row.RowNumber} 行生效日期为空");
        values["失效日期"] = NormalizeInventoryCostMappingDate(values["失效日期"], row.RowNumber, "失效日期");
        if (!string.IsNullOrWhiteSpace(values["失效日期"])
            && DateOnly.ParseExact(values["失效日期"], "yyyy-MM-dd", CultureInfo.InvariantCulture)
                <= DateOnly.ParseExact(values["生效日期"], "yyyy-MM-dd", CultureInfo.InvariantCulture))
            throw new InvalidDataException($"第 {row.RowNumber} 行失效日期必须晚于生效日期");

        var uniqueKey = $"{category}\u001f{values["库存品号"]}\u001f{values["生效日期"]}";
        if (!uniqueRows.Add(uniqueKey))
            throw new InvalidDataException($"第 {row.RowNumber} 行与文件内其他记录重复：{category}/{values["库存品号"]}/{values["生效日期"]}");
        output.AppendLine(string.Join(',', wanted.Select(column => CsvCell(values[column]))));
        importedRows++;
    }
    if (importedRows == 0) throw new InvalidDataException($"{sourceLabel}没有可导入的映射数据");
    return output.ToString();
}
static string ConvertInventoryCostMappingWorkbookToCsv(byte[] bytes) =>
    ConvertInventoryCostMappingRowsToCsv(ReadWorkbookSheetRows(bytes, "映射导入"), "Excel“映射导入”工作表");
static string ConvertInventoryCostMappingCsvToCsv(string csvText)
{
    var rows = ParseCsvRecords(csvText)
        .Select((cells, index) => (RowNumber: index + 1, Cells: cells))
        .ToList();
    return ConvertInventoryCostMappingRowsToCsv(rows, "CSV 文件");
}
static IReadOnlyList<string> ItemMasterImportColumns() =>
[
    "品号", "品名", "工时底数", "规格", "固定前置天数", "主要仓库",
    "品号类别编码", "品号类别名称", "存货分类", "品号属性"
];
static string NormalizeItemMasterColumnName(string name)
{
    var normalized = NormalizeCsvColumnName(name);
    return normalized switch
    {
        "会计" or "品号类别" or "品号类别编号" => "品号类别编码",
        _ => normalized
    };
}
static string NormalizeItemCategoryCode(string? rawCode)
{
    var code = (rawCode ?? "").Trim().ToUpperInvariant();
    if (decimal.TryParse(code, NumberStyles.Number, CultureInfo.InvariantCulture, out var numeric)
        && numeric == decimal.Truncate(numeric))
        return decimal.Truncate(numeric).ToString("0", CultureInfo.InvariantCulture);
    return code;
}
static (string CategoryName, string InventoryType) ItemCategoryFromCode(string? rawCode)
{
    var code = NormalizeItemCategoryCode(rawCode);
    return code switch
    {
        "10" => ("原材料", "原材料"),
        "20" => ("半成品", "半成品"),
        "30" => ("成品", "成品"),
        "40" => ("辅材", "其他"),
        "50" => ("工具", "其他"),
        "60" => ("服务", "其他"),
        "S101" => ("三井原材料", "原材料"),
        "S201" => ("三井半成品", "半成品"),
        "S301" => ("三井成品", "成品"),
        "S401" => ("三井工具", "其他"),
        "S501" => ("三井辅材", "其他"),
        _ => ("未识别", "其他")
    };
}
static string NormalizeItemMasterCsvForImport(string csvText, out bool normalized, List<string> categoryChanges)
{
    var rows = ParseCsvRecords(csvText).ToList();
    Dictionary<int, string>? headerByColumn = null;
    var headerRowIndex = -1;
    for (var rowIndex = 0; rowIndex < Math.Min(rows.Count, 30); rowIndex++)
    {
        var values = rows[rowIndex]
            .Select((value, column) => new { column, name = NormalizeItemMasterColumnName(value) })
            .Where(item => !string.IsNullOrWhiteSpace(item.name))
            .ToDictionary(item => item.column, item => item.name);
        if (values.Values.Contains("品号") && values.Values.Contains("品号类别编码"))
        {
            headerByColumn = values;
            headerRowIndex = rowIndex;
            break;
        }
    }
    if (headerByColumn == null)
        throw new InvalidDataException("未找到品号信息表头；请保留“品号”及“会计/品号类别编码”列");

    var wanted = ItemMasterImportColumns();
    var sourceColumns = headerByColumn
        .Where(pair => wanted.Contains(pair.Value, StringComparer.Ordinal))
        .ToDictionary(pair => pair.Key, pair => pair.Value);
    var itemOrder = new List<string>();
    var items = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    for (var rowIndex = headerRowIndex + 1; rowIndex < rows.Count; rowIndex++)
    {
        var row = rows[rowIndex];
        var values = wanted.ToDictionary(column => column, _ => "", StringComparer.Ordinal);
        foreach (var pair in sourceColumns)
            if (pair.Key < row.Count) values[pair.Value] = row[pair.Key].Trim();
        if (values.Values.All(string.IsNullOrWhiteSpace)) continue;

        values["品号"] = values["品号"].Trim();
        values["品名"] = values["品名"].Trim();
        // ERP 导出常有品号无品名；COPY(NULL '') 会把未加引号的空单元格写成 NULL，NOT NULL 列会失败。
        if (string.IsNullOrWhiteSpace(values["品名"]))
            values["品名"] = values["品号"];
        values["主要仓库"] = values["主要仓库"].Trim().ToUpperInvariant();
        values["品号类别编码"] = NormalizeItemCategoryCode(values["品号类别编码"]);
        values["品号属性"] = values["品号属性"].Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(values["品号"]))
            throw new InvalidDataException($"CSV 第 {rowIndex + 1} 行品号为空");
        if (string.IsNullOrWhiteSpace(values["品号类别编码"]))
            throw new InvalidDataException($"CSV 第 {rowIndex + 1} 行品号类别编码为空");

        var category = ItemCategoryFromCode(values["品号类别编码"]);
        values["品号类别名称"] = category.CategoryName;
        values["存货分类"] = category.InventoryType;
        if (!items.TryGetValue(values["品号"], out var previous)) itemOrder.Add(values["品号"]);
        else if (!string.Equals(previous["品号类别编码"], values["品号类别编码"], StringComparison.OrdinalIgnoreCase))
            categoryChanges.Add($"第 {rowIndex + 1} 行 {values["品号"]}：{previous["品号类别编码"]} → {values["品号类别编码"]}");
        // 同一文件内出现重复品号（如将最新 ERP 导出追贴在旧主数据末尾）时，以后出现的新记录为准覆盖旧记录。
        items[values["品号"]] = values;
    }
    if (items.Count == 0) throw new InvalidDataException("品号信息 CSV 没有可导入的数据");
    var output = new StringBuilder();
    output.AppendLine(string.Join(',', wanted.Select(CsvCell)));
    foreach (var itemNo in itemOrder)
        output.AppendLine(string.Join(',', wanted.Select(column => CsvCell(items[itemNo][column]))));
    normalized = true;
    return output.ToString();
}
static List<string>? ResolveCsvImportColumns(string table, IReadOnlyList<string> targetColumns, IReadOnlyList<string> csvColumns)
{
    var optionalColumns = table.ToLowerInvariant() switch
    {
        "fact_cash_flow" => new HashSet<string>(["来源文件"], StringComparer.Ordinal),
        "fact_inventory_aging" => new HashSet<string>(["日期", "仓库", "仓库名称"], StringComparer.Ordinal),
        "fact_payroll" => new HashSet<string>(["用工性质"], StringComparer.Ordinal),
        "fact_labor_allocation" => new HashSet<string>(["用工性质", "SKU/工单/样品项目", "备注", "来源单据", "录入人", "更新时间"], StringComparer.Ordinal),
        "fact_sales" => new HashSet<string>(["原单价", "折扣", "销售单价", "销售价格", "直接材料", "委外加工", "机加人工", "包装人工", "收入来源", "价格版本", "价格匹配状态", "成本版本", "成本匹配状态"], StringComparer.Ordinal),
        "fact_standard_cost" => new HashSet<string>(["人工", "单位成本", "生效日期", "失效日期", "成本版本", "状态", "备注"], StringComparer.Ordinal),
        "fact_semi_finished_cost" => new HashSet<string>(["生效日期", "失效日期"], StringComparer.Ordinal),
        "dim_product_price" => new HashSet<string>(["SKU2", "公司", "失效日期", "价格版本", "状态", "备注"], StringComparer.Ordinal),
        "dim_outsourcing_price" => new HashSet<string>(["品名", "计价方式", "失效日期", "价格版本", "状态", "备注"], StringComparer.Ordinal),
        "dim_outsourcing_weight" => new HashSet<string>(["品号", "状态", "备注"], StringComparer.Ordinal),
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
static string NormalizeOutsourcingPriceCsvForImport(string csvText, out bool normalized)
{
    normalized = false;
    var records = ParseCsvRecords(csvText).ToList();
    if (records.Count == 0) return csvText;
    var headers = records[0].Select(value => value.Trim().TrimStart('\uFEFF')).ToList();
    var itemCodeIndex = headers.FindIndex(value => NormalizeCsvColumnName(value) == NormalizeCsvColumnName("品号"));
    var itemNameIndex = headers.FindIndex(value => NormalizeCsvColumnName(value) == NormalizeCsvColumnName("品名"));
    if (itemCodeIndex >= 0 && itemNameIndex < 0)
    {
        // 兼容上一版短期使用过的模板；该列的值从现在起按委外进货“品名”解释。
        headers[itemCodeIndex] = "品名";
        normalized = true;
    }
    var unitIndex = headers.FindIndex(value => NormalizeCsvColumnName(value) == NormalizeCsvColumnName("单位"));
    var methodIndex = headers.FindIndex(value => NormalizeCsvColumnName(value) == NormalizeCsvColumnName("计价方式"));
    if (methodIndex < 0)
    {
        headers.Add("计价方式");
        methodIndex = headers.Count - 1;
        normalized = true;
    }
    for (var rowIndex = 1; rowIndex < records.Count; rowIndex++)
    {
        var row = records[rowIndex];
        while (row.Count < headers.Count) row.Add("");
        var method = row[methodIndex].Trim();
        if (method is "重量" or "按KG" or "按公斤") method = "按重量";
        else if (method is "单个" or "按个" or "按个数" or "按数量") method = "按件";
        if (string.IsNullOrWhiteSpace(method))
        {
            var unit = unitIndex >= 0 ? row[unitIndex].Trim().Replace(" ", "").ToUpperInvariant() : "";
            method = unit is "KG" or "公斤" or "千克" or "元/KG" ? "按重量"
                : unit is "件" or "PC" or "PCS" or "元/件" ? "按件"
                : "待配置";
        }
        if (row[methodIndex] != method) normalized = true;
        row[methodIndex] = method;
    }
    var output = new StringBuilder();
    output.AppendLine(string.Join(',', headers.Select(CsvCell)));
    foreach (var row in records.Skip(1))
    {
        while (row.Count < headers.Count) row.Add("");
        if (row.All(string.IsNullOrWhiteSpace)) continue;
        output.AppendLine(string.Join(',', row.Take(headers.Count).Select(CsvCell)));
    }
    return output.ToString();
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
static string NormalizeTrailingEmptyCsvColumns(string csvText, out bool normalized)
{
    normalized = false;
    if (string.IsNullOrWhiteSpace(csvText)) return csvText;
    var firstLineEnd = csvText.IndexOfAny(['\r', '\n']);
    var headerLine = firstLineEnd >= 0 ? csvText[..firstLineEnd] : csvText;
    var header = ParseCsvLine(headerLine);
    var retainedColumns = header.Count;
    while (retainedColumns > 0 && string.IsNullOrWhiteSpace(header[retainedColumns - 1]))
        retainedColumns--;
    if (retainedColumns == 0 || retainedColumns == header.Count) return csvText;

    var records = ParseCsvRecords(csvText).ToList();
    var discardedCellsContainData = records.Skip(1)
        .Any(row => row.Skip(retainedColumns).Any(cell => !string.IsNullOrWhiteSpace(cell)));
    if (discardedCellsContainData) return csvText;

    var output = new StringBuilder();
    foreach (var row in records)
        output.AppendLine(string.Join(',', row.Take(retainedColumns).Select(CsvCell)));
    normalized = true;
    return output.ToString();
}
static IReadOnlyList<string> DimProductImportColumns() =>
[
    "SKU", "SKU2", "品号", "中文名", "产品类别", "品类"
];
static IReadOnlyList<string> LegacyDimProductImportColumns() =>
[
    "SKU", "SKU2", "品号", "中文名", "未税单价", "易飞含税价", "产品类别"
];
static string DecodeLooseCsvCell(string value)
{
    var text = value ?? "";
    return text.Length >= 2 && text[0] == '"' && text[^1] == '"'
        ? text[1..^1].Replace("\"\"", "\"")
        : text;
}
static bool IsDimProductPriceCell(string value)
{
    var text = DecodeLooseCsvCell(value).Trim();
    return string.IsNullOrEmpty(text)
        || decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _);
}
static bool IsLooseCsvFieldComplete(string value)
{
    var text = (value ?? "").Trim();
    return !text.StartsWith('"') || text.Length >= 2 && text.EndsWith('"');
}
static bool IsDimProductRecordStart(string line)
{
    var parts = line.Split(',');
    if (parts.Length < 4) return false;
    var sku = DecodeLooseCsvCell(parts[0]).Trim();
    var sku2 = DecodeLooseCsvCell(parts[1]).Trim();
    var productCode = DecodeLooseCsvCell(parts[2]).Trim();
    static bool IsValidCodeCell(string value) =>
        !value.Any(char.IsWhiteSpace) && !value.Contains('"');
    return sku.Length > 0 && sku2.Length > 0
        && IsValidCodeCell(sku) && IsValidCodeCell(sku2)
        // 成品主数据中有合法的历史 SKU 暂无品号，不能因第三列为空就把整行并入上一条记录。
        && (productCode.Length == 0 || IsValidCodeCell(productCode));
}
static List<string> ParseLooseCurrentDimProductRow(string text, int rowStart, int columnCount)
{
    text = text.TrimEnd('\r', '\n');
    var separators = new List<int>(4);
    for (var index = 0; index < text.Length && separators.Count < 3; index++)
        if (text[index] == ',') separators.Add(index);
    var tailSeparators = new List<int>();
    var inQuotes = false;
    for (var index = text.Length - 1; index > (separators.Count == 3 ? separators[2] : -1); index--)
    {
        if (text[index] == '"') inQuotes = !inQuotes;
        if (text[index] == ',' && !inQuotes)
        {
            tailSeparators.Insert(0, index);
            if (tailSeparators.Count == columnCount - 4) break;
        }
    }
    var lastSeparator = tailSeparators.Count == columnCount - 4 ? tailSeparators[0] : -1;
    if (separators.Count < 3 || lastSeparator <= separators[2])
        throw new InvalidDataException(
            $"新版 5/6 列成品 SKU CSV 第 {rowStart} 行字段结构异常；应为 SKU、SKU2、品号、中文名、产品类别（6 列另含品类），请检查中文名或产品类别中的英文逗号、双引号或换行");

    var nameCell = text[(separators[2] + 1)..lastSeparator];
    var categoryCells = tailSeparators.Select((position, index) =>
        text[(position + 1)..(index + 1 < tailSeparators.Count ? tailSeparators[index + 1] : text.Length)]).ToList();
    if (!IsLooseCsvFieldComplete(nameCell) || categoryCells.Any(cell => !IsLooseCsvFieldComplete(cell)))
        throw new InvalidDataException(
            $"新版 5/6 列成品 SKU CSV 第 {rowStart} 行存在未闭合的双引号；请在 Excel/WPS 中重新保存该单元格，或将字段内英文双引号写成两个双引号");

    var cells = new List<string>
    {
        DecodeLooseCsvCell(text[..separators[0]]),
        DecodeLooseCsvCell(text[(separators[0] + 1)..separators[1]]),
        DecodeLooseCsvCell(text[(separators[1] + 1)..separators[2]]),
        DecodeLooseCsvCell(nameCell)
    };
    cells.AddRange(categoryCells.Select(DecodeLooseCsvCell));
    return cells;
}
static IEnumerable<(int Line, List<string> Cells)> ParseLooseCurrentDimProductRecords(string text, int columnCount)
{
    var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    var firstContentLine = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
    if (firstContentLine < 0) yield break;
    yield return (firstContentLine + 1, lines[firstContentLine].Split(',').ToList());

    var buffer = new StringBuilder();
    var rowStart = firstContentLine + 2;
    for (var index = firstContentLine + 1; index < lines.Length; index++)
    {
        var physicalLine = lines[index];
        if (buffer.Length == 0 && string.IsNullOrWhiteSpace(physicalLine)) continue;
        if (buffer.Length > 0 && !string.IsNullOrWhiteSpace(physicalLine) && IsDimProductRecordStart(physicalLine))
        {
            yield return (rowStart, ParseLooseCurrentDimProductRow(buffer.ToString(), rowStart, columnCount));
            buffer.Clear();
        }
        if (buffer.Length == 0)
        {
            rowStart = index + 1;
            if (!IsDimProductRecordStart(physicalLine))
                throw new InvalidDataException(
                    $"新版 5/6 列成品 SKU CSV 第 {rowStart} 行无法识别到 SKU 和 SKU2；请检查上一行中文名或产品类别中的换行和双引号");
        }
        else buffer.Append('\n');
        buffer.Append(physicalLine);
    }
    if (!string.IsNullOrWhiteSpace(buffer.ToString()))
        yield return (rowStart, ParseLooseCurrentDimProductRow(buffer.ToString(), rowStart, columnCount));
}
static IEnumerable<(int Line, List<string> Cells)> ParseLooseLegacyDimProductRecords(string text)
{
    var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    var firstContentLine = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
    if (firstContentLine < 0) yield break;
    yield return (firstContentLine + 1, lines[firstContentLine].Split(',').ToList());

    var buffer = new StringBuilder();
    var rowStart = firstContentLine + 2;
    for (var index = firstContentLine + 1; index < lines.Length; index++)
    {
        var physicalLine = lines[index];
        if (buffer.Length == 0 && string.IsNullOrWhiteSpace(physicalLine)) continue;
        if (buffer.Length > 0 && !string.IsNullOrWhiteSpace(physicalLine) && IsDimProductRecordStart(physicalLine))
            throw new InvalidDataException($"旧版 7 列成品 SKU CSV 第 {rowStart} 行记录缺少有效的两个价格尾列，无法在第 {index + 1} 行新 SKU 前闭合");
        if (buffer.Length == 0) rowStart = index + 1;
        else buffer.Append('\n');
        buffer.Append(physicalLine);

        var parts = buffer.ToString().Split(',').ToList();
        if (parts.Count >= LegacyDimProductImportColumns().Count
            && parts.Take(2).All(value => !string.IsNullOrWhiteSpace(DecodeLooseCsvCell(value)))
            && IsDimProductPriceCell(parts[^3])
            && IsDimProductPriceCell(parts[^2])
            && IsLooseCsvFieldComplete(parts[^1]))
        {
            yield return (rowStart, parts);
            buffer.Clear();
        }
    }
    if (!string.IsNullOrWhiteSpace(buffer.ToString()))
        throw new InvalidDataException($"旧版 7 列成品 SKU CSV 第 {rowStart} 行记录缺少有效的两个价格尾列，文件末尾无法闭合");
}
static string NormalizeDimProductCsvForImport(string csvText, out bool normalized)
{
    var expectedColumns = DimProductImportColumns();
    var legacyColumns = LegacyDimProductImportColumns();
    var firstLineEnd = csvText.IndexOfAny(['\r', '\n']);
    var headerLine = firstLineEnd >= 0 ? csvText[..firstLineEnd] : csvText;
    var actualHeader = ParseCsvLine(headerLine)
        .Select(DecodeLooseCsvCell)
        .Select((value, index) => index == 0 ? value.TrimStart('\uFEFF') : value)
        .Select(NormalizeCsvColumnName)
        .ToList();
    var isFiveColumnHeader = actualHeader.SequenceEqual(
        expectedColumns.Take(5).Select(NormalizeCsvColumnName), StringComparer.Ordinal);
    var isCurrentHeader = actualHeader.SequenceEqual(
        expectedColumns.Select(NormalizeCsvColumnName), StringComparer.Ordinal);
    var isLegacyHeader = actualHeader.SequenceEqual(
        legacyColumns.Select(NormalizeCsvColumnName), StringComparer.Ordinal);
    if (!isCurrentHeader && !isFiveColumnHeader && !isLegacyHeader)
        throw new InvalidDataException("成品 SKU CSV 表头应为：" + string.Join('、', expectedColumns)
            + "；旧版 7 列文件仍可兼容导入，但其中价格列会忽略，请另行维护成品销售价格历史");

    if (isCurrentHeader || isFiveColumnHeader)
    {
        var columnCount = isFiveColumnHeader ? 5 : 6;
        try
        {
            var records = ParseCsvRecords(csvText).ToList();
            if (records.Count > 0 && records.All(row => row.Count == columnCount))
            {
                normalized = isFiveColumnHeader;
                if (!isFiveColumnHeader) return csvText;
                return string.Join(',', expectedColumns.Select(CsvCell)) + "\n"
                    + string.Join("\n", records.Skip(1).Select(row => string.Join(',', row.Append("").Select(CsvCell)))) + "\n";
            }
        }
        catch (InvalidDataException)
        {
            // WPS may save inch marks as bare quotes, causing a strict CSV parser to merge later rows.
        }

        var currentRecords = ParseLooseCurrentDimProductRecords(csvText, columnCount)
            .Where(record => record.Cells.Any(cell => !string.IsNullOrWhiteSpace(cell)))
            .ToList();
        if (currentRecords.Count == 0) throw new InvalidDataException("成品 SKU CSV 内容为空");
        var currentOutput = new StringBuilder();
        currentOutput.AppendLine(string.Join(',', expectedColumns.Select(CsvCell)));
        foreach (var record in currentRecords.Skip(1))
            currentOutput.AppendLine(string.Join(',', (isFiveColumnHeader ? record.Cells.Append("") : record.Cells).Select(CsvCell)));
        if (currentRecords.Count == 1) throw new InvalidDataException("成品 SKU CSV 没有数据行");
        normalized = true;
        return currentOutput.ToString();
    }

    try
    {
        var records = ParseCsvRecords(csvText).ToList();
        if (records.Count > 0 && records.All(row => row.Count == legacyColumns.Count))
        {
            var converted = new StringBuilder();
            converted.AppendLine(string.Join(',', expectedColumns.Select(CsvCell)));
            foreach (var row in records.Skip(1))
                converted.AppendLine(string.Join(',', new[] { row[0], row[1], row[2], row[3], row[6], "" }.Select(CsvCell)));
            normalized = true;
            return converted.ToString();
        }
    }
    catch (InvalidDataException) { }

    var looseRecords = ParseLooseLegacyDimProductRecords(csvText)
        .Where(record => record.Cells.Any(cell => !string.IsNullOrWhiteSpace(cell)))
        .ToList();
    if (looseRecords.Count == 0) throw new InvalidDataException("成品 SKU CSV 内容为空");

    var output = new StringBuilder();
    output.AppendLine(string.Join(',', expectedColumns.Select(CsvCell)));
    var dataRows = 0;
    foreach (var record in looseRecords.Skip(1))
    {
        var parts = record.Cells;
        if (parts.Count < legacyColumns.Count)
            throw new InvalidDataException($"成品 SKU CSV 第 {record.Line} 行只有 {parts.Count} 列，无法恢复旧版 {legacyColumns.Count} 列记录");

        var row = new List<string>(expectedColumns.Count)
        {
            DecodeLooseCsvCell(parts[0]),
            DecodeLooseCsvCell(parts[1]),
            DecodeLooseCsvCell(parts[2]),
            DecodeLooseCsvCell(string.Join(',', parts.Skip(3).Take(parts.Count - 6))),
            DecodeLooseCsvCell(parts[^1]),
            ""
        };
        output.AppendLine(string.Join(',', row.Select(CsvCell)));
        dataRows++;
    }
    if (dataRows == 0) throw new InvalidDataException("成品 SKU CSV 没有数据行");
    normalized = true;
    return output.ToString();
}
static bool TryParseSalesDate(string? value, out DateTime date)
{
    var text = (value ?? "").Trim();
    string[] formats = ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyyMMdd", "yyyy-MM"];
    if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces, out date))
        return true;
    return DateTime.TryParse(text, CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.AllowWhiteSpaces, out date);
}
static decimal? ParseSalesDecimal(string? value, string column, int rowNumber)
{
    var text = (value ?? "").Trim();
    if (string.IsNullOrEmpty(text)) return null;
    text = text.Replace(",", "", StringComparison.Ordinal);
    if (decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var number))
        return number;
    throw new InvalidDataException($"销售明细第 {rowNumber} 行“{column}”不是有效数字：{value}");
}
static string SalesDecimal(decimal? value)
    => value.HasValue ? value.Value.ToString("0.################", CultureInfo.InvariantCulture) : "";
static ProductPriceRow? MatchProductPrice(
    IReadOnlyList<ProductPriceRow> prices, string sku, string sku2, string company, DateTime orderDate)
{
    static bool Active(ProductPriceRow row, DateTime date) =>
        row.EffectiveFrom.Date <= date.Date && (!row.EffectiveTo.HasValue || date.Date < row.EffectiveTo.Value.Date);
    static int CompanyRank(ProductPriceRow row, string company) =>
        string.Equals(row.Company, company, StringComparison.OrdinalIgnoreCase) ? 0
        : row.Company is "全部" or "all" ? 1 : 2;

    var exact = prices
        .Where(row => string.Equals(row.Sku, sku, StringComparison.OrdinalIgnoreCase) && Active(row, orderDate))
        .Where(row => CompanyRank(row, company) < 2)
        .OrderBy(row => CompanyRank(row, company))
        .ThenByDescending(row => row.EffectiveFrom)
        .FirstOrDefault();
    if (exact != null) return exact with { MatchLevel = "SKU" };

    var fallback = prices
        .Where(row => !string.IsNullOrWhiteSpace(sku2)
            && string.Equals(row.Sku2, sku2, StringComparison.OrdinalIgnoreCase) && Active(row, orderDate))
        .Where(row => CompanyRank(row, company) < 2)
        .OrderBy(row => CompanyRank(row, company))
        .ThenByDescending(row => row.EffectiveFrom)
        .ToList();
    if (fallback.Count == 0) return null;
    var bestCompanyRank = CompanyRank(fallback[0], company);
    var candidates = fallback
        .Where(row => CompanyRank(row, company) == bestCompanyRank)
        .GroupBy(row => row.Sku, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.OrderByDescending(row => row.EffectiveFrom).First())
        .ToList();
    return candidates.Select(row => row.UnitPrice).Distinct().Count() == 1
        ? candidates.OrderByDescending(row => row.EffectiveFrom).First() with { MatchLevel = "SKU2" }
        : null;
}
static StandardCostRow? MatchStandardCost(
    IReadOnlyList<StandardCostRow> costs, string sku2, DateTime orderDate)
    => costs
        .Where(row => string.Equals(row.Sku2, sku2, StringComparison.OrdinalIgnoreCase)
            && row.EffectiveFrom.Date <= orderDate.Date
            && (!row.EffectiveTo.HasValue || orderDate.Date < row.EffectiveTo.Value.Date))
        .OrderByDescending(row => row.EffectiveFrom)
        .FirstOrDefault();
static string SalesOrderDateSql(string alias) => $@"CASE
    WHEN {alias}.""订单时间"" ~ '^\d{{8}}$' THEN to_date({alias}.""订单时间"",'YYYYMMDD')
    WHEN {alias}.""订单时间"" ~ '^\d{{4}}-\d{{1,2}}-\d{{1,2}}' THEN to_date(substring({alias}.""订单时间"",1,10),'YYYY-MM-DD')
    WHEN {alias}.""订单时间"" ~ '^\d{{4}}/\d{{1,2}}/\d{{1,2}}' THEN to_date(substring({alias}.""订单时间"",1,10),'YYYY/MM/DD')
    WHEN {alias}.""订单时间"" ~ '^\d{{4}}-\d{{1,2}}$' THEN to_date({alias}.""订单时间""||'-01','YYYY-MM-DD')
    ELSE NULL END";
static string ProductionReceiptDateSql(string alias) => $@"CASE
    WHEN {alias}.""日期"" ~ '^\d{{8}}$' THEN to_date({alias}.""日期"",'YYYYMMDD')
    WHEN {alias}.""日期"" ~ '^\d{{4}}-\d{{1,2}}-\d{{1,2}}' THEN to_date(substring({alias}.""日期"",1,10),'YYYY-MM-DD')
    WHEN {alias}.""日期"" ~ '^\d{{4}}/\d{{1,2}}/\d{{1,2}}' THEN to_date(substring({alias}.""日期"",1,10),'YYYY/MM/DD')
    WHEN {alias}.""日期"" ~ '^\d{{4}}-\d{{1,2}}$' THEN to_date({alias}.""日期""||'-01','YYYY-MM-DD')
    ELSE NULL END";
static string ProductionPriceMatchCtes(string receiptFilter) => $@"
    product_prices AS (
        SELECT btrim(p.""SKU"") AS sku,
               btrim(p.""SKU2"") AS sku2,
               p.""未税单价""::float8 AS unit_price,
               p.""生效日期"" AS effective_from,
               p.""失效日期"" AS effective_to
        FROM dim_product_price p
        WHERE lower(btrim(COALESCE(p.""公司"",'全部'))) IN ('全部','all')
          AND COALESCE(NULLIF(btrim(p.""状态""),''),'启用')='启用'
    ), product_code_prices AS (
        SELECT btrim(d.""品号"") AS product_code,
               p.unit_price, p.effective_from, p.effective_to
        FROM dim_product d
        JOIN product_prices p ON p.sku=btrim(d.""SKU"")
        WHERE COALESCE(btrim(d.""品号""),'')<>''
    ), scoped_finished_receipts AS (
        SELECT r.ctid AS receipt_row_id, r.*, {ProductionReceiptDateSql("r")} AS receipt_date
        FROM fact_finished_goods_receipt r
        WHERE {receiptFilter}
    ), price_by_sku AS (
        SELECT r.receipt_row_id, MAX(p.unit_price)::float8 AS unit_price
        FROM scoped_finished_receipts r
        JOIN product_prices p ON p.sku=btrim(r.""品名"")
          AND p.effective_from<=r.receipt_date
          AND (p.effective_to IS NULL OR r.receipt_date<p.effective_to)
        GROUP BY r.receipt_row_id
    ), price_by_code AS (
        SELECT r.receipt_row_id, MAX(p.unit_price)::float8 AS unit_price
        FROM scoped_finished_receipts r
        JOIN product_code_prices p ON p.product_code=btrim(r.""产品品号"")
          AND p.effective_from<=r.receipt_date
          AND (p.effective_to IS NULL OR r.receipt_date<p.effective_to)
        GROUP BY r.receipt_row_id
    ), price_by_sku2 AS (
        SELECT r.receipt_row_id, MAX(p.unit_price)::float8 AS unit_price
        FROM scoped_finished_receipts r
        JOIN product_prices p ON p.sku2=btrim(r.""SKU2"")
          AND p.effective_from<=r.receipt_date
          AND (p.effective_to IS NULL OR r.receipt_date<p.effective_to)
        GROUP BY r.receipt_row_id
    ), finished_cost_candidates AS (
        SELECT r.receipt_row_id,
               c.""直接材料""::numeric AS material_cost,
               c.""委外加工""::numeric AS outsourcing_cost,
               c.""机加人工""::numeric AS machining_cost,
               c.""包装人工""::numeric AS packaging_cost,
               c.""单位成本""::numeric AS unit_cost,
               c.""生效日期"" AS effective_from,
               MAX(c.""生效日期"") OVER (PARTITION BY r.receipt_row_id) AS latest_effective_date
        FROM scoped_finished_receipts r
        JOIN fact_standard_cost c
          ON btrim(c.""SKU2"")=btrim(r.""SKU2"")
         AND COALESCE(NULLIF(btrim(c.""状态""),''),'启用')='启用'
         AND r.receipt_date IS NOT NULL
         AND c.""生效日期""<=r.receipt_date
         AND (c.""失效日期"" IS NULL OR r.receipt_date<c.""失效日期"")
    ), finished_cost_match AS (
        SELECT receipt_row_id,
               CASE WHEN COUNT(*) FILTER (WHERE material_cost IS NULL OR outsourcing_cost IS NULL
                                                     OR machining_cost IS NULL OR packaging_cost IS NULL
                                                     OR unit_cost IS NULL)=0
                          AND COUNT(*) FILTER (WHERE ABS(unit_cost-(material_cost+outsourcing_cost+machining_cost+packaging_cost))>0.01)=0
                          AND COUNT(DISTINCT ROW(round(material_cost,6),round(outsourcing_cost,6),
                                                 round(machining_cost,6),round(packaging_cost,6),round(unit_cost,6)))=1
                    THEN MAX(material_cost)::float8 ELSE NULL END AS standard_material_cost,
               CASE WHEN COUNT(*) FILTER (WHERE material_cost IS NULL OR outsourcing_cost IS NULL
                                                     OR machining_cost IS NULL OR packaging_cost IS NULL
                                                     OR unit_cost IS NULL)=0
                          AND COUNT(*) FILTER (WHERE ABS(unit_cost-(material_cost+outsourcing_cost+machining_cost+packaging_cost))>0.01)=0
                          AND COUNT(DISTINCT ROW(round(material_cost,6),round(outsourcing_cost,6),
                                                 round(machining_cost,6),round(packaging_cost,6),round(unit_cost,6)))=1
                    THEN MAX(outsourcing_cost)::float8 ELSE NULL END AS standard_outsourcing_cost,
               CASE WHEN COUNT(*) FILTER (WHERE material_cost IS NULL OR outsourcing_cost IS NULL
                                                     OR machining_cost IS NULL OR packaging_cost IS NULL
                                                     OR unit_cost IS NULL)=0
                          AND COUNT(*) FILTER (WHERE ABS(unit_cost-(material_cost+outsourcing_cost+machining_cost+packaging_cost))>0.01)=0
                          AND COUNT(DISTINCT ROW(round(material_cost,6),round(outsourcing_cost,6),
                                                 round(machining_cost,6),round(packaging_cost,6),round(unit_cost,6)))=1
                    THEN MAX(machining_cost+packaging_cost)::float8 ELSE NULL END AS standard_labor_cost
        FROM finished_cost_candidates
        WHERE effective_from=latest_effective_date
        GROUP BY receipt_row_id
    ), priced_finished AS (
        SELECT r.*,
               COALESCE(ps.unit_price, pc.unit_price, ps2.unit_price) AS TaxExclusivePrice,
               cm.standard_material_cost,
               cm.standard_outsourcing_cost,
               cm.standard_labor_cost
        FROM scoped_finished_receipts r
        LEFT JOIN price_by_sku ps ON ps.receipt_row_id=r.receipt_row_id
        LEFT JOIN price_by_code pc ON pc.receipt_row_id=r.receipt_row_id
        LEFT JOIN price_by_sku2 ps2 ON ps2.receipt_row_id=r.receipt_row_id
        LEFT JOIN finished_cost_match cm ON cm.receipt_row_id=r.receipt_row_id
    )";
static string ProductionSemiCostMatchCtes(string receiptFilter) => $@"
    scoped_semi_receipts AS (
        SELECT r.ctid AS receipt_row_id, r.*, {ProductionReceiptDateSql("r")} AS receipt_date
        FROM fact_semi_finished_receipt r
        WHERE {receiptFilter}
    ), semi_cost_candidates AS (
        SELECT r.receipt_row_id,
               c.""合计""::numeric AS unit_cost,
               c.""材料成本""::numeric AS material_cost,
               c.""人工成本""::numeric AS labor_cost,
               c.""委外成本""::numeric AS outsourcing_cost,
               c.""制造费用""::numeric AS manufacturing_cost,
               c.""管理费用""::numeric AS management_cost,
               c.""生效日期"" AS effective_from,
               MAX(c.""生效日期"") OVER (PARTITION BY r.receipt_row_id) AS latest_effective_date
        FROM scoped_semi_receipts r
        JOIN fact_semi_finished_cost c
          ON btrim(c.""元件品号"")=btrim(r.""产品品号"")
         AND c.""生效日期""<=r.receipt_date
         AND (c.""失效日期"" IS NULL OR r.receipt_date<c.""失效日期"")
    ), semi_cost_match AS (
        SELECT receipt_row_id,
               CASE WHEN COUNT(*) FILTER (WHERE unit_cost IS NULL)=0
                          AND COUNT(DISTINCT ROW(
                              round(unit_cost,6),
                              round(COALESCE(material_cost,0),6),
                              round(COALESCE(labor_cost,0),6),
                              round(COALESCE(outsourcing_cost,0),6),
                              round(COALESCE(manufacturing_cost,0),6),
                              round(COALESCE(management_cost,0),6)))=1
                    THEN MAX(unit_cost)::float8 ELSE NULL END AS standard_unit_cost,
               CASE WHEN COUNT(*) FILTER (WHERE unit_cost IS NULL)=0
                          AND COUNT(DISTINCT ROW(
                              round(unit_cost,6),
                              round(COALESCE(material_cost,0),6),
                              round(COALESCE(labor_cost,0),6),
                              round(COALESCE(outsourcing_cost,0),6),
                              round(COALESCE(manufacturing_cost,0),6),
                              round(COALESCE(management_cost,0),6)))=1
                    THEN MAX(COALESCE(material_cost,0))::float8 ELSE NULL END AS standard_material_cost,
               CASE WHEN COUNT(*) FILTER (WHERE unit_cost IS NULL)=0
                          AND COUNT(DISTINCT ROW(
                              round(unit_cost,6),
                              round(COALESCE(material_cost,0),6),
                              round(COALESCE(labor_cost,0),6),
                              round(COALESCE(outsourcing_cost,0),6),
                              round(COALESCE(manufacturing_cost,0),6),
                              round(COALESCE(management_cost,0),6)))=1
                    THEN MAX(COALESCE(labor_cost,0))::float8 ELSE NULL END AS standard_labor_cost,
               COUNT(*) FILTER (WHERE unit_cost IS NULL)>0
                 OR COUNT(DISTINCT ROW(
                      round(unit_cost,6),
                      round(COALESCE(material_cost,0),6),
                      round(COALESCE(labor_cost,0),6),
                      round(COALESCE(outsourcing_cost,0),6),
                      round(COALESCE(manufacturing_cost,0),6),
                      round(COALESCE(management_cost,0),6)))>1 AS ambiguous
        FROM semi_cost_candidates
        WHERE effective_from=latest_effective_date
        GROUP BY receipt_row_id
    ), costed_semi AS (
        SELECT r.*, m.standard_unit_cost, m.standard_material_cost, m.standard_labor_cost,
               COALESCE(m.ambiguous,false) AS cost_ambiguous
        FROM scoped_semi_receipts r
        LEFT JOIN semi_cost_match m ON m.receipt_row_id=r.receipt_row_id
    )";
static string SkuPriceImpactCte(string salesFilter) => $@"
    WITH sales_base AS (
        SELECT s.*,
               {YmExpr("订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")} AS ym,
               {SalesOrderDateSql("s")} AS sale_date
        FROM vw_sales_profit_base s
        WHERE {salesFilter}
    ), sales_priced AS (
        SELECT
            COALESCE(NULLIF(b.""SKU2"",''),NULLIF(b.""SKU"",''),'未编码') AS sku,
            b.""订单时间"" AS order_time,
            b.sale_date,
            b.ym,
            b.""公司"" AS company,
            b.""SKU"" AS sales_sku,
            b.""SKU2"" AS sales_sku2,
            COALESCE(b.""数量"",0)::float8 AS qty,
            COALESCE(b.""有效销售收入"",0)::float8 AS revenue,
            COALESCE(NULLIF(btrim(b.""有效收入来源""),''),'历史导入') AS revenue_source,
            COALESCE(cp.unit_price,NULLIF(b.""原单价"",0))::float8 AS current_price,
            COALESCE(pp.unit_price,cp.unit_price,NULLIF(b.""原单价"",0))::float8 AS previous_price,
            NULLIF(cp.price_version,'') AS current_price_version,
            NULLIF(pp.price_version,'') AS previous_price_version,
            cp.effective_from AS current_effective_from,
            pp.effective_from AS previous_effective_from,
            CASE WHEN cp.unit_price IS NOT NULL THEN '成品销售价格历史'
                 WHEN NULLIF(b.""原单价"",0) IS NOT NULL THEN '销售明细原单价兜底'
                 ELSE '未匹配' END AS baseline_source
        FROM sales_base b
        LEFT JOIN LATERAL (
            SELECT p.""SKU"",p.""公司"",p.""未税单价""::float8 AS unit_price,
                   p.""生效日期"" AS effective_from,COALESCE(p.""价格版本"",'') AS price_version
            FROM dim_product_price p
            WHERE (p.""SKU""=b.""SKU"" OR (
                      b.""收入价格匹配层级""='SKU2'
                      AND COALESCE(NULLIF(b.""SKU2"",''),'')<>''
                      AND p.""SKU2""=b.""SKU2""
                      AND (COALESCE(NULLIF(b.""收入价格版本"",''),'')='' OR p.""价格版本""=b.""收入价格版本"")))
              AND p.""公司"" IN (b.""公司"",'全部','all')
              AND COALESCE(p.""状态"",'启用')='启用'
              AND b.sale_date IS NOT NULL
              AND p.""生效日期""<=b.sale_date
              AND (p.""失效日期"" IS NULL OR b.sale_date<p.""失效日期"")
            ORDER BY CASE WHEN p.""SKU""=b.""SKU"" THEN 0 ELSE 1 END,
                     CASE WHEN p.""公司""=b.""公司"" THEN 0 ELSE 1 END,
                     p.""生效日期"" DESC
            LIMIT 1
        ) cp ON true
        LEFT JOIN LATERAL (
            SELECT p.""未税单价""::float8 AS unit_price,
                   p.""生效日期"" AS effective_from,COALESCE(p.""价格版本"",'') AS price_version
            FROM dim_product_price p
            WHERE p.""SKU""=cp.""SKU"" AND p.""公司""=cp.""公司""
              AND COALESCE(p.""状态"",'启用')='启用'
              AND p.""生效日期""<cp.effective_from
            ORDER BY p.""生效日期"" DESC
            LIMIT 1
        ) pp ON true
    )";
static string SalesCostMatchCte(string salesFilter) => $@"
    WITH scoped_sales AS (
        SELECT s.ctid AS sale_row_id, s.*, {SalesOrderDateSql("s")} AS sale_date
        FROM fact_sales s
        WHERE {salesFilter}
    ), cost_match AS (
        SELECT s.*,
               c.material AS standard_material,
               c.outsourcing AS standard_outsourcing,
               c.machining AS standard_machining,
               c.packaging AS standard_packaging,
               c.cost_version AS matched_cost_version
        FROM scoped_sales s
        LEFT JOIN LATERAL (
            SELECT COALESCE(c.""直接材料"",0) AS material,
                   COALESCE(c.""委外加工"",0) AS outsourcing,
                   COALESCE(c.""机加人工"",0) AS machining,
                   COALESCE(c.""包装人工"",0) AS packaging,
                   COALESCE(c.""成本版本"",'') AS cost_version
            FROM fact_standard_cost c
            WHERE c.""SKU2""=s.""SKU2""
              AND COALESCE(c.""状态"",'启用')='启用'
              AND s.sale_date IS NOT NULL
              AND c.""生效日期""<=s.sale_date
              AND (c.""失效日期"" IS NULL OR s.sale_date<c.""失效日期"")
            ORDER BY c.""生效日期"" DESC
            LIMIT 1
        ) c ON true
    )";
static string SalesMetricQualitySql(string salesFilter) => $@"
    SELECT COUNT(*)::bigint AS ""RowCount"",
           COUNT(*) FILTER (WHERE ""有效销售收入"" IS NULL)::bigint AS ""RevenueInvalidRows"",
           COUNT(*) FILTER (WHERE COALESCE(""数量"",0)<>0 AND COALESCE(""有效销售收入"",0)=0)::bigint AS ""ZeroRevenueRows"",
           COUNT(*) FILTER (WHERE ""收入计算状态"" IN ('成交单价运行时补算','价格表运行时补算'))::bigint AS ""RuntimeRevenueRows"",
           COUNT(*) FILTER (WHERE ""成本快照状态""='成本快照缺失')::bigint AS ""CostInvalidRows"",
           COUNT(*) FILTER (WHERE ""标准成本匹配状态""='未匹配标准成本')::bigint AS ""StandardCostUnmatchedRows"",
           COALESCE(SUM(""有效销售收入""),0)::float8 AS ""KnownRevenue""
    FROM vw_sales_profit_base
    WHERE {salesFilter}";
static object SalesMetricQualityPayload(SalesMetricQuality row) => new
{
    rowCount = row.RowCount,
    revenueInvalidRows = row.RevenueInvalidRows,
    zeroRevenueRows = row.ZeroRevenueRows,
    runtimeRevenueRows = row.RuntimeRevenueRows,
    costInvalidRows = row.CostInvalidRows,
    standardCostUnmatchedRows = row.StandardCostUnmatchedRows,
    knownRevenue = row.KnownRevenue,
    revenueComplete = row.RevenueInvalidRows == 0,
    costComplete = row.CostInvalidRows == 0,
    calculation = "收入优先取销售事实快照；快照为空时依次按成交单价、销售日期有效价格补算，仍未定价的记录单独标记而不伪装为零收入。四项成本只取销售时保存的标准成本快照。"
};
static string SalesCostSummarySql(string salesFilter) => $@"
    {SalesCostMatchCte(salesFilter)}
    SELECT COUNT(*)::bigint AS ""RowCount"",
           COUNT(*) FILTER (WHERE matched_cost_version IS NOT NULL)::bigint AS ""MatchedRows"",
           COUNT(*) FILTER (WHERE matched_cost_version IS NULL)::bigint AS ""UnmatchedRows"",
           COUNT(DISTINCT ""SKU2"") FILTER (WHERE matched_cost_version IS NOT NULL)::int AS ""MatchedSkuCount"",
           COUNT(DISTINCT ""SKU2"") FILTER (WHERE matched_cost_version IS NULL)::int AS ""UnmatchedSkuCount"",
           COALESCE(SUM(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0)),0)::float8 AS ""TotalPreviousCost"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN COALESCE(""直接材料"",0) ELSE 0 END),0)::float8 AS ""PreviousMaterial"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN COALESCE(""委外加工"",0) ELSE 0 END),0)::float8 AS ""PreviousOutsourcing"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN COALESCE(""机加人工"",0) ELSE 0 END),0)::float8 AS ""PreviousMachining"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN COALESCE(""包装人工"",0) ELSE 0 END),0)::float8 AS ""PreviousPackaging"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN standard_material*COALESCE(""数量"",0) ELSE 0 END),0)::float8 AS ""RecalculatedMaterial"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN standard_outsourcing*COALESCE(""数量"",0) ELSE 0 END),0)::float8 AS ""RecalculatedOutsourcing"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN standard_machining*COALESCE(""数量"",0) ELSE 0 END),0)::float8 AS ""RecalculatedMachining"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NOT NULL THEN standard_packaging*COALESCE(""数量"",0) ELSE 0 END),0)::float8 AS ""RecalculatedPackaging"",
           COALESCE(SUM(CASE WHEN matched_cost_version IS NULL THEN COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0) ELSE 0 END),0)::float8 AS ""UnmatchedPreviousCost"",
           COUNT(DISTINCT NULLIF(matched_cost_version,''))::int AS ""CostVersionCount""
    FROM cost_match";
static object SalesCostSummaryPayload(SalesCostRecalculationSummary row) => new
{
    rowCount = row.RowCount,
    matchedRows = row.MatchedRows,
    unmatchedRows = row.UnmatchedRows,
    matchedSkuCount = row.MatchedSkuCount,
    unmatchedSkuCount = row.UnmatchedSkuCount,
    matchRate = row.RowCount == 0 ? 0 : (double)row.MatchedRows / row.RowCount,
    totalPreviousCost = row.TotalPreviousCost,
    unmatchedPreviousCost = row.UnmatchedPreviousCost,
    previousMatchedCost = row.PreviousMaterial + row.PreviousOutsourcing + row.PreviousMachining + row.PreviousPackaging,
    recalculatedCost = row.RecalculatedMaterial + row.RecalculatedOutsourcing + row.RecalculatedMachining + row.RecalculatedPackaging,
    delta = row.RecalculatedMaterial + row.RecalculatedOutsourcing + row.RecalculatedMachining + row.RecalculatedPackaging
        - row.PreviousMaterial - row.PreviousOutsourcing - row.PreviousMachining - row.PreviousPackaging,
    costVersionCount = row.CostVersionCount,
    components = new[]
    {
        new { name = "直接材料", previous = row.PreviousMaterial, recalculated = row.RecalculatedMaterial, delta = row.RecalculatedMaterial-row.PreviousMaterial },
        new { name = "委外加工", previous = row.PreviousOutsourcing, recalculated = row.RecalculatedOutsourcing, delta = row.RecalculatedOutsourcing-row.PreviousOutsourcing },
        new { name = "机加人工", previous = row.PreviousMachining, recalculated = row.RecalculatedMachining, delta = row.RecalculatedMachining-row.PreviousMachining },
        new { name = "包装人工", previous = row.PreviousPackaging, recalculated = row.RecalculatedPackaging, delta = row.RecalculatedPackaging-row.PreviousPackaging }
    }
};
static async Task<SalesPricingNormalization> NormalizeSalesCsvForImportAsync(
    NpgsqlConnection db, string csvText, IReadOnlyList<string> targetColumns, CancellationToken cancellationToken)
{
    var records = ParseCsvRecords(csvText)
        .Where(row => row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
        .ToList();
    if (records.Count < 2) throw new InvalidDataException("销售明细 CSV 没有数据行");

    var targetByNormalized = targetColumns.ToDictionary(NormalizeCsvColumnName, value => value, StringComparer.Ordinal);
    var headers = records[0]
        .Select((header, index) => index == 0 ? header.TrimStart('\uFEFF') : header)
        .Select(header => targetByNormalized.GetValueOrDefault(NormalizeCsvColumnName(header), header.Trim()))
        .ToList();
    if (headers.Select(NormalizeCsvColumnName).Distinct(StringComparer.Ordinal).Count() != headers.Count)
        throw new InvalidDataException("销售明细 CSV 存在重复表头");

    string[] required = ["订单时间", "SKU", "SKU2", "数量", "公司"];
    var normalizedHeaders = headers.Select(NormalizeCsvColumnName).ToHashSet(StringComparer.Ordinal);
    var missing = required.Where(column => !normalizedHeaders.Contains(NormalizeCsvColumnName(column))).ToList();
    if (missing.Count > 0) throw new InvalidDataException("销售明细缺少自动定价必需字段：" + string.Join('、', missing));

    string[] generated = ["原单价", "折扣", "销售单价", "销售价格", "直接材料", "委外加工", "机加人工", "包装人工", "收入来源", "价格版本", "价格匹配状态", "成本版本", "成本匹配状态"];
    foreach (var column in generated)
        if (!normalizedHeaders.Contains(NormalizeCsvColumnName(column)))
        {
            headers.Add(column);
            normalizedHeaders.Add(NormalizeCsvColumnName(column));
        }
    var indexByColumn = headers
        .Select((column, index) => (Column: NormalizeCsvColumnName(column), Index: index))
        .ToDictionary(item => item.Column, item => item.Index, StringComparer.Ordinal);

    var prices = (await db.QueryAsync<ProductPriceRow>(new CommandDefinition(@"
        SELECT ""SKU"" AS Sku, COALESCE(""SKU2"",'') AS Sku2, COALESCE(""公司"",'全部') AS Company,
               ""未税单价"" AS UnitPrice, ""生效日期"" AS EffectiveFrom, ""失效日期"" AS EffectiveTo,
               COALESCE(""价格版本"",'') AS PriceVersion, '' AS MatchLevel
        FROM dim_product_price
        WHERE COALESCE(""状态"",'启用')='启用'
        ORDER BY ""生效日期"" DESC", cancellationToken: cancellationToken))).ToList();
    var standardCosts = (await db.QueryAsync<StandardCostRow>(new CommandDefinition(@"
        SELECT ""SKU2"" AS Sku2,
               COALESCE(""直接材料"",0) AS Material,
               COALESCE(""委外加工"",0) AS Outsourcing,
               COALESCE(""机加人工"",0) AS Machining,
               COALESCE(""包装人工"",0) AS Packaging,
               ""生效日期"" AS EffectiveFrom,
               ""失效日期"" AS EffectiveTo,
               COALESCE(""成本版本"",'') AS CostVersion
        FROM fact_standard_cost
        WHERE COALESCE(""状态"",'启用')='启用'
        ORDER BY ""生效日期"" DESC", cancellationToken: cancellationToken))).ToList();

    var output = new StringBuilder();
    output.AppendLine(string.Join(',', headers.Select(CsvCell)));
    var actualRevenueRows = 0;
    var transactionPriceRows = 0;
    var priceTableRows = 0;
    var matchedRows = 0;
    var unmatchedBaselineRows = 0;
    var sku2FallbackRows = 0;
    var unresolved = new List<Dictionary<string, object>>();
    var unmatchedBaseline = new List<Dictionary<string, object>>();
    var costMatchedRows = 0;
    var unmatchedCosts = new List<SalesCostUnmatchedImportRow>();

    for (var recordIndex = 1; recordIndex < records.Count; recordIndex++)
    {
        var rowNumber = recordIndex + 1;
        var row = records[recordIndex].ToList();
        if (row.Count > records[0].Count)
            throw new InvalidDataException($"销售明细第 {rowNumber} 行列数超过表头，请检查逗号和双引号");
        while (row.Count < headers.Count) row.Add("");

        string Get(string column) => row[indexByColumn[NormalizeCsvColumnName(column)]];
        void Set(string column, string value) => row[indexByColumn[NormalizeCsvColumnName(column)]] = value;

        var sku = Get("SKU").Trim();
        var sku2 = Get("SKU2").Trim();
        var company = Get("公司").Trim();
        var orderDateText = Get("订单时间");
        if (!TryParseSalesDate(orderDateText, out var orderDate))
            throw new InvalidDataException($"销售明细第 {rowNumber} 行订单时间无法用于价格匹配：{orderDateText}");
        var qty = ParseSalesDecimal(Get("数量"), "数量", rowNumber)
            ?? throw new InvalidDataException($"销售明细第 {rowNumber} 行数量为空");
        var providedRevenue = ParseSalesDecimal(Get("销售价格"), "销售价格", rowNumber);
        var providedUnitPrice = ParseSalesDecimal(Get("销售单价"), "销售单价", rowNumber);
        var providedOriginalPrice = ParseSalesDecimal(Get("原单价"), "原单价", rowNumber);
        var price = MatchProductPrice(prices, sku, sku2, company, orderDate);
        var standardCost = MatchStandardCost(standardCosts, sku2, orderDate);
        if (price != null)
        {
            matchedRows++;
            if (price.MatchLevel == "SKU2") sku2FallbackRows++;
        }
        else
        {
            unmatchedBaselineRows++;
            unmatchedBaseline.Add(new() { ["CSV行号"] = rowNumber, ["订单时间"] = orderDate.ToString("yyyy-MM-dd"),
                ["SKU"] = sku, ["SKU2"] = sku2, ["公司"] = company, ["未匹配原因"] = "销售日期没有生效的基准价格" });
        }

        decimal revenue;
        decimal unitPrice;
        string incomeSource;
        if (providedRevenue.HasValue)
        {
            revenue = providedRevenue.Value;
            unitPrice = qty == 0 ? providedUnitPrice ?? 0 : revenue / qty;
            incomeSource = "实际收入";
            actualRevenueRows++;
        }
        else if (providedUnitPrice.HasValue)
        {
            unitPrice = providedUnitPrice.Value;
            revenue = unitPrice * qty;
            incomeSource = "成交单价计算";
            transactionPriceRows++;
        }
        else if (price != null)
        {
            unitPrice = price.UnitPrice;
            revenue = unitPrice * qty;
            incomeSource = "价格表估算";
            priceTableRows++;
        }
        else
        {
            var unmatchedRow = headers.Select((header, index) => (header, index)).ToDictionary(x => x.header, x => (object)row[x.index]);
            unmatchedRow["CSV行号"] = rowNumber;
            unmatchedRow["未匹配原因"] = "没有实际收入/成交单价，也没有匹配到生效价格";
            unresolved.Add(unmatchedRow);
            continue;
        }

        var originalPrice = providedOriginalPrice ?? price?.UnitPrice;
        var discount = originalPrice.HasValue && originalPrice.Value != 0
            ? unitPrice / originalPrice.Value
            : ParseSalesDecimal(Get("折扣"), "折扣", rowNumber);
        Set("原单价", SalesDecimal(originalPrice));
        Set("折扣", SalesDecimal(discount));
        Set("销售单价", SalesDecimal(unitPrice));
        Set("销售价格", SalesDecimal(revenue));
        Set("收入来源", incomeSource);
        Set("价格版本", price?.PriceVersion ?? "");
        Set("价格匹配状态", price == null ? "未匹配基准价" : price.MatchLevel == "SKU2" ? "已匹配SKU2" : "已匹配SKU");
        if (standardCost == null)
        {
            Set("直接材料", "");
            Set("委外加工", "");
            Set("机加人工", "");
            Set("包装人工", "");
            Set("成本版本", "");
            Set("成本匹配状态", "未匹配标准成本");
            unmatchedCosts.Add(new(rowNumber, orderDate.ToString("yyyy-MM-dd"), sku, sku2, company, "销售日期没有生效的标准成本版本"));
        }
        else
        {
            Set("直接材料", SalesDecimal(standardCost.Material * qty));
            Set("委外加工", SalesDecimal(standardCost.Outsourcing * qty));
            Set("机加人工", SalesDecimal(standardCost.Machining * qty));
            Set("包装人工", SalesDecimal(standardCost.Packaging * qty));
            Set("成本版本", standardCost.CostVersion);
            Set("成本匹配状态", "已匹配标准成本");
            costMatchedRows++;
        }
        output.AppendLine(string.Join(',', row.Select(CsvCell)));
    }

    if (unresolved.Count > 0)
        throw ImportUnmatchedException($"有 {unresolved.Count} 行既没有实际收入/成交单价，也没有匹配到生效价格，无法计算销售收入。请导出未匹配数据清单核对。", unresolved);

    return new SalesPricingNormalization(output.ToString(), new SalesPricingSummary(
        actualRevenueRows, transactionPriceRows, priceTableRows, matchedRows,
        unmatchedBaselineRows, sku2FallbackRows, costMatchedRows, unmatchedCosts.Count), unmatchedCosts, unmatchedBaseline);
}

static InvalidDataException ImportUnmatchedException(string message, object rows)
{
    var exception = new InvalidDataException(message);
    exception.Data["unmatchedRows"] = rows;
    return exception;
}
static async Task<List<IDictionary<string, object>>> GetWarehouseFreeAgingItemMasterGapAsync(NpgsqlConnection db, NpgsqlTransaction tx,
    CancellationToken cancellationToken)
{
    var rows = await db.QueryAsync(new CommandDefinition(@"
        SELECT a.*, '品号信息中未找到该品号' AS ""未匹配原因""
        FROM fact_inventory_aging a
        LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
        WHERE COALESCE(btrim(a.""仓库""),'')=''
          AND COALESCE(btrim(a.""仓库名称""),'')=''
          AND COALESCE(btrim(a.""品号""),'')<>''
          AND i.""品号"" IS NULL
        ORDER BY btrim(a.""品号""), a.""日期""",
        transaction: tx, cancellationToken: cancellationToken));
    return rows.Select(row => (IDictionary<string, object>)row).ToList();
}
static async Task ValidateImportedTableAsync(NpgsqlConnection db, NpgsqlTransaction tx, string table,
    CancellationToken cancellationToken)
{
    if (string.Equals(table, "dim_item_master", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_item_master
            SET ""品号""=btrim(""品号""),
                ""品名""=btrim(COALESCE(""品名"",'')),
                ""主要仓库""=NULLIF(upper(btrim(COALESCE(""主要仓库"",''))),''),
                ""品号类别编码""=upper(btrim(""品号类别编码"")),
                ""品号属性""=NULLIF(upper(btrim(COALESCE(""品号属性"",''))),'')",
            transaction: tx, cancellationToken: cancellationToken));
        var invalid = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT('品号=',COALESCE(""品号"",''),', 品号类别编码=',COALESCE(""品号类别编码"",''),', 存货分类=',COALESCE(""存货分类"",''))
            FROM dim_item_master
            WHERE COALESCE(btrim(""品号""),'')=''
               OR COALESCE(btrim(""品号类别编码""),'')=''
               OR ""存货分类"" NOT IN ('原材料','半成品','成品','其他')
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrWhiteSpace(invalid))
            throw new InvalidDataException($"品号信息校验失败：{invalid}");
        var uncoveredAgingItems = await GetWarehouseFreeAgingItemMasterGapAsync(db, tx, cancellationToken);
        if (uncoveredAgingItems.Count > 0)
            throw ImportUnmatchedException(
                $"品号信息未覆盖现有无仓库库龄中的 {uncoveredAgingItems.Select(row => row["品号"].ToString()!.Trim()).Distinct().Count()} 个品号（{uncoveredAgingItems.Count} 条记录）。请导入完整品号信息，不能删除库龄仍在使用的品号。", uncoveredAgingItems);
        return;
    }
    if (string.Equals(table, "fact_inventory_aging", StringComparison.OrdinalIgnoreCase))
    {
        var uncoveredAgingItems = await GetWarehouseFreeAgingItemMasterGapAsync(db, tx, cancellationToken);
        if (uncoveredAgingItems.Count > 0)
            throw ImportUnmatchedException(
                $"无仓库库龄中有 {uncoveredAgingItems.Select(row => row["品号"].ToString()!.Trim()).Distinct().Count()} 个品号（{uncoveredAgingItems.Count} 条记录） 未在品号信息中找到。请先覆盖导入完整品号信息，再重新导入存货库龄。", uncoveredAgingItems);
        return;
    }
    if (string.Equals(table, "dim_product", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_product
            SET ""SKU""=btrim(""SKU""),
                ""SKU2""=btrim(""SKU2""),
                ""品号""=btrim(""品号""),
                ""品类""=NULLIF(btrim(""品类""),'')
            WHERE ""SKU"" IS DISTINCT FROM btrim(""SKU"")
               OR ""SKU2"" IS DISTINCT FROM btrim(""SKU2"")
               OR ""品号"" IS DISTINCT FROM btrim(""品号"")
               OR ""品类"" IS DISTINCT FROM NULLIF(btrim(""品类""),'')",
            transaction: tx, cancellationToken: cancellationToken));
        return;
    }
    if (string.Equals(table, "fact_sales", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE fact_sales
            SET ""订单时间""=btrim(""订单时间""),
                ""SKU""=btrim(""SKU""),
                ""SKU2""=btrim(""SKU2""),
                ""公司""=btrim(""公司"")
            WHERE ""订单时间"" IS DISTINCT FROM btrim(""订单时间"")
               OR ""SKU"" IS DISTINCT FROM btrim(""SKU"")
               OR ""SKU2"" IS DISTINCT FROM btrim(""SKU2"")
               OR ""公司"" IS DISTINCT FROM btrim(""公司"")",
            transaction: tx, cancellationToken: cancellationToken));
        return;
    }
    if (string.Equals(table, "fact_purchase_detail", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE fact_purchase_detail
            SET ""供应商编号""=btrim(COALESCE(""供应商编号"",'')),
                ""供应商简称""=NULLIF(btrim(COALESCE(""供应商简称"",'')),''),
                ""验收/退货日""=btrim(COALESCE(""验收/退货日"",'')),
                ""品号""=btrim(COALESCE(""品号"",'')),
                ""品名""=NULLIF(btrim(COALESCE(""品名"",'')),''),
                ""异动别""=btrim(COALESCE(""异动别"",'')),
                ""单位""=NULLIF(btrim(COALESCE(""单位"",'')),''),
                ""币种""=COALESCE(NULLIF(upper(btrim(""币种"")),''),'RMB'),
                ""交货仓库""=NULLIF(btrim(COALESCE(""交货仓库"",'')),'')",
            transaction: tx, cancellationToken: cancellationToken));
        var invalid = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT('供应商=',COALESCE(""供应商编号"",''),', 品号=',COALESCE(""品号"",''),', 日期=',COALESCE(""验收/退货日"",''),', 异动=',COALESCE(""异动别"",''))
            FROM fact_purchase_detail
            WHERE COALESCE(""供应商编号"",'')=''
               OR COALESCE(""品号"",'')=''
               OR COALESCE(""验收/退货日"",'')!~ '^\d{4}-\d{1,2}-\d{1,2}$'
               OR ""异动别"" NOT IN ('验收','退货')
               OR COALESCE(""汇率"",0)<=0
               OR (""异动别""='验收' AND (COALESCE(""计价/退货数量"",0)<0 OR COALESCE(""本币税前金额"",0)<0))
               OR (""异动别""='退货' AND (COALESCE(""计价/退货数量"",0)>0 OR COALESCE(""本币税前金额"",0)>0))
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrWhiteSpace(invalid))
            throw new InvalidDataException($"采购明细校验失败：{invalid}；请检查供应商、品号、日期、验收/退货方向、汇率以及数量/金额符号");
        return;
    }
    if (string.Equals(table, "dim_inventory_cost_mapping", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_inventory_cost_mapping
            SET ""库存类别""=btrim(""库存类别""),
                ""库存品号""=btrim(""库存品号""),
                ""库存品名""=NULLIF(btrim(COALESCE(""库存品名"",'')),''),
                ""标准成本编码""=btrim(""标准成本编码""),
                ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用'),
                ""备注""=NULLIF(btrim(COALESCE(""备注"",'')),'')",
            transaction: tx, cancellationToken: cancellationToken));
        var overlap = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT(p.""库存类别"",'/',p.""库存品号"",'：',
                          p.""生效日期"",COALESCE('~'||p.""失效日期""::text,'~长期'),' 与 ',
                          x.""生效日期"",COALESCE('~'||x.""失效日期""::text,'~长期'))
            FROM dim_inventory_cost_mapping p
            JOIN dim_inventory_cost_mapping x ON x.ctid>p.ctid
             AND x.""库存类别""=p.""库存类别"" AND x.""库存品号""=p.""库存品号""
             AND x.""状态""='启用' AND p.""状态""='启用'
             AND daterange(x.""生效日期"",x.""失效日期"",'[)')
                 && daterange(p.""生效日期"",p.""失效日期"",'[)')
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrWhiteSpace(overlap))
            throw new InvalidDataException($"库存标准成本映射生效期间重叠：{overlap}");

        return;
    }
    if (string.Equals(table, "dim_outsourcing_price", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_outsourcing_price
            SET ""品名""=COALESCE(""品名"",''),
                ""价格版本""=COALESCE(NULLIF(btrim(""价格版本""),''),'OUTSOURCE-IMPORT'),
                ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')", transaction: tx, cancellationToken: cancellationToken));
        var invalid = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT('工艺=',COALESCE(""工艺编号""::text,''),', 供应商=',COALESCE(""委外供应商"",''),', 品名=',COALESCE(""品名"",''))
            FROM dim_outsourcing_price
            WHERE ""工艺编号"" IS NULL OR COALESCE(btrim(""委外供应商""),'')=''
               OR ""单价"" IS NULL OR ""单价""<0
               OR COALESCE(btrim(""生效日期""),'')!~'^\d{4}-\d{1,2}-\d{1,2}$'
               OR (COALESCE(btrim(""失效日期""),'')<>'' AND COALESCE(btrim(""失效日期""),'')!~'^\d{4}-\d{1,2}-\d{1,2}$')
               OR (COALESCE(btrim(""失效日期""),'')<>'' AND to_date(""失效日期"",'YYYY-MM-DD')<=to_date(""生效日期"",'YYYY-MM-DD'))
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrEmpty(invalid))
            throw new InvalidDataException($"委外工艺单价校验失败：{invalid}；请检查工艺、供应商、非负单价和生效/失效日期");
        var overlap = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT('工艺=',p.""工艺编号"",', 供应商=',p.""委外供应商"",', 品名=',COALESCE(NULLIF(p.""品名"",''),'通用'))
            FROM dim_outsourcing_price p
            JOIN dim_outsourcing_price x ON x.ctid>p.ctid
             AND x.""工艺编号""=p.""工艺编号"" AND x.""委外供应商""=p.""委外供应商""
             AND COALESCE(btrim(x.""品名""),'')=COALESCE(btrim(p.""品名""),'')
             AND COALESCE(x.""状态"",'启用')='启用' AND COALESCE(p.""状态"",'启用')='启用'
             AND daterange(to_date(x.""生效日期"",'YYYY-MM-DD'),CASE WHEN COALESCE(btrim(x.""失效日期""),'')='' THEN NULL ELSE to_date(x.""失效日期"",'YYYY-MM-DD') END,'[)')
                 && daterange(to_date(p.""生效日期"",'YYYY-MM-DD'),CASE WHEN COALESCE(btrim(p.""失效日期""),'')='' THEN NULL ELSE to_date(p.""失效日期"",'YYYY-MM-DD') END,'[)')
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrEmpty(overlap))
            throw new InvalidDataException($"委外工艺单价生效期间重叠：{overlap}");
        return;
    }
    if (string.Equals(table, "dim_outsourcing_weight", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_outsourcing_weight
            SET ""品号""=COALESCE(""品号"",''),""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')", transaction: tx, cancellationToken: cancellationToken));
        var invalid = await db.ExecuteScalarAsync<string?>(new CommandDefinition(@"
            SELECT CONCAT('品号=',COALESCE(""品号"",''),', 品名=',COALESCE(""品名"",''))
            FROM dim_outsourcing_weight
            WHERE (COALESCE(btrim(""品号""),'')='' AND COALESCE(btrim(""品名""),'')='')
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (!string.IsNullOrEmpty(invalid))
            throw new InvalidDataException($"委外子件重量校验失败：{invalid}；品号和品名至少填写一项");
        return;
    }
    if (string.Equals(table, "dim_product_price", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dim_product_price
            SET ""SKU""=btrim(""SKU""),
                ""SKU2""=btrim(""SKU2""),
                ""公司""=COALESCE(NULLIF(btrim(""公司""),''),'全部'),
                ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')",
            transaction: tx, cancellationToken: cancellationToken));
        var overlap = await db.QueryFirstOrDefaultAsync<ProductPriceOverlapRow>(new CommandDefinition(@"
        SELECT p.""SKU"" AS Sku, p.""公司"" AS Company,
               p.""生效日期"" AS FirstEffectiveFrom, p.""失效日期"" AS FirstEffectiveTo,
               x.""生效日期"" AS SecondEffectiveFrom, x.""失效日期"" AS SecondEffectiveTo
        FROM dim_product_price p
        JOIN dim_product_price x
          ON x.ctid > p.ctid
         AND x.""SKU""=p.""SKU"" AND x.""公司""=p.""公司""
         AND COALESCE(x.""状态"",'启用')='启用' AND COALESCE(p.""状态"",'启用')='启用'
         AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')
        LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (overlap != null)
            throw new InvalidDataException(
                $"销售价格期间重叠：{overlap.Sku}/{overlap.Company} 的 "
                + $"{overlap.FirstEffectiveFrom:yyyy-MM-dd}~{overlap.FirstEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 与 "
                + $"{overlap.SecondEffectiveFrom:yyyy-MM-dd}~{overlap.SecondEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 重叠");
        return;
    }
    if (string.Equals(table, "fact_semi_finished_cost", StringComparison.OrdinalIgnoreCase))
    {
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE fact_semi_finished_cost
            SET ""元件品号""=btrim(""元件品号"")
            WHERE ""元件品号"" IS DISTINCT FROM btrim(""元件品号"")",
            transaction: tx, cancellationToken: cancellationToken));
        var semiCostImbalance = await db.QueryFirstOrDefaultAsync<SemiFinishedCostBalanceRow>(new CommandDefinition(@"
            SELECT COALESCE(""元件品号"",'') AS Sku2,
                   COALESCE(""材料成本"",0)::float8 AS MaterialCost,
                   COALESCE(""人工成本"",0)::float8 AS LaborCost,
                   COALESCE(""委外成本"",0)::float8 AS OutsourcingCost,
                   COALESCE(""制造费用"",0)::float8 AS ManufacturingCost,
                   COALESCE(""管理费用"",0)::float8 AS ManagementCost,
                   COALESCE(""合计"",0)::float8 AS TotalCost,
                   (COALESCE(""材料成本"",0)+COALESCE(""人工成本"",0)+COALESCE(""委外成本"",0)
                    +COALESCE(""制造费用"",0)+COALESCE(""管理费用"",0))::float8 AS ComponentCost
            FROM fact_semi_finished_cost
            WHERE COALESCE(btrim(""元件品号""),'')=''
               OR ""合计"" IS NULL
               OR ABS(COALESCE(""合计"",0)-(
                    COALESCE(""材料成本"",0)+COALESCE(""人工成本"",0)+COALESCE(""委外成本"",0)
                    +COALESCE(""制造费用"",0)+COALESCE(""管理费用"",0)))
                  > GREATEST(0.02,ABS(COALESCE(""合计"",0))*0.001)
            ORDER BY ctid
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (semiCostImbalance != null)
        {
            var sku2 = string.IsNullOrWhiteSpace(semiCostImbalance.Sku2) ? "（元件品号为空）" : semiCostImbalance.Sku2;
            var difference = semiCostImbalance.TotalCost - semiCostImbalance.ComponentCost;
            throw new InvalidDataException(
                $"半成品成本校验失败：{sku2} 的合计 {semiCostImbalance.TotalCost:N4}，"
                + $"但材料 {semiCostImbalance.MaterialCost:N4} + 人工 {semiCostImbalance.LaborCost:N4} "
                + $"+ 委外 {semiCostImbalance.OutsourcingCost:N4} + 制造费用 {semiCostImbalance.ManufacturingCost:N4} "
                + $"+ 管理费用 {semiCostImbalance.ManagementCost:N4} = 五项成本合计 {semiCostImbalance.ComponentCost:N4}，"
                + $"差额 {difference:N4}。请修正合计或分项；元件品号和合计也不能为空");
        }
        var semiCostOverlap = await db.QueryFirstOrDefaultAsync<StandardCostOverlapRow>(new CommandDefinition(@"
            SELECT p.""元件品号"" AS Sku2,
                   p.""生效日期"" AS FirstEffectiveFrom, p.""失效日期"" AS FirstEffectiveTo,
                   x.""生效日期"" AS SecondEffectiveFrom, x.""失效日期"" AS SecondEffectiveTo
            FROM fact_semi_finished_cost p
            JOIN fact_semi_finished_cost x
              ON x.ctid > p.ctid
             AND btrim(x.""元件品号"")=btrim(p.""元件品号"")
             AND x.""生效日期""<>p.""生效日期""
             AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')
            LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
        if (semiCostOverlap != null)
            throw new InvalidDataException(
                $"半成品成本期间重叠：{semiCostOverlap.Sku2} 的 "
                + $"{semiCostOverlap.FirstEffectiveFrom:yyyy-MM-dd}~{semiCostOverlap.FirstEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 与 "
                + $"{semiCostOverlap.SecondEffectiveFrom:yyyy-MM-dd}~{semiCostOverlap.SecondEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 重叠");
        return;
    }
    if (!string.Equals(table, "fact_standard_cost", StringComparison.OrdinalIgnoreCase)) return;
    await db.ExecuteAsync(new CommandDefinition(@"
        UPDATE fact_standard_cost
        SET ""SKU2""=btrim(""SKU2""),
            ""成本版本""=btrim(""成本版本""),
            ""状态""=COALESCE(NULLIF(btrim(""状态""),''),'启用')",
        transaction: tx, cancellationToken: cancellationToken));
    var costOverlap = await db.QueryFirstOrDefaultAsync<StandardCostOverlapRow>(new CommandDefinition(@"
        SELECT p.""SKU2"" AS Sku2,
               p.""生效日期"" AS FirstEffectiveFrom, p.""失效日期"" AS FirstEffectiveTo,
               x.""生效日期"" AS SecondEffectiveFrom, x.""失效日期"" AS SecondEffectiveTo
        FROM fact_standard_cost p
        JOIN fact_standard_cost x
          ON x.ctid > p.ctid
         AND x.""SKU2""=p.""SKU2""
         AND COALESCE(x.""状态"",'启用')='启用' AND COALESCE(p.""状态"",'启用')='启用'
         AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')
        LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
    if (costOverlap != null)
        throw new InvalidDataException(
            $"标准成本期间重叠：{costOverlap.Sku2} 的 "
            + $"{costOverlap.FirstEffectiveFrom:yyyy-MM-dd}~{costOverlap.FirstEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 与 "
            + $"{costOverlap.SecondEffectiveFrom:yyyy-MM-dd}~{costOverlap.SecondEffectiveTo?.ToString("yyyy-MM-dd") ?? "长期"} 重叠");
    var imbalance = await db.QueryFirstOrDefaultAsync<StandardCostBalanceRow>(new CommandDefinition(@"
        SELECT ""SKU2"" AS Sku2, ""单位成本""::float8 AS UnitCost,
               (COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0))::float8 AS ComponentCost
        FROM fact_standard_cost
        WHERE COALESCE(TRIM(""SKU2""),'')=''
           OR COALESCE(TRIM(""成本版本""),'')=''
           OR ""单位成本"" IS NULL
           OR ABS(COALESCE(""单位成本"",0)-(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0)))
              > GREATEST(0.02,ABS(COALESCE(""单位成本"",0))*0.001)
        LIMIT 1", transaction: tx, cancellationToken: cancellationToken));
    if (imbalance != null)
        throw new InvalidDataException($"标准成本校验失败：{imbalance.Sku2} 的单位成本 {imbalance.UnitCost:N4} 与四项成本合计 {imbalance.ComponentCost:N4} 不一致，或缺少 SKU2/成本版本");
}
static async Task<InventoryCostMappingQualitySummary> GetInventoryCostMappingQualityAsync(
    NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken cancellationToken)
{
    const string cte = @"
        WITH active_mapping AS (
            SELECT btrim(""库存类别"") AS category,
                   btrim(""库存品号"") AS inventory_no,
                   btrim(""标准成本编码"") AS cost_code,
                   ""生效日期"" AS effective_date
            FROM dim_inventory_cost_mapping
            WHERE COALESCE(btrim(""状态""),'启用')='启用'
        ),
        finished_required AS (
            SELECT DISTINCT btrim(""品号"") AS inventory_no
            FROM fact_finished_goods_inventory
            WHERE COALESCE(btrim(""品号""),'')<>''
            UNION
            SELECT DISTINCT btrim(a.""品号"") AS inventory_no
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
            WHERE COALESCE(btrim(a.""品号""),'')<>''
              AND COALESCE(i.""存货分类"",
                    CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%成品%' THEN '成品' ELSE '其他' END)='成品'
        ),
        semi_required AS (
            SELECT DISTINCT btrim(""品号"") AS inventory_no
            FROM fact_semi_finished_inventory
            WHERE COALESCE(btrim(""品号""),'')<>''
            UNION
            SELECT DISTINCT btrim(a.""品号"") AS inventory_no
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
            WHERE COALESCE(btrim(a.""品号""),'')<>''
              AND COALESCE(i.""存货分类"",
                    CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%半成品%' THEN '半成品' ELSE '其他' END)='半成品'
        )
";
    var summary = await db.QuerySingleAsync<InventoryCostMappingQualitySummary>(new CommandDefinition(cte + @"
        SELECT
            (SELECT COUNT(*) FROM active_mapping WHERE category='成品')::bigint AS ""FinishedMappings"",
            (SELECT COUNT(*) FROM active_mapping WHERE category='半成品')::bigint AS ""SemiMappings"",
            (SELECT COUNT(DISTINCT m.cost_code)
             FROM active_mapping m
             WHERE m.category='成品' AND NOT EXISTS (
                 SELECT 1 FROM fact_standard_cost c
                 WHERE btrim(c.""SKU2"")=m.cost_code
                   AND COALESCE(c.""状态"",'启用')='启用'
                   AND c.""生效日期""<=m.effective_date
                   AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.effective_date)
             ))::bigint AS ""FinishedCostMissing"",
            (SELECT COUNT(DISTINCT m.cost_code)
             FROM active_mapping m
             WHERE m.category='半成品' AND NOT EXISTS (
                 SELECT 1 FROM fact_semi_finished_cost c
                 WHERE btrim(c.""元件品号"")=m.cost_code
                   AND c.""合计"" IS NOT NULL
                   AND c.""生效日期""<=m.effective_date
                   AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.effective_date)
             ))::bigint AS ""SemiCostMissing"",
            (SELECT COUNT(*) FROM finished_required r WHERE NOT EXISTS (
                 SELECT 1 FROM active_mapping m
                 WHERE m.category='成品' AND m.inventory_no=r.inventory_no
             ))::bigint AS ""FinishedInventoryUnmapped"",
            (SELECT COUNT(*) FROM semi_required r WHERE NOT EXISTS (
                 SELECT 1 FROM active_mapping m
                 WHERE m.category='半成品' AND m.inventory_no=r.inventory_no
             ))::bigint AS ""SemiInventoryUnmapped"",
            (SELECT COUNT(DISTINCT m.cost_code)
             FROM active_mapping m
             WHERE m.category='成品' AND NOT EXISTS (
                 SELECT 1 FROM dim_product p WHERE btrim(p.""SKU2"")=m.cost_code
             ))::bigint AS ""FinishedProductSku2Missing""",
        transaction: tx, cancellationToken: cancellationToken));
    var rows = await db.QueryAsync(new CommandDefinition(cte + @"
        SELECT m.category AS ""库存类别"", m.inventory_no AS ""库存品号"", m.cost_code AS ""标准成本编码"",
               m.effective_date::text AS ""生效日期"", '映射生效日期没有有效成品标准成本' AS ""未匹配原因""
        FROM active_mapping m WHERE m.category='成品' AND NOT EXISTS (
            SELECT 1 FROM fact_standard_cost c WHERE btrim(c.""SKU2"")=m.cost_code
            AND COALESCE(c.""状态"",'启用')='启用' AND c.""生效日期""<=m.effective_date
            AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.effective_date))
        UNION ALL
        SELECT m.category, m.inventory_no, m.cost_code, m.effective_date::text, '映射生效日期没有有效半成品标准成本'
        FROM active_mapping m WHERE m.category='半成品' AND NOT EXISTS (
            SELECT 1 FROM fact_semi_finished_cost c WHERE btrim(c.""元件品号"")=m.cost_code
            AND c.""合计"" IS NOT NULL AND c.""生效日期""<=m.effective_date
            AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.effective_date))
        UNION ALL
        SELECT '成品', r.inventory_no, '', '', '事实表品号未维护启用的库存成本映射'
        FROM finished_required r WHERE NOT EXISTS (
            SELECT 1 FROM active_mapping m WHERE m.category='成品' AND m.inventory_no=r.inventory_no)
        UNION ALL
        SELECT '半成品', r.inventory_no, '', '', '事实表品号未维护启用的库存成本映射'
        FROM semi_required r WHERE NOT EXISTS (
            SELECT 1 FROM active_mapping m WHERE m.category='半成品' AND m.inventory_no=r.inventory_no)
        UNION ALL
        SELECT m.category, m.inventory_no, m.cost_code, m.effective_date::text, '成品映射目标未进入SKU2维度'
        FROM active_mapping m WHERE m.category='成品' AND NOT EXISTS (
            SELECT 1 FROM dim_product p WHERE btrim(p.""SKU2"")=m.cost_code)
        ORDER BY 1, 2, 5", transaction: tx, cancellationToken: cancellationToken));
    summary.UnmatchedRows = rows.Select(row => (IDictionary<string, object>)row).ToList();
    return summary;
}

static async Task<CsvImportSimulation> SimulateCsvImportAsync(NpgsqlConnection db, string table, IReadOnlyList<string> columns,
    string csvText, string mode, CancellationToken cancellationToken)
{
    await using var tx = await db.BeginTransactionAsync(cancellationToken);
    if (mode == "replace" && table == "dim_item_master")
        await db.ExecuteAsync(new CommandDefinition("LOCK TABLE dim_item_master IN ACCESS EXCLUSIVE MODE", transaction: tx, cancellationToken: cancellationToken));
    var existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
        $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
    var preservedRows = 0;
    if (mode == "replace" && table == "dim_item_master")
        preservedRows = await ItemMasterImport.ReplaceAsync(db, tx, columns, csvText, cancellationToken);
    else
    {
        if (mode == "replace")
            await db.ExecuteAsync(new CommandDefinition($"TRUNCATE TABLE {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var quotedColumns = string.Join(",", columns.Select(QuoteIdent));
        await using var writer = await db.BeginTextImportAsync(
            $"COPY {QuoteIdent(table)} ({quotedColumns}) FROM STDIN WITH (FORMAT csv, HEADER true, NULL '')", cancellationToken);
        await writer.WriteAsync(csvText.AsMemory(), cancellationToken);
    }
    await ValidateImportedTableAsync(db, tx, table, cancellationToken);
    var inventoryCostMappingQuality = string.Equals(table, "dim_inventory_cost_mapping", StringComparison.OrdinalIgnoreCase)
        ? await GetInventoryCostMappingQualityAsync(db, tx, cancellationToken)
        : null;
    var finalRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
        $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
    await tx.RollbackAsync(cancellationToken);
    return new CsvImportSimulation(
        mode == "append" ? Math.Max(0, finalRows - existingRows) : finalRows - preservedRows,
        inventoryCostMappingQuality, preservedRows);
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
    "dim_material_price" => "材料核价单",
    "fact_sales" => "销售明细",
    "fact_standard_cost" => "标准成本",
    "dim_product_price" => "成品销售价格历史",
    "fact_finished_goods_receipt" => "成品入库(实际)",
    "fact_semi_finished_receipt" => "半成品入库",
    "fact_semi_finished_cost" => "半成品成本BOM",
    "fact_outsourcing_receipt" => "委外进货",
    "fact_purchase_detail" => "采购明细",
    "fact_payroll" => "薪资明细",
    "fact_labor_allocation" => "人工工时分摊",
    "fact_expense" => "期间费用",
    "fact_expense_detail" => "期间费用发生明细",
    "fact_cash_flow" => "资金流水",
    "fact_inventory_aging" => "存货库龄",
    "fact_raw_material_inventory" => "原材料进销存",
    "fact_semi_finished_inventory" => "半成品进销存",
    "fact_finished_goods_inventory" => "成品进销存",
    "dim_date" => "日期维度",
    "dim_company" => "事业部",
    "dim_warehouse" => "仓库",
    "dim_inventory_category" => "存货类别",
    "dim_item_master" => "品号信息",
    "dim_inventory_cost_mapping" => "库存标准成本映射",
    "dim_product" => "成品SKU",
    "dim_standard_hours" => "半成品单位工时",
    "dim_labor_rate" => "工序人工费率",
    "dim_item_route" => "品号工艺路线",
    "dim_outsourcing_price" => "委外工艺单价",
    "dim_outsourcing_weight" => "委外子件重量",
    "dim_labor_activity" => "工时去向字典",
    "dim_expense_structure" => "费用结构",
    "dim_expense_mapping" => "费用科目与单据映射",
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
                WHEN t.table_name = 'dim_inventory_cost_mapping' THEN 0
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

app.MapGet("/api/detail/export", async (HttpContext ctx, string table) =>
{
    if (string.IsNullOrWhiteSpace(table))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { message = "请选择数据表" }, ctx.RequestAborted);
        return;
    }
    if (!IsDetailDataTable(table))
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(new { message = $"未找到可导出的数据表：{table}" }, ctx.RequestAborted);
        return;
    }

    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var columns = (await db.QueryAsync<string>(new CommandDefinition(@"
        SELECT column_name
        FROM information_schema.columns
        WHERE table_schema = 'public' AND table_name = @table
        ORDER BY CASE WHEN @table='fact_inventory_aging' AND column_name='日期' THEN 0 ELSE ordinal_position END,
                 ordinal_position", new { table }, cancellationToken: ctx.RequestAborted))).ToList();
    if (columns.Count == 0)
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(new { message = $"未找到数据表：{table}" }, ctx.RequestAborted);
        return;
    }

    var fileName = $"{table}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);

    var quotedColumns = string.Join(",", columns.Select(QuoteIdent));
    using var reader = await db.BeginTextExportAsync(
        $"COPY (SELECT {quotedColumns} FROM {QuoteIdent(table)}) TO STDOUT WITH (FORMAT csv, HEADER true)",
        ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
});


// 基础资料整批交换：导出的原始 CSV 可原样回导；预检和正式导入使用同一事务路径。
app.MapGet("/api/detail/batch-export", async (HttpContext ctx) =>
{
    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ctx.RequestAborted);
    var names = (await db.QueryAsync<string>(new CommandDefinition(
        "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' AND starts_with(table_name,'dim_') ORDER BY table_name",
        transaction: tx, cancellationToken: ctx.RequestAborted))).ToList();
    using var output = new MemoryStream();
    long total = 0;
    using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var table in names)
        {
            await using var entry = archive.CreateEntry(table + ".csv", CompressionLevel.Fastest).Open();
            await using var writer = new StreamWriter(entry, new UTF8Encoding(true), leaveOpen: true);
            using var reader = await db.BeginTextExportAsync($"COPY {QuoteIdent(table)} TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
            var buffer = new char[32768];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
            {
                total += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read));
                if (total > 200L * 1024 * 1024) return Results.BadRequest(new { message = "基础资料超过 200 MB，请使用单表导出" });
                await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
            }
        }
    }
    await tx.CommitAsync(ctx.RequestAborted);
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.File(output.ToArray(), "application/zip", $"basic-data_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
});

app.MapGet("/api/detail/fact-batch-export", async (HttpContext ctx) =>
{
    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ctx.RequestAborted);
    var names = (await db.QueryAsync<string>(new CommandDefinition(
        "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' AND starts_with(table_name,'fact_') ORDER BY table_name",
        transaction: tx, cancellationToken: ctx.RequestAborted))).ToList();
    using var output = new MemoryStream();
    long total = 0;
    using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var table in names)
        {
            await using var entry = archive.CreateEntry(table + ".csv", CompressionLevel.Fastest).Open();
            await using var writer = new StreamWriter(entry, new UTF8Encoding(true), leaveOpen: true);
            using var reader = await db.BeginTextExportAsync($"COPY {QuoteIdent(table)} TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
            var buffer = new char[32768];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
            {
                total += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, read));
                if (total > 200L * 1024 * 1024) return Results.BadRequest(new { message = "事实表数据超过 200 MB，请使用明细查询中的单表导出" });
                await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
            }
        }
    }
    await tx.CommitAsync(ctx.RequestAborted);
    ctx.Response.Headers.CacheControl = "no-store";
    return Results.File(output.ToArray(), "application/zip", $"fact-data_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
});

app.MapPost("/api/detail/batch-import", async (HttpContext ctx) =>
{
    string? activeTable = null;
    try
    {
        if (!ctx.User.IsInRole("admin") && !ctx.User.IsInRole("成本会计"))
            return Results.Json(new { message = "无权导入数据" }, statusCode: 403);
        var ct = ctx.RequestAborted;
        var form = await ctx.Request.ReadFormAsync(ct);
        var mode = form["mode"].ToString();
        var confirmed = form["confirm"].ToString() == "true";
        var tableType = form["tableType"].ToString();
        if (string.IsNullOrEmpty(tableType)) tableType = "dim";
        if (tableType is not ("dim" or "fact")) return Results.BadRequest(new { message = "请选择维度表或事实表" });
        var label = tableType == "fact" ? "事实表" : "基础资料表";
        const long uploadLimit = 50;
        if (mode is not ("replace" or "append")) return Results.BadRequest(new { message = "请选择覆盖或追加模式" });
        if (form.Files.Count == 0 || form.Files.Sum(file => file.Length) > uploadLimit * 1024 * 1024)
            return Results.BadRequest(new { message = $"请选择 ZIP 或多个 CSV，上传总大小不能超过 {uploadLimit} MB" });
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long expanded = 0;
        async Task ReadFile(string name, Stream stream)
        {
            if (!Regex.IsMatch(name, $@"^{tableType}_[a-z0-9_]+(?:_\d{{8}}_\d{{6}})?\.csv$"))
                throw new InvalidDataException($"不支持的文件：{name}。请使用导出的{label} CSV，保留英文表名");
            var table = Regex.Replace(name[..^4], @"_\d{8}_\d{6}$", "");
            if (files.ContainsKey(table)) throw new InvalidDataException($"重复数据表：{table}");
            if (files.Count >= 100) throw new InvalidDataException("一次最多导入 100 张表");
            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) > 0)
            {
                expanded += count;
                if (bytes.Length + count > uploadLimit * 1024 * 1024 || expanded > 200L * 1024 * 1024)
                    throw new InvalidDataException($"每张表解压后不能超过 {uploadLimit} MB，整批不能超过 200 MB");
                await bytes.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (bytes.Length == 0) throw new InvalidDataException($"{name} 文件为空，必须保留表头");
            files.Add(table, bytes.ToArray());
        }
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            if (file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                if (archive.Entries.Count > 100) throw new InvalidDataException("ZIP 最多包含 100 个 CSV 文件，请勿包含目录或其他文件");
                foreach (var entry in archive.Entries)
                {
                    await using var entryStream = entry.Open();
                    await ReadFile(entry.FullName, entryStream);
                }
            }
            else await ReadFile(file.FileName, stream);
        }
        if (files.Count == 0) return Results.BadRequest(new { message = $"未找到{label} CSV" });
        await using var db = Db();
        await db.OpenAsync(ct);
        var allowed = (await db.QueryAsync<string>(new CommandDefinition(
            "SELECT table_name FROM information_schema.tables WHERE table_schema='public' AND table_type='BASE TABLE' AND starts_with(table_name,@prefix)",
            new { prefix = tableType + "_" }, cancellationToken: ct))).ToHashSet(StringComparer.Ordinal);
        if (files.Keys.Any(table => !allowed.Contains(table)))
            return Results.BadRequest(new { message = $"包含不存在或不允许导入的{label}" });
        await using var tx = await db.BeginTransactionAsync(ct);
        await db.ExecuteAsync(new CommandDefinition("SET LOCAL lock_timeout='15s'", transaction: tx, cancellationToken: ct));
        var names = files.Keys.Order(StringComparer.Ordinal).ToList();
        await db.ExecuteAsync(new CommandDefinition($"LOCK TABLE {string.Join(',', names.Select(QuoteIdent))} IN ACCESS EXCLUSIVE MODE", transaction: tx, cancellationToken: ct));
        var results = new List<object>();
        for (var index = 0; index < names.Count; index++)
        {
            var table = activeTable = names[index];
            var columns = (await db.QueryAsync<string>(new CommandDefinition(
                "SELECT column_name FROM information_schema.columns WHERE table_schema='public' AND table_name=@table ORDER BY ordinal_position",
                new { table }, tx, cancellationToken: ct))).ToList();
            var csv = DecodeCsvBytes(files[table]).TrimStart('\uFEFF');
            if (table == "dim_standard_hours")
                csv = BomBaseData.Normalize(table, ParseCsvRecords(csv).ToList(), out _);
            var end = csv.IndexOfAny(['\r', '\n']);
            var headers = ParseCsvLine(end < 0 ? csv : csv[..end]);
            if (headers.Count != columns.Count || !headers.Order(StringComparer.Ordinal).SequenceEqual(columns.Order(StringComparer.Ordinal)))
                throw new InvalidDataException($"{TableCnName(table)} ({table}) 表头不匹配。批量导入请使用“导出全部{label}”中的 CSV 并保留全部列；模板文件请使用单表导入");
            var staged = QuoteIdent($"batch_data_{index}");
            var target = QuoteIdent(table);
            var fields = string.Join(',', columns.Select(QuoteIdent));
            await db.ExecuteAsync(new CommandDefinition($"CREATE TEMP TABLE {staged} (LIKE {target} INCLUDING ALL) ON COMMIT DROP", transaction: tx, cancellationToken: ct));
            await using (var writer = await db.BeginTextImportAsync($"COPY {staged} ({string.Join(',', headers.Select(QuoteIdent))}) FROM STDIN WITH (FORMAT csv, HEADER true)", ct))
                await writer.WriteAsync(csv.AsMemory(), ct);
            var existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {target}", transaction: tx, cancellationToken: ct));
            var importedRows = await db.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {staged}", transaction: tx, cancellationToken: ct));
            var preservedRows = mode == "replace" && table == "dim_item_master"
                ? await ItemMasterImport.PreserveReferencedAsync(db, tx, staged, ct) : 0;
            var fileSha256 = Convert.ToHexString(SHA256.HashData(files[table])).ToLowerInvariant();
            var duplicate = await db.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM app_data_import_log WHERE table_name=@table AND file_sha256=@fileSha256)", new { table, fileSha256 }, tx, cancellationToken: ct));
            ImportBackupInfo? backup = null;
            if (confirmed)
                backup = await CreateImportBackupAsync(db, tx, table, columns, Path.Combine(builder.Environment.ContentRootPath, "import-backups"), table + ".csv", ctx.User.Identity?.Name ?? "", existingRows, ct);
            // 保留被事实表引用的主键，不能 TRUNCATE 字典，也不能级联清空业务数据。
            var keys = (await db.QueryAsync<string>(new CommandDefinition(@"
                SELECT a.attname FROM pg_index i
                CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=k.attnum
                WHERE i.indrelid=to_regclass(@table) AND i.indisprimary ORDER BY k.ord", new { table }, tx, cancellationToken: ct))).ToList();
            if (mode == "replace" && keys.Count > 0)
            {
                var updates = columns.Except(keys).Select(column => $"{QuoteIdent(column)}=EXCLUDED.{QuoteIdent(column)}").ToList();
                var conflict = updates.Count > 0 ? "DO UPDATE SET " + string.Join(',', updates) : "DO NOTHING";
                await db.ExecuteAsync(new CommandDefinition($"INSERT INTO {target} ({fields}) SELECT {fields} FROM {staged} WHERE true ON CONFLICT ({string.Join(',', keys.Select(QuoteIdent))}) {conflict}", transaction: tx, cancellationToken: ct));
                var match = string.Join(" AND ", keys.Select(key => $"t.{QuoteIdent(key)}=s.{QuoteIdent(key)}"));
                await db.ExecuteAsync(new CommandDefinition($"DELETE FROM {target} t WHERE NOT EXISTS (SELECT 1 FROM {staged} s WHERE {match})", transaction: tx, cancellationToken: ct));
            }
            else
            {
                if (mode == "replace") await db.ExecuteAsync(new CommandDefinition($"DELETE FROM {target}", transaction: tx, cancellationToken: ct));
                await db.ExecuteAsync(new CommandDefinition($"INSERT INTO {target} ({fields}) SELECT {fields} FROM {staged}", transaction: tx, cancellationToken: ct));
            }
            var finalRows = await db.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {target}", transaction: tx, cancellationToken: ct));
            if (confirmed)
                await db.ExecuteAsync(new CommandDefinition(@"
                    INSERT INTO app_data_import_log(table_name,file_name,file_sha256,import_mode,previous_rows,imported_rows,final_rows,imported_by,backup_file)
                    VALUES(@table,@fileName,@fileSha256,@mode,@existingRows,@importedRows,@finalRows,@importedBy,@backupFile)",
                    new { table, fileName = table + ".csv", fileSha256, mode, existingRows, importedRows, finalRows, importedBy = ctx.User.Identity?.Name ?? "", backupFile = backup!.RelativePath }, tx, cancellationToken: ct));
            results.Add(new { table, cnName = TableCnName(table), existingRows, importedRows, finalRows, preservedRows, duplicateFile = duplicate, backup });
        }
        foreach (var table in names)
        {
            activeTable = table;
            await ValidateImportedTableAsync(db, tx, table, ct);
        }
        if (confirmed) await tx.CommitAsync(ct);
        else await tx.RollbackAsync(ct);
        return Results.Ok(new { ok = true, requiresConfirmation = !confirmed, mode, tables = results,
            message = confirmed ? $"已成功导入 {names.Count} 张{label}，原表已自动备份" : $"{names.Count} 张{label}整批预检通过，数据库尚未修改" });
    }
    catch (Exception ex) when (ex is InvalidDataException or PostgresException or BadHttpRequestException)
    {
        var detail = ex is PostgresException pg ? pg.MessageText : ex.Message;
        return Results.BadRequest(new { message = $"{activeTable ?? "文件"}：{detail}；整批未提交，数据库数据未修改", table = activeTable });
    }
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(55L * 1024 * 1024));

app.MapGet("/api/detail/import-template", (HttpContext ctx, string table, string? format) =>
{
    if (string.Equals(table, "dim_material_price", StringComparison.OrdinalIgnoreCase))
    {
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            return Results.File(Encoding.UTF8.GetBytes("\uFEFF" + string.Join(',', MaterialPriceImport.SourceHeaders.Select(CsvCell)) + "\r\n"), "text/csv; charset=utf-8", "材料核价单导入模板.csv");
        var path = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "templates", "材料核价单导入模板.xlsx"));
        if (!File.Exists(path)) return Results.NotFound(new { message = "材料核价单导入模板文件不存在" });
        return Results.File(path, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "材料核价单导入模板.xlsx");
    }
    if (BomBaseData.Supports(table))
    {
        var headers = table == "dim_labor_rate" ? BomBaseData.LaborHeaders
            : table == "dim_standard_hours" ? BomBaseData.HoursHeaders : BomBaseData.RouteHeaders;
        return Results.File(Encoding.UTF8.GetBytes("\uFEFF" + string.Join(',', headers) + "\r\n"), "text/csv; charset=utf-8", TableCnName(table) + "导入模板.csv");
    }
    var isLaborAllocation = string.Equals(table, "fact_labor_allocation", StringComparison.OrdinalIgnoreCase);
    var isPayroll = string.Equals(table, "fact_payroll", StringComparison.OrdinalIgnoreCase);
    var isSales = string.Equals(table, "fact_sales", StringComparison.OrdinalIgnoreCase);
    var isProduct = string.Equals(table, "dim_product", StringComparison.OrdinalIgnoreCase);
    var isItemMaster = string.Equals(table, "dim_item_master", StringComparison.OrdinalIgnoreCase);
    var isInventoryAging = string.Equals(table, "fact_inventory_aging", StringComparison.OrdinalIgnoreCase);
    var isInventoryCostMapping = string.Equals(table, "dim_inventory_cost_mapping", StringComparison.OrdinalIgnoreCase);
    var isProductPrice = string.Equals(table, "dim_product_price", StringComparison.OrdinalIgnoreCase);
    var isStandardCost = string.Equals(table, "fact_standard_cost", StringComparison.OrdinalIgnoreCase);
    var isSemiFinishedCost = string.Equals(table, "fact_semi_finished_cost", StringComparison.OrdinalIgnoreCase);
    var isOutsourcingPrice = string.Equals(table, "dim_outsourcing_price", StringComparison.OrdinalIgnoreCase);
    var isOutsourcingWeight = string.Equals(table, "dim_outsourcing_weight", StringComparison.OrdinalIgnoreCase);
    var isPurchase = string.Equals(table, "fact_purchase_detail", StringComparison.OrdinalIgnoreCase);
    if (isInventoryCostMapping)
    {
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            var columns = new[]
            {
                "库存类别*", "库存品号*", "库存品名", "标准成本编码*", "生效日期*",
                "失效日期", "状态*", "备注", "系统读取成本表", "校验结果"
            };
            var content = "\uFEFF" + string.Join(',', columns.Select(CsvCell)) + "\r\n";
            return Results.File(Encoding.UTF8.GetBytes(content), "text/csv; charset=utf-8", "库存标准成本映射导入模板.csv");
        }
        var mappingTemplateName = "库存标准成本映射导入模板.xlsx";
        var mappingTemplatePath = Path.GetFullPath(Path.Combine(
            builder.Environment.ContentRootPath, "..", "templates", mappingTemplateName));
        if (!File.Exists(mappingTemplatePath))
            return Results.NotFound(new { message = "库存标准成本映射导入模板文件不存在" });
        ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        ctx.Response.Headers.Pragma = "no-cache";
        ctx.Response.Headers.Expires = "0";
        return Results.File(mappingTemplatePath,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", mappingTemplateName);
    }
    if (isItemMaster || isInventoryAging)
    {
        var columns = isItemMaster
            ? new[] { "品号", "品名", "工时底数", "规格", "固定前置天数", "主要仓库", "品号类别编码", "品号属性" }
            : new[]
            {
                "日期", "品号", "品名", "规格", "单位", "小单位", "包装单位",
                "30日以内库存数量", "30日以内库存金额", "30 至 60日库存数量", "30 至 60日库存金额",
                "60 至 90日库存数量", "60 至 90日库存金额", "90 至 180日库存数量", "90 至 180日库存金额",
                "180 至 360日库存数量", "180 至 360日库存金额", "360日以上库存数量", "360日以上库存金额",
                "单位成本", "30日以内包装数量", "30 至 60日包装数量", "60 至 90日包装数量",
                "90 至 180日包装数量", "180 至 360日包装数量", "360日以上包装数量"
            };
        var generatedTemplateName = isItemMaster ? "品号信息导入模板.csv" : "存货库龄无仓库导入模板.csv";
        var content = "\uFEFF" + string.Join(',', columns.Select(CsvCell)) + "\r\n";
        return Results.File(Encoding.UTF8.GetBytes(content), "text/csv; charset=utf-8", generatedTemplateName);
    }
    if (isSales || isProduct || isProductPrice || isStandardCost || isSemiFinishedCost || isOutsourcingPrice || isOutsourcingWeight || isPurchase)
    {
        var columns = isSales
            ? new[] { "产品类别", "订单时间", "SKU", "SKU2", "原单价", "折扣", "销售单价", "数量", "销售价格", "公司" }
            : isPurchase
                ? new[]
                {
                    "供应商编号", "供应商简称", "验收/退货日", "品    号", "供应商品号", "品    名", "规    格", "异动别",
                    "验收/退货单号", "验收数量", "验退数量", "计价/退货数量", "单位", "小单位", "币种", "汇率", "单价",
                    "原币税前金额", "采购单号", "供应商单号", "交货仓库", "采购人员", "开票", "暂不付款", "备    注",
                    "原币税额", "本币税前金额", "本币税额", "验收包装数量", "验退包装数量", "包装数量", "包装单位",
                    "扣款说明", "发票号码", "已开票数量", "原币金额", "本币金额", "破坏数量", "报废数量", "破坏包装数量",
                    "报废包装数量", "退货数量", "类    型"
                }
            : isProduct
                ? DimProductImportColumns().ToArray()
            : isProductPrice
                ? new[] { "SKU", "SKU2", "公司", "未税单价", "生效日期", "失效日期", "价格版本", "状态", "备注" }
            : isStandardCost
                ? new[] { "SKU2", "直接材料", "委外加工", "机加人工", "包装人工", "人工", "单位成本", "生效日期", "失效日期", "成本版本", "状态", "备注" }
            : isSemiFinishedCost
                ? new[] { "产品", "阶次", "元件品号", "品名", "材料成本", "人工成本", "委外成本", "制造费用", "管理费用", "合计", "总工时(h)", "生效日期", "失效日期" }
            : isOutsourcingPrice
                ? new[] { "工艺编号", "项目名称", "委外供应商", "品名", "计价方式", "单位", "单价", "生效日期", "失效日期" }
                : new[] { "品号", "品名", "重量", "单位" };
        var generatedTemplateName = isSales ? "销售明细导入模板.csv"
            : isPurchase ? "采购明细导入模板.csv"
            : isProduct ? "成品SKU主数据导入模板.csv"
            : isProductPrice ? "成品销售价格历史导入模板.csv"
            : isStandardCost ? "标准成本历史导入模板.csv"
            : isSemiFinishedCost ? "半成品成本BOM历史导入模板.csv"
            : isOutsourcingPrice ? "委外工艺单价导入模板.csv"
            : "委外子件重量导入模板.csv";
        var content = "\uFEFF" + string.Join(',', columns.Select(CsvCell)) + "\r\n";
        return Results.File(Encoding.UTF8.GetBytes(content), "text/csv; charset=utf-8", generatedTemplateName);
    }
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

app.MapPost("/api/detail/clear", async (HttpContext ctx) =>
{
    if (!ctx.User.IsInRole("admin") && !ctx.User.IsInRole("成本会计") && !ctx.User.IsInRole("财务总监"))
        return Results.Json(new { message = "无权清空数据" }, statusCode: 403);
    var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
    var table = form["table"].FirstOrDefault()?.Trim();
    if (string.IsNullOrWhiteSpace(table) || !IsDetailDataTable(table))
        return Results.BadRequest(new { message = "请选择要清空的事实表或维度表" });
    if (form["confirm"].FirstOrDefault() != table)
        return Results.BadRequest(new { message = "请确认要清空的目标表" });
    try
    {
        var ct = ctx.RequestAborted;
        using var db = Db();
        await db.OpenAsync(ct);
        var columns = (await db.QueryAsync<string>(new CommandDefinition(@"
            SELECT c.column_name FROM information_schema.columns c
            JOIN information_schema.tables t USING (table_schema, table_name)
            WHERE c.table_schema='public' AND t.table_type='BASE TABLE' AND c.table_name=@table
            ORDER BY c.ordinal_position", new { table }, cancellationToken: ct))).ToList();
        if (columns.Count == 0) return Results.NotFound(new { message = "未找到数据表：" + table });
        await using var tx = await db.BeginTransactionAsync(ct);
        await db.ExecuteAsync(new CommandDefinition("SET LOCAL lock_timeout = '5s'", transaction: tx, cancellationToken: ct));
        var quotedTable = "public." + QuoteIdent(table);
        await db.ExecuteAsync(new CommandDefinition($"LOCK TABLE {quotedTable} IN ACCESS EXCLUSIVE MODE", transaction: tx, cancellationToken: ct));
        var existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {quotedTable}", transaction: tx, cancellationToken: ct));
        var backup = await CreateImportBackupAsync(db, tx, table, columns,
            Path.Combine(builder.Environment.ContentRootPath, "import-backups"), "清空当前表",
            ctx.User.Identity?.Name ?? "", existingRows, ct);
        // 不使用 CASCADE，禁止连带清空关联表。
        await db.ExecuteAsync(new CommandDefinition($"TRUNCATE TABLE {quotedTable}", transaction: tx, cancellationToken: ct));
        await db.ExecuteAsync(new CommandDefinition(@"
            INSERT INTO app_data_import_log(table_name,file_name,file_sha256,import_mode,previous_rows,imported_rows,final_rows,imported_by,backup_file)
            VALUES(@table,'清空当前表','','clear',@existingRows,0,0,@user,@backupFile)",
            new { table, existingRows, user = ctx.User.Identity?.Name ?? "", backupFile = backup.RelativePath }, transaction: tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Results.Ok(new { table, clearedRows = existingRows, rows = 0, backup });
    }
    catch (PostgresException ex) when (ex.SqlState is "0A000" or "23503")
    {
        return Results.Conflict(new { message = "该表存在外键关联，不能单独清空；数据未修改。请使用覆盖导入维护数据。" });
    }
    catch (PostgresException ex) when (ex.SqlState == "55P03")
    {
        return Results.Conflict(new { message = "该表正在使用中，未执行清空，请稍后重试。" });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        app.Logger.LogError(ex, "清空数据表 {Table} 失败", table);
        return Results.Problem("清空失败，事务已回滚，请检查服务日志后重试。");
    }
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
        var isMaterialPrice = string.Equals(table, "dim_material_price", StringComparison.OrdinalIgnoreCase);
        var isMaterialWorkbook = isMaterialPrice && (file.FileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase) || file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase));
        var isLaborAllocation = string.Equals(table, "fact_labor_allocation", StringComparison.OrdinalIgnoreCase);
        var isInventoryCostMapping = string.Equals(table, "dim_inventory_cost_mapping", StringComparison.OrdinalIgnoreCase);
        var isLaborWorkbook = isLaborAllocation
            && file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);
        var isInventoryMappingWorkbook = isInventoryCostMapping
            && file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);
        if (!isCsv && !isLaborWorkbook && !isInventoryMappingWorkbook && !isMaterialWorkbook)
            return Results.BadRequest(new
            {
                message = isMaterialPrice ? "材料核价单支持 XLS、XLSX 或 CSV 文件" : isLaborAllocation
                    ? "人工工时分摊支持 XLSX 模板或 CSV 文件"
                    : isInventoryCostMapping
                        ? "库存标准成本映射支持 XLSX 模板或 CSV 文件"
                        : "当前仅支持 CSV 文件导入"
            });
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
        var decodedText = isLaborWorkbook || isInventoryMappingWorkbook || isMaterialWorkbook ? "" : DecodeCsvBytes(fileBytes);
        var csvText = isMaterialWorkbook ? MaterialPriceImport.FromWorkbook(fileBytes)
            : isMaterialPrice ? MaterialPriceImport.FromRows(ParseCsvRecords(decodedText).Select((cells, index) => (index + 1, cells)))
            : isLaborWorkbook
            ? ConvertLaborAllocationWorkbookToCsv(fileBytes)
            : isInventoryMappingWorkbook
                ? ConvertInventoryCostMappingWorkbookToCsv(fileBytes)
            : isLaborAllocation && isCsv
                ? ConvertLaborAllocationCsvToCsv(decodedText)
            : isInventoryCostMapping && isCsv
                ? ConvertInventoryCostMappingCsvToCsv(decodedText)
                : decodedText;
        var csvNormalized = false;
        var categoryChanges = new List<string>();
        if (isCsv)
        {
            csvText = NormalizeTrailingEmptyCsvColumns(csvText, out var trailingColumnsNormalized);
            csvNormalized |= trailingColumnsNormalized;
        }
        if (isCsv && string.Equals(table, "dim_product", StringComparison.OrdinalIgnoreCase))
        {
            csvText = NormalizeDimProductCsvForImport(csvText, out var dimProductNormalized);
            csvNormalized |= dimProductNormalized;
        }
        if (isCsv && string.Equals(table, "dim_item_master", StringComparison.OrdinalIgnoreCase))
        {
            csvText = NormalizeItemMasterCsvForImport(csvText, out var itemMasterNormalized, categoryChanges);
            csvNormalized |= itemMasterNormalized;
        }
        if (isCsv && string.Equals(table, "dim_outsourcing_price", StringComparison.OrdinalIgnoreCase))
        {
            csvText = NormalizeOutsourcingPriceCsvForImport(csvText, out var outsourcingPriceNormalized);
            csvNormalized |= outsourcingPriceNormalized;
        }
        var exactDuplicatesRemoved = 0;
        if (BomBaseData.Supports(table))
            csvText = BomBaseData.Normalize(table, ParseCsvRecords(csvText).ToList(), out exactDuplicatesRemoved);
        object? importUnmatchedRows = null;
        SalesPricingSummary? salesPricing = null;
        if (isCsv && string.Equals(table, "fact_sales", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedSales = await NormalizeSalesCsvForImportAsync(db, csvText, columns, ctx.RequestAborted);
            if (normalizedSales.UnmatchedCosts.Count > 0)
                return Results.Json(new
                {
                    ok = false,
                    code = "STANDARD_COST_UNMATCHED",
                    message = $"销售导入预检发现 {normalizedSales.UnmatchedCosts.Count:N0} 行没有匹配到销售日期对应的标准成本，已停止导入。请先维护标准成本版本并导出核对明细。",
                    salesPricing = normalizedSales.Summary,
                    unmatchedCosts = normalizedSales.UnmatchedCosts
                }, statusCode: StatusCodes.Status422UnprocessableEntity);
            csvText = normalizedSales.CsvText;
            salesPricing = normalizedSales.Summary;
            importUnmatchedRows = normalizedSales.UnmatchedBaseline;
        }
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
        var isWarehouseFreeInventoryAging = string.Equals(table, "fact_inventory_aging", StringComparison.OrdinalIgnoreCase)
            && !importColumns.Contains("仓库", StringComparer.Ordinal)
            && !importColumns.Contains("仓库名称", StringComparer.Ordinal);
        if (isWarehouseFreeInventoryAging)
        {
            var itemMasterRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM dim_item_master", cancellationToken: ctx.RequestAborted));
            if (itemMasterRows == 0)
                return Results.Json(new
                {
                    ok = false,
                    code = "ITEM_MASTER_REQUIRED",
                    unmatchedRows = ParseCsvRecords(csvText).Skip(1).Where(row => row.Any(value => !string.IsNullOrWhiteSpace(value)))
                        .Select(row => importColumns.Select((column, index) => (column, index))
                            .ToDictionary(x => x.column, x => x.index < row.Count ? row[x.index] : "")
                            .Append(new KeyValuePair<string, string>("未匹配原因", "尚未导入品号信息"))
                            .ToDictionary(x => x.Key, x => x.Value)).ToList(),
                    message = "无仓库库龄必须先导入品号信息。请先到“明细查询 → 品号信息”完成覆盖导入，再重新导入存货库龄。"
                }, statusCode: StatusCodes.Status409Conflict);
        }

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
            var simulation = await SimulateCsvImportAsync(db, table, importColumns, csvText, mode, cancellationToken);
            var importedRows = simulation.ImportedRows;
            var previewInventoryCostMappingQuality = simulation.InventoryCostMappingQuality;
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
                finalRows = mode == "replace" ? importedRows + simulation.PreservedRows : existingRows + importedRows,
                preservedRows = simulation.PreservedRows,
                columns = importColumns.Count,
                omittedColumns,
                csvNormalized,
                salesPricing,
                unmatchedRows = (object?)previewInventoryCostMappingQuality?.UnmatchedRows ?? importUnmatchedRows,
                inventoryCostMappingQuality = previewInventoryCostMappingQuality,
                exactDuplicatesRemoved,
                duplicateFile = duplicate != null,
                previousImport = duplicate,
                message = (categoryChanges.Count > 0 ? $"警告：同品号类别变更 {categoryChanges.Count} 次，按最后一行覆盖，请核对（{string.Join("；", categoryChanges.Take(5))}）；" : "")
                    + (simulation.PreservedRows > 0 ? $"另保留历史库龄仍在使用的 {simulation.PreservedRows:N0} 条旧品号；" : "")
                    + (table == "dim_standard_hours" ? "单位工时已按小时四舍五入保留4位小数；" : "")
                    + (exactDuplicatesRemoved > 0 ? $"已合并 {exactDuplicatesRemoved} 条完全重复记录；" : "") + (csvNormalized ? "已自动规范化 WPS CSV；" : "")
                    + (salesPricing != null ? $"销售收入已自动处理：实际收入 {salesPricing.ActualRevenueRows:N0} 行、成交单价计算 {salesPricing.TransactionPriceRows:N0} 行、价格表估算 {salesPricing.PriceTableRows:N0} 行；四项成本已按标准成本自动计算 {salesPricing.CostMatchedRows:N0} 行；" : "")
                    + (previewInventoryCostMappingQuality != null
                        ? $"映射结构校验通过；成本表暂缺成品 {previewInventoryCostMappingQuality.FinishedCostMissing:N0} 个编码、半成品 {previewInventoryCostMappingQuality.SemiCostMissing:N0} 个编码，允许先导入后补成本；"
                        : "")
                    + (duplicate != null
                    ? $"检测到相同内容曾于 {duplicate.ImportedAt} 导入（文件：{duplicate.FileName}）"
                    : mode == "replace"
                    ? $"校验通过；确认后将用 {importedRows:N0} 条数据覆盖现有 {existingRows:N0} 条数据"
                    : $"校验通过；确认后将在现有 {existingRows:N0} 条数据后追加 {importedRows:N0} 条数据")
            });
        }

        await using var tx = await db.BeginTransactionAsync(cancellationToken);
        if (isWarehouseFreeInventoryAging)
        {
            await db.ExecuteAsync(new CommandDefinition(
                "LOCK TABLE dim_item_master IN ACCESS SHARE MODE", transaction: tx, cancellationToken: cancellationToken));
            var itemMasterRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM dim_item_master", transaction: tx, cancellationToken: cancellationToken));
            if (itemMasterRows == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return Results.Json(new
                {
                    ok = false,
                    code = "ITEM_MASTER_REQUIRED",
                    unmatchedRows = ParseCsvRecords(csvText).Skip(1).Where(row => row.Any(value => !string.IsNullOrWhiteSpace(value)))
                        .Select(row => importColumns.Select((column, index) => (column, index))
                            .ToDictionary(x => x.column, x => x.index < row.Count ? row[x.index] : "")
                            .Append(new KeyValuePair<string, string>("未匹配原因", "尚未导入品号信息"))
                            .ToDictionary(x => x.Key, x => x.Value)).ToList(),
                    message = "无仓库库龄必须先导入品号信息。请先到“明细查询 → 品号信息”完成覆盖导入，再重新导入存货库龄。"
                }, statusCode: StatusCodes.Status409Conflict);
            }
        }
        await db.ExecuteAsync(new CommandDefinition($"LOCK TABLE {QuoteIdent(table)} IN ACCESS EXCLUSIVE MODE", transaction: tx, cancellationToken: cancellationToken));
        existingRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var backupDirectory = Path.Combine(builder.Environment.ContentRootPath, "import-backups");
        var backup = await CreateImportBackupAsync(db, tx, table, columns, backupDirectory, file.FileName,
            ctx.User.Identity?.Name ?? "", existingRows, cancellationToken);
        var preservedRows = 0;
        if (mode == "replace" && table == "dim_item_master")
            preservedRows = await ItemMasterImport.ReplaceAsync(db, tx, importColumns, csvText, cancellationToken);
        else
        {
            if (mode == "replace")
                await db.ExecuteAsync(new CommandDefinition($"TRUNCATE TABLE {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
            var quotedColumns = string.Join(",", importColumns.Select(QuoteIdent));
            await using var writer = await db.BeginTextImportAsync(
                $"COPY {QuoteIdent(table)} ({quotedColumns}) FROM STDIN WITH (FORMAT csv, HEADER true, NULL '')", cancellationToken);
            await writer.WriteAsync(csvText.AsMemory(), cancellationToken);
        }
        await ValidateImportedTableAsync(db, tx, table, cancellationToken);
        var inventoryCostMappingQuality = isInventoryCostMapping
            ? await GetInventoryCostMappingQualityAsync(db, tx, cancellationToken)
            : null;
        var rowCount = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {QuoteIdent(table)}", transaction: tx, cancellationToken: cancellationToken));
        var importedCount = mode == "replace" ? rowCount - preservedRows : Math.Max(0, rowCount - existingRows);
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
            preservedRows,
            rows = rowCount,
            columns = importColumns.Count,
            omittedColumns,
            csvNormalized,
            salesPricing,
            unmatchedRows = (object?)inventoryCostMappingQuality?.UnmatchedRows ?? importUnmatchedRows,
            inventoryCostMappingQuality,
            importedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            backup
        });
    }
    catch (InvalidDataException ex)
    {
        return Results.BadRequest(new { message = ex.Message, unmatchedRows = ex.Data["unmatchedRows"] });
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

// ============ 销售标准成本快照 ============
// 利润页面继续读取 fact_sales 四项成本；这里只在销售导入或用户明确执行指定月份重算时刷新快照。
app.MapGet("/api/sales-cost/recalculation-preview", async (string? period, string? company) =>
{
    var selectedPeriod = (period ?? "").Trim();
    if (!Regex.IsMatch(selectedPeriod, @"^\d{4}-\d{2}$"))
        return Results.BadRequest(new { message = "请选择一个明确月份（YYYY-MM）后再预检标准成本" });
    var selectedCompany = NormCompany(company);
    var salesFilter = Where(selectedPeriod, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
        + CompanyAnd(selectedCompany).Replace("\"公司\"", "s.\"公司\"");
    await using var db = Db();
    var summary = await db.QuerySingleAsync<SalesCostRecalculationSummary>(SalesCostSummarySql(salesFilter));
    var history = await db.QueryAsync(@"
        SELECT period, company, matched_rows AS ""matchedRows"", unmatched_rows AS ""unmatchedRows"",
               previous_cost::float8 AS ""previousCost"", recalculated_cost::float8 AS ""recalculatedCost"",
               performed_by AS ""performedBy"",
               to_char(performed_at AT TIME ZONE 'Asia/Shanghai','YYYY-MM-DD HH24:MI:SS') AS ""performedAt""
        FROM app_sales_cost_recalculation_log
        WHERE period=@selectedPeriod AND company=@selectedCompany
        ORDER BY performed_at DESC LIMIT 5", new { selectedPeriod, selectedCompany });
    return Results.Ok(new
    {
        period = selectedPeriod,
        company = selectedCompany,
        calculation = "销售四项成本=销售数量×销售日期对应的标准成本版本；重算只更新指定月份，未匹配时整批停止，历史月份不会自动回写。",
        summary = SalesCostSummaryPayload(summary),
        history
    });
});

app.MapGet("/api/sales-cost/unmatched-standard-export", async (HttpContext ctx, string? period, string? company) =>
{
    var selectedPeriod = (period ?? "").Trim();
    if (!Regex.IsMatch(selectedPeriod, @"^\d{4}-\d{2}$"))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { message = "请选择一个明确月份（YYYY-MM）后再导出" }, ctx.RequestAborted);
        return;
    }
    var selectedCompany = NormCompany(company);
    var salesFilter = Where(selectedPeriod, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
        + CompanyAnd(selectedCompany).Replace("\"公司\"", "s.\"公司\"");
    var cte = SalesCostMatchCte(salesFilter);
    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=unmatched_standard_cost_{selectedPeriod}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);
    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            {cte}
            SELECT ""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",
                   ""直接材料"",""委外加工"",""机加人工"",""包装人工"",""成本版本"",""成本匹配状态"",
                   CASE WHEN COALESCE(TRIM(""SKU2""),'')='' THEN 'SKU2为空'
                        WHEN sale_date IS NULL THEN '订单时间无法转换为日期'
                        ELSE '销售日期没有生效的标准成本版本' END AS ""未匹配原因""
            FROM cost_match
            WHERE matched_cost_version IS NULL
            ORDER BY ""订单时间"",""SKU2""
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
});

app.MapPost("/api/sales-cost/recalculate", async (HttpContext ctx, SalesCostRecalculationDto request) =>
{
    if (!ctx.User.IsInRole("admin") && !ctx.User.IsInRole("成本会计"))
        return Results.Json(new { message = "仅财务总监或成本会计可执行销售标准成本重算" }, statusCode: 403);
    var selectedPeriod = (request.Period ?? "").Trim();
    if (!Regex.IsMatch(selectedPeriod, @"^\d{4}-\d{2}$"))
        return Results.BadRequest(new { message = "重算必须指定一个明确月份（YYYY-MM），不允许使用全部期间或多选月份" });
    var selectedCompany = NormCompany(request.Company);
    var scopePolicy = DataScopeGuard.Current(ctx);
    if (scopePolicy.Kind == DataScopeKind.Company)
    {
        if (selectedCompany != "all" && !string.Equals(selectedCompany, scopePolicy.Value, StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { code = "DATA_SCOPE_FORBIDDEN", message = "请求的公司超出当前账号的数据范围。" }, statusCode: 403);
        selectedCompany = scopePolicy.Value!;
    }
    var salesFilter = Where(selectedPeriod, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
        + CompanyAnd(selectedCompany).Replace("\"公司\"", "s.\"公司\"");
    var cancellationToken = ctx.RequestAborted;
    await using var db = Db();
    await db.OpenAsync(cancellationToken);
    await using var tx = await db.BeginTransactionAsync(cancellationToken);
    await db.ExecuteAsync(new CommandDefinition("LOCK TABLE fact_sales IN SHARE ROW EXCLUSIVE MODE", transaction: tx, cancellationToken: cancellationToken));
    var summary = await db.QuerySingleAsync<SalesCostRecalculationSummary>(new CommandDefinition(
        SalesCostSummarySql(salesFilter), transaction: tx, cancellationToken: cancellationToken));
    if (summary.RowCount == 0)
    {
        await tx.RollbackAsync(cancellationToken);
        return Results.BadRequest(new { message = $"{selectedPeriod}/{selectedCompany} 没有可重算的销售记录" });
    }
    if (summary.UnmatchedRows > 0)
    {
        await tx.RollbackAsync(cancellationToken);
        return Results.Json(new
        {
            code = "STANDARD_COST_UNMATCHED",
            message = $"有 {summary.UnmatchedRows:N0} 行（{summary.UnmatchedSkuCount:N0} 个 SKU2）未匹配标准成本，本次未修改任何销售成本。请先导出明细并补齐标准成本。",
            period = selectedPeriod,
            company = selectedCompany,
            summary = SalesCostSummaryPayload(summary)
        }, statusCode: StatusCodes.Status409Conflict);
    }

    var columns = (await db.QueryAsync<string>(new CommandDefinition(@"
        SELECT column_name FROM information_schema.columns
        WHERE table_schema='public' AND table_name='fact_sales'
        ORDER BY ordinal_position", transaction: tx, cancellationToken: cancellationToken))).ToList();
    var backupDirectory = Path.Combine(builder.Environment.ContentRootPath, "import-backups");
    var totalRows = await db.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM fact_sales", transaction: tx, cancellationToken: cancellationToken));
    var backup = await CreateImportBackupAsync(db, tx, "fact_sales", columns, backupDirectory,
        $"sales-cost-recalculate_{selectedPeriod}_{selectedCompany}.system", ctx.User.Identity?.Name ?? "", totalRows, cancellationToken);

    var cte = SalesCostMatchCte(salesFilter);
    var updatedRows = await db.ExecuteAsync(new CommandDefinition($@"
        {cte}
        UPDATE fact_sales s
        SET ""直接材料""=m.standard_material*COALESCE(m.""数量"",0),
            ""委外加工""=m.standard_outsourcing*COALESCE(m.""数量"",0),
            ""机加人工""=m.standard_machining*COALESCE(m.""数量"",0),
            ""包装人工""=m.standard_packaging*COALESCE(m.""数量"",0),
            ""成本版本""=m.matched_cost_version,
            ""成本匹配状态""='已匹配标准成本'
        FROM cost_match m
        WHERE s.ctid=m.sale_row_id AND m.matched_cost_version IS NOT NULL", transaction: tx, cancellationToken: cancellationToken));
    var previousMatchedCost = summary.PreviousMaterial + summary.PreviousOutsourcing + summary.PreviousMachining + summary.PreviousPackaging;
    var recalculatedCost = summary.RecalculatedMaterial + summary.RecalculatedOutsourcing + summary.RecalculatedMachining + summary.RecalculatedPackaging;
    await db.ExecuteAsync(new CommandDefinition(@"
        INSERT INTO app_sales_cost_recalculation_log(
            period,company,matched_rows,unmatched_rows,previous_cost,recalculated_cost,performed_by,backup_file)
        VALUES(@selectedPeriod,@selectedCompany,@matchedRows,0,@previousCost,@recalculatedCost,@performedBy,@backupFile)",
        new
        {
            selectedPeriod,
            selectedCompany,
            matchedRows = updatedRows,
            previousCost = previousMatchedCost,
            recalculatedCost,
            performedBy = ctx.User.Identity?.Name ?? "",
            backupFile = backup.RelativePath
        }, transaction: tx, cancellationToken: cancellationToken));
    await tx.CommitAsync(cancellationToken);
    return Results.Ok(new
    {
        ok = true,
        period = selectedPeriod,
        company = selectedCompany,
        updatedRows,
        summary = SalesCostSummaryPayload(summary),
        backup,
        message = $"已按销售日期对应的标准成本版本重算 {updatedRows:N0} 行；重算前已保存 fact_sales 快照。"
    });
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
        COALESCE(SUM(""有效销售收入""),0)::float8 revenue, COALESCE(SUM(""利润直接材料""),0)::float8 material,
        COALESCE(SUM(""利润委外加工""),0)::float8 outsourcing, COALESCE(SUM(""利润机加人工""),0)::float8 machining,
        COALESCE(SUM(""利润包装人工""),0)::float8 packaging, COALESCE(SUM(""数量""),0)::bigint qty
        FROM vw_sales_profit_base WHERE {sw}{sc}");
    var salesQuality = await db.QuerySingleAsync<SalesMetricQuality>(SalesMetricQualitySql(sw + sc));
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
    var pl = (await db.QueryAsync<NameVal>($@"SELECT COALESCE(NULLIF(""产品类别"",''),'未分类') Name, COALESCE(SUM(""有效销售收入""),0)::float8 Value FROM vw_sales_profit_base WHERE {sw}{sc} GROUP BY ""产品类别"" ORDER BY Value DESC")).Select(r => new { name = r.Name, value = r.Value });
    var co = (await db.QueryAsync<NameVal>($@"SELECT COALESCE(NULLIF(""公司"",''),'未分类') Name, COALESCE(SUM(""有效销售收入""),0)::float8 Value FROM vw_sales_profit_base WHERE {sw}{sc} GROUP BY ""公司"" ORDER BY Value DESC")).Select(r => new { name = r.Name, value = r.Value });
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
        ["salesQuality"] = SalesMetricQualityPayload(salesQuality),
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
app.MapExpenseDetailEndpoints(
    connStr,
    builder.Environment.ContentRootPath,
    p => NormPeriod(p),
    c => NormCompany(c),
    (p, col) => Where(p, col),
    c => CompanyAnd(c),
    col => YmExpr(col));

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
        var cashMonth = YmExpr("月");
        var cashFlowLevel1Values = "('经营活动现金流入','经营活动现金流出','投资活动现金流入','投资活动现金流出','筹资活动现金流入','筹资活动现金流出')";
        var cashCategory = $@"CASE
            WHEN TRIM(COALESCE(""现金流量大类"",'')) IN {cashFlowLevel1Values}
                THEN TRIM(""现金流量大类"")
            WHEN TRIM(COALESCE(""现金流量明细"",'')) IN {cashFlowLevel1Values}
                THEN TRIM(""现金流量明细"")
            ELSE COALESCE(NULLIF(TRIM(""现金流量大类""),''),'未分类')
        END";
        var cashItem = $@"CASE
            WHEN TRIM(COALESCE(""现金流量大类"",'')) IN {cashFlowLevel1Values}
                THEN COALESCE(NULLIF(TRIM(""现金流量明细""),''),'未分类')
            WHEN TRIM(COALESCE(""现金流量明细"",'')) IN {cashFlowLevel1Values}
                THEN COALESCE(NULLIF(TRIM(""现金流量大类""),''),'未分类')
            ELSE COALESCE(NULLIF(TRIM(""现金流量明细""),''),'未分类')
        END";

        var summary = await db.QuerySingleAsync<CashSummary>($@"
            SELECT
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COALESCE(SUM({exTax}),0)::float8 ExTax,
                COALESCE(SUM(CASE WHEN {cashCategory} LIKE '经营活动现金流%' THEN {net} ELSE 0 END),0)::float8 OperatingNet,
                COUNT(*)::bigint Rows
            FROM fact_cash_flow
            WHERE {where}");

        var trend = (await db.QueryAsync<CashTrendRow>($@"
            SELECT
                {cashMonth} Ym,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net
            FROM fact_cash_flow
            WHERE {where} AND ""月"" IS NOT NULL
            GROUP BY {cashMonth}
            HAVING {cashMonth} ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY Ym")).ToList();

        var categories = (await db.QueryAsync<CashBreakdownRow>($@"
            SELECT
                {cashCategory} Name,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COUNT(*)::bigint RowCount
            FROM fact_cash_flow
            WHERE {where}
            GROUP BY {cashCategory}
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
                {cashItem} Name,
                {cashCategory} Category,
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COUNT(*)::bigint RowCount
            FROM fact_cash_flow
            WHERE {where}
            GROUP BY {cashItem}, {cashCategory}
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC
            LIMIT 80")).ToList();

        var latestCashMonth = await db.ExecuteScalarAsync<string?>($@"
            SELECT MAX({cashMonth})
            FROM fact_cash_flow
            WHERE {cashMonth} ~ '^\d{{4}}-\d{{2}}$'{CompanyAnd(company2)}");
        var selectedPeriods = PeriodParts(period);
        var selectedMonths = selectedPeriods.Where(value => value.Length == 7).OrderBy(value => value, StringComparer.Ordinal).ToList();
        var selectedYears = selectedPeriods.Select(value => value[..4]).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToList();
        var ytdEnd = selectedMonths.LastOrDefault()
            ?? (selectedYears.Count > 0 ? selectedYears[^1] + "-12" : latestCashMonth);
        ytdEnd = Regex.IsMatch(ytdEnd ?? "", @"^\d{4}-\d{2}$") ? ytdEnd : DateTime.Now.ToString("yyyy-MM");
        var ytdStart = ytdEnd![..4] + "-01";
        var ytdWhere = period == "none"
            ? "1=0"
            : $"{cashMonth} BETWEEN '{ytdStart}' AND '{ytdEnd}'" + CompanyAnd(company2);
        var ytdSummary = await db.QuerySingleAsync<CashSummary>($@"
            SELECT
                COALESCE(SUM({income}),0)::float8 Income,
                COALESCE(SUM({payment}),0)::float8 Payment,
                COALESCE(SUM({net}),0)::float8 Net,
                COALESCE(SUM({exTax}),0)::float8 ExTax,
                COALESCE(SUM(CASE WHEN {cashCategory} LIKE '经营活动现金流%' THEN {net} ELSE 0 END),0)::float8 OperatingNet,
                COUNT(*)::bigint Rows
            FROM fact_cash_flow WHERE {ytdWhere}");
        var ytdCategories = (await db.QueryAsync<CashBreakdownRow>($@"
            SELECT {cashCategory} Name,
                   COALESCE(SUM({income}),0)::float8 Income,
                   COALESCE(SUM({payment}),0)::float8 Payment,
                   COALESCE(SUM({net}),0)::float8 Net,
                   COUNT(*)::bigint RowCount
            FROM fact_cash_flow WHERE {ytdWhere}
            GROUP BY {cashCategory}
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();
        var ytdItems = (await db.QueryAsync<CashItemRow>($@"
            SELECT {cashItem} Name,
                   {cashCategory} Category,
                   COALESCE(SUM({income}),0)::float8 Income,
                   COALESCE(SUM({payment}),0)::float8 Payment,
                   COALESCE(SUM({net}),0)::float8 Net,
                   COUNT(*)::bigint RowCount
            FROM fact_cash_flow WHERE {ytdWhere}
            GROUP BY {cashItem}, {cashCategory}
            ORDER BY ABS(COALESCE(SUM({net}),0)) DESC")).ToList();

        var rows = (await db.QueryAsync<CashDetailRow>($@"
            SELECT
                ""月"" AS ""Month"",
                COALESCE(NULLIF(""公司"",''),'未分类') AS ""Company"",
                {cashCategory} AS ""Category"",
                {cashItem} AS ""Item"",
                COALESCE(""对方账户"",'') AS ""Counterparty"",
                COALESCE(""摘要"",'') AS ""Summary"",
                COALESCE({income},0)::float8 AS ""Income"",
                COALESCE({payment},0)::float8 AS ""Payment"",
                COALESCE({net},0)::float8 AS ""Net""
            FROM fact_cash_flow
            WHERE {where}
            ORDER BY {cashMonth} DESC, ABS({net}) DESC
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
app.MapGet("/api/inventory/periods", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync<string>($@"
        SELECT DISTINCT ym FROM (
            SELECT {YmExpr("日期")} ym FROM fact_raw_material_inventory WHERE ""日期"" IS NOT NULL
            UNION
            SELECT {YmExpr("日期")} ym FROM fact_semi_finished_inventory WHERE ""日期"" IS NOT NULL
            UNION
            SELECT {YmExpr("日期")} ym FROM fact_finished_goods_inventory WHERE ""日期"" IS NOT NULL
        ) t
        WHERE ym ~ '^\d{{4}}-\d{{2}}$'
        ORDER BY ym DESC"));
});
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
            SELECT COALESCE(i.""存货分类"",
                        CASE WHEN a.""仓库名称"" LIKE '%原材料%' THEN '原材料'
                             WHEN a.""仓库名称"" LIKE '%半成品%' THEN '半成品'
                             WHEN a.""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END) AS Type,
                   SUM(""30日以内库存金额"")::float8 B30,
                   SUM(""30 至 60日库存金额""+""60 至 90日库存金额"")::float8 B3090,
                   SUM(""90 至 180日库存金额"")::float8 B90180,
                   SUM(""180 至 360日库存金额"")::float8 B180360,
                   SUM(""360日以上库存金额"")::float8 B360
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
            WHERE {whf} GROUP BY 1")).ToList();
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
            SELECT a.""品号"" Code, a.""品名"" Name, COALESCE(a.""仓库名称"",'') Wh,
                   COALESCE(i.""存货分类"",
                        CASE WHEN a.""仓库名称"" LIKE '%原材料%' THEN '原材料'
                             WHEN a.""仓库名称"" LIKE '%半成品%' THEN '半成品'
                             WHEN a.""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END) AS Type,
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
            FROM fact_inventory_aging a
            LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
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
        var invPeriods = (await db.QueryAsync<string>($@"
            SELECT DISTINCT ym FROM (
                SELECT {YmExpr("日期")} ym FROM fact_raw_material_inventory WHERE ""日期"" IS NOT NULL
                UNION
                SELECT {YmExpr("日期")} ym FROM fact_semi_finished_inventory WHERE ""日期"" IS NOT NULL
                UNION
                SELECT {YmExpr("日期")} ym FROM fact_finished_goods_inventory WHERE ""日期"" IS NOT NULL
            ) t
            WHERE ym ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY ym")).ToList();
        if (invPeriods.Count == 0)
            return Results.Ok(new { total = 0d, stale = 0d, staleRatio = 0d, byType = Array.Empty<object>(), aging = Array.Empty<object>(), staleTop = Array.Empty<object>() });

        DateTime ParseYm(string ym) => DateTime.Parse(ym + "-01");
        string PrevMonth(string ym) => ParseYm(ym).AddMonths(-1).ToString("yyyy-MM");
        int PeriodDays(string ym)
        {
            var dt = ParseYm(ym);
            return DateTime.DaysInMonth(dt.Year, dt.Month);
        }

        async Task<dynamic> BuildInventorySnapshot(string ym)
        {
            var businessDate = new DateTime(ParseYm(ym).Year, ParseYm(ym).Month, PeriodDays(ym));
            var warehousePredicate = w == "all" ? "1=1" : @"""仓库名称""=@wh";

            object CalcTurnover(double opening, double closing, double outbound)
            {
                var averageInventory = (opening + closing) / 2d;
                var rate = averageInventory <= 0 ? 0d : outbound / averageInventory;
                var turnoverDays = rate <= 0 ? 0d : PeriodDays(ym) / rate;
                return new { rate, days = turnoverDays };
            }

            async Task<InventoryCostAggregate> LoadRawCost()
            {
                return await db.QuerySingleAsync<InventoryCostAggregate>($@"
                    SELECT
                        COALESCE(SUM(""期初库存额""),0)::float8 SourceOpening,
                        COALESCE(SUM(""期末库存额""),0)::float8 SourceClosing,
                        COALESCE(SUM(""本期领料净额""),0)::float8 SourceOutbound,
                        COALESCE(SUM(""期初库存额""),0)::float8 MatchedSourceOpening,
                        COALESCE(SUM(""期末库存额""),0)::float8 MatchedSourceClosing,
                        COALESCE(SUM(""本期领料净额""),0)::float8 MatchedSourceOutbound,
                        COALESCE(SUM(""期初库存额""),0)::float8 StandardOpening,
                        COALESCE(SUM(""期末库存额""),0)::float8 StandardClosing,
                        COALESCE(SUM(""本期领料净额""),0)::float8 StandardOutbound,
                        COUNT(*)::bigint TotalRows,
                        COUNT(*)::bigint MatchedRows,
                        0::bigint MissingMappingRows,
                        0::bigint MissingCostRows,
                        0::bigint AmbiguousCostRows
                    FROM fact_raw_material_inventory
                    WHERE {YmExpr("日期")}=@ym AND {warehousePredicate}",
                    new { ym, wh = w });
            }

            async Task<InventoryCostAggregate> LoadMappedCost(
                string table,
                string category,
                string outboundQtyColumn,
                string outboundAmountColumn)
            {
                var effectiveCostCte = category == "成品"
                    ? @"
                        effective_cost AS (
                            SELECT DISTINCT ON (c.""SKU2"")
                                   c.""SKU2"" cost_code,
                                   c.""单位成本""::numeric unit_cost,
                                   false ambiguous
                            FROM fact_standard_cost c
                            WHERE c.""状态""='启用'
                              AND c.""生效日期""<=@businessDate
                              AND (c.""失效日期"" IS NULL OR @businessDate<c.""失效日期"")
                            ORDER BY c.""SKU2"", c.""生效日期"" DESC
                        )"
                    : @"
                        eligible_semi_cost AS (
                            SELECT
                                btrim(c.""元件品号"") cost_code,
                                c.""合计"",
                                c.""生效日期"",
                                MAX(c.""生效日期"") OVER (
                                    PARTITION BY btrim(c.""元件品号"")) latest_effective_date
                            FROM fact_semi_finished_cost c
                            WHERE COALESCE(btrim(c.""元件品号""),'')<>''
                              AND c.""生效日期""<=@businessDate
                              AND (c.""失效日期"" IS NULL OR @businessDate<c.""失效日期"")
                        ),
                        effective_cost AS (
                            SELECT
                                cost_code,
                                CASE WHEN COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)<=1
                                     THEN MAX(""合计"")::numeric ELSE NULL END unit_cost,
                                COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)>1 ambiguous
                            FROM eligible_semi_cost
                            WHERE ""生效日期""=latest_effective_date
                            GROUP BY cost_code
                        )";

                return await db.QuerySingleAsync<InventoryCostAggregate>($@"
                    WITH inventory_rows AS (
                        SELECT
                            btrim(""品号"") inventory_no,
                            COALESCE(""期初库存量"",0)::numeric opening_qty,
                            COALESCE(""期末库存量"",0)::numeric closing_qty,
                            COALESCE(""{outboundQtyColumn}"",0)::numeric outbound_qty,
                            COALESCE(""期初库存额"",0)::numeric source_opening,
                            COALESCE(""期末库存额"",0)::numeric source_closing,
                            COALESCE(""{outboundAmountColumn}"",0)::numeric source_outbound
                        FROM {table}
                        WHERE {YmExpr("日期")}=@ym AND {warehousePredicate}
                    ),
                    effective_mapping AS (
                        SELECT DISTINCT ON (x.""库存品号"")
                               x.""库存品号"" inventory_no,
                               x.""标准成本编码"" cost_code
                        FROM dim_inventory_cost_mapping x
                        WHERE x.""库存类别""=@category
                          AND x.""状态""='启用'
                          AND x.""生效日期""<=@businessDate
                          AND (x.""失效日期"" IS NULL OR @businessDate<x.""失效日期"")
                        ORDER BY x.""库存品号"", x.""生效日期"" DESC
                    ),
                    {effectiveCostCte},
                    priced AS (
                        SELECT i.*, m.cost_code, cost.unit_cost,
                               COALESCE(cost.ambiguous,false) ambiguous,
                               (m.cost_code IS NOT NULL
                                AND cost.unit_cost IS NOT NULL
                                 AND NOT COALESCE(cost.ambiguous,false)) is_matched
                        FROM inventory_rows i
                        LEFT JOIN effective_mapping m ON m.inventory_no=i.inventory_no
                        LEFT JOIN effective_cost cost ON cost.cost_code=m.cost_code
                    )
                    SELECT
                        COALESCE(SUM(source_opening),0)::float8 SourceOpening,
                        COALESCE(SUM(source_closing),0)::float8 SourceClosing,
                        COALESCE(SUM(source_outbound),0)::float8 SourceOutbound,
                        COALESCE(SUM(source_opening) FILTER (WHERE is_matched),0)::float8 MatchedSourceOpening,
                        COALESCE(SUM(source_closing) FILTER (WHERE is_matched),0)::float8 MatchedSourceClosing,
                        COALESCE(SUM(source_outbound) FILTER (WHERE is_matched),0)::float8 MatchedSourceOutbound,
                        COALESCE(SUM(opening_qty*unit_cost) FILTER (WHERE is_matched),0)::float8 StandardOpening,
                        COALESCE(SUM(closing_qty*unit_cost) FILTER (WHERE is_matched),0)::float8 StandardClosing,
                        COALESCE(SUM(outbound_qty*unit_cost) FILTER (WHERE is_matched),0)::float8 StandardOutbound,
                        COUNT(*)::bigint TotalRows,
                        COUNT(*) FILTER (WHERE is_matched)::bigint MatchedRows,
                        COUNT(*) FILTER (WHERE cost_code IS NULL)::bigint MissingMappingRows,
                        COUNT(*) FILTER (WHERE cost_code IS NOT NULL AND unit_cost IS NULL AND NOT ambiguous)::bigint MissingCostRows,
                        COUNT(*) FILTER (WHERE cost_code IS NOT NULL AND ambiguous)::bigint AmbiguousCostRows
                    FROM priced",
                    new { ym, wh = w, category, businessDate });
            }

            object CategoryComparison(string type, InventoryCostAggregate row)
            {
                var isRaw = type == "原材料";
                var hasComparableRows = isRaw || row.MatchedRows > 0;
                var fullCoverage = row.TotalRows == row.MatchedRows;
                var coverage = row.TotalRows == 0 ? 1d : (double)row.MatchedRows / row.TotalRows;
                double? standardAmount = hasComparableRows ? row.StandardClosing : null;
                double? difference = hasComparableRows ? row.StandardClosing - row.MatchedSourceClosing : null;
                object? standardTurnover = hasComparableRows
                    ? CalcTurnover(row.StandardOpening, row.StandardClosing, row.StandardOutbound)
                    : null;
                return new
                {
                    type,
                    sourceAmount = row.SourceClosing,
                    comparableSourceAmount = row.MatchedSourceClosing,
                    standardAmount,
                    difference,
                    unpricedSourceAmount = Math.Max(0d, row.SourceClosing - row.MatchedSourceClosing),
                    totalRows = row.TotalRows,
                    matchedRows = row.MatchedRows,
                    missingMappingRows = row.MissingMappingRows,
                    missingCostRows = row.MissingCostRows,
                    ambiguousCostRows = row.AmbiguousCostRows,
                    coverage,
                    fullCoverage,
                    sourceTurnover = CalcTurnover(row.SourceOpening, row.SourceClosing, row.SourceOutbound),
                    standardTurnover
                };
            }

            var rawCost = await LoadRawCost();
            var semiCost = await LoadMappedCost(
                "fact_semi_finished_inventory", "半成品", "本期领料净量", "本期领料净额");
            var finishedCost = await LoadMappedCost(
                "fact_finished_goods_inventory", "成品", "本期销货净量", "本期销货净额");
            var rawComparison = CategoryComparison("原材料", rawCost);
            var semiComparison = CategoryComparison("半成品", semiCost);
            var finishedComparison = CategoryComparison("成品", finishedCost);
            var producedTotalRows = semiCost.TotalRows + finishedCost.TotalRows;
            var producedMatchedRows = semiCost.MatchedRows + finishedCost.MatchedRows;
            var producedCoverage = producedTotalRows == 0 ? 1d : (double)producedMatchedRows / producedTotalRows;
            var fullCoverage = producedTotalRows == producedMatchedRows;
            var sourceTotal = rawCost.SourceClosing + semiCost.SourceClosing + finishedCost.SourceClosing;
            var comparableSourceAmount = rawCost.SourceClosing + semiCost.MatchedSourceClosing + finishedCost.MatchedSourceClosing;
            var standardCoveredAmount = rawCost.StandardClosing + semiCost.StandardClosing + finishedCost.StandardClosing;
            var standardTotal = fullCoverage ? standardCoveredAmount : (double?)null;

            return new
            {
                period = ym,
                raw = rawCost.SourceClosing,
                semi = semiCost.SourceClosing,
                finished = finishedCost.SourceClosing,
                total = sourceTotal,
                rawTurnover = CalcTurnover(rawCost.SourceOpening, rawCost.SourceClosing, rawCost.SourceOutbound),
                semiTurnover = CalcTurnover(semiCost.SourceOpening, semiCost.SourceClosing, semiCost.SourceOutbound),
                finishedTurnover = CalcTurnover(finishedCost.SourceOpening, finishedCost.SourceClosing, finishedCost.SourceOutbound),
                costComparison = new
                {
                    sourceTotal,
                    comparableSourceAmount,
                    standardCoveredAmount,
                    standardTotal,
                    difference = standardCoveredAmount - comparableSourceAmount,
                    unpricedSourceAmount = Math.Max(0d, sourceTotal - comparableSourceAmount),
                    producedCoverage,
                    fullCoverage,
                    totalRows = producedTotalRows,
                    matchedRows = producedMatchedRows,
                    missingMappingRows = semiCost.MissingMappingRows + finishedCost.MissingMappingRows,
                    missingCostRows = semiCost.MissingCostRows + finishedCost.MissingCostRows,
                    ambiguousCostRows = semiCost.AmbiguousCostRows + finishedCost.AmbiguousCostRows,
                    categories = new[] { rawComparison, semiComparison, finishedComparison },
                    basis = "原材料沿用来源金额；成品/半成品按库存数量×有效标准单位成本，仅对已匹配记录计算差额"
                }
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
        var agingDateFilterForA = agingDateFilter.Replace("\"日期\"", "a.\"日期\"");
        var agingDateFilterForAw = agingDateFilter.Replace("\"日期\"", "aw.\"日期\"");
        var agingWarehouseFilter = w == "all"
            ? "1=1"
            : $@"(
                a.""仓库名称""='{w.Replace("'", "''")}'
                OR (
                    COALESCE(btrim(a.""仓库名称""),'')=''
                    AND NOT EXISTS (
                        SELECT 1 FROM fact_inventory_aging aw
                        WHERE ({agingDateFilterForAw})
                          AND COALESCE(btrim(aw.""仓库名称""),'')<>''
                    )
                )
            )";
        var agingWhere = $"({agingWarehouseFilter}) AND ({agingDateFilterForA})";
        var agingBusinessMonth = agingPeriod ?? anchor;
        var agingBusinessDate = new DateTime(
            ParseYm(agingBusinessMonth).Year,
            ParseYm(agingBusinessMonth).Month,
            PeriodDays(agingBusinessMonth));
        var agingCostRows = (await db.QueryAsync<InventoryAgingCostRow>($@"
            WITH base AS (
                SELECT
                    COALESCE(btrim(a.""品号""),'') Code,
                    COALESCE(btrim(a.""品名""),'') Name,
                    COALESCE(NULLIF(btrim(a.""仓库名称""),''),'汇总（无仓库维度）') Wh,
                    COALESCE(i.""存货分类"",
                        CASE WHEN a.""仓库名称"" LIKE '%原材料%' THEN '原材料'
                             WHEN a.""仓库名称"" LIKE '%半成品%' THEN '半成品'
                             WHEN a.""仓库名称"" LIKE '%成品%' THEN '成品' ELSE '其他' END) Type,
                    i.""品号"" IS NOT NULL item_matched,
                    COALESCE(a.""30日以内库存数量"",0)::numeric Q30,
                    (COALESCE(a.""30 至 60日库存数量"",0)+COALESCE(a.""60 至 90日库存数量"",0))::numeric Q3090,
                    COALESCE(a.""90 至 180日库存数量"",0)::numeric Q90180,
                    COALESCE(a.""180 至 360日库存数量"",0)::numeric Q180360,
                    COALESCE(a.""360日以上库存数量"",0)::numeric Q360,
                    COALESCE(a.""30日以内库存金额"",0)::numeric B30,
                    (COALESCE(a.""30 至 60日库存金额"",0)+COALESCE(a.""60 至 90日库存金额"",0))::numeric B3090,
                    COALESCE(a.""90 至 180日库存金额"",0)::numeric B90180,
                    COALESCE(a.""180 至 360日库存金额"",0)::numeric B180360,
                    COALESCE(a.""360日以上库存金额"",0)::numeric B360
                FROM fact_inventory_aging a
                LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
                WHERE {agingWhere}
            ),
            effective_mapping AS (
                SELECT DISTINCT ON (x.""库存类别"",x.""库存品号"")
                       x.""库存类别"" category,
                       x.""库存品号"" inventory_no,
                       x.""标准成本编码"" cost_code
                FROM dim_inventory_cost_mapping x
                WHERE x.""库存类别"" IN ('成品','半成品')
                  AND x.""状态""='启用'
                  AND x.""生效日期""<=@agingBusinessDate
                  AND (x.""失效日期"" IS NULL OR @agingBusinessDate<x.""失效日期"")
                ORDER BY x.""库存类别"",x.""库存品号"",x.""生效日期"" DESC
            ),
            effective_finished_cost AS (
                SELECT DISTINCT ON (c.""SKU2"")
                       c.""SKU2"" cost_code,
                       c.""单位成本""::numeric unit_cost
                FROM fact_standard_cost c
                WHERE c.""状态""='启用'
                  AND c.""生效日期""<=@agingBusinessDate
                  AND (c.""失效日期"" IS NULL OR @agingBusinessDate<c.""失效日期"")
                ORDER BY c.""SKU2"",c.""生效日期"" DESC
            ),
            eligible_semi_cost AS (
                SELECT
                    btrim(c.""元件品号"") cost_code,
                    c.""合计"",
                    c.""生效日期"",
                    MAX(c.""生效日期"") OVER (
                        PARTITION BY btrim(c.""元件品号"")) latest_effective_date
                FROM fact_semi_finished_cost c
                WHERE COALESCE(btrim(c.""元件品号""),'')<>''
                  AND c.""生效日期""<=@agingBusinessDate
                  AND (c.""失效日期"" IS NULL OR @agingBusinessDate<c.""失效日期"")
            ),
            effective_semi_cost AS (
                SELECT
                    cost_code,
                    CASE WHEN COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)<=1
                         THEN MAX(""合计"")::numeric ELSE NULL END unit_cost,
                    COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)>1 ambiguous
                FROM eligible_semi_cost
                WHERE ""生效日期""=latest_effective_date
                GROUP BY cost_code
            ),
            priced AS (
                SELECT b.*, m.cost_code,
                       CASE WHEN b.Type='成品' THEN fc.unit_cost
                            WHEN b.Type='半成品' THEN sc.unit_cost
                            ELSE NULL END unit_cost,
                       CASE WHEN b.Type='半成品' THEN COALESCE(sc.ambiguous,false)
                            ELSE false END ambiguous
                FROM base b
                LEFT JOIN effective_mapping m
                  ON m.category=b.Type AND m.inventory_no=b.Code
                LEFT JOIN effective_finished_cost fc
                  ON b.Type='成品' AND fc.cost_code=m.cost_code
                LEFT JOIN effective_semi_cost sc
                  ON b.Type='半成品' AND sc.cost_code=m.cost_code
            ),
            classified AS (
                SELECT p.*,
                       CASE WHEN Type='原材料' THEN '原材料沿用来源成本'
                            WHEN Type='其他' AND item_matched THEN '其他类别沿用来源成本'
                            WHEN Type='其他' THEN '库存类别待确认'
                            WHEN cost_code IS NULL THEN '缺少映射'
                            WHEN ambiguous THEN '成本歧义'
                            WHEN unit_cost IS NULL THEN '缺少成本'
                            ELSE '已匹配' END cost_status
                FROM priced p
            )
            SELECT
                Code, Name, Wh, Type,
                Q30::float8 Q30, Q3090::float8 Q3090, Q90180::float8 Q90180,
                Q180360::float8 Q180360, Q360::float8 Q360,
                B30::float8 B30, B3090::float8 B3090, B90180::float8 B90180,
                B180360::float8 B180360, B360::float8 B360,
                (Q30+Q3090+Q90180+Q180360+Q360)::float8 Qty,
                (B30+B3090+B90180+B180360+B360)::float8 Amt,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B30
                     WHEN cost_status='已匹配' THEN Q30*unit_cost END::float8 StandardB30,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B3090
                     WHEN cost_status='已匹配' THEN Q3090*unit_cost END::float8 StandardB3090,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B90180
                     WHEN cost_status='已匹配' THEN Q90180*unit_cost END::float8 StandardB90180,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B180360
                     WHEN cost_status='已匹配' THEN Q180360*unit_cost END::float8 StandardB180360,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B360
                     WHEN cost_status='已匹配' THEN Q360*unit_cost END::float8 StandardB360,
                CASE WHEN cost_status IN ('原材料沿用来源成本','其他类别沿用来源成本') THEN B30+B3090+B90180+B180360+B360
                     WHEN cost_status='已匹配' THEN (Q30+Q3090+Q90180+Q180360+Q360)*unit_cost END::float8 StandardAmt,
                cost_code StandardCostCode,
                unit_cost::float8 StandardUnitCost,
                cost_status CostStatus
            FROM classified
            ORDER BY Amt DESC",
            new { agingPeriod, agingBusinessDate })).ToList();

        var total = agingCostRows.Sum(r => r.Amt);
        var stale = agingCostRows.Sum(r => r.B180360 + r.B360);
        var byType = new[]
        {
            new { type = "原材料", amount = (double)currentSnapshot.raw },
            new { type = "半成品", amount = (double)currentSnapshot.semi },
            new { type = "成品", amount = (double)currentSnapshot.finished }
        };
        var agingTypes = new[] { "原材料", "半成品", "成品" }
            .Concat(agingCostRows.Select(r => r.Type))
            .Distinct()
            .ToList();
        var aging = agingTypes.Select(type =>
        {
            var typed = agingCostRows.Where(r => r.Type == type).ToList();
            return new
            {
                type,
                buckets = new[] {
                    new{name="30日内",value=typed.Sum(r => r.B30)}, new{name="30-90日",value=typed.Sum(r => r.B3090)},
                    new{name="90-180日",value=typed.Sum(r => r.B90180)}, new{name="180-360日",value=typed.Sum(r => r.B180360)},
                    new{name="360日以上",value=typed.Sum(r => r.B360)}
                }
            };
        }).ToList();
        var agingStandard = agingTypes.Select(type =>
        {
            var typed = agingCostRows.Where(r => r.Type == type).ToList();
            return new
            {
                type,
                buckets = new[] {
                    new{name="30日内",value=typed.Sum(r => r.StandardB30 ?? 0d)}, new{name="30-90日",value=typed.Sum(r => r.StandardB3090 ?? 0d)},
                    new{name="90-180日",value=typed.Sum(r => r.StandardB90180 ?? 0d)}, new{name="180-360日",value=typed.Sum(r => r.StandardB180360 ?? 0d)},
                    new{name="360日以上",value=typed.Sum(r => r.StandardB360 ?? 0d)}
                }
            };
        }).ToList();
        var agingCategoryComparison = agingTypes.Select(type =>
        {
            var typed = agingCostRows.Where(r => r.Type == type).ToList();
            var priced = typed.Where(r => r.StandardAmt.HasValue).ToList();
            var sourceAmount = typed.Sum(r => r.Amt);
            var comparableSourceAmount = priced.Sum(r => r.Amt);
            var standardAmountValue = priced.Sum(r => r.StandardAmt ?? 0d);
            var hasComparableRows = priced.Count > 0 || typed.Count == 0;
            return new
            {
                type,
                sourceAmount,
                comparableSourceAmount,
                standardAmount = hasComparableRows ? standardAmountValue : (double?)null,
                difference = hasComparableRows ? standardAmountValue - comparableSourceAmount : (double?)null,
                unpricedSourceAmount = Math.Max(0d, sourceAmount - comparableSourceAmount),
                totalRows = typed.Count,
                matchedRows = priced.Count,
                coverage = typed.Count == 0 ? 1d : (double)priced.Count / typed.Count,
                fullCoverage = typed.Count == priced.Count
            };
        }).ToList();
        var agingComparableRows = agingCostRows.Where(r => r.StandardAmt.HasValue).ToList();
        var agingComparableSourceAmount = agingComparableRows.Sum(r => r.Amt);
        var agingStandardCoveredAmount = agingComparableRows.Sum(r => r.StandardAmt ?? 0d);
        var agingFullCoverage = agingCostRows.All(r => r.StandardAmt.HasValue);
        var producedAgingRows = agingCostRows.Count(r => r.Type is "成品" or "半成品");
        var matchedProducedAgingRows = agingCostRows.Count(r => (r.Type is "成品" or "半成品") && r.CostStatus == "已匹配");
        var standardStaleCovered = agingComparableRows.Sum(r => (r.StandardB180360 ?? 0d) + (r.StandardB360 ?? 0d));
        var agingDetails = agingCostRows.Select(r => new
        {
            code = r.Code,
            name = r.Name,
            wh = r.Wh,
            type = r.Type,
            q30 = r.Q30,
            q3090 = r.Q3090,
            q90180 = r.Q90180,
            q180360 = r.Q180360,
            q360 = r.Q360,
            qty = r.Qty,
            b30 = r.B30,
            b3090 = r.B3090,
            b90180 = r.B90180,
            b180360 = r.B180360,
            b360 = r.B360,
            amt = r.Amt,
            standardB30 = r.StandardB30,
            standardB3090 = r.StandardB3090,
            standardB90180 = r.StandardB90180,
            standardB180360 = r.StandardB180360,
            standardB360 = r.StandardB360,
            standardAmt = r.StandardAmt,
            difference = r.StandardAmt.HasValue ? r.StandardAmt.Value - r.Amt : (double?)null,
            standardCostCode = r.StandardCostCode,
            standardUnitCost = r.StandardUnitCost,
            costStatus = r.CostStatus
        }).ToList();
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
            agingStandard,
            agingCostComparison = new
            {
                sourceTotal = total,
                comparableSourceAmount = agingComparableSourceAmount,
                standardCoveredAmount = agingStandardCoveredAmount,
                standardTotal = agingFullCoverage ? agingStandardCoveredAmount : (double?)null,
                difference = agingStandardCoveredAmount - agingComparableSourceAmount,
                unpricedSourceAmount = Math.Max(0d, total - agingComparableSourceAmount),
                staleSourceAmount = stale,
                staleStandardCoveredAmount = standardStaleCovered,
                staleStandardRatio = agingStandardCoveredAmount == 0 ? 0d : standardStaleCovered / agingStandardCoveredAmount,
                producedCoverage = producedAgingRows == 0 ? 1d : (double)matchedProducedAgingRows / producedAgingRows,
                fullCoverage = agingFullCoverage,
                totalRows = agingCostRows.Count,
                matchedRows = agingComparableRows.Count,
                missingMappingRows = agingCostRows.Count(r => r.CostStatus == "缺少映射"),
                missingCostRows = agingCostRows.Count(r => r.CostStatus == "缺少成本"),
                ambiguousCostRows = agingCostRows.Count(r => r.CostStatus == "成本歧义"),
                unknownTypeRows = agingCostRows.Count(r => r.CostStatus == "库存类别待确认"),
                categories = agingCategoryComparison,
                basis = "原材料及品号主数据确认的其他类别沿用来源金额；成品/半成品按各库龄数量×有效标准单位成本，未匹配记录不按零成本计入"
            },
            agingDetails,
            staleTop = agingDetails.Take(20)
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

app.MapGet("/api/inventory/uncovered-export", async (HttpContext ctx, string? period, string? wh) =>
{
    var requestedPeriod = NormPeriod(period);
    if (requestedPeriod == "none")
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { message = "当前未选择库存期间，无法导出未覆盖明细" }, ctx.RequestAborted);
        return;
    }

    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var availablePeriods = (await db.QueryAsync<string>(new CommandDefinition($@"
        SELECT DISTINCT ym FROM (
            SELECT {YmExpr("日期")} ym FROM fact_raw_material_inventory WHERE ""日期"" IS NOT NULL
            UNION
            SELECT {YmExpr("日期")} ym FROM fact_semi_finished_inventory WHERE ""日期"" IS NOT NULL
            UNION
            SELECT {YmExpr("日期")} ym FROM fact_finished_goods_inventory WHERE ""日期"" IS NOT NULL
        ) t
        WHERE ym ~ '^\d{{4}}-\d{{2}}$'
        ORDER BY ym", cancellationToken: ctx.RequestAborted))).ToList();
    var anchor = ResolveAvailablePeriod(availablePeriods, requestedPeriod);
    if (string.IsNullOrWhiteSpace(anchor))
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(new { message = "没有可导出的库存快照" }, ctx.RequestAborted);
        return;
    }

    var warehouse = NormCompany(wh);
    var warehousePredicate = warehouse == "all"
        ? "TRUE"
        : $@"""仓库名称""='{warehouse.Replace("'", "''")}'";
    var monthStart = DateTime.ParseExact(anchor + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var businessDate = new DateTime(monthStart.Year, monthStart.Month,
        DateTime.DaysInMonth(monthStart.Year, monthStart.Month)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    var fileName = $"inventory_uncovered_{anchor}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);

    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            WITH inventory_rows AS (
                SELECT
                    '半成品'::text category,
                    COALESCE(btrim(""品号""),'') inventory_no,
                    COALESCE(btrim(""品名""),'') inventory_name,
                    COALESCE(btrim(""仓库名称""),'') warehouse_name,
                    COALESCE(""期末库存量"",0)::numeric closing_qty,
                    COALESCE(""期末库存额"",0)::numeric source_amount
                FROM fact_semi_finished_inventory
                WHERE {YmExpr("日期")}='{anchor}' AND {warehousePredicate}
                UNION ALL
                SELECT
                    '成品'::text,
                    COALESCE(btrim(""品号""),''),
                    COALESCE(btrim(""品名""),''),
                    COALESCE(btrim(""仓库名称""),''),
                    COALESCE(""期末库存量"",0)::numeric,
                    COALESCE(""期末库存额"",0)::numeric
                FROM fact_finished_goods_inventory
                WHERE {YmExpr("日期")}='{anchor}' AND {warehousePredicate}
            ),
            effective_mapping AS (
                SELECT DISTINCT ON (x.""库存类别"",x.""库存品号"")
                       x.""库存类别"" category,
                       x.""库存品号"" inventory_no,
                       x.""标准成本编码"" cost_code,
                       x.""生效日期"" effective_from,
                       x.""失效日期"" effective_to,
                       x.""状态"" mapping_status,
                       x.""备注"" mapping_note
                FROM dim_inventory_cost_mapping x
                WHERE x.""库存类别"" IN ('成品','半成品')
                  AND x.""状态""='启用'
                  AND x.""生效日期""<=DATE '{businessDate}'
                  AND (x.""失效日期"" IS NULL OR DATE '{businessDate}'<x.""失效日期"")
                ORDER BY x.""库存类别"",x.""库存品号"",x.""生效日期"" DESC
            ),
            effective_finished_cost AS (
                SELECT DISTINCT ON (c.""SKU2"")
                       c.""SKU2"" cost_code,
                       c.""单位成本""::numeric unit_cost
                FROM fact_standard_cost c
                WHERE c.""状态""='启用'
                  AND c.""生效日期""<=DATE '{businessDate}'
                  AND (c.""失效日期"" IS NULL OR DATE '{businessDate}'<c.""失效日期"")
                ORDER BY c.""SKU2"",c.""生效日期"" DESC
            ),
            eligible_semi_cost AS (
                SELECT
                    btrim(c.""元件品号"") cost_code,
                    c.""合计"",
                    c.""生效日期"",
                    MAX(c.""生效日期"") OVER (
                        PARTITION BY btrim(c.""元件品号"")) latest_effective_date
                FROM fact_semi_finished_cost c
                WHERE COALESCE(btrim(c.""元件品号""),'')<>''
                  AND c.""生效日期""<=DATE '{businessDate}'
                  AND (c.""失效日期"" IS NULL OR DATE '{businessDate}'<c.""失效日期"")
            ),
            effective_semi_cost AS (
                SELECT
                    cost_code,
                    CASE WHEN COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)<=1
                         THEN MAX(""合计"")::numeric ELSE NULL END unit_cost,
                    COUNT(DISTINCT round(""合计""::numeric,6)) FILTER (WHERE ""合计"" IS NOT NULL)>1 ambiguous,
                    array_to_string(
                        array_agg(DISTINCT round(""合计""::numeric,6) ORDER BY round(""合计""::numeric,6))
                            FILTER (WHERE ""合计"" IS NOT NULL),
                        ' / ') candidate_costs
                FROM eligible_semi_cost
                WHERE ""生效日期""=latest_effective_date
                GROUP BY cost_code
            ),
            classified AS (
                SELECT
                    i.*,
                    m.cost_code,
                    m.effective_from,
                    m.effective_to,
                    m.mapping_status,
                    m.mapping_note,
                    CASE WHEN i.category='成品' THEN fc.unit_cost ELSE sc.unit_cost END unit_cost,
                    CASE WHEN i.category='半成品' THEN COALESCE(sc.ambiguous,false) ELSE false END ambiguous,
                    CASE WHEN i.category='半成品' THEN sc.candidate_costs ELSE NULL END candidate_costs,
                    CASE WHEN m.cost_code IS NULL THEN '缺少映射'
                         WHEN i.category='半成品' AND COALESCE(sc.ambiguous,false) THEN '成本歧义'
                         WHEN CASE WHEN i.category='成品' THEN fc.unit_cost ELSE sc.unit_cost END IS NULL THEN '缺少成本'
                         ELSE '已匹配' END uncovered_reason
                FROM inventory_rows i
                LEFT JOIN effective_mapping m
                  ON m.category=i.category AND m.inventory_no=i.inventory_no
                LEFT JOIN effective_finished_cost fc
                  ON i.category='成品' AND fc.cost_code=m.cost_code
                LEFT JOIN effective_semi_cost sc
                  ON i.category='半成品' AND sc.cost_code=m.cost_code
            )
            SELECT
                '{anchor}' AS ""快照期间"",
                warehouse_name AS ""仓库名称"",
                closing_qty AS ""期末库存数量"",
                source_amount AS ""当前来源金额"",
                uncovered_reason AS ""未覆盖原因"",
                CASE WHEN uncovered_reason='缺少映射' THEN 'dim_inventory_cost_mapping'
                     WHEN category='成品' THEN 'fact_standard_cost'
                     ELSE 'fact_semi_finished_cost' END AS ""待维护数据表"",
                CASE WHEN uncovered_reason='缺少映射'
                         THEN '填写标准成本编码后导入库存标准成本映射；成品对应 fact_standard_cost.SKU2，半成品对应 fact_semi_finished_cost.元件品号'
                     WHEN uncovered_reason='成本歧义'
                         THEN '同一半成品元件品号存在多个不同合计成本，请核对并统一 fact_semi_finished_cost'
                     WHEN category='成品'
                         THEN '请在 fact_standard_cost 补充该 SKU2 在快照日期有效的启用标准成本'
                     ELSE '请在 fact_semi_finished_cost 补充该元件品号的合计成本' END AS ""建议处理"",
                category AS ""库存类别"",
                inventory_no AS ""库存品号"",
                inventory_name AS ""库存品名"",
                cost_code AS ""标准成本编码"",
                candidate_costs AS ""候选标准单位成本"",
                COALESCE(effective_from,DATE '{anchor}-01') AS ""生效日期"",
                effective_to AS ""失效日期"",
                COALESCE(mapping_status,'启用') AS ""状态"",
                COALESCE(mapping_note,'未覆盖明细导出建议，请核实标准成本编码后维护') AS ""备注""
            FROM classified
            WHERE uncovered_reason<>'已匹配'
            ORDER BY uncovered_reason,category,inventory_no,warehouse_name
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
});

async Task<CvpResult> ComputeCvp(NpgsqlConnection db, string? requestedPeriod, string? requestedCompany)
{
    var period = NormPeriod(requestedPeriod);
    var company = NormCompany(requestedCompany);
    var sw = Where(period, "订单时间"); var ew = Where(period, "月份");
    var sc = CompanyAnd(company); var ec = CompanyAnd(company);
    var expenseWhere = ew.Replace("\"月份\"", "e.\"月份\"") + ec.Replace("\"公司\"", "e.\"公司\"");
    var s = await db.QuerySingleAsync($@"SELECT COALESCE(SUM(""有效销售收入""),0)::float8 rev,
        COALESCE(SUM(""利润直接成本""),0)::float8 var, COALESCE(SUM(""数量""),0)::bigint qty
        FROM vw_sales_profit_base WHERE {sw}{sc}");
    var salesQuality = await db.QuerySingleAsync<SalesMetricQuality>(SalesMetricQualitySql(sw + sc));
    double rev = s.rev, salesVar = s.var; long qty = s.qty;
    var fixedCost = await db.QuerySingleAsync<double>($@"
        SELECT
            COALESCE(SUM(CASE WHEN ds.""费用类别"" IN ('固定成本','固定费用','变动成本','变动费用') THEN e.""金额"" ELSE 0 END),0)::float8
        FROM fact_expense e
        LEFT JOIN dim_expense_structure ds
          ON e.""一级科目"" = ds.""一级科目"" AND e.""二级科目"" = ds.""二级科目""
        WHERE {expenseWhere}");
    double varc = salesVar;
    double contrib = rev - varc, cmR = rev == 0 ? 0 : contrib / rev;
    double? beRev = cmR > 0 && fixedCost >= 0 ? fixedCost / cmR : null;
    double price = qty == 0 ? 0 : rev / qty, uVar = qty == 0 ? 0 : varc / qty, uCm = price - uVar;
    double? beQty = uCm > 0 && fixedCost >= 0 ? fixedCost / uCm : null;
    double? safetyMargin = rev > 0 && beRev.HasValue ? (rev - beRev.Value) / rev : null;
    double op = contrib - fixedCost;
    var skus = (await db.QueryAsync<SkuRow>($@"SELECT ""SKU2"" Sku2, SUM(""数量"")::bigint Qty,
        COALESCE(SUM(""有效销售收入""),0)::float8 Rev, COALESCE(SUM(""利润直接成本""),0)::float8 Var
        FROM vw_sales_profit_base WHERE {sw}{sc} GROUP BY ""SKU2"" ORDER BY Rev DESC"))
        .Select(r => new CvpSkuMetric(r.Sku2, r.Qty, r.Rev, r.Var, r.Rev - r.Var,
            r.Rev == 0 ? 0 : (r.Rev - r.Var) / r.Rev)).ToList();
    return new CvpResult(
        period, company, rev, varc, salesVar, fixedCost, qty, contrib, cmR,
        beRev, beQty, safetyMargin, price, uVar, uCm,
        op == 0 ? 0 : contrib / op, op, skus,
        "变动成本=销售四项成本（直接材料+委外加工+机加人工+包装人工），仅取销售成本快照；边际贡献率=(销售收入-变动成本)/销售收入；固定成本按 dim_expense_structure 归集固定成本、固定费用及原变动费用池（变动成本、变动费用），费用只计入一次；边际贡献率或单位边际贡献不大于0时不存在可达到的保本点",
        ["vw_sales_profit_base", "fact_expense", "dim_expense_structure"], SalesMetricQualityPayload(salesQuality));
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

static string SalesCategoryTrendSql(string salesFilter)
{
    var month = YmExpr("订单时间").Replace("\"订单时间\"", "s.\"订单时间\"");
    return $@"
        WITH category_by_sku2 AS (
            SELECT ""SKU2"",
                CASE WHEN COUNT(DISTINCT NULLIF(btrim(""品类""),''))>1 THEN '品类冲突'
                     ELSE MAX(NULLIF(btrim(""品类""),'')) END AS category
            FROM dim_product
            WHERE NULLIF(btrim(""SKU2""),'') IS NOT NULL
            GROUP BY ""SKU2""
        ), classified AS (
            SELECT {month} AS ym,
                COALESCE(CASE WHEN p.""SKU"" IS NOT NULL THEN NULLIF(btrim(p.""品类""),'')
                              ELSE c.category END,'未分类') AS category,
                s.""有效销售收入"" AS revenue,
                s.""有效销售收入"" - s.""利润直接成本"" AS profit,
                s.""数量"" AS qty
            FROM vw_sales_profit_base s
            LEFT JOIN dim_product p ON p.""SKU""=s.""SKU""
            LEFT JOIN category_by_sku2 c ON c.""SKU2""=s.""SKU2""
            WHERE {salesFilter}
        )
        SELECT category AS ""Category"",ym AS ""Ym"",
            SUM(revenue)::float8 AS ""Revenue"",
            SUM(profit)::float8 AS ""Profit"",
            COUNT(*) FILTER (WHERE profit IS NULL)::bigint AS ""IncompleteProfitRows"",
            COALESCE(SUM(qty),0)::float8 AS ""Qty"",
            COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue"",
            COUNT(*)::bigint AS ""RowCount"",
            COUNT(*) FILTER (WHERE revenue IS NULL)::bigint AS ""UnpricedRows""
        FROM classified
        WHERE ym ~ '^[0-9]{{4}}-(0[1-9]|1[0-2])$'
        GROUP BY category,ym
        ORDER BY ym,category";
}

// ============ 销售分析 ============
// 标准售价只认销售日期有效的 dim_product_price 匹配结果；销售明细原单价兜底不参与标准售价差额。
app.MapGet("/api/sales-analysis", async (string? period, string? company) =>
{
    try
    {
        period = NormPeriod(period);
        var company2 = NormCompany(company);
        var salesFilter = Where(period, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
            + CompanyAnd(company2).Replace("\"公司\"", "s.\"公司\"");
        var priceCte = SkuPriceImpactCte(salesFilter);

        using var db = Db();
        var sql = $@"
            {priceCte}
            SELECT
                COALESCE(SUM(revenue),0)::float8 AS ""Revenue"",
                COALESCE(SUM(qty),0)::float8 AS ""Qty"",
                COUNT(*)::bigint AS ""RowCount"",
                COUNT(DISTINCT sku)::int AS ""SkuCount"",
                COUNT(*) FILTER (WHERE baseline_source='成品销售价格历史')::bigint AS ""MatchedRows"",
                COUNT(*) FILTER (
                    WHERE baseline_source='成品销售价格历史'
                      AND ABS(revenue-current_price*qty)>0.000001)::bigint AS ""VarianceRows"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue ELSE 0 END),0)::float8 AS ""ComparableRevenue"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN current_price*qty ELSE 0 END),0)::float8 AS ""StandardAmount"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue-current_price*qty ELSE 0 END),0)::float8 AS ""VarianceAmount"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' AND revenue-current_price*qty>0
                                  THEN revenue-current_price*qty ELSE 0 END),0)::float8 AS ""PremiumAmount"",
                COALESCE(-SUM(CASE WHEN baseline_source='成品销售价格历史' AND revenue-current_price*qty<0
                                   THEN revenue-current_price*qty ELSE 0 END),0)::float8 AS ""DiscountAmount"",
                COALESCE(SUM(CASE WHEN baseline_source<>'成品销售价格历史' THEN revenue ELSE 0 END),0)::float8 AS ""UnmatchedRevenue"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN ABS(revenue) ELSE 0 END),0)::float8 AS ""MatchedAbsoluteRevenue"",
                COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue""
            FROM sales_priced;

            {priceCte}
            SELECT
                ym AS ""Ym"",
                COALESCE(SUM(revenue),0)::float8 AS ""Revenue"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue ELSE 0 END),0)::float8 AS ""ComparableRevenue"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN current_price*qty ELSE 0 END),0)::float8 AS ""StandardAmount"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue-current_price*qty ELSE 0 END),0)::float8 AS ""VarianceAmount"",
                COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN ABS(revenue) ELSE 0 END),0)::float8 AS ""MatchedAbsoluteRevenue"",
                COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue""
            FROM sales_priced
            WHERE ym ~ '^\d{{4}}-\d{{2}}$'
            GROUP BY ym
            ORDER BY ym;

            {priceCte},
            product AS (
                SELECT
                    ""SKU2"",
                    MAX(NULLIF(NULLIF(btrim(""中文名""),''),'#REF!')) AS product_name,
                    MAX(NULLIF(NULLIF(btrim(""产品类别""),''),'#REF!')) AS product_category,
                    CASE WHEN COUNT(DISTINCT NULLIF(btrim(""品类""),''))>1 THEN '品类冲突'
                         ELSE MAX(NULLIF(btrim(""品类""),'')) END AS finished_category
                FROM dim_product
                GROUP BY ""SKU2""
            ), classified_sales AS (
                SELECT s.*,
                    COALESCE(CASE WHEN d.""SKU"" IS NOT NULL THEN NULLIF(btrim(d.""品类""),'')
                                  ELSE p.finished_category END,'未分类') AS finished_category
                FROM sales_priced s
                LEFT JOIN dim_product d ON d.""SKU""=s.sales_sku
                LEFT JOIN product p ON p.""SKU2""=s.sales_sku2
            ), sku_sales AS (
                SELECT
                    sku,
                    CASE WHEN COUNT(DISTINCT finished_category)>1 THEN '品类冲突'
                         ELSE MAX(finished_category) END AS finished_category,
                    COALESCE(SUM(qty),0)::float8 AS qty,
                    COALESCE(SUM(revenue),0)::float8 AS revenue,
                    COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN qty ELSE 0 END),0)::float8 AS matched_qty,
                    COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue ELSE 0 END),0)::float8 AS comparable_revenue,
                    COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN current_price*qty ELSE 0 END),0)::float8 AS standard_amount,
                    COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN revenue-current_price*qty ELSE 0 END),0)::float8 AS variance_amount,
                    COALESCE(SUM(CASE WHEN baseline_source='成品销售价格历史' THEN ABS(revenue) ELSE 0 END),0)::float8 AS matched_absolute_revenue,
                    COALESCE(SUM(ABS(revenue)),0)::float8 AS absolute_revenue,
                    COUNT(*) FILTER (WHERE baseline_source='成品销售价格历史')::bigint AS matched_rows,
                    COUNT(*)::bigint AS row_count
                FROM classified_sales
                GROUP BY sku
            )
            SELECT
                a.sku AS ""Sku"",
                COALESCE(p.product_name,a.sku) AS ""Name"",
                COALESCE(p.product_category,'未分类') AS ""Category"",
                a.finished_category AS ""FinishedCategory"",
                a.qty AS ""Qty"",
                a.revenue AS ""Revenue"",
                a.matched_qty AS ""MatchedQty"",
                a.comparable_revenue AS ""ComparableRevenue"",
                a.standard_amount AS ""StandardAmount"",
                a.variance_amount AS ""VarianceAmount"",
                CASE WHEN ABS(a.matched_qty)>0.000001 THEN a.comparable_revenue/a.matched_qty END::float8 AS ""ActualUnitPrice"",
                CASE WHEN ABS(a.matched_qty)>0.000001 THEN a.standard_amount/a.matched_qty END::float8 AS ""StandardUnitPrice"",
                CASE WHEN ABS(a.standard_amount)>0.000001 THEN a.variance_amount/ABS(a.standard_amount) END::float8 AS ""VarianceRate"",
                a.matched_absolute_revenue AS ""MatchedAbsoluteRevenue"",
                a.absolute_revenue AS ""AbsoluteRevenue"",
                a.matched_rows AS ""MatchedRows"",
                a.row_count AS ""RowCount""
            FROM sku_sales a
            LEFT JOIN product p ON p.""SKU2""=a.sku
            ORDER BY ABS(a.variance_amount) DESC, ABS(a.revenue) DESC;

            {priceCte}
            SELECT
                revenue_source AS ""Source"",
                COUNT(*)::bigint AS ""RowCount"",
                COALESCE(SUM(revenue),0)::float8 AS ""Revenue"",
                COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue""
            FROM sales_priced
            GROUP BY revenue_source
            ORDER BY ABS(COALESCE(SUM(revenue),0)) DESC;

            {SalesCategoryTrendSql(salesFilter)}";

        using var grid = await db.QueryMultipleAsync(sql);
        var summary = await grid.ReadSingleAsync<SalesAnalysisSummary>();
        var trend = (await grid.ReadAsync<SalesAnalysisTrend>()).ToList();
        var rows = (await grid.ReadAsync<SalesAnalysisRow>()).ToList();
        var revenueSources = (await grid.ReadAsync<SalesAnalysisRevenueSource>()).ToList();
        var categoryTrend = (await grid.ReadAsync<SalesCategoryTrend>()).ToList();

        return Results.Ok(new
        {
            period,
            company = company2,
            calculation = "销售收入取 vw_sales_profit_base.有效销售收入；标准售价只取销售日期落在有效期内、且按公司及 SKU/SKU2 匹配到 dim_product_price 的未税单价。可比销售金额仅包含已匹配标准价的销售行；标准售价金额=匹配标准单价×销量；标准售价差额=可比销售金额-标准售价金额，正数为溢价，负数为折让。退货按销售明细的带符号数量和金额参与计算。",
            dataSources = new[]
            {
                "vw_sales_profit_base.有效销售收入/有效收入来源/订单时间/公司/SKU/SKU2/数量",
                "dim_product_price.SKU/SKU2/公司/未税单价/生效日期/失效日期/价格版本",
                "dim_product.SKU/SKU2/中文名/产品类别/品类"
            },
            summary = new
            {
                revenue = summary.Revenue,
                qty = summary.Qty,
                rowCount = summary.RowCount,
                skuCount = summary.SkuCount,
                matchedRows = summary.MatchedRows,
                unmatchedRows = summary.RowCount - summary.MatchedRows,
                varianceRows = summary.VarianceRows,
                comparableRevenue = summary.ComparableRevenue,
                standardAmount = summary.StandardAmount,
                varianceAmount = summary.VarianceAmount,
                premiumAmount = summary.PremiumAmount,
                discountAmount = summary.DiscountAmount,
                unmatchedRevenue = summary.UnmatchedRevenue,
                baselineCoverage = summary.AbsoluteRevenue == 0 ? 0 : summary.MatchedAbsoluteRevenue / summary.AbsoluteRevenue
            },
            trend = trend.Select(x => new
            {
                ym = x.Ym,
                revenue = x.Revenue,
                comparableRevenue = x.ComparableRevenue,
                standardAmount = x.StandardAmount,
                varianceAmount = x.VarianceAmount,
                baselineCoverage = x.AbsoluteRevenue == 0 ? 0 : x.MatchedAbsoluteRevenue / x.AbsoluteRevenue
            }).ToList(),
            rows = rows.Select(x => new
            {
                sku = x.Sku,
                name = x.Name,
                category = x.Category,
                finishedCategory = x.FinishedCategory,
                qty = x.Qty,
                revenue = x.Revenue,
                matchedQty = x.MatchedQty,
                comparableRevenue = x.ComparableRevenue,
                standardAmount = x.StandardAmount,
                varianceAmount = x.VarianceAmount,
                actualUnitPrice = x.ActualUnitPrice,
                standardUnitPrice = x.StandardUnitPrice,
                varianceRate = x.VarianceRate,
                matchedRows = x.MatchedRows,
                rowCount = x.RowCount,
                baselineCoverage = x.AbsoluteRevenue == 0 ? 0 : x.MatchedAbsoluteRevenue / x.AbsoluteRevenue
            }).ToList(),
            categoryTrend = categoryTrend.Select(x => new
            {
                category = x.Category,
                ym = x.Ym,
                profit = x.Profit,
                incompleteProfitRows = x.IncompleteProfitRows,
                revenue = x.Revenue,
                qty = x.Qty,
                absoluteRevenue = x.AbsoluteRevenue,
                rowCount = x.RowCount,
                unpricedRows = x.UnpricedRows
            }).ToList(),
            revenueSources = revenueSources.Select(x => new
            {
                source = x.Source,
                rowCount = x.RowCount,
                revenue = x.Revenue,
                absoluteRevenue = x.AbsoluteRevenue
            }).ToList()
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

app.MapGet("/api/sales-analysis/variance-export", async (HttpContext ctx, string? period, string? company) =>
{
    period = NormPeriod(period);
    var company2 = NormCompany(company);
    var salesFilter = Where(period, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
        + CompanyAnd(company2).Replace("\"公司\"", "s.\"公司\"");

    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var fileName = $"sales_standard_price_variance_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);

    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            {SkuPriceImpactCte(salesFilter)}
            SELECT
                order_time AS ""订单时间"",
                sale_date AS ""销售日期"",
                company AS ""公司"",
                sales_sku AS ""SKU"",
                sales_sku2 AS ""SKU2"",
                qty AS ""销量"",
                revenue_source AS ""销售明细收入来源"",
                revenue AS ""销售明细金额"",
                current_price AS ""匹配标准单价"",
                current_price*qty AS ""标准售价金额"",
                revenue-current_price*qty AS ""标准售价差额"",
                CASE WHEN ABS(current_price*qty)>0.000001
                     THEN (revenue-current_price*qty)/ABS(current_price*qty) END AS ""差额率"",
                CASE WHEN revenue-current_price*qty>0 THEN '溢价'
                     WHEN revenue-current_price*qty<0 THEN '折让'
                     ELSE '一致' END AS ""差额方向"",
                current_effective_from AS ""标准价生效日期"",
                current_price_version AS ""价格版本"",
                baseline_source AS ""匹配来源""
            FROM sales_priced
            WHERE baseline_source='成品销售价格历史'
              AND ABS(revenue-current_price*qty)>0.000001
            ORDER BY ABS(revenue-current_price*qty) DESC, sale_date, sales_sku, sales_sku2
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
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
        var salesQuality = await db.QuerySingleAsync<SalesMetricQuality>(SalesMetricQualitySql(sw + sc));

        var productMatch = await db.QuerySingleAsync<SkuProductMatchSummary>($@"
            SELECT
                COUNT(*)::bigint AS RowCount,
                COUNT(DISTINCT s.""SKU2"")::int AS SkuCount
            FROM fact_sales s
            WHERE {sw.Replace("\"订单时间\"", "s.\"订单时间\"")}{sc.Replace("\"公司\"", "s.\"公司\"")}
              AND COALESCE(TRIM(s.""SKU2""),'')<>''
              AND NOT EXISTS (
                  SELECT 1
                  FROM dim_product p
                  WHERE p.""SKU2""=s.""SKU2"")");

        var priceSalesWhere = sw.Replace("\"订单时间\"", "s.\"订单时间\"")
            + sc.Replace("\"公司\"", "s.\"公司\"");
        var priceImpactCte = SkuPriceImpactCte(priceSalesWhere);
        var priceImpactSql = $@"
            {priceImpactCte}
            SELECT
                sku AS ""Sku"",
                COALESCE(SUM(ABS(qty)),0)::float8 AS ""WeightedQty"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN ABS(qty)*current_price ELSE 0 END),0)::float8 AS ""CurrentPriceAmount"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN ABS(qty)*previous_price ELSE 0 END),0)::float8 AS ""PreviousPriceAmount"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN (current_price-previous_price)*qty ELSE 0 END),0)::float8 AS ""PriceChangeImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN current_price*qty-revenue ELSE 0 END),0)::float8 AS ""DiscountImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN revenue-previous_price*qty ELSE 0 END),0)::float8 AS ""NetPriceImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN revenue ELSE 0 END),0)::float8 AS ""SalesDetailRevenue"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN current_price*qty ELSE 0 END),0)::float8 AS ""CurrentBaselineRevenue"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN previous_price*qty ELSE 0 END),0)::float8 AS ""PreviousBaselineRevenue"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN ABS(revenue) ELSE 0 END),0)::float8 AS ""MatchedRevenue"",
                COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue"",
                COUNT(*) FILTER (WHERE current_price IS NOT NULL)::bigint AS ""MatchedRows"",
                COUNT(*)::bigint AS ""RowCount"",
                COUNT(*) FILTER (WHERE baseline_source='成品销售价格历史')::bigint AS ""PriceHistoryBaselineRows"",
                COUNT(*) FILTER (WHERE baseline_source='销售明细原单价兜底')::bigint AS ""OriginalPriceFallbackRows"",
                COUNT(DISTINCT current_price_version)::int AS ""PriceVersionCount""
            FROM sales_priced
            GROUP BY sku
            ORDER BY ABS(COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN revenue-previous_price*qty ELSE 0 END),0)) DESC;

            {priceImpactCte}
            SELECT
                ym AS ""Ym"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN (current_price-previous_price)*qty ELSE 0 END),0)::float8 AS ""PriceChangeImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN current_price*qty-revenue ELSE 0 END),0)::float8 AS ""DiscountImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN revenue-previous_price*qty ELSE 0 END),0)::float8 AS ""NetPriceImpact"",
                COALESCE(SUM(CASE WHEN current_price IS NOT NULL THEN ABS(revenue) ELSE 0 END),0)::float8 AS ""MatchedRevenue"",
                COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue""
            FROM sales_priced
            WHERE ym ~ '^\d{{4}}-\d{{2}}$'
            GROUP BY ym
            ORDER BY ym;

            {priceImpactCte}
            SELECT revenue_source AS ""Source"",
                   COUNT(*)::bigint AS ""RowCount"",
                   COALESCE(SUM(revenue),0)::float8 AS ""Revenue"",
                   COALESCE(SUM(ABS(revenue)),0)::float8 AS ""AbsoluteRevenue""
            FROM sales_priced
            GROUP BY revenue_source
            ORDER BY ABS(COALESCE(SUM(revenue),0)) DESC";
        using var priceGrid = await db.QueryMultipleAsync(priceImpactSql);
        var priceImpactRows = (await priceGrid.ReadAsync<SkuPriceImpactBase>()).ToList();
        var priceImpactTrend = (await priceGrid.ReadAsync<SkuPriceImpactTrend>()).ToList();
        var priceRevenueSources = (await priceGrid.ReadAsync<PriceImpactRevenueSource>()).ToList();
        var priceImpactBySku = priceImpactRows.ToDictionary(x => x.Sku, StringComparer.OrdinalIgnoreCase);

        var baseRows = (await db.QueryAsync<SkuProfitBase>($@"
            WITH product AS (
                SELECT
                    ""SKU2"",
                    MAX(NULLIF(NULLIF(TRIM(""中文名""),''),'#REF!')) AS product_name,
                    MAX(NULLIF(NULLIF(TRIM(""产品类别""),''),'#REF!')) AS product_category
                FROM dim_product
                GROUP BY ""SKU2""
            ), sales AS (
                SELECT
                    COALESCE(NULLIF(""SKU2"",''), NULLIF(""SKU"",''), '未编码') AS sku,
                    MAX(NULLIF(NULLIF(TRIM(""产品类别""),''),'#REF!')) AS category,
                    SUM(COALESCE(""数量"",0))::float8 AS qty,
                    SUM(COALESCE(""有效销售收入"",0))::float8 AS revenue,
                    SUM(COALESCE(""原单价"",0) * COALESCE(""数量"",0))::float8 AS original_revenue,
                    SUM(COALESCE(""利润直接材料"",0))::float8 AS material,
                    SUM(COALESCE(""利润委外加工"",0))::float8 AS outsourcing,
                    SUM(COALESCE(""利润机加人工"",0))::float8 AS machining,
                    SUM(COALESCE(""利润包装人工"",0))::float8 AS packaging,
                    MIN(COALESCE(""有效销售单价"",0))::float8 AS min_price,
                    MAX(COALESCE(""有效销售单价"",0))::float8 AS max_price,
                    (SUM(CASE WHEN std.standard_unit_cost IS NOT NULL THEN ABS(COALESCE(""数量"",0))*std.standard_unit_cost ELSE 0 END)
                        / NULLIF(SUM(CASE WHEN std.standard_unit_cost IS NOT NULL THEN ABS(COALESCE(""数量"",0)) ELSE 0 END),0))::float8 AS standard_unit_cost,
                    COUNT(*)::bigint AS row_count,
                    COUNT(DISTINCT {YmExpr("订单时间")})::int AS active_months
                FROM vw_sales_profit_base fs
                LEFT JOIN LATERAL (
                    SELECT (COALESCE(c.""直接材料"",0)+COALESCE(c.""委外加工"",0)+COALESCE(c.""机加人工"",0)+COALESCE(c.""包装人工"",0)) AS standard_unit_cost
                    FROM fact_standard_cost c
                    WHERE c.""SKU2""=fs.""SKU2""
                      AND COALESCE(c.""状态"",'启用')='启用'
                      AND c.""生效日期""<={SalesOrderDateSql("fs")}
                      AND (c.""失效日期"" IS NULL OR {SalesOrderDateSql("fs")}<c.""失效日期"")
                    ORDER BY c.""生效日期"" DESC LIMIT 1
                ) std ON true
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
                s.standard_unit_cost AS StandardUnitCost,
                s.row_count AS RowCount,
                s.active_months AS ActiveMonths
            FROM sales s
            LEFT JOIN product p ON p.""SKU2"" = s.sku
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
            priceImpactBySku.TryGetValue(x.Sku, out var priceImpact);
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
                currentReferencePrice = priceImpact == null || priceImpact.WeightedQty == 0 ? (double?)null : priceImpact.CurrentPriceAmount / priceImpact.WeightedQty,
                previousReferencePrice = priceImpact == null || priceImpact.WeightedQty == 0 ? (double?)null : priceImpact.PreviousPriceAmount / priceImpact.WeightedQty,
                priceMatchedQty = priceImpact?.WeightedQty ?? 0,
                salesDetailRevenue = priceImpact?.SalesDetailRevenue ?? 0,
                currentBaselineRevenue = priceImpact?.CurrentBaselineRevenue ?? 0,
                previousBaselineRevenue = priceImpact?.PreviousBaselineRevenue ?? 0,
                priceChangeImpact = priceImpact?.PriceChangeImpact ?? 0,
                discountRevenueImpact = -(priceImpact?.DiscountImpact ?? 0),
                netPriceImpact = priceImpact?.NetPriceImpact ?? 0,
                priceBaselineCoverage = priceImpact == null || priceImpact.AbsoluteRevenue == 0 ? 0 : priceImpact.MatchedRevenue / priceImpact.AbsoluteRevenue,
                priceVersionCount = priceImpact?.PriceVersionCount ?? 0,
                priceHistoryBaselineRows = priceImpact?.PriceHistoryBaselineRows ?? 0,
                originalPriceFallbackRows = priceImpact?.OriginalPriceFallbackRows ?? 0,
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
                SUM(COALESCE(""有效销售收入"",0))::float8 AS Revenue,
                SUM(COALESCE(""数量"",0))::float8 AS Qty,
                SUM(COALESCE(""利润直接成本"",0))::float8 AS DirectCost,
                COUNT(DISTINCT COALESCE(NULLIF(""SKU2"",''), NULLIF(""SKU"",'')))::int AS SkuCount
            FROM vw_sales_profit_base
            WHERE {sw}{sc}
            GROUP BY {YmExpr("订单时间")}
            HAVING {YmExpr("订单时间")} ~ '^\d{{4}}-\d{{2}}$'
            ORDER BY Ym")).ToDictionary(x => x.Ym, StringComparer.OrdinalIgnoreCase);
        var monthlyExpenses = (await db.QueryAsync<SkuProfitMonthlyExpense>($@"
            SELECT
                {YmExpr("月份")} AS Ym,
                COALESCE(SUM(CASE WHEN ""一级科目""='制造费用' THEN ""金额"" ELSE 0 END),0)::float8 AS Manufacturing,
                COALESCE(SUM(CASE WHEN ""一级科目"" IN ('营业税金及附加','管理费用','销售费用','财务费用') THEN ""金额"" ELSE 0 END),0)::float8 AS PeriodExpense
            FROM fact_expense
            WHERE {ew}{ec}
            GROUP BY {YmExpr("月份")}")).ToDictionary(x => x.Ym, StringComparer.OrdinalIgnoreCase);
        var trend = monthlySales.Keys
        .Union(monthlyExpenses.Keys, StringComparer.OrdinalIgnoreCase)
        .OrderBy(ym => ym, StringComparer.OrdinalIgnoreCase)
        .Select(ym =>
        {
            monthlySales.TryGetValue(ym, out var x);
            monthlyExpenses.TryGetValue(ym, out var e);
            x ??= new SkuProfitMonthlyBase(ym, 0, 0, 0, 0);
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
        var unallocatedManufacturing = expense.Manufacturing - allocatedManufacturingTotal;
        var unallocatedPeriodExpense = expense.PeriodExpense - allocatedPeriodExpenseTotal;
        var totalDirectContribution = totalRevenue - totalDirectCost;
        var allocatedGrossProfit = rows.Sum(x => x.grossProfit);
        var allocatedOperatingProfit = rows.Sum(x => x.operatingProfit);
        var totalGrossProfit = allocatedGrossProfit - unallocatedManufacturing;
        var totalOperatingProfit = allocatedOperatingProfit - unallocatedManufacturing - unallocatedPeriodExpense;
        var positiveProfit = rows.Where(x => x.operatingProfit > 0).Sum(x => x.operatingProfit);
        var top10Positive = rows.Where(x => x.operatingProfit > 0).Take(10).Sum(x => x.operatingProfit);
        var totalPriceChangeImpact = priceImpactRows.Sum(x => x.PriceChangeImpact);
        var totalDiscountImpact = priceImpactRows.Sum(x => x.DiscountImpact);
        var totalNetPriceImpact = priceImpactRows.Sum(x => x.NetPriceImpact);
        var totalSalesDetailRevenue = priceImpactRows.Sum(x => x.SalesDetailRevenue);
        var totalCurrentBaselineRevenue = priceImpactRows.Sum(x => x.CurrentBaselineRevenue);
        var totalPreviousBaselineRevenue = priceImpactRows.Sum(x => x.PreviousBaselineRevenue);
        var totalPriceMatchedRevenue = priceImpactRows.Sum(x => x.MatchedRevenue);
        var totalPriceAbsoluteRevenue = priceImpactRows.Sum(x => x.AbsoluteRevenue);
        return Results.Ok(new
        {
            period,
            company = company2,
            allocation = new
            {
                manufacturing = "制造费用按SKU直接成本占比分摊",
                periodExpense = "营业税金及附加、管理费用、销售费用、财务费用按SKU收入占比分摊",
                unallocated = "没有可分摊销售或分摊基数为零时，费用仍计入汇总经营利润，并单独列为未分摊费用"
            },
            salesQuality = SalesMetricQualityPayload(salesQuality),
            productMatch = new
            {
                unmatchedRowCount = productMatch.RowCount,
                unmatchedSkuCount = productMatch.SkuCount
            },
            priceImpact = new
            {
                calculation = "销售明细收入统一取 vw_sales_profit_base.有效销售收入，并按有效收入来源区分收入快照、成交单价补算和价格表补算：优先保留收入快照，快照为空时依次按成交单价、销售日期有效价格补算；本期基准收入=销售日期有效的本期基准价×销量；调价影响=本期基准收入-上一版基准收入；折扣/溢价影响=销售明细收入-本期基准收入；净价格影响=销售明细收入-上一版基准收入。价格历史未匹配时才用销售明细原单价兜底；首版价格没有上一版时按本期基准处理。",
                dataSources = new[] { "vw_sales_profit_base.有效销售收入/有效收入来源/订单时间/SKU/SKU2/原单价/数量", "dim_product_price.SKU/公司/未税单价/生效日期/失效日期/价格版本" },
                revenueSources = priceRevenueSources.Select(x => new
                {
                    source = x.Source,
                    rowCount = x.RowCount,
                    revenue = x.Revenue,
                    absoluteRevenue = x.AbsoluteRevenue
                }).ToList(),
                summary = new
                {
                    salesDetailRevenue = totalSalesDetailRevenue,
                    currentBaselineRevenue = totalCurrentBaselineRevenue,
                    previousBaselineRevenue = totalPreviousBaselineRevenue,
                    unmatchedSalesDetailRevenue = totalRevenue - totalSalesDetailRevenue,
                    priceChangeImpact = totalPriceChangeImpact,
                    discountImpact = totalDiscountImpact,
                    discountRevenueImpact = -totalDiscountImpact,
                    netPriceImpact = totalNetPriceImpact,
                    matchedRevenue = totalPriceMatchedRevenue,
                    absoluteRevenue = totalPriceAbsoluteRevenue,
                    baselineCoverage = totalPriceAbsoluteRevenue == 0 ? 0 : totalPriceMatchedRevenue / totalPriceAbsoluteRevenue,
                    matchedRows = priceImpactRows.Sum(x => x.MatchedRows),
                    rowCount = priceImpactRows.Sum(x => x.RowCount),
                    priceHistoryBaselineRows = priceImpactRows.Sum(x => x.PriceHistoryBaselineRows),
                    originalPriceFallbackRows = priceImpactRows.Sum(x => x.OriginalPriceFallbackRows)
                },
                trend = priceImpactTrend.Select(x => new
                {
                    ym = x.Ym,
                    priceChangeImpact = x.PriceChangeImpact,
                    discountImpact = x.DiscountImpact,
                    discountRevenueImpact = -x.DiscountImpact,
                    netPriceImpact = x.NetPriceImpact,
                    baselineCoverage = x.AbsoluteRevenue == 0 ? 0 : x.MatchedRevenue / x.AbsoluteRevenue
                }).ToList()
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
                unallocatedManufacturing,
                grossProfit = totalGrossProfit,
                grossMargin = totalRevenue == 0 ? 0 : totalGrossProfit / totalRevenue,
                periodExpense = allocatedPeriodExpenseTotal,
                sourcePeriodExpense = expense.PeriodExpense,
                unallocatedPeriodExpense,
                allocatedOperatingProfit,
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

app.MapGet("/api/sku-profitability/price-impact-export", async (HttpContext ctx, string? period, string? company, string? type) =>
{
    period = NormPeriod(period);
    var company2 = NormCompany(company);
    var exportType = (type ?? "all").Trim().ToLowerInvariant();
    var exportConfig = exportType switch
    {
        "all" => (Filter: "TRUE", Suffix: "all"),
        "price-change" or "price_change" => (Filter: "current_price IS NOT NULL AND ABS((current_price-previous_price)*qty)>0.000001", Suffix: "price_change"),
        "discount" => (Filter: "current_price IS NOT NULL AND ABS(revenue-current_price*qty)>0.000001", Suffix: "discount_premium"),
        "net" => (Filter: "current_price IS NOT NULL AND ABS(revenue-previous_price*qty)>0.000001", Suffix: "net_price"),
        "unmatched" => (Filter: "current_price IS NULL", Suffix: "unmatched_baseline"),
        _ => (Filter: "", Suffix: "")
    };
    if (string.IsNullOrEmpty(exportConfig.Filter))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { message = "价格影响明细类型必须为 all、price-change（兼容 price_change）、discount、net 或 unmatched" }, ctx.RequestAborted);
        return;
    }
    var salesFilter = Where(period, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"")
        + CompanyAnd(company2).Replace("\"公司\"", "s.\"公司\"");

    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var fileName = $"sales_price_impact_{exportConfig.Suffix}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);

    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            {SkuPriceImpactCte(salesFilter)}
            SELECT
                order_time AS ""订单时间"",
                company AS ""公司"",
                sales_sku AS ""SKU"",
                sales_sku2 AS ""SKU2"",
                qty AS ""销量"",
                revenue_source AS ""销售明细收入来源"",
                revenue AS ""销售明细收入"",
                previous_price AS ""上一版基准单价"",
                CASE WHEN current_price IS NOT NULL THEN previous_price*qty END AS ""上一版基准收入"",
                previous_effective_from AS ""上一版生效日期"",
                previous_price_version AS ""上一版价格版本"",
                current_price AS ""本期基准单价"",
                CASE WHEN current_price IS NOT NULL THEN current_price*qty END AS ""本期基准收入"",
                current_effective_from AS ""本期生效日期"",
                current_price_version AS ""本期价格版本"",
                CASE WHEN current_price IS NOT NULL THEN (current_price-previous_price)*qty END AS ""调价影响"",
                CASE WHEN current_price IS NOT NULL THEN revenue-current_price*qty END AS ""折扣溢价影响"",
                CASE WHEN current_price IS NOT NULL THEN revenue-previous_price*qty END AS ""净价格影响"",
                baseline_source AS ""基准价来源""
            FROM sales_priced
            WHERE {exportConfig.Filter}
            ORDER BY sale_date, sales_sku, sales_sku2
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
});

app.MapGet("/api/sku-profitability/unmatched-product-export", async (HttpContext ctx, string? period, string? company) =>
{
    period = NormPeriod(period);
    var company2 = NormCompany(company);
    var sw = Where(period, "订单时间").Replace("\"订单时间\"", "s.\"订单时间\"");
    var sc = CompanyAnd(company2).Replace("\"公司\"", "s.\"公司\"");

    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var fileName = $"sales_sku2_unmatched_product_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);

    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            SELECT
                s.""订单时间"",
                s.""公司"",
                s.""SKU"",
                s.""SKU2"",
                s.""产品类别"",
                s.""原单价"",
                s.""折扣"",
                s.""销售单价"",
                s.""数量"",
                s.""销售价格"",
                s.""直接材料"",
                s.""委外加工"",
                s.""机加人工"",
                s.""包装人工"",
                '成品维度缺少销售SKU2' AS ""未匹配原因""
            FROM fact_sales s
            WHERE {sw}{sc}
              AND COALESCE(TRIM(s.""SKU2""),'')<>''
              AND NOT EXISTS (
                  SELECT 1
                  FROM dim_product p
                  WHERE p.""SKU2""=s.""SKU2"")
            ORDER BY s.""订单时间"", s.""SKU2"", s.""SKU""
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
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
                     ELSE 0 END),0)::float8 AS PackagingAttendanceHours,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='机加组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""人数"",0)
                     ELSE 0 END),0)::bigint AS MachiningHeadcount,
                   COALESCE(SUM(CASE
                     WHEN btrim(""分组"")='包装组' AND btrim(""归集"")='生产-直接人工'
                     THEN COALESCE(""人数"",0)
                     ELSE 0 END),0)::bigint AS PackagingHeadcount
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
        var payrollHeadcountByMonth = payrollProductionRows
            .Select(x => new { Ym = PayrollMonth(x.Month), x.MachiningHeadcount, x.PackagingHeadcount })
            .Where(x => x.Ym != null && (period == "all" || PeriodIncludes(period, x.Ym)))
            .GroupBy(x => x.Ym!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new { ym = g.Key, machining = g.Sum(x => x.MachiningHeadcount), packaging = g.Sum(x => x.PackagingHeadcount) })
            .ToList();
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

        var actualPackagingLabor = SumSelected(packagingByMonth) + SumSelected(packagingSupportCostByMonth);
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
        var finished = await db.QuerySingleAsync<ProductionReceiptSummary>($@"
            WITH {ProductionPriceMatchCtes(fw.Replace("\"日期\"", "r.\"日期\""))}
            SELECT
                COALESCE(SUM(COALESCE(""生产入库"",0) * COALESCE(TaxExclusivePrice,0)),0)::float8 OutputValue,
                COALESCE(SUM(""生产入库""),0)::float8 ReceiptQty,
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_material_cost),0)::float8 DirectMaterial,
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_outsourcing_cost),0)::float8 Outsourcing,
                0::float8 PackagingLabor,
                0::float8 MachiningLabor,
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_labor_cost),0)::float8 StandardLabor,
                COALESCE(SUM(CASE WHEN TaxExclusivePrice IS NOT NULL THEN ""生产入库"" ELSE 0 END),0)::float8 PriceMatchedQty,
                COALESCE(SUM(CASE WHEN TaxExclusivePrice IS NULL THEN ""生产入库"" ELSE 0 END),0)::float8 PriceUnmatchedQty,
                COALESCE(SUM(CASE WHEN standard_material_cost IS NOT NULL THEN ""生产入库"" ELSE 0 END),0)::float8 CostMatchedQty,
                COALESCE(SUM(CASE WHEN standard_material_cost IS NULL THEN ""生产入库"" ELSE 0 END),0)::float8 CostUnmatchedQty
            FROM priced_finished");

        const double semiOutputMarkup = 1.2;
        var semiFinished = await db.QuerySingleAsync<ProductionReceiptSummary>($@"
            WITH {ProductionSemiCostMatchCtes(fw.Replace("\"日期\"", "r.\"日期\""))}
            SELECT
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_unit_cost * @semiOutputMarkup),0)::float8 OutputValue,
                COALESCE(SUM(""生产入库""),0)::float8 ReceiptQty,
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_material_cost),0)::float8 DirectMaterial,
                0::float8 Outsourcing,
                0::float8 PackagingLabor,
                COALESCE(SUM(COALESCE(""生产入库"",0) * standard_labor_cost),0)::float8 MachiningLabor,
                0::float8 StandardLabor,
                0::float8 PriceMatchedQty,
                0::float8 PriceUnmatchedQty,
                COALESCE(SUM(CASE WHEN standard_unit_cost IS NOT NULL THEN ""生产入库"" ELSE 0 END),0)::float8 CostMatchedQty,
                COALESCE(SUM(CASE WHEN standard_unit_cost IS NULL THEN ""生产入库"" ELSE 0 END),0)::float8 CostUnmatchedQty
            FROM costed_semi", new { semiOutputMarkup });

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
        var unmatchedStandardHourSkus = (await db.QueryAsync($@"
            WITH unit_hours AS (
                SELECT btrim(""元件品号"") ComponentCode
                FROM dim_standard_hours
                WHERE COALESCE(btrim(""元件品号""),'')<>''
                GROUP BY btrim(""元件品号"")
            )
            SELECT {YmExpr("日期").Replace("\"日期\"", "r.\"日期\"")} AS ""ym"",
                   btrim(r.""产品品号"") AS ""productCode"",
                   COALESCE(MAX(NULLIF(btrim(r.""品名""),'')),'') AS ""productName"",
                   COALESCE(MAX(NULLIF(btrim(r.""规格""),'')),'') AS ""spec"",
                   COALESCE(SUM(r.""生产入库""),0)::float8 AS ""unmatchedReceiptQty"",
                   COUNT(DISTINCT NULLIF(btrim(r.""工单编号""),''))::int AS ""workOrderCount"",
                   MIN(r.""日期"") AS ""minReceiptDate"",
                   MAX(r.""日期"") AS ""maxReceiptDate"",
                   '标准工时表缺少元件品号' AS ""reason""
            FROM fact_semi_finished_receipt r
            LEFT JOIN unit_hours h ON btrim(r.""产品品号"")=h.ComponentCode
            WHERE {fw.Replace("\"日期\"", "r.\"日期\"")}
              AND COALESCE(r.""生产入库"",0)>0
              AND h.ComponentCode IS NULL
            GROUP BY 1, btrim(r.""产品品号"")
            ORDER BY 1, ""unmatchedReceiptQty"" DESC, ""productCode""")).ToList();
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
            WITH {ProductionPriceMatchCtes(fw.Replace("\"日期\"", "r.\"日期\""))}, finished AS (
                SELECT {YmExpr("日期")} Ym,
                       SUM(COALESCE(""生产入库"",0) * COALESCE(TaxExclusivePrice,0))::float8 FinishedOutputValue,
                       SUM(COALESCE(""生产入库"",0) * standard_material_cost)::float8 FinishedDirectMaterial,
                       SUM(COALESCE(""生产入库"",0) * standard_outsourcing_cost)::float8 FinishedOutsourcing,
                       SUM(COALESCE(""生产入库"",0) * standard_labor_cost)::float8 FinishedStandardLabor
                FROM priced_finished GROUP BY 1
            ), {ProductionSemiCostMatchCtes(fw.Replace("\"日期\"", "r.\"日期\""))}, semi AS (
                SELECT {YmExpr("日期")} Ym,
                       SUM(COALESCE(""生产入库"",0) * standard_unit_cost * @semiOutputMarkup)::float8 SemiOutputValue,
                       SUM(COALESCE(""生产入库"",0) * standard_material_cost)::float8 SemiDirectMaterial,
                       SUM(COALESCE(""生产入库"",0) * standard_labor_cost)::float8 SemiMachiningLabor
                FROM costed_semi GROUP BY 1
            )
            SELECT COALESCE(f.Ym,s.Ym) Ym,
                   COALESCE(f.FinishedOutputValue,0)::float8 FinishedOutputValue,
                   COALESCE(f.FinishedDirectMaterial,0)::float8 FinishedDirectMaterial,
                   COALESCE(f.FinishedOutsourcing,0)::float8 FinishedOutsourcing,
                   COALESCE(f.FinishedStandardLabor,0)::float8 FinishedStandardLabor,
                   COALESCE(s.SemiOutputValue,0)::float8 SemiOutputValue,
                   COALESCE(s.SemiDirectMaterial,0)::float8 SemiDirectMaterial,
                   COALESCE(s.SemiMachiningLabor,0)::float8 SemiMachiningLabor
            FROM finished f FULL JOIN semi s ON f.Ym=s.Ym
            WHERE COALESCE(f.Ym,s.Ym) IS NOT NULL ORDER BY Ym", new { semiOutputMarkup })).ToList();
        var trend = trendBase;

        return Results.Ok(new
        {
            period,
            finishedGoods = new
            {
                outputValue = finished.OutputValue,
                receiptQty = finished.ReceiptQty,
                directMaterial = finished.DirectMaterial,
                outsourcing = finished.Outsourcing,
                standardLabor = finished.StandardLabor,
                priceMatchedQty = finished.PriceMatchedQty,
                priceUnmatchedQty = finished.PriceUnmatchedQty,
                priceMatchRate = finished.ReceiptQty == 0 ? 0 : finished.PriceMatchedQty / finished.ReceiptQty,
                priceSource = "dim_product_price",
                priceScope = "按入库日期匹配公司=全部/all的启用价格；依次按SKU、品号映射SKU、SKU2匹配",
                costMatchedQty = finished.CostMatchedQty,
                costUnmatchedQty = finished.CostUnmatchedQty,
                costMatchRate = finished.ReceiptQty == 0 ? 0 : finished.CostMatchedQty / finished.ReceiptQty,
                costSource = "fact_standard_cost",
                costScope = "SKU2匹配；按入库日期匹配启用且位于[生效日期,失效日期)内的最新标准成本；标准直接材料=直接材料×入库数量，标准委外加工=委外加工×入库数量，标准人工=(机加人工+包装人工)×入库数量；缺成本、单位成本与四项合计不平或同版本分项歧义时不计入"
            },
            semiFinished = new
            {
                outputValue = semiFinished.OutputValue,
                receiptQty = semiFinished.ReceiptQty,
                directMaterial = semiFinished.DirectMaterial,
                machiningLabor = semiFinished.MachiningLabor,
                costMatchedQty = semiFinished.CostMatchedQty,
                costUnmatchedQty = semiFinished.CostUnmatchedQty,
                costMatchRate = semiFinished.ReceiptQty == 0 ? 0 : semiFinished.CostMatchedQty / semiFinished.ReceiptQty,
                costSource = "fact_semi_finished_cost",
                costScope = "产品品号=元件品号；按入库日期匹配[生效日期,失效日期)内最新版本；产值取合计×1.2，直接材料取材料成本，机加人工取人工成本；同版本任一成本分项不一致时按成本歧义处理",
                markupRate = semiOutputMarkup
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
                unmatchedSkus = unmatchedStandardHourSkus,
                trend = efficiencyTrend
            },
            laborAllocation = new
            {
                headcountByMonth = payrollHeadcountByMonth.Select(x => new { x.ym, headcount = x.machining }),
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
                actualMachiningLabor = machiningLabor,
                sourcePayrollCost = sourceMachiningPayrollCost,
                fallbackPayrollCost = fallbackMachiningPayrollCost,
                pools = allocationPoolReconciliation,
                breakdown = allocationBreakdown
            },
            packagingAllocation = new
            {
                headcountByMonth = payrollHeadcountByMonth.Select(x => new { x.ym, headcount = x.packaging }),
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
                actualPackagingLabor,
                includedInFinishedStandardLabor = false,
                addedAgainToFinishedStandardLabor = false,
                pools = packagingPoolReconciliation,
                breakdown = packagingAllocationBreakdown
            },
            trend,
            payrollMonthYearAmbiguous,
            calculation = "成品生产入库产值=生产入库数量×成品销售价格历史中入库日期有效的未税单价；生产入库表无公司字段，因此只匹配公司=全部/all的启用价格，依次按SKU、品号映射SKU、SKU2匹配。成品三项成本统一按SKU2和入库日期匹配启用的最新成品标准成本：标准直接材料=生产入库数量×直接材料，标准委外加工=生产入库数量×委外加工，标准人工=生产入库数量×(机加人工+包装人工)；缺成本、单位成本与四项合计不平或同一最新版本分项歧义时不计入并披露未匹配数量。半成品生产入库产值=生产入库数量×入库日期有效的半成品标准成本合计×1.2；半成品直接材料=生产入库数量×同一有效标准成本的材料成本，半成品机加人工=生产入库数量×同一有效标准成本的人工成本，成本分项不乘1.2。产品品号匹配元件品号，按[生效日期,失效日期)取最新版本，同版本任一成本分项不一致时判为成本歧义，相关产值和成本项均不计入。成品与半成品入库数量均只取生产入库列，委外进货不计入。薪资表中的机加组和包装组生产直接人工仅用于人工分摊、实际人工去向和生产效率分析，不再混入成品或半成品标准成本卡片；机加包装支援成本只作为实际包装人工参考。人工工时分摊按月份＋用工性质逐池勾稽，只有分摊工时与同池薪资出勤工时差异不超过 MAX(1小时,2%) 的池才生效并按小时人工成本重分配；未维护、未勾稽完整或缺少薪资的池整池回退。生产效率=标准应耗工时÷已勾稽分摊池的机加作业工时加回退池的薪资出勤工时。"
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
            SELECT
                {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ym,
                o.""委外供应商"" AS ""supplierCode"",
                COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商"") AS ""supplierName"",
                o.""工艺""::text AS ""processCode"",
                o.process_name AS ""processName"",
                COALESCE(SUM(o.direction*o.billing_qty),0)::float8 AS ""billQty"",
                COALESCE(SUM(o.direction*o.receipt_qty),0)::float8 AS ""receiptQty"",
                COALESCE(SUM(o.direction*o.charge_weight),0)::float8 AS ""chargeWeight"",
                COALESCE(SUM(o.""报废数量""),0)::float8 AS ""scrapQty"",
                COALESCE(SUM(o.payable),0)::float8 AS ""payable"",
                COALESCE(SUM(o.direction*COALESCE(o.""原币金额合计"",0)),0)::float8 AS ""originalAmountWithTax"",
                COALESCE(SUM(COALESCE(o.""报废数量"",0)*COALESCE(o.scrap_unit_cost,0)),0)::float8 AS ""deduct"",
                COALESCE(SUM(o.payable)-SUM(COALESCE(o.""报废数量"",0)*COALESCE(o.scrap_unit_cost,0)),0)::float8 AS ""netPayable"",
                COALESCE(AVG(NULLIF(o.effective_price,0)),0)::float8 AS ""avgEffectivePrice"",
                COALESCE(AVG(NULLIF(o.""委外单价"",0)),0)::float8 AS ""avgDocumentPrice"",
                STRING_AGG(DISTINCT o.pricing_method, '、' ORDER BY o.pricing_method) AS ""pricingMethods"",
                COUNT(*)::int AS ""rowCount""
            FROM vw_outsourcing_payment_base o
            WHERE {ow}
            GROUP BY ym,o.""委外供应商"",COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商""),o.""工艺"",o.process_name
            ORDER BY ym DESC,""payable"" DESC,""supplierName"",o.process_name", scopeParams)).ToList();

        var unmatchedPrices = (await db.QueryAsync($@"
            SELECT
                {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ""ym"",
                o.""品号"" AS ""skuCode"",
                COALESCE(NULLIF(o.""品名"",''),o.""品号"") AS ""skuName"",
                COALESCE(NULLIF(o.""规格"",''),'') AS ""spec"",
                o.""委外供应商"" AS ""supplierCode"",
                COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商"") AS ""supplierName"",
                o.""工艺""::text AS ""processCode"",
                o.process_name AS ""processName"",
                COALESCE(SUM(o.direction*o.billing_qty),0)::float8 AS ""billQty"",
                COALESCE(SUM(o.direction*o.receipt_qty),0)::float8 AS ""receiptQty"",
                COALESCE(MAX(o.unit_weight),0)::float8 AS ""unitWeight"",
                COALESCE(SUM(o.direction*o.charge_weight),0)::float8 AS ""chargeWeight"",
                COALESCE(SUM(o.direction*o.charge_quantity),0)::float8 AS ""chargeQuantity"",
                COALESCE(AVG(NULLIF(o.""委外单价"",0)),0)::float8 AS ""avgDocumentPrice"",
                COALESCE(SUM(o.direction*o.charge_quantity*COALESCE(o.""委外单价"",0)),0)::float8 AS ""documentAmount"",
                STRING_AGG(DISTINCT o.pricing_method, '、' ORDER BY o.pricing_method) AS ""pricingMethod"",
                COUNT(*)::int AS ""rowCount"",
                MIN(o.""验收/退货日"") AS ""minReceiptDate"",
                MAX(o.""验收/退货日"") AS ""maxReceiptDate"",
                CASE
                    WHEN BOOL_OR(NOT o.method_supported) THEN '计价方式未配置或暂不支持，请在委外工艺单价表维护按重量/按件'
                    WHEN BOOL_OR(NOT o.price_matched) AND BOOL_OR(o.weight_missing) AND MAX(o.catalog_count)=0 THEN '缺少SKU单位重量；价格表缺少该供应商工艺/品名'
                    WHEN BOOL_OR(NOT o.price_matched) AND BOOL_OR(o.weight_missing) AND MIN(o.next_effective_date) IS NOT NULL THEN '缺少SKU单位重量；价格生效日晚于验收日'
                    WHEN BOOL_OR(o.weight_missing) THEN '按重量计价但缺少SKU单位重量'
                    WHEN MAX(o.catalog_count)=0 THEN '价格表缺少该供应商工艺/品名'
                    WHEN MIN(o.next_effective_date) IS NOT NULL THEN '价格生效日晚于验收日'
                    ELSE '缺少验收日前有效价'
                END AS ""reason""
            FROM vw_outsourcing_payment_base o
            WHERE {ow}
              AND (NOT o.price_matched OR o.weight_missing OR NOT o.method_supported)
            GROUP BY ym,o.""品号"",o.""品名"",o.""规格"",o.""委外供应商"",
                     COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商""),o.""工艺"",o.process_name
            ORDER BY ym DESC,""documentAmount"" DESC,""supplierName"",o.process_name,""skuCode""
            LIMIT 200", scopeParams)).ToList();

        var missingWeightSummary = await db.QuerySingleAsync($@"
            SELECT
                COUNT(*)::int AS ""rowCount"",
                COUNT(DISTINCT COALESCE(NULLIF(btrim(o.""品号""),''),NULLIF(btrim(o.""品名""),'')))::int AS ""skuCount"",
                COALESCE(SUM(o.direction*o.receipt_qty),0)::float8 AS ""receiptQty"",
                COUNT(DISTINCT NULLIF(btrim(o.""委外供应商""),''))::int AS ""supplierCount""
            FROM vw_outsourcing_payment_base o
            WHERE {ow} AND o.weight_required AND o.weight_missing", scopeParams);

        var unmatchedWeightDetails = includeDetails == true ? (await db.QueryAsync($@"
            SELECT
                {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ""ym"",
                o.""验收/退货日"" AS ""receiptDate"",
                o.""异动别"" AS ""movementType"",
                o.""进货/退货单号"" AS ""documentNo"",
                o.""工单单号"" AS ""workOrderNo"",
                o.""品号"" AS ""skuCode"",
                COALESCE(NULLIF(o.""品名"",''),o.""品号"") AS ""skuName"",
                COALESCE(NULLIF(o.""规格"",''),'') AS ""spec"",
                o.""委外供应商"" AS ""supplierCode"",
                COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商"") AS ""supplierName"",
                o.""工艺""::text AS ""processCode"",
                o.process_name AS ""processName"",
                COALESCE(o.""仓库名称"",'') AS ""warehouseName"",
                o.pricing_method AS ""pricingMethod"",
                o.pricing_unit AS ""pricingUnit"",
                o.billing_qty::float8 AS ""billQty"",
                o.receipt_qty::float8 AS ""receiptQty"",
                COALESCE(o.""委外单价"",0)::float8 AS ""documentPrice"",
                COALESCE(o.""原币金额合计"",0)::float8 AS ""originalAmountWithTax"",
                CASE WHEN COALESCE(btrim(o.""品号""),'')='' THEN '委外进货品号为空'
                     ELSE '按重量计价，但委外子件重量表未匹配该品号/品名' END AS ""reason""
            FROM vw_outsourcing_payment_base o
            WHERE {ow} AND o.weight_required AND o.weight_missing
            ORDER BY ym DESC,o.receipt_date DESC,""supplierName"",""skuName"",""documentNo""", scopeParams)).ToList() : new List<dynamic>();

        var supplierSkuDetails = includeDetails == true ? (await db.QueryAsync($@"
            SELECT
                {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "o.\"验收/退货日\"")} AS ""ym"",
                o.""委外供应商"" AS ""supplierCode"",
                COALESCE(NULLIF(o.""供应商简称"",''),o.""委外供应商"") AS ""supplierName"",
                o.""工艺""::text AS ""processCode"",
                o.process_name AS ""processName"",
                o.""品号"" AS ""skuCode"",
                COALESCE(NULLIF(o.""品名"",''),o.""品号"") AS ""skuName"",
                COALESCE(NULLIF(o.""规格"",''),'') AS ""spec"",
                o.""验收/退货日"" AS ""receiptDate"",
                o.""进货/退货单号"" AS ""documentNo"",
                o.""工单单号"" AS ""workOrderNo"",
                o.""异动别"" AS ""movementType"",
                COALESCE(o.unit_weight,0)::float8 AS ""unitWeight"",
                o.pricing_method AS ""pricingMethod"",
                o.pricing_unit AS ""pricingUnit"",
                o.effective_price::float8 AS ""effectivePrice"",
                COALESCE(o.""委外单价"",0)::float8 AS ""documentPrice"",
                o.matched_effective_date AS ""matchedEffectiveDate"",
                o.matched_price_version AS ""priceVersion"",
                o.matched_price_sku AS ""matchedPriceName"",
                o.price_source AS ""priceSource"",
                (o.direction*o.billing_qty)::float8 AS ""billQty"",
                (o.direction*o.receipt_qty)::float8 AS ""receiptQty"",
                (o.direction*o.charge_weight)::float8 AS ""chargeWeight"",
                (o.direction*o.charge_quantity)::float8 AS ""chargeQuantity"",
                o.payable::float8 AS ""payable"",
                (o.direction*COALESCE(o.""原币金额合计"",0))::float8 AS ""originalAmountWithTax"",
                1::int AS ""rowCount""
            FROM vw_outsourcing_payment_base o
            WHERE {ow}
            ORDER BY ym DESC,""supplierName"",""processName"",""skuCode"",o.receipt_date,""documentNo""", scopeParams)).ToList() : new List<dynamic>();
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
            missingWeightSummary,
            unmatchedWeightDetails,
            supplierSkuDetails,
            dataSources = new[] { "fact_outsourcing_receipt", "dim_outsourcing_price", "dim_outsourcing_weight", "vw_outsourcing_payment_base" },
            calculation = "按验收日匹配启用价格：供应商＋工艺＋品名专用价优先，价格表品名为空时使用供应商＋工艺通用价。按件应付=计价数量（为空或0时取验收数量）×元/件单价；按重量应付=计价数量×SKU单位重量×元/KG单价；退货反向冲减。按件记录不要求维护重量。报废应扣供应商货款=报废数量×半成品单位成本，属于应扣测算额，不代表已经扣款或追回；净应付=应付加工费-报废应扣货款。"
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 采购分析 ============
app.MapGet("/api/purchase-analysis", async (HttpContext ctx, string? period) =>
{
    try
    {
        period = NormPeriod(period);
        var policy = DataScopeGuard.Current(ctx);
        var siteAnd = policy.Kind == DataScopeKind.Site && !string.IsNullOrWhiteSpace(policy.Value)
            ? $" AND COALESCE(p.\"交货仓库\",'') LIKE '{policy.Value.Replace("'", "''")}%'"
            : "";
        var purchaseFilter = Where(period, "验收/退货日").Replace("\"验收/退货日\"", "p.\"验收/退货日\"") + siteAnd;
        var baseCte = $@"
            WITH purchase_base AS (
                SELECT
                    {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "p.\"验收/退货日\"")} AS ym,
                    btrim(COALESCE(p.""供应商编号"",'')) AS supplier_code,
                    COALESCE(NULLIF(btrim(p.""供应商简称""),''),btrim(COALESCE(p.""供应商编号"",'')),'未命名供应商') AS supplier_name,
                    btrim(COALESCE(p.""品号"",'')) AS item_code,
                    COALESCE(NULLIF(btrim(p.""品名""),''),btrim(COALESCE(p.""品号"",'')),'未命名物料') AS item_name,
                    COALESCE(NULLIF(btrim(p.""规格""),''),'') AS specification,
                    COALESCE(NULLIF(btrim(p.""单位""),''),'未注明') AS unit,
                    btrim(COALESCE(p.""异动别"",'')) AS movement,
                    COALESCE(p.""计价/退货数量"",0)::numeric AS priced_qty,
                    COALESCE(p.""本币税前金额"",0)::numeric AS tax_exclusive_amount,
                    COALESCE(p.""本币金额"",0)::numeric AS tax_inclusive_amount,
                    upper(btrim(COALESCE(p.""开票"",''))) AS invoiced,
                    upper(btrim(COALESCE(p.""暂不付款"",''))) AS payment_hold,
                    COALESCE(p.""破坏数量"",0)::numeric + COALESCE(p.""报废数量"",0)::numeric AS quality_qty
                FROM fact_purchase_detail p
                WHERE {purchaseFilter}
            )";

        var sql = $@"
            {baseCte}
            SELECT
                COALESCE(SUM(tax_exclusive_amount),0)::float8 AS ""NetAmount"",
                COALESCE(SUM(tax_inclusive_amount),0)::float8 AS ""TaxInclusiveAmount"",
                COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0),0)::float8 AS ""ReceiptAmount"",
                COALESCE(-SUM(tax_exclusive_amount) FILTER (WHERE movement='退货' OR tax_exclusive_amount<0),0)::float8 AS ""ReturnAmount"",
                COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0 AND invoiced='Y'),0)::float8 AS ""InvoicedAmount"",
                COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0 AND payment_hold='Y'),0)::float8 AS ""PaymentHoldAmount"",
                COALESCE(SUM(priced_qty),0)::float8 AS ""NetQuantity"",
                COALESCE(SUM(quality_qty),0)::float8 AS ""QualityQuantity"",
                COUNT(*)::bigint AS ""RowCount"",
                COUNT(DISTINCT NULLIF(supplier_code,''))::int AS ""SupplierCount"",
                COUNT(DISTINCT NULLIF(item_code,''))::int AS ""ItemCount"",
                (SELECT COUNT(*)::int FROM (
                    SELECT item_code,unit FROM purchase_base
                    WHERE movement='验收' AND priced_qty>0 AND tax_exclusive_amount>0 AND item_code<>''
                    GROUP BY item_code,unit HAVING COUNT(DISTINCT ym)>=2
                ) comparable) AS ""ComparableItemCount""
            FROM purchase_base;

            {baseCte}, monthly_base AS (
                SELECT ym,
                       COALESCE(SUM(tax_exclusive_amount),0)::float8 AS net_amount,
                       COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0),0)::float8 AS receipt_amount,
                       COALESCE(-SUM(tax_exclusive_amount) FILTER (WHERE movement='退货' OR tax_exclusive_amount<0),0)::float8 AS return_amount,
                       COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0 AND invoiced='Y'),0)::float8 AS invoiced_amount,
                       COUNT(DISTINCT NULLIF(supplier_code,''))::int AS supplier_count,
                       COUNT(DISTINCT NULLIF(item_code,''))::int AS item_count
                FROM purchase_base WHERE ym ~ '^\d{{4}}-\d{{2}}$' GROUP BY ym
            )
            SELECT ym AS ""Ym"", net_amount AS ""NetAmount"", receipt_amount AS ""ReceiptAmount"",
                   return_amount AS ""ReturnAmount"", invoiced_amount AS ""InvoicedAmount"",
                   supplier_count AS ""SupplierCount"", item_count AS ""ItemCount"",
                   CASE WHEN ABS(LAG(net_amount) OVER (ORDER BY ym))>0.000001
                        THEN (net_amount-LAG(net_amount) OVER (ORDER BY ym))/ABS(LAG(net_amount) OVER (ORDER BY ym)) END::float8 AS ""MomRate""
            FROM monthly_base ORDER BY ym;

            {baseCte}, supplier_month AS (
                SELECT supplier_code,MAX(supplier_name) AS supplier_name,ym,
                       COALESCE(SUM(tax_exclusive_amount),0)::float8 AS amount
                FROM purchase_base WHERE supplier_code<>'' GROUP BY supplier_code,ym
            ), supplier_ranked AS (
                SELECT *,ROW_NUMBER() OVER (PARTITION BY supplier_code ORDER BY ym DESC) AS rn
                FROM supplier_month
            ), supplier_total AS (
                SELECT supplier_code,MAX(supplier_name) AS supplier_name,
                       COALESCE(SUM(tax_exclusive_amount),0)::float8 AS amount,
                       COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0),0)::float8 AS receipt_amount,
                       COALESCE(-SUM(tax_exclusive_amount) FILTER (WHERE movement='退货' OR tax_exclusive_amount<0),0)::float8 AS return_amount,
                       COALESCE(SUM(tax_exclusive_amount) FILTER (WHERE movement='验收' AND tax_exclusive_amount>0 AND invoiced='Y'),0)::float8 AS invoiced_amount,
                       COUNT(DISTINCT NULLIF(item_code,''))::int AS item_count,
                       COUNT(DISTINCT ym)::int AS active_months,
                       COUNT(*)::bigint AS row_count
                FROM purchase_base WHERE supplier_code<>'' GROUP BY supplier_code
            )
            SELECT t.supplier_code AS ""SupplierCode"",t.supplier_name AS ""SupplierName"",
                   t.amount AS ""Amount"",t.receipt_amount AS ""ReceiptAmount"",t.return_amount AS ""ReturnAmount"",
                   t.invoiced_amount AS ""InvoicedAmount"",t.item_count AS ""ItemCount"",t.active_months AS ""ActiveMonths"",
                   t.row_count AS ""RowCount"",
                   MAX(r.ym) FILTER (WHERE r.rn=1) AS ""CurrentMonth"",
                   COALESCE(MAX(r.amount) FILTER (WHERE r.rn=1),0)::float8 AS ""CurrentAmount"",
                   MAX(r.ym) FILTER (WHERE r.rn=2) AS ""PreviousMonth"",
                   COALESCE(MAX(r.amount) FILTER (WHERE r.rn=2),0)::float8 AS ""PreviousAmount""
            FROM supplier_total t LEFT JOIN supplier_ranked r ON r.supplier_code=t.supplier_code AND r.rn<=2
            GROUP BY t.supplier_code,t.supplier_name,t.amount,t.receipt_amount,t.return_amount,t.invoiced_amount,t.item_count,t.active_months,t.row_count
            ORDER BY ABS(t.amount) DESC,t.supplier_code;

            {baseCte}, positive AS (
                SELECT * FROM purchase_base
                WHERE movement='验收' AND priced_qty>0 AND tax_exclusive_amount>0 AND item_code<>''
            ), item_month AS (
                SELECT item_code,MAX(item_name) AS item_name,MAX(specification) AS specification,unit,ym,
                       SUM(tax_exclusive_amount)::float8 AS amount,SUM(priced_qty)::float8 AS qty,
                       (SUM(tax_exclusive_amount)/NULLIF(SUM(priced_qty),0))::float8 AS price,
                       COUNT(DISTINCT supplier_code)::int AS supplier_count
                FROM positive GROUP BY item_code,unit,ym
            ), ranked AS (
                SELECT *,ROW_NUMBER() OVER (PARTITION BY item_code,unit ORDER BY ym DESC) AS rn
                FROM item_month
            )
            SELECT item_code AS ""ItemCode"",MAX(item_name) AS ""ItemName"",MAX(specification) AS ""Specification"",unit AS ""Unit"",
                   '' AS ""SupplierCode"",'' AS ""SupplierName"",COUNT(*)::int AS ""ComparableMonths"",
                   MAX(ym) FILTER (WHERE rn=1) AS ""CurrentMonth"",MAX(price) FILTER (WHERE rn=1)::float8 AS ""CurrentPrice"",
                   MAX(qty) FILTER (WHERE rn=1)::float8 AS ""CurrentQuantity"",MAX(supplier_count) FILTER (WHERE rn=1)::int AS ""CurrentSupplierCount"",
                   MAX(ym) FILTER (WHERE rn=2) AS ""PreviousMonth"",MAX(price) FILTER (WHERE rn=2)::float8 AS ""PreviousPrice"",
                   MAX(qty) FILTER (WHERE rn=2)::float8 AS ""PreviousQuantity"",MAX(supplier_count) FILTER (WHERE rn=2)::int AS ""PreviousSupplierCount"",
                   CASE WHEN ABS(MAX(price) FILTER (WHERE rn=2))>0.000001
                        THEN (MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))/ABS(MAX(price) FILTER (WHERE rn=2)) END::float8 AS ""ChangeRate"",
                   ((MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))*MAX(qty) FILTER (WHERE rn=1))::float8 AS ""PriceImpact"",
                   SUM(amount)::float8 AS ""Amount""
            FROM ranked GROUP BY item_code,unit HAVING COUNT(*)>=2
            ORDER BY ABS(CASE WHEN ABS(MAX(price) FILTER (WHERE rn=2))>0.000001
                              THEN (MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))/ABS(MAX(price) FILTER (WHERE rn=2)) END) DESC NULLS LAST,
                     ABS(SUM(amount)) DESC LIMIT 500;

            {baseCte}, positive AS (
                SELECT * FROM purchase_base
                WHERE movement='验收' AND priced_qty>0 AND tax_exclusive_amount>0 AND item_code<>'' AND supplier_code<>''
            ), supplier_item_month AS (
                SELECT item_code,MAX(item_name) AS item_name,MAX(specification) AS specification,unit,supplier_code,MAX(supplier_name) AS supplier_name,ym,
                       SUM(tax_exclusive_amount)::float8 AS amount,SUM(priced_qty)::float8 AS qty,
                       (SUM(tax_exclusive_amount)/NULLIF(SUM(priced_qty),0))::float8 AS price
                FROM positive GROUP BY item_code,unit,supplier_code,ym
            ), ranked AS (
                SELECT *,ROW_NUMBER() OVER (PARTITION BY item_code,unit,supplier_code ORDER BY ym DESC) AS rn
                FROM supplier_item_month
            )
            SELECT item_code AS ""ItemCode"",MAX(item_name) AS ""ItemName"",MAX(specification) AS ""Specification"",unit AS ""Unit"",
                   supplier_code AS ""SupplierCode"",MAX(supplier_name) AS ""SupplierName"",COUNT(*)::int AS ""ComparableMonths"",
                   MAX(ym) FILTER (WHERE rn=1) AS ""CurrentMonth"",MAX(price) FILTER (WHERE rn=1)::float8 AS ""CurrentPrice"",
                   MAX(qty) FILTER (WHERE rn=1)::float8 AS ""CurrentQuantity"",1 AS ""CurrentSupplierCount"",
                   MAX(ym) FILTER (WHERE rn=2) AS ""PreviousMonth"",MAX(price) FILTER (WHERE rn=2)::float8 AS ""PreviousPrice"",
                   MAX(qty) FILTER (WHERE rn=2)::float8 AS ""PreviousQuantity"",1 AS ""PreviousSupplierCount"",
                   CASE WHEN ABS(MAX(price) FILTER (WHERE rn=2))>0.000001
                        THEN (MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))/ABS(MAX(price) FILTER (WHERE rn=2)) END::float8 AS ""ChangeRate"",
                   ((MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))*MAX(qty) FILTER (WHERE rn=1))::float8 AS ""PriceImpact"",
                   SUM(amount)::float8 AS ""Amount""
            FROM ranked GROUP BY item_code,unit,supplier_code HAVING COUNT(*)>=2
            ORDER BY ABS(CASE WHEN ABS(MAX(price) FILTER (WHERE rn=2))>0.000001
                              THEN (MAX(price) FILTER (WHERE rn=1)-MAX(price) FILTER (WHERE rn=2))/ABS(MAX(price) FILTER (WHERE rn=2)) END) DESC NULLS LAST,
                     ABS(SUM(amount)) DESC LIMIT 500";

        await using var db = Db();
        using var grid = await db.QueryMultipleAsync(sql);
        var summary = await grid.ReadSingleAsync<PurchaseAnalysisSummary>();
        var monthly = (await grid.ReadAsync<PurchaseAnalysisMonth>()).ToList();
        var suppliers = (await grid.ReadAsync<PurchaseSupplierRow>()).ToList();
        var itemPriceChanges = (await grid.ReadAsync<PurchasePriceRow>()).ToList();
        var supplierItemPriceChanges = (await grid.ReadAsync<PurchasePriceRow>()).ToList();
        var topFiveAmount = suppliers.OrderByDescending(x => x.Amount).Take(5).Sum(x => x.Amount);

        return Results.Ok(new
        {
            period,
            scope = policy.Label,
            calculation = "采购额统一取本币税前金额并让退货负数直接冲减；正向采购额只取验收且金额为正的记录。跨月未税加权价=正向本币税前金额÷正向计价/退货数量，按品号+单位比较最近两个有数据月份；同供应商视图进一步固定供应商，减少供应商组合变化干扰。开票覆盖率按正向采购额计算，不代表已经付款。",
            dataSources = new[] { "fact_purchase_detail.验收/退货日/供应商编号/品号/单位", "fact_purchase_detail.计价/退货数量/本币税前金额/本币金额", "fact_purchase_detail.开票/暂不付款/交货仓库" },
            summary = new
            {
                netAmount = summary.NetAmount,
                taxInclusiveAmount = summary.TaxInclusiveAmount,
                receiptAmount = summary.ReceiptAmount,
                returnAmount = summary.ReturnAmount,
                returnRate = summary.ReceiptAmount == 0 ? 0 : summary.ReturnAmount / summary.ReceiptAmount,
                invoicedAmount = summary.InvoicedAmount,
                invoiceCoverage = summary.ReceiptAmount == 0 ? 0 : summary.InvoicedAmount / summary.ReceiptAmount,
                paymentHoldAmount = summary.PaymentHoldAmount,
                netQuantity = summary.NetQuantity,
                qualityQuantity = summary.QualityQuantity,
                rowCount = summary.RowCount,
                supplierCount = summary.SupplierCount,
                itemCount = summary.ItemCount,
                comparableItemCount = summary.ComparableItemCount,
                topFiveConcentration = summary.NetAmount <= 0 ? 0 : topFiveAmount / summary.NetAmount
            },
            monthly = monthly.Select(x => new
            {
                ym = x.Ym,
                netAmount = x.NetAmount,
                receiptAmount = x.ReceiptAmount,
                returnAmount = x.ReturnAmount,
                invoicedAmount = x.InvoicedAmount,
                invoiceCoverage = x.ReceiptAmount == 0 ? 0 : x.InvoicedAmount / x.ReceiptAmount,
                supplierCount = x.SupplierCount,
                itemCount = x.ItemCount,
                momRate = x.MomRate
            }),
            suppliers = suppliers.Select(x => new
            {
                supplierCode = x.SupplierCode,
                supplierName = x.SupplierName,
                amount = x.Amount,
                share = summary.NetAmount <= 0 ? 0 : x.Amount / summary.NetAmount,
                receiptAmount = x.ReceiptAmount,
                returnAmount = x.ReturnAmount,
                returnRate = x.ReceiptAmount == 0 ? 0 : x.ReturnAmount / x.ReceiptAmount,
                invoicedAmount = x.InvoicedAmount,
                invoiceCoverage = x.ReceiptAmount == 0 ? 0 : x.InvoicedAmount / x.ReceiptAmount,
                itemCount = x.ItemCount,
                activeMonths = x.ActiveMonths,
                rowCount = x.RowCount,
                currentMonth = x.CurrentMonth,
                currentAmount = x.CurrentAmount,
                previousMonth = x.PreviousMonth,
                previousAmount = x.PreviousAmount,
                trendRate = Math.Abs(x.PreviousAmount) < 0.000001 ? (double?)null : (x.CurrentAmount - x.PreviousAmount) / Math.Abs(x.PreviousAmount)
            }),
            itemPriceChanges,
            supplierItemPriceChanges
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

app.MapGet("/api/purchase-analysis/price-change-export", async (HttpContext ctx, string? period) =>
{
    period = NormPeriod(period);
    var policy = DataScopeGuard.Current(ctx);
    var siteAnd = policy.Kind == DataScopeKind.Site && !string.IsNullOrWhiteSpace(policy.Value)
        ? $" AND COALESCE(p.\"交货仓库\",'') LIKE '{policy.Value.Replace("'", "''")}%'"
        : "";
    var purchaseFilter = Where(period, "验收/退货日").Replace("\"验收/退货日\"", "p.\"验收/退货日\"") + siteAnd;
    await using var db = Db();
    await db.OpenAsync(ctx.RequestAborted);
    var fileName = $"purchase_price_changes_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
    ctx.Response.ContentType = "text/csv; charset=utf-8";
    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
    ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ctx.RequestAborted);
    using var reader = await db.BeginTextExportAsync($@"
        COPY (
            WITH monthly AS (
                SELECT {YmExpr("验收/退货日").Replace("\"验收/退货日\"", "p.\"验收/退货日\"")} AS 月份,
                       btrim(p.""品号"") AS 品号,
                       MAX(NULLIF(btrim(p.""品名""),'')) AS 品名,
                       MAX(NULLIF(btrim(p.""规格""),'')) AS 规格,
                       COALESCE(NULLIF(btrim(p.""单位""),''),'未注明') AS 单位,
                       btrim(p.""供应商编号"") AS 供应商编号,
                       MAX(NULLIF(btrim(p.""供应商简称""),'')) AS 供应商简称,
                       SUM(p.""本币税前金额"")::numeric AS 本币税前金额,
                       SUM(p.""计价/退货数量"")::numeric AS 计价数量,
                       SUM(p.""本币税前金额"")/NULLIF(SUM(p.""计价/退货数量""),0) AS 未税加权均价
                FROM fact_purchase_detail p
                WHERE {purchaseFilter}
                  AND p.""异动别""='验收' AND p.""计价/退货数量"">0 AND p.""本币税前金额"">0
                  AND COALESCE(btrim(p.""品号""),'')<>'' AND COALESCE(btrim(p.""供应商编号""),'')<>''
                GROUP BY 1,btrim(p.""品号""),COALESCE(NULLIF(btrim(p.""单位""),''),'未注明'),btrim(p.""供应商编号"")
            ), compared AS (
                SELECT *,LAG(月份) OVER (PARTITION BY 品号,单位,供应商编号 ORDER BY 月份) AS 上期月份,
                         LAG(未税加权均价) OVER (PARTITION BY 品号,单位,供应商编号 ORDER BY 月份) AS 上期未税加权均价
                FROM monthly
            )
            SELECT 月份,上期月份,品号,品名,规格,单位,供应商编号,供应商简称,计价数量,本币税前金额,
                   未税加权均价,上期未税加权均价,
                   (未税加权均价/NULLIF(上期未税加权均价,0)-1) AS 价格环比,
                   (未税加权均价-上期未税加权均价)*计价数量 AS 本期价格影响额
            FROM compared WHERE 上期未税加权均价 IS NOT NULL
            ORDER BY ABS(未税加权均价/NULLIF(上期未税加权均价,0)-1) DESC NULLS LAST,月份 DESC,品号,供应商编号
        ) TO STDOUT WITH (FORMAT csv, HEADER true)", ctx.RequestAborted);
    await using var writer = new StreamWriter(ctx.Response.Body, new UTF8Encoding(false), 81920, leaveOpen: true);
    var buffer = new char[81920];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
        await writer.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
    await writer.FlushAsync(ctx.RequestAborted);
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
app.MapPost("/api/llm/{id}/enabled", async (HttpContext ctx, int id, EnabledDto d) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403);
    using var db = Db();
    var changed = await db.ExecuteAsync("UPDATE llm_config SET enabled=@v WHERE id=@id", new { id, v = d.Value });
    if (changed == 0) return Results.NotFound(new { ok = false, code = "LLM_NOT_FOUND", message = "模型不存在" });
    return Results.Ok(new { ok = true, enabled = d.Value });
});
app.MapDelete("/api/llm/{id}", async (HttpContext ctx, int id) => { if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403); using var db = Db(); await db.ExecuteAsync("DELETE FROM llm_config WHERE id=@id", new { id }); return Results.Ok(new { ok = true }); });
app.MapPost("/api/llm/{id}/test", async (HttpContext ctx, int id) =>
{
    if (!ctx.User.IsInRole("admin")) return Results.Json(new { message = "无权操作" }, statusCode: 403);
    using var db = Db();
    var c = await db.QueryFirstOrDefaultAsync("SELECT base_url, api_key, model, enabled FROM llm_config WHERE id=@id", new { id });
    if (c == null) return Results.NotFound(new { ok = false, message = "模型不存在" });
    if (!(bool)c.enabled)
        return Results.Json(
            new { ok = false, code = "LLM_DISABLED", status = "已停用", message = "模型已停用，不会向供应商发起测试请求" },
            statusCode: StatusCodes.Status409Conflict);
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
List<ChatMessage> BuildMsgsH(string summaryNote, List<ChatMessage> turns, string question, string ctx, SkillSnapshot skill, string[]? images = null)
{
    var list = new List<ChatMessage>
    {
        new(ChatRole.System, AiSys(skill) + "\n" + AnalysisImages.Instruction),
        new(ChatRole.System, SkillBootstrap(skill))
    };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new ChatMessage(ChatRole.System, summaryNote));
    list.AddRange(turns);
    list.Add(AnalysisImages.Message(ChatRole.User, question + "\n\n【当前请求上下文】\n" + ctx, images));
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
async Task<(string summaryNote, List<ChatMessage> turns)> BuildHistory(NpgsqlConnection db, int convId, int ownerUserId, int currentImages = 0)
{
    const int BUDGET = 80000, DIGEST = 200;
    if (convId <= 0) return ("", new List<ChatMessage>());
    var conv = await db.QueryFirstOrDefaultAsync(
        "SELECT summary FROM ai_conversation WHERE id=@convId AND owner_user_id=@ownerUserId",
        new { convId, ownerUserId });
    if (conv == null) return ("", new List<ChatMessage>());
    string summary = (string)(conv.summary ?? "");
    var msgs = (await db.QueryAsync("SELECT id, role, content, images::text AS images FROM ai_message WHERE conversation_id=@convId AND evicted=false ORDER BY id", new { convId })).ToList();
    int cap = Math.Max(2000, BUDGET - summary.Length);   // 摘要也占预算
    int acc = 0, keepFrom = msgs.Count;
    int imageCount = currentImages;
    for (int i = msgs.Count - 1; i >= 0; i--)            // 从最新往回累计
    {
        int len = ((string)msgs[i].content).Length + 8;
        var imageLen = AnalysisImages.Read((string)msgs[i].images).Length;
        if (acc + len <= cap && imageCount + imageLen <= AnalysisImages.MaxCount)
        { acc += len; imageCount += imageLen; keepFrom = i; } else break;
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
    var turns = kept.Select(m => AnalysisImages.Message((string)m.role == "user" ? ChatRole.User : ChatRole.Assistant, (string)m.content, AnalysisImages.Read((string)m.images))).ToList();
    string note = string.IsNullOrEmpty(summary) ? "" : "【历史会话摘要（更早轮次已压缩，仅供延续上下文）】\n" + summary;
    return (note, turns);
}

// 只存最终问答文本（不含工具调用过程），并更新会话时间
async Task StoreTurn(NpgsqlConnection db, int convId, string question, string answer, string[]? images = null)
{
    await db.ExecuteAsync("INSERT INTO ai_message(conversation_id, role, content, images) VALUES(@convId,'user',@q,CAST(@images AS jsonb)),(@convId,'assistant',@a,'[]'::jsonb)",
        new { convId, q = question ?? "", a = answer ?? "", images = JsonSerializer.Serialize(images ?? []) });
    await db.ExecuteAsync("UPDATE ai_conversation SET updated_at=now() WHERE id=@convId", new { convId });
}

// ===== 原生工具层：数据库表和查询结果始终按当前登录账号的数据范围隔离 =====
async Task<string> ResolveAiCompany(NpgsqlConnection db, HttpContext httpCtx, string? question, string? selectedCompany)
{
    var policy = DataScopeGuard.Current(httpCtx);
    if (policy.Kind == DataScopeKind.Company && !string.IsNullOrWhiteSpace(policy.Value)) return policy.Value;
    if (policy.Kind == DataScopeKind.Site) return policy.Label;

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

List<AITool> AiTools(DataScopePolicy scope) =>
[
    AIFunctionFactory.Create(ReadSkillBody, "read_skill", "重新读取当前 SKILL.md 正文。宿主已在每轮自动加载；需要确认磁盘上的最新内容时可再次调用。"),
    AIFunctionFactory.Create(ListSkillRefs, "list_skill_references", "列出技能可用的字段级数据字典文件(reference/*.md)。"),
    AIFunctionFactory.Create((string file) => ReadSkillRef(file), "read_skill_reference", "读取某个字段字典文件(如 dimensions.md / facts.md)，含各表字段含义/类型/取值/关联键。参数 file 为文件名。"),
    AIFunctionFactory.Create(() => aiScopedDataTools.ListTablesAsync(scope), "list_tables", "列出当前账号数据范围内可供 AI 查询的表及中文名。探索第一步。"),
    AIFunctionFactory.Create((string tables) => aiScopedDataTools.GetSchemaAsync(tables, scope), "get_table_schema", "查看当前账号数据范围内一张或多张表的列名/类型/口径注释；参数 tables 为逗号分隔的表名。"),
    AIFunctionFactory.Create((string sql) => aiScopedDataTools.RunSqlAsync(sql, scope), "run_sql", "在当前账号数据范围内执行只读 SQL(仅 SELECT/WITH)并返回结果(最多300行)。中文列名必须加双引号；金额单位元。"),
];
ChatOptions AgentOpts(string model, DataScopePolicy scope) => new()
{
    ModelId = model,
    Temperature = 0.3f,
    MaxOutputTokens = 2048,
    Tools = AiTools(scope)
};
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
List<Dictionary<string, object?>> RawMsgs(string summaryNote, List<ChatMessage> turns, string question, string ctx, SkillSnapshot skill, string[]? images = null)
{
    var list = new List<Dictionary<string, object?>>
    {
        new() { ["role"] = "system", ["content"] = AiSys(skill) + "\n" + AnalysisImages.Instruction },
        new() { ["role"] = "system", ["content"] = SkillBootstrap(skill) }
    };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new() { ["role"] = "system", ["content"] = summaryNote });
    foreach (var t in turns) list.Add(new() { ["role"] = t.Role == ChatRole.User ? "user" : "assistant", ["content"] = AnalysisImages.RawContent(t) });
    list.Add(new() { ["role"] = "user", ["content"] = AnalysisImages.RawContent(AnalysisImages.Message(ChatRole.User, question + "\n\n【当前请求上下文】\n" + ctx, images)) });
    return list;
}

// 工具定义（主代理与子代理共用）：技能、权威指标与只读数据库工具
object[] DbToolDefs(DataScopePolicy scope) => new object[]
{
    new { type = "function", function = new { name = "read_skill", description = "重新读取磁盘上的当前 SKILL.md 正文；宿主已在每轮自动加载", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "list_skill_references", description = "列出技能可用的字段级数据字典文件(reference/*.md)", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "read_skill_reference", description = "读取某字段字典文件(如 dimensions.md/facts.md)，含各表字段含义/类型/取值/关联键", parameters = new { type = "object", properties = new { file = new { type = "string", description = "文件名，如 facts.md" } }, required = new[] { "file" } } } },
    new { type = "function", function = new { name = "list_tables", description = $"列出账号数据范围“{scope.Label}”内可供 AI 查询的表及中文名", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
    new { type = "function", function = new { name = "get_table_schema", description = "查看当前账号数据范围内表的列名/类型/口径，参数 tables 逗号分隔", parameters = new { type = "object", properties = new { tables = new { type = "string", description = "逗号分隔的表名" } }, required = new[] { "tables" } } } },
    new { type = "function", function = new { name = "run_sql", description = "在当前账号数据范围内执行只读 SQL(仅 SELECT/WITH)取数", parameters = new { type = "object", properties = new { sql = new { type = "string", description = "SQL语句，中文列名加双引号" } }, required = new[] { "sql" } } } },
};
// 统一执行数据库工具
async Task<string> ExecDbTool(string name, string argStr, DataScopePolicy scope, CancellationToken cancellationToken = default)
{
    try
    {
        using var ad = JsonDocument.Parse(string.IsNullOrWhiteSpace(argStr) ? "{}" : argStr);
        return name switch
        {
            "read_skill" => ReadSkillBody(),
            "list_skill_references" => ListSkillRefs(),
            "read_skill_reference" => ReadSkillRef(ad.RootElement.TryGetProperty("file", out var rf) ? rf.GetString() ?? "" : ""),
            "list_tables" => await aiScopedDataTools.ListTablesAsync(scope, cancellationToken),
            "get_table_schema" => await aiScopedDataTools.GetSchemaAsync(ad.RootElement.TryGetProperty("tables", out var t) ? t.GetString() ?? "" : "", scope, cancellationToken),
            "run_sql" => await aiScopedDataTools.RunSqlAsync(ad.RootElement.TryGetProperty("sql", out var sq) ? sq.GetString() ?? "" : "", scope, cancellationToken),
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
async Task<string> RunSubagent(string baseUrl, string apiKey, string model, string task, string sharedCtx, DataScopePolicy scope, Dictionary<string, object?> extra, CancellationToken ct)
{
    const int SUB_MAX = 20;
    var skill = LoadSkill();
    if (string.IsNullOrWhiteSpace(skill.Body))
        throw new InvalidOperationException("SKILL.md 加载失败，子代理已拒绝在无技能口径下运行: " + skill.Error);
    var subTools = DbToolDefs(scope);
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
            msgs.Add(new Dictionary<string, object?> { ["role"] = "tool", ["tool_call_id"] = v.id, ["content"] = await ExecDbTool(v.name, v.args, scope, ct) });
    }
    msgs.Add(new Dictionary<string, object?> { ["role"] = "user", ["content"] = "请基于已查数据立即给出结论，不要再调用工具。" });
    var (fc, _) = await Call(false);
    return fc;
}

// 原生流式 Agent(OpenAI 兼容)：仅向客户端发送最终答案与安全的工具状态，不透出模型推理过程
async Task<string> StreamOpenAiAgent(string baseUrl, string apiKey, string model, List<Dictionary<string, object?>> msgs, string sharedCtx, DataScopePolicy scope, Dictionary<string, object?> extra, Func<object, Task> send, CancellationToken ct)
{
    const int MAX_ROUNDS = 24;
    object tools = DbToolDefs(scope).Append(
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
                result = await ExecDbTool(v.name, v.args.ToString(), scope, ct);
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
            try { return (idx, await RunSubagent(baseUrl, apiKey, model, task, sharedCtx, scope, extra, ct)); }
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

Task<AiInsightReport> BuildAiInsightReport(
    DataScopePolicy scope,
    string period,
    string company,
    CancellationToken cancellationToken)
    => aiInsightService.GenerateAsync(period, company, scope, cancellationToken);

// 按角色挑选模型：只允许 enabled=true 的模型参与选择；角色模型不可用时回退到已启用的默认模型。
async Task<dynamic?> PickModel(NpgsqlConnection db, string role)
{
    string col = role == "designer" ? "is_designer" : "is_analyst";
    var row = await db.QueryFirstOrDefaultAsync(
        $"SELECT * FROM llm_config WHERE {col}=true AND enabled=true AND btrim(api_key)<>'' ORDER BY id LIMIT 1")
        ?? await db.QueryFirstOrDefaultAsync(
            "SELECT * FROM llm_config WHERE is_default=true AND enabled=true AND btrim(api_key)<>'' ORDER BY id LIMIT 1");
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
    if (!AnalysisImages.TryValidate(ask.Images, out var images, out var imageError))
        return Results.BadRequest(new { message = imageError });
    if (string.IsNullOrWhiteSpace(ask.Question))
        ask = ask with { Question = images.Length > 0 ? "请分析这些图片中的内容。" : "" };
    if (ask.Question.Length == 0) return Results.BadRequest(new { message = "请输入问题或上传图片。" });
    try
    {
        var skill = LoadSkill();
        if (string.IsNullOrWhiteSpace(skill.Body))
            return Results.Json(new { message = "SKILL.md 加载失败，已拒绝在无业务口径下调用 AI。", detail = skill.Error }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var ownerUserId = SecurityGuard.GetUserId(httpCtx.User);
        using var db = Db();
        var scopePolicy = DataScopeGuard.Current(httpCtx);
        var effectiveCompany = await ResolveAiCompany(db, httpCtx, ask.Question, ask.Company);
        var period = await ResolveAiPeriod(db, ask.Period);
        var insightReport = await BuildAiInsightReport(scopePolicy, period, effectiveCompany, httpCtx.RequestAborted);
        var sourceContext = string.IsNullOrWhiteSpace(ask.SourcePage) ? "" : $"\n提问入口/当前页面：{Regex.Replace(ask.SourcePage.Trim(), @"\s+", " ")}";
        var analysisContext = $"筛选期间：{period}\n筛选公司/事业部：{effectiveCompany}\n账号数据范围：{scopePolicy.Label}{sourceContext}\n数据库工具由宿主强制限定在该账号数据范围内。请按本轮 SKILL 正文选择数据表、计算口径和只读查询工具。";
        var convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question, ownerUserId,
            SecurityGuard.GetDataScope(httpCtx.User), httpCtx.User.IsInRole("admin"));
        if (convId == null) return Results.NotFound(new { message = "会话不存在" });
        var (summaryNote, turns) = await BuildHistory(db, convId.Value, ownerUserId, images.Length);
        var def = await PickModel(db, "analyst");
        string answer, model;
        if (def != null)
        {
            model = (string)def.provider + "/" + (string)def.model;
            try
            {
                using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
                var r = await client.GetResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, analysisContext, skill, images), AgentOpts((string)def.model, scopePolicy));
                answer = string.IsNullOrWhiteSpace(r.Text) ? "(空)" : r.Text;
            }
            catch (Exception ex) { answer = "调用大模型失败，未生成业务结论。请检查模型配置后重试。" + ((images.Length > 0 || turns.Any(t => t.Contents.OfType<Microsoft.Extensions.AI.DataContent>().Any())) ? "\n本次包含图片，请确认分析角色 A 的模型支持图片理解。" : "") + "\n\n(错误: " + ex.Message + ")"; }
        }
        else { model = "无已启用分析模型"; answer = "没有已启用且已配置 Key 的分析模型，未向任何模型供应商发送数据。请在大模型配置中启用可用模型。"; }
        await StoreTurn(db, convId.Value, ask.Question, answer, images);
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
    if (!AnalysisImages.TryValidate(ask.Images, out var images, out var imageError) || (string.IsNullOrWhiteSpace(ask.Question) && images.Length == 0))
    {
        httpCtx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await httpCtx.Response.WriteAsJsonAsync(new { message = imageError ?? "请输入问题或上传图片。" });
        return;
    }
    if (string.IsNullOrWhiteSpace(ask.Question)) ask = ask with { Question = "请分析这些图片中的内容。" };
    var skill = LoadSkill();
    if (string.IsNullOrWhiteSpace(skill.Body))
    {
        httpCtx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpCtx.Response.WriteAsJsonAsync(new { message = "SKILL.md 加载失败，已拒绝在无业务口径下调用 AI。", detail = skill.Error });
        return;
    }
    using var db = Db();
    var scopePolicy = DataScopeGuard.Current(httpCtx);
    var effectiveCompany = await ResolveAiCompany(db, httpCtx, ask.Question, ask.Company);
    var period = await ResolveAiPeriod(db, ask.Period);
    var insightReport = await BuildAiInsightReport(scopePolicy, period, effectiveCompany, httpCtx.RequestAborted);
    var sourceContext = string.IsNullOrWhiteSpace(ask.SourcePage) ? "" : $"\n提问入口/当前页面：{Regex.Replace(ask.SourcePage.Trim(), @"\s+", " ")}";
    var analysisContext = $"筛选期间：{period}\n筛选公司/事业部：{effectiveCompany}\n账号数据范围：{scopePolicy.Label}{sourceContext}\n数据库工具由宿主强制限定在该账号数据范围内。请按本轮 SKILL 正文选择数据表、计算口径和只读查询工具。";
    var ownerUserId = SecurityGuard.GetUserId(httpCtx.User);
    var convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question, ownerUserId,
        SecurityGuard.GetDataScope(httpCtx.User), httpCtx.User.IsInRole("admin"));
    if (convId == null) { httpCtx.Response.StatusCode = StatusCodes.Status404NotFound; return; }
    var (summaryNote, turns) = await BuildHistory(db, convId.Value, ownerUserId, images.Length);
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    var def = await PickModel(db, "analyst");
    string model = def == null ? "无已启用分析模型" : (string)def.provider + "/" + (string)def.model;
    await Send(new { meta = new { period, company = effectiveCompany, model, conversationId = convId.Value, skill = new { name = skill.Name, version = skill.Version, loaded = true, lastModifiedUtc = skill.LastWriteUtc } } });
    await Send(new { tool = "read_skill", source = "host", version = skill.Version });
    await Send(new { insights = insightReport });

    if (def == null)
    {
        var ans = "没有已启用且已配置 Key 的分析模型，未向任何模型供应商发送数据。请在大模型配置中启用可用模型。";
        await Send(new { delta = ans });
        await StoreTurn(db, convId.Value, ask.Question, ans, images);
        await Send(new { done = true }); return;
    }
    bool anthropic = ((string)def.base_url ?? "").Contains("anthropic", StringComparison.OrdinalIgnoreCase);
    var full = new StringBuilder();   // 只累积最终答案文本（不含思考/工具过程）
    try
    {
        if (anthropic)
        {
            using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
            await foreach (var upd in client.GetStreamingResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, analysisContext, skill, images), AgentOpts((string)def.model, scopePolicy), httpCtx.RequestAborted))
            {
                foreach (var content in upd.Contents)
                    if (content is Microsoft.Extensions.AI.FunctionCallContent fc) await Send(new { tool = fc.Name });
                if (!string.IsNullOrEmpty(upd.Text)) { full.Append(upd.Text); await Send(new { delta = upd.Text }); }
            }
        }
        else   // OpenAI 兼容(DeepSeek/通义/GLM/Ollama)：原生流式，只向浏览器发送最终答案
        {
            var ans = await StreamOpenAiAgent((string)def.base_url, (string)def.api_key, (string)def.model,
                RawMsgs(summaryNote, turns, ask.Question, analysisContext, skill, images), analysisContext, scopePolicy, OaiExtra(def), Send, httpCtx.RequestAborted);
            full.Append(ans);
        }
        await StoreTurn(db, convId.Value, ask.Question, full.Length > 0 ? full.ToString() : "(空)", images);
        await Send(new { done = true });
    }
    catch (OperationCanceledException) { if (full.Length > 0) await StoreTurn(db, convId.Value, ask.Question, full.ToString(), images); }
    catch (Exception ex)
    {
        var fb = "调用大模型失败，未生成业务结论。请检查模型配置后重试。" + ((images.Length > 0 || turns.Any(t => t.Contents.OfType<Microsoft.Extensions.AI.DataContent>().Any())) ? "\n本次包含图片，请确认分析角色 A 的模型支持图片理解。" : "") + "\n\n(错误: " + ex.Message + ")";
        try { await Send(new { delta = fb }); await StoreTurn(db, convId.Value, ask.Question, fb, images); await Send(new { done = true }); } catch { }
    }
});

// ============ AB 角色编排：设计(B)角色 —— 把 A 的分析结论排成研报幻灯片 ============
// SSE 流：data: {meta|delta|done}；系统提示词=slide-skill(仅此处注入)，模型=设计角色；不带数据库工具(铁律:数字照搬A)
app.MapPost("/api/ai/design", async (HttpContext httpCtx, DesignDto d) =>
{
    bool refine = d.Refine == true && !string.IsNullOrWhiteSpace(d.CurrentHtml);
    var explicitInstruction = (d.Instruction ?? "").Trim();
    string? screenshotDataUrl = null;
    string? screenshotMediaType = null;
    if (!string.IsNullOrWhiteSpace(d.ScreenshotDataUrl))
    {
        if (!refine)
        {
            httpCtx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpCtx.Response.WriteAsJsonAsync(new { message = "截图只能用于当前研报页微调。" });
            return;
        }
        if (!TryParseDesignScreenshot(d.ScreenshotDataUrl, out screenshotDataUrl, out screenshotMediaType, out var screenshotError))
        {
            httpCtx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpCtx.Response.WriteAsJsonAsync(new { message = screenshotError });
            return;
        }
        if (string.IsNullOrWhiteSpace(explicitInstruction))
        {
            httpCtx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpCtx.Response.WriteAsJsonAsync(new { message = "请先明确说明这一页应该怎么调整，AI 不会自行决定修改内容。" });
            return;
        }
        if (explicitInstruction.Length > 800)
        {
            httpCtx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpCtx.Response.WriteAsJsonAsync(new { message = "单次页面修改要求不能超过 800 个字符。" });
            return;
        }
    }
    var requestedMode = (d.Mode ?? "").Trim().ToLowerInvariant();
    var designMode = refine
        ? "creative"
        : requestedMode switch
        {
            "ultra" => "ultra",
            "economy" => "economy",
            "creative" => "creative",
            _ => d.Economy != false ? "economy" : "creative"
        };
    bool ultraMode = designMode == "ultra";
    bool economyMode = designMode == "economy";
    var skill = LoadDesignSkill();
    if (!ultraMode && string.IsNullOrWhiteSpace(skill.Body))
    {
        httpCtx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpCtx.Response.WriteAsJsonAsync(new { message = "设计 SKILL.md 加载失败，已拒绝在无技能约束下调用 AI。", detail = skill.Error });
        return;
    }
    using var db = Db();
    var ownerUserId = SecurityGuard.GetUserId(httpCtx.User);
    var dataScope = SecurityGuard.GetDataScope(httpCtx.User);
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    if (ultraMode)
    {
        try
        {
            var rendered = UltraEconomyDeckRenderer.Render(d.Question, d.Analysis);
            var validation = DesignDeckCompleteness.ValidateBatch(
                rendered.Html,
                rendered.Units,
                "stop",
                rendered.Units);
            await Send(new
            {
                meta = new
                {
                    model = "程序固定模板 / 0 Token",
                    designMode,
                    economyMode = false,
                    zeroDesignTokens = true,
                    systemPromptCharacters = 0,
                    renderer = new
                    {
                        name = "SAP 16:9 固定模板渲染器",
                        version = UltraEconomyDeckRenderer.Version
                    }
                }
            });
            await Send(new
            {
                tool = "program_renderer",
                source = "backend",
                version = UltraEconomyDeckRenderer.Version
            });
            await Send(new
            {
                plan = new
                {
                    mode = designMode,
                    batches = 0,
                    sourceUnits = rendered.Units.Count,
                    sourceCharacters = (d.Analysis ?? "").Length,
                    pages = rendered.PageCount,
                    validation = "source-ids+source-numbers+html",
                    zeroDesignTokens = true,
                    resumedBatches = 0,
                    cachedPages = 0
                }
            });
            if (!validation.IsValid)
                throw new InvalidOperationException("固定模板完整性校验未通过：" + validation.Message);
            await Send(new { delta = rendered.Html });
            await Send(new
            {
                done = true,
                complete = true,
                pages = rendered.PageCount,
                sourceUnits = rendered.Units.Count,
                batches = 0,
                mode = designMode,
                economyMode = false,
                zeroDesignTokens = true,
                cached = false
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            try
            {
                await Send(new { error = "固定模板生成未完成：" + ex.Message });
                await Send(new
                {
                    done = true,
                    complete = false,
                    mode = designMode,
                    zeroDesignTokens = true,
                    resumable = false
                });
            }
            catch { }
        }
        return;
    }

    var dz = await PickModel(db, "designer");
    if (dz == null) { await Send(new { error = "没有已启用且已配置 Key 的设计模型，未向任何模型供应商发送数据。请到「大模型配置」启用可用模型。" }); await Send(new { done = true }); return; }
    var designSystemPrompt = DesignDeckCompleteness.SelectSystemPrompt(skill.Body, economyMode);
    string model = (string)dz.provider + "/" + (string)dz.model;
    await Send(new
    {
        meta = new
        {
            model,
            designMode,
            economyMode,
            systemPromptCharacters = designSystemPrompt.Length,
            skill = new { name = skill.Name, version = skill.Version, loaded = true, lastModifiedUtc = skill.LastWriteUtc }
        }
    });
    await Send(new { tool = "read_skill", source = "host", version = skill.Version });

    var ct = httpCtx.RequestAborted;
    bool anthropic = ((string)dz.base_url ?? "").Contains("anthropic", StringComparison.OrdinalIgnoreCase);
    int designMaxTokens = dz.max_tokens != null ? Math.Max(1024, (int)dz.max_tokens) : 16384;
    double economyTemperature = dz.temperature != null ? (double)dz.temperature : 0.2;

    async Task<(string Text, string FinishReason)> CallDesignModel(
        string userText,
        string? imageDataUrl = null,
        string? imageMediaType = null)
    {
        var generated = new StringBuilder();
        var finishReason = "unknown";

        if (anthropic)
        {
            var opts = new ChatOptions { ModelId = (string)dz.model, MaxOutputTokens = designMaxTokens };
            if (economyMode) opts.Temperature = (float)economyTemperature;
            else if (dz.temperature != null) opts.Temperature = (float)(double)dz.temperature;
            if (dz.top_p != null) opts.TopP = (float)(double)dz.top_p;
            using var client = BuildChatClient((string)dz.base_url, (string)dz.api_key, (string)dz.model);
            var userMessage = imageDataUrl == null
                ? new ChatMessage(ChatRole.User, userText)
                : new ChatMessage(ChatRole.User, new List<AIContent>
                {
                    new Microsoft.Extensions.AI.TextContent(userText),
                    new Microsoft.Extensions.AI.DataContent(imageDataUrl, imageMediaType!)
                });
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, designSystemPrompt),
                userMessage
            };
            await foreach (var update in client.GetStreamingResponseAsync(messages, opts, ct))
                if (!string.IsNullOrEmpty(update.Text)) generated.Append(update.Text);
            return (generated.ToString(), finishReason);
        }

        var extra = DesignOaiExtra(dz);
        extra["max_tokens"] = designMaxTokens;
        if (economyMode) extra["temperature"] = economyTemperature;
        object userContent = userText;
        if (imageDataUrl != null)
        {
            userContent = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = userText
                },
                new Dictionary<string, object?>
                {
                    ["type"] = "image_url",
                    ["image_url"] = new Dictionary<string, object?>
                    {
                        ["url"] = imageDataUrl,
                        ["detail"] = "high"
                    }
                }
            };
        }
        var rawMessages = new List<Dictionary<string, object?>>
        {
            new() { ["role"] = "system", ["content"] = designSystemPrompt },
            new() { ["role"] = "user", ["content"] = userContent }
        };
        var payload = new Dictionary<string, object?>
        {
            ["model"] = (string)dz.model,
            ["stream"] = true,
            ["messages"] = rawMessages
        };
        foreach (var kv in extra) payload[kv.Key] = kv.Value;

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            ((string)dz.base_url).TrimEnd('/') + "/chat/completions");
        request.Headers.Add("Authorization", "Bearer " + (string)dz.api_key);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");
        using var response = await httpRaw.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var upstreamError = Trunc(await response.Content.ReadAsStringAsync(ct), 300);
            if ((int)response.StatusCode == StatusCodes.Status429TooManyRequests)
                throw new InvalidOperationException(
                    "设计模型 Token 配额或余额不足（HTTP 429），请充值或切换有额度的设计模型。");
            throw new Exception("HTTP " + (int)response.StatusCode + " " + upstreamError);
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            ct.ThrowIfCancellationRequested();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (!doc.RootElement.TryGetProperty("choices", out var choices)
                    || choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var finish)
                    && finish.ValueKind == JsonValueKind.String)
                    finishReason = finish.GetString() ?? finishReason;
                if (!choice.TryGetProperty("delta", out var delta)) continue;
                if (delta.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString();
                    if (!string.IsNullOrEmpty(text)) generated.Append(text);
                }
            }
            catch (JsonException)
            {
                continue;
            }
        }
        return (generated.ToString(), finishReason);
    }

    async Task<(string Html, DesignValidation Validation, bool FallbackUsed)> GenerateValidatedBatch(
        IReadOnlyList<DesignSourceUnit> allUnits,
        DesignBatch batch,
        int batchCount,
        bool forceProgramFallback = false)
    {
        async Task<(string Html, DesignValidation Validation, bool FallbackUsed)> RenderFallback(
            string reason)
        {
            var fallback = UltraEconomyDeckRenderer.RenderBatchFallback(
                d.Question,
                batch.Units,
                includeCover: batch.Index == 1,
                includeClosing: batch.Index == batchCount);
            var fallbackValidation = DesignDeckCompleteness.ValidateBatch(
                fallback.Html,
                batch.Units,
                "stop",
                allUnits);
            if (fallbackValidation.IsValid)
            {
                await Send(new
                {
                    tool = "program_fallback",
                    batch = batch.Index,
                    source = "backend",
                    version = UltraEconomyDeckRenderer.Version,
                    reason
                });
                return (fallback.Html, fallbackValidation, true);
            }

            throw new InvalidOperationException(
                $"第 {batch.Index}/{batchCount} 批的固定模板兜底未通过完整性校验：{fallbackValidation.Message}");
        }

        if (forceProgramFallback)
        {
            await Send(new
            {
                progress = new
                {
                    batch = batch.Index,
                    total = batchCount,
                    fallback = true,
                    message = "正在用新版固定模板优化旧补齐页，不重复调用设计模型"
                }
            });
            return await RenderFallback("旧固定模板补齐页需要版式升级");
        }

        DesignValidation? lastValidation = null;
        string? retryFeedback = null;
        string? modelError = null;
        var attemptLimit = economyMode ? 1 : 2;
        for (var attempt = 1; attempt <= attemptLimit; attempt++)
        {
            var prompt = DesignDeckCompleteness.BuildBatchPrompt(
                d.Question,
                allUnits,
                batch,
                batchCount,
                retryFeedback,
                economyMode);
            (string Text, string FinishReason) result;
            try
            {
                result = await CallDesignModel(prompt);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                modelError = ex.Message;
                await Send(new
                {
                    progress = new
                    {
                        batch = batch.Index,
                        total = batchCount,
                        attempt,
                        retrying = false,
                        fallback = true,
                        message = "设计模型调用失败，正在用固定模板补齐当前批次",
                        detail = ex.Message
                    }
                });
                break;
            }
            var html = DesignDeckCompleteness.ExtractCompleteSlides(result.Text);
            var validation = DesignDeckCompleteness.ValidateBatch(
                html,
                batch.Units,
                result.FinishReason,
                allUnits);
            if (validation.IsValid)
            {
                var layoutFeedback = DesignDeckCompleteness.GetLayoutContrastRetryFeedback(html, economyMode);
                if (layoutFeedback != null && attempt < attemptLimit)
                {
                    lastValidation = validation;
                    retryFeedback = layoutFeedback;
                    await Send(new
                    {
                        progress = new
                        {
                            batch = batch.Index,
                            total = batchCount,
                            attempt,
                            retrying = true,
                            fallback = false,
                            message = "本批排版优化中（自动重试）",
                            detail = layoutFeedback
                        }
                    });
                    continue;
                }
                return (html, validation, false);
            }
            lastValidation = validation;
            retryFeedback = validation.Message;
            var willRetryModel = attempt < attemptLimit;
            await Send(new
            {
                progress = new
                {
                    batch = batch.Index,
                    total = batchCount,
                    attempt,
                    retrying = willRetryModel,
                    fallback = !willRetryModel,
                    message = willRetryModel
                        ? "本批排版优化中（自动重试）"
                        : "本批改用固定模板补齐原始数据",
                    detail = validation.Message
                }
            });
        }

        return await RenderFallback(
            modelError ?? lastValidation?.Message ?? "模型输出未通过完整性校验");
    }

    async Task SaveDesignCheckpoint(
        string sourceHash,
        string html,
        int completedBatches,
        int totalBatches,
        int sourceUnits,
        int pageCount,
        string status)
    {
        await db.ExecuteAsync(@"
            INSERT INTO ai_design_draft(
                owner_user_id,source_hash,data_scope,question,content,
                completed_batches,total_batches,source_units,page_count,status,
                model,skill_version,updated_at)
            VALUES(
                @ownerUserId,@sourceHash,@dataScope,@question,@html,
                @completedBatches,@totalBatches,@sourceUnits,@pageCount,@status,
                @model,@skillVersion,now())
            ON CONFLICT(owner_user_id,source_hash) DO UPDATE SET
                data_scope=EXCLUDED.data_scope,
                question=EXCLUDED.question,
                content=EXCLUDED.content,
                completed_batches=EXCLUDED.completed_batches,
                total_batches=EXCLUDED.total_batches,
                source_units=EXCLUDED.source_units,
                page_count=EXCLUDED.page_count,
                status=EXCLUDED.status,
                model=EXCLUDED.model,
                skill_version=EXCLUDED.skill_version,
                updated_at=now()
            WHERE EXCLUDED.completed_batches>=ai_design_draft.completed_batches",
            new
            {
                ownerUserId,
                sourceHash,
                dataScope,
                question = (d.Question ?? "").Trim(),
                html,
                completedBatches,
                totalBatches,
                sourceUnits,
                pageCount,
                status,
                model,
                skillVersion = skill.Version
            });
    }

    var checkpointBatches = 0;
    var plannedBatches = 0;
    var persistedHtmlSnapshot = "";
    try
    {
        if (refine)
        {
            var prompt = new StringBuilder();
            prompt.AppendLine(screenshotDataUrl == null
                ? "【任务模式】微调"
                : "【任务模式】根据当前页截图修复单页排版");
            if (screenshotDataUrl != null)
            {
                prompt.AppendLine($"\n【当前页】第 {Math.Max(1, d.SlideIndex ?? 1)} 页");
                prompt.AppendLine("\n【截图判读要求】");
                prompt.AppendLine("1. 截图只用于理解页面现状、用户指向的区域和批注，不得自行扩展修改范围。");
                prompt.AppendLine("2. 只执行“用户本轮明确修改要求”；用户没有要求改动的区域应尽量保持原样。");
                prompt.AppendLine("3. 只输出修复后的一个完整 <section class=\"slide\">...</section>，禁止解释和 Markdown 代码围栏。");
                prompt.AppendLine("4. 必须保留原页 data-source-ids、所有数字、单位、标题和核心结论；仅调整布局、尺寸、间距、颜色和图表表达。");
                prompt.AppendLine("5. 继续遵守设计 SKILL 中的 16:9 安全区、grid/flex 布局和禁止 absolute 手摆的规则。");
            }
            var repairHistory = (d.RepairHistory ?? Array.Empty<string>())
                .Select(item => (item ?? "").Trim())
                .Where(item => item.Length > 0)
                .TakeLast(6)
                .ToArray();
            if (repairHistory.Length > 0)
            {
                prompt.AppendLine("\n【本页此前的用户修改要求，仅用于理解‘再小一点’等上下文】");
                foreach (var item in repairHistory) prompt.AppendLine("- " + item[..Math.Min(item.Length, 800)]);
            }
            prompt.AppendLine("\n【用户本轮明确修改要求（只执行本轮要求，不要自行发挥）】\n" + explicitInstruction);
            prompt.AppendLine("\n【当前幻灯片 HTML】\n" + d.CurrentHtml);
            prompt.AppendLine("\n【原始分析问题】\n" + (d.Question ?? "").Trim());
            prompt.AppendLine("\n【A 的分析结论原文】\n" + (d.Analysis ?? "").Trim());
            var result = await CallDesignModel(prompt.ToString(), screenshotDataUrl, screenshotMediaType);
            var html = DesignDeckCompleteness.ExtractCompleteSlides(result.Text);
            var validation = DesignDeckCompleteness.ValidateRefinement(
                html,
                result.FinishReason,
                expectedSectionCount: 1,
                sourceHtml: d.CurrentHtml);
            if (!validation.IsValid)
                throw new InvalidOperationException("微调结果未通过完整性校验：" + validation.Message);
            await Send(new { delta = html });
            await Send(new
            {
                done = true,
                complete = true,
                pages = validation.SectionCount,
                mode = "refine",
                vision = screenshotDataUrl != null,
                slideIndex = Math.Max(1, d.SlideIndex ?? 1)
            });
            return;
        }

        var units = DesignDeckCompleteness.BuildUnits(d.Analysis);
        var batches = DesignDeckCompleteness.BuildBatches(units);
        plannedBatches = batches.Count;
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join(
                    "\n",
                    "design-checkpoint-v1",
                    dataScope,
                    skill.Version,
                    (d.Question ?? "").Trim(),
                    (d.Analysis ?? "").Trim()))))
            .ToLowerInvariant();
        var checkpointHtml = "";
        var programFallbackBatches = new HashSet<int>();

        var retryBatchSet = (d.RetryBatches ?? Array.Empty<int>())
            .Where(index => index >= 1 && index <= batches.Count)
            .Distinct()
            .OrderBy(index => index)
            .ToArray();
        if (retryBatchSet.Length > 0 && !string.IsNullOrWhiteSpace(d.CurrentHtml))
        {
            var baseHtml = DesignDeckCompleteness.ExtractCompleteSlides(d.CurrentHtml);
            await Send(new
            {
                plan = new
                {
                    mode = designMode,
                    economyMode,
                    batches = batches.Count,
                    sourceUnits = units.Count,
                    retryBatches = retryBatchSet
                }
            });

            var replacements = new Dictionary<int, string>();
            var retryReviewNumbers = new List<string>();
            foreach (var index in retryBatchSet)
            {
                var batch = batches[index - 1];
                await Send(new
                {
                    progress = new
                    {
                        batch = index,
                        total = batches.Count,
                        message = $"正在用设计模型重做第 {index}/{batches.Count} 批"
                    }
                });
                var regenerated = await GenerateValidatedBatch(
                    units,
                    batch,
                    batches.Count,
                    forceProgramFallback: false);
                replacements[index] = regenerated.Html;
                foreach (var number in regenerated.Validation.MissingNumbers
                    .Concat(regenerated.Validation.UnexpectedNumbers))
                    if (!retryReviewNumbers.Contains(number)) retryReviewNumbers.Add(number);
            }

            var mergedHtml = DesignDeckCompleteness.ReplaceBatches(baseHtml, batches, replacements);
            var mergedFallbackIndexes =
                DesignDeckCompleteness.FindFixedFallbackBatchIndexes(mergedHtml, batches);
            var mergedPages = DesignDeckCompleteness.CountCompleteSlides(mergedHtml);
            if (economyMode)
                await SaveDesignCheckpoint(
                    sourceHash,
                    mergedHtml,
                    batches.Count,
                    batches.Count,
                    units.Count,
                    mergedPages,
                    "complete");

            await Send(new { delta = mergedHtml });
            await Send(new
            {
                done = true,
                complete = true,
                pages = mergedPages,
                sourceUnits = units.Count,
                batches = batches.Count,
                mode = designMode,
                economyMode,
                resumedBatches = 0,
                fallbackBatches = mergedFallbackIndexes.Count,
                fallbackBatchIndexes = mergedFallbackIndexes,
                reviewNumbers = retryReviewNumbers.Take(30).ToArray(),
                reviewNumberCount = retryReviewNumbers.Count,
                cached = false
            });
            return;
        }

        if (d.ForceRestart == true)
        {
            await db.ExecuteAsync(
                "DELETE FROM ai_design_draft WHERE owner_user_id=@ownerUserId AND source_hash=@sourceHash",
                new { ownerUserId, sourceHash });
        }
        if (economyMode)
        {
            await db.ExecuteAsync(
                "DELETE FROM ai_design_draft WHERE owner_user_id=@ownerUserId AND updated_at<now()-interval '30 days'",
                new { ownerUserId });
            if (d.ForceRestart != true)
            {
                var draft = await db.QueryFirstOrDefaultAsync<DesignDraftRow>(@"
                    SELECT content AS Content,
                           completed_batches AS CompletedBatches,
                           total_batches AS TotalBatches,
                           source_units AS SourceUnits,
                           page_count AS PageCount,
                           status AS Status
                    FROM ai_design_draft
                    WHERE owner_user_id=@ownerUserId
                      AND source_hash=@sourceHash
                      AND data_scope=@dataScope",
                    new { ownerUserId, sourceHash, dataScope });
                if (draft != null
                    && draft.TotalBatches == batches.Count
                    && draft.SourceUnits == units.Count)
                {
                    checkpointHtml = DesignDeckCompleteness.ExtractCompleteSlides(draft.Content);
                    checkpointBatches = DesignDeckCompleteness.FindCompletedBatchCount(
                        checkpointHtml,
                        batches,
                        units);
                }

                if (checkpointBatches == 0 && !string.IsNullOrWhiteSpace(d.CurrentHtml))
                {
                    var clientHtml = DesignDeckCompleteness.ExtractCompleteSlides(d.CurrentHtml);
                    var clientCompleted = DesignDeckCompleteness.FindCompletedBatchCount(
                        clientHtml,
                        batches,
                        units);
                    if (clientCompleted > 0)
                    {
                        checkpointHtml = clientHtml;
                        checkpointBatches = clientCompleted;
                        await SaveDesignCheckpoint(
                            sourceHash,
                            checkpointHtml,
                            checkpointBatches,
                            batches.Count,
                            units.Count,
                            DesignDeckCompleteness.CountCompleteSlides(checkpointHtml),
                            checkpointBatches == batches.Count ? "complete" : "draft");
                    }
                }

                if (checkpointBatches == 0 && draft != null)
                {
                    checkpointHtml = "";
                    await db.ExecuteAsync(
                        "DELETE FROM ai_design_draft WHERE owner_user_id=@ownerUserId AND source_hash=@sourceHash",
                        new { ownerUserId, sourceHash });
                }
            }
        }

        if (economyMode
            && checkpointBatches > 0
            && !string.IsNullOrWhiteSpace(checkpointHtml))
        {
            var outdatedFallbackBatches =
                DesignDeckCompleteness.FindOutdatedFixedFallbackBatchIndexes(
                    checkpointHtml,
                    batches,
                    UltraEconomyDeckRenderer.Version);
            if (outdatedFallbackBatches.Count > 0)
            {
                foreach (var batchIndex in outdatedFallbackBatches)
                    programFallbackBatches.Add(batchIndex);

                var firstFallbackBatch = outdatedFallbackBatches.Min();
                checkpointHtml = DesignDeckCompleteness.KeepBatchesBefore(
                    checkpointHtml,
                    batches,
                    firstFallbackBatch);
                checkpointBatches = DesignDeckCompleteness.FindCompletedBatchCount(
                    checkpointHtml,
                    batches,
                    units);
                if (checkpointBatches != firstFallbackBatch - 1)
                    throw new InvalidOperationException(
                        "旧补齐页之前的缓存批次未通过完整性校验，请使用“从头设计”重新生成。");

                var retainedPages =
                    DesignDeckCompleteness.CountCompleteSlides(checkpointHtml);
                await db.ExecuteAsync(@"
                    UPDATE ai_design_draft
                    SET content=@html,
                        completed_batches=@completedBatches,
                        total_batches=@totalBatches,
                        source_units=@sourceUnits,
                        page_count=@pageCount,
                        status='draft',
                        updated_at=now()
                    WHERE owner_user_id=@ownerUserId
                      AND source_hash=@sourceHash
                      AND data_scope=@dataScope",
                    new
                    {
                        html = checkpointHtml,
                        completedBatches = checkpointBatches,
                        totalBatches = batches.Count,
                        sourceUnits = units.Count,
                        pageCount = retainedPages,
                        ownerUserId,
                        sourceHash,
                        dataScope
                    });
            }
        }

        var cachedPages = DesignDeckCompleteness.CountCompleteSlides(checkpointHtml);
        var resumedBatches = checkpointBatches;
        await Send(new
        {
            plan = new
            {
                batches = batches.Count,
                sourceUnits = units.Count,
                sourceCharacters = (d.Analysis ?? "").Length,
                validation = "source-ids+source-numbers+html",
                mode = designMode,
                economyMode,
                resumedBatches,
                cachedPages,
                repairFallbackBatches = programFallbackBatches.Count
            }
        });

        if (resumedBatches > 0)
        {
            await Send(new
            {
                resume = new
                {
                    completedBatches = resumedBatches,
                    total = batches.Count,
                    cachedPages,
                    nextBatch = resumedBatches < batches.Count ? resumedBatches + 1 : (int?)null,
                    message = resumedBatches == batches.Count
                        ? "已读取完整研报缓存，无需再次调用模型"
                        : $"已恢复前 {resumedBatches} 批，从第 {resumedBatches + 1} 批继续"
                }
            });
            await Send(new { delta = checkpointHtml });
        }

        var totalPages = cachedPages;
        var fallbackBatches = 0;
        var reviewNumbers = new List<string>();
        var persistedHtml = new StringBuilder(checkpointHtml);
        persistedHtmlSnapshot = checkpointHtml;
        foreach (var batch in batches.Skip(resumedBatches))
        {
            await Send(new
            {
                progress = new
                {
                    batch = batch.Index,
                    total = batches.Count,
                    sourceUnits = batch.Units.Select(unit => unit.Id).ToArray(),
                    message = $"正在设计第 {batch.Index}/{batches.Count} 批"
                }
            });
            var generated = await GenerateValidatedBatch(
                units,
                batch,
                batches.Count,
                forceProgramFallback: programFallbackBatches.Contains(batch.Index));
            if (generated.FallbackUsed) fallbackBatches++;
            foreach (var number in generated.Validation.MissingNumbers
                .Concat(generated.Validation.UnexpectedNumbers))
                if (!reviewNumbers.Contains(number)) reviewNumbers.Add(number);
            totalPages += generated.Validation.SectionCount;
            if (persistedHtml.Length > 0) persistedHtml.AppendLine();
            persistedHtml.Append(generated.Html);
            checkpointBatches = batch.Index;
            persistedHtmlSnapshot = persistedHtml.ToString();
            if (economyMode)
            {
                await SaveDesignCheckpoint(
                    sourceHash,
                    persistedHtml.ToString(),
                    checkpointBatches,
                    batches.Count,
                    units.Count,
                    totalPages,
                    checkpointBatches == batches.Count ? "complete" : "draft");
            }
            await Send(new { delta = generated.Html });
            await Send(new
            {
                batchDone = new
                {
                    batch = batch.Index,
                    total = batches.Count,
                    pages = generated.Validation.SectionCount,
                    totalPages,
                    reviewNumbers = generated.Validation.MissingNumbers
                        .Concat(generated.Validation.UnexpectedNumbers)
                        .Distinct()
                        .Take(10)
                        .ToArray(),
                    checkpointSaved = economyMode,
                    fallbackUsed = generated.FallbackUsed
                }
            });
        }

        var fallbackBatchIndexes = DesignDeckCompleteness
            .FindFixedFallbackBatchIndexes(persistedHtml.ToString(), batches)
            .ToArray();
        await Send(new
        {
            done = true,
            complete = true,
            pages = totalPages,
            sourceUnits = units.Count,
            batches = batches.Count,
            mode = designMode,
            economyMode,
            resumedBatches,
            fallbackBatches,
            fallbackBatchIndexes,
            reviewNumbers = reviewNumbers.Take(30).ToArray(),
            reviewNumberCount = reviewNumbers.Count,
            cached = resumedBatches == batches.Count
        });
    }
    catch (OperationCanceledException)
    {
        try
        {
            var stoppedPages = DesignDeckCompleteness.CountCompleteSlides(
                string.IsNullOrWhiteSpace(persistedHtmlSnapshot) ? null : persistedHtmlSnapshot);
            await Send(new
            {
                done = true,
                complete = false,
                stopped = true,
                pages = stoppedPages,
                mode = designMode,
                economyMode,
                resumable = economyMode && checkpointBatches > 0,
                completedBatches = checkpointBatches,
                batches = plannedBatches
            });
        }
        catch { }
    }
    catch (Exception ex)
    {
        try
        {
            var checkpointHint = economyMode
                ? checkpointBatches > 0
                    ? $" 已保存前 {checkpointBatches}/{plannedBatches} 批，下次点击“继续生成”将从第 {checkpointBatches + 1} 批开始。"
                    : " 当前还没有完成可保存的批次，下次将从第 1 批开始。"
                : "";
            var errorPrefix = refine && screenshotDataUrl != null
                ? "截图修复未完成："
                : "设计未完成：";
            var capabilityHint = refine && screenshotDataUrl != null
                ? " 请确认当前“设计角色 B”模型支持图片理解。"
                : "";
            await Send(new { error = errorPrefix + ex.Message + capabilityHint + checkpointHint });
            await Send(new
            {
                done = true,
                complete = false,
                mode = designMode,
                resumable = economyMode && checkpointBatches > 0,
                completedBatches = checkpointBatches,
                batches = plannedBatches
            });
        }
        catch { }
    }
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
    var msgs = await db.QueryAsync("SELECT role, content, images::text AS images FROM ai_message WHERE conversation_id=@id ORDER BY id", new { id });
    return Results.Ok(new { id = (int)conv.id, title = (string)conv.title, messages = msgs.Select(m => new { role = (string)m.role, content = (string)m.content, images = AnalysisImages.Read((string)m.images) }) });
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

static bool TryParseDesignScreenshot(
    string? value,
    out string? dataUrl,
    out string? mediaType,
    out string? error)
{
    dataUrl = null;
    mediaType = null;
    error = null;
    var input = (value ?? "").Trim();
    var match = Regex.Match(
        input,
        @"^data:(image/(?:png|jpeg|webp));base64,([A-Za-z0-9+/=\r\n]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    if (!match.Success)
    {
        error = "截图仅支持 PNG、JPEG 或 WebP 图片。";
        return false;
    }

    try
    {
        var bytes = Convert.FromBase64String(match.Groups[2].Value);
        if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
        {
            error = "截图必须小于 8 MB。";
            return false;
        }
    }
    catch (FormatException)
    {
        error = "截图内容不是有效的 Base64 图片。";
        return false;
    }

    mediaType = match.Groups[1].Value.ToLowerInvariant();
    dataUrl = $"data:{mediaType};base64,{match.Groups[2].Value.Replace("\r", "").Replace("\n", "")}";
    return true;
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
    var username = (d.Username ?? "").Trim();
    var suppliedPassword = d.Password ?? "";
    var u = await db.QueryFirstOrDefaultAsync<LoginUserRow>(@"
        SELECT id AS Id, username AS Username, COALESCE(display_name,username) AS DisplayName,
               COALESCE(role,'') AS Role, COALESCE(modules,'') AS Modules,
               COALESCE(data_scope,'') AS DataScope, status AS Status, password AS Password
        FROM app_user WHERE username=@username", new { username });
    if (u != null)
    {
        var lockedUntil = await db.ExecuteScalarAsync<DateTime?>(@"
            SELECT locked_until FROM app_login_security
            WHERE user_id=@userId AND locked_until>now()", new { userId = u.Id });
        if (lockedUntil.HasValue)
        {
            var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((lockedUntil.Value - DateTime.UtcNow).TotalSeconds));
            ctx.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Results.Json(new
            {
                ok = false,
                code = "ACCOUNT_TEMPORARILY_LOCKED",
                message = "登录失败次数过多，账号已临时锁定，请稍后再试。",
                retryAfterSeconds
            }, statusCode: StatusCodes.Status429TooManyRequests);
        }
    }

    var passwordMatches = SecurityGuard.VerifyPassword(suppliedPassword, u?.Password ?? dummyLoginPasswordHash, out var needsUpgrade);
    if (u == null || !passwordMatches)
    {
        if (u != null)
        {
            var failure = await db.QuerySingleAsync<LoginFailureState>(@"
                INSERT INTO app_login_security(
                    user_id,failed_count,window_started_at,locked_until,last_failed_at,last_failed_ip)
                VALUES(@userId,1,now(),NULL,now(),@remoteIp)
                ON CONFLICT(user_id) DO UPDATE SET
                    failed_count=CASE
                        WHEN app_login_security.window_started_at>now()-(@windowMinutes*interval '1 minute')
                        THEN app_login_security.failed_count+1 ELSE 1 END,
                    window_started_at=CASE
                        WHEN app_login_security.window_started_at>now()-(@windowMinutes*interval '1 minute')
                        THEN app_login_security.window_started_at ELSE now() END,
                    locked_until=CASE
                        WHEN app_login_security.locked_until>now() THEN app_login_security.locked_until
                        WHEN (CASE
                            WHEN app_login_security.window_started_at>now()-(@windowMinutes*interval '1 minute')
                            THEN app_login_security.failed_count+1 ELSE 1 END)>=@maxFailures
                        THEN now()+(@lockMinutes*interval '1 minute') ELSE NULL END,
                    last_failed_at=now(),
                    last_failed_ip=EXCLUDED.last_failed_ip
                RETURNING failed_count AS FailedCount, locked_until AS LockedUntil",
                new
                {
                    userId = u.Id,
                    remoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    windowMinutes = loginFailureWindowMinutes,
                    maxFailures = loginMaxFailures,
                    lockMinutes = loginLockMinutes
                });
            if (failure.LockedUntil.HasValue)
            {
                var retryAfterSeconds = Math.Max(1,
                    (int)Math.Ceiling((failure.LockedUntil.Value - DateTime.UtcNow).TotalSeconds));
                ctx.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return Results.Json(new
                {
                    ok = false,
                    code = "ACCOUNT_TEMPORARILY_LOCKED",
                    message = "登录失败次数过多，账号已临时锁定，请稍后再试。",
                    retryAfterSeconds
                }, statusCode: StatusCodes.Status429TooManyRequests);
            }
        }
        return Results.Json(new { ok = false, message = "用户名或密码错误" }, statusCode: 401);
    }
    if (u.Status != "启用") return Results.Json(new { ok = false, message = "该账号已停用，请联系管理员" }, statusCode: 403);

    if (needsUpgrade)
        await db.ExecuteAsync("UPDATE app_user SET password=@password WHERE id=@id",
            new { id = u.Id, password = SecurityGuard.HashPassword(suppliedPassword) });
    await db.ExecuteAsync("DELETE FROM app_login_security WHERE user_id=@userId", new { userId = u.Id });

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
static string NormalizeUserModules(string? value)
{
    if (string.Equals(value?.Trim(), "ALL", StringComparison.OrdinalIgnoreCase)) return "ALL";
    var modules = (value ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(module => Regex.IsMatch(module, "^[a-z][a-z0-9-]{0,31}$"))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    // 数据导入和成本重算属于写权限；具备写权限的账号必须同时具备只读明细入口。
    if (modules.Contains("dataio")) modules.Add("detailview");
    return string.Join(',', modules.OrderBy(module => module, StringComparer.OrdinalIgnoreCase));
}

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
    var normalizedModules = NormalizeUserModules(d.Modules);
    if (d.Id > 0)
    {
        if (!string.IsNullOrEmpty(d.Password) && (d.Password.Length < minimumPasswordLength || knownDefaultPasswords.Contains(d.Password)))
            return Results.BadRequest(new { message = $"新密码至少需要 {minimumPasswordLength} 个字符，且不能使用已知默认密码" });
        await db.ExecuteAsync(
            "UPDATE app_user SET display_name=@DisplayName,role=@Role,modules=@Modules,data_scope=@DataScope,status=@Status WHERE id=@Id",
            new { d.Id, d.DisplayName, d.Role, Modules = normalizedModules, d.DataScope, d.Status });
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
            new { d.Username, d.DisplayName, d.Role, Modules = normalizedModules, d.DataScope, d.Status, password = SecurityGuard.HashPassword(d.Password) });
    }
    return Results.Ok(new { ok = true });
});

// ── 挂载预算引擎端点 ──
app.MapBudgetEndpoints(state);
app.MapDataQualityEndpoints(connStr);
app.MapBomEndpoints(connStr);
app.MapMonitoringEndpoints(connStr, systemMonitor);
app.MapDatabaseBackupEndpoints(databaseBackup);
app.MapAiInsightEndpoints(aiInsightService);

app.Run();

record ExpRow(string Cat, double Amt);
record ImportBackupInfo(string FileName, string RelativePath, long Rows, string Sha256, DateTime CreatedAt);
record SkillSnapshot(string Name, string Description, string Body, string Version, DateTime LastWriteUtc, string? Error);
record ImportDuplicateRow(string FileName, string ImportedAt, string ImportedBy);
record CsvImportSimulation(long ImportedRows, InventoryCostMappingQualitySummary? InventoryCostMappingQuality, int PreservedRows);
record InventoryCostMappingQualitySummary(
    long FinishedMappings,
    long SemiMappings,
    long FinishedCostMissing,
    long SemiCostMissing,
    long FinishedInventoryUnmapped,
    long SemiInventoryUnmapped,
    long FinishedProductSku2Missing)
{
    public List<IDictionary<string, object>> UnmatchedRows { get; set; } = [];
}
record ProductPriceRow(string Sku, string Sku2, string Company, decimal UnitPrice, DateTime EffectiveFrom, DateTime? EffectiveTo, string PriceVersion, string MatchLevel);
record ProductPriceOverlapRow(string Sku, string Company, DateTime FirstEffectiveFrom, DateTime? FirstEffectiveTo, DateTime SecondEffectiveFrom, DateTime? SecondEffectiveTo);
record StandardCostRow(string Sku2, decimal Material, decimal Outsourcing, decimal Machining, decimal Packaging, DateTime EffectiveFrom, DateTime? EffectiveTo, string CostVersion);
record StandardCostOverlapRow(string Sku2, DateTime FirstEffectiveFrom, DateTime? FirstEffectiveTo, DateTime SecondEffectiveFrom, DateTime? SecondEffectiveTo);
record StandardCostBalanceRow(string Sku2, double UnitCost, double ComponentCost);
record SemiFinishedCostBalanceRow(
    string Sku2,
    double MaterialCost,
    double LaborCost,
    double OutsourcingCost,
    double ManufacturingCost,
    double ManagementCost,
    double TotalCost,
    double ComponentCost);
record SalesCostUnmatchedImportRow(int RowNumber, string OrderDate, string Sku, string Sku2, string Company, string Reason);
record SalesPricingSummary(int ActualRevenueRows, int TransactionPriceRows, int PriceTableRows, int MatchedRows, int UnmatchedBaselineRows, int Sku2FallbackRows, int CostMatchedRows, int CostUnmatchedRows);
record SalesPricingNormalization(string CsvText, SalesPricingSummary Summary, IReadOnlyList<SalesCostUnmatchedImportRow> UnmatchedCosts, IReadOnlyList<Dictionary<string, object>> UnmatchedBaseline);
record SalesCostRecalculationSummary(long RowCount, long MatchedRows, long UnmatchedRows, int MatchedSkuCount, int UnmatchedSkuCount,
    double TotalPreviousCost, double PreviousMaterial, double PreviousOutsourcing, double PreviousMachining, double PreviousPackaging,
    double RecalculatedMaterial, double RecalculatedOutsourcing, double RecalculatedMachining, double RecalculatedPackaging,
    double UnmatchedPreviousCost, int CostVersionCount);
record SalesMetricQuality(long RowCount, long RevenueInvalidRows, long ZeroRevenueRows, long RuntimeRevenueRows,
    long CostInvalidRows, long StandardCostUnmatchedRows, double KnownRevenue);
record SalesCostRecalculationDto(string? Period, string? Company);
record PasswordMigrationRow(int Id, string? Password);
record LoginUserRow(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string Status, string Password);
record LoginFailureState(int FailedCount, DateTime? LockedUntil);
record PasswordAuditRow(int Id, string Password);
record ExpDetailRow(string Cat, string SubCat, double Amt);
record MetricTarget(string Code, string Name, double Target, string Direction, double MaxScore);
record NameVal(string Name, double Value);
record InvRow(string Type, double B30, double B3090, double B90180, double B180360, double B360);
record StaleRow(string Code, string Name, string Wh, string Type, double Q30, double Q3090, double Q90180, double Q180360, double Q360, double B30, double B3090, double B90180, double B180360, double B360, double Qty, double Amt);
sealed class InventoryCostAggregate
{
    public double SourceOpening { get; set; }
    public double SourceClosing { get; set; }
    public double SourceOutbound { get; set; }
    public double MatchedSourceOpening { get; set; }
    public double MatchedSourceClosing { get; set; }
    public double MatchedSourceOutbound { get; set; }
    public double StandardOpening { get; set; }
    public double StandardClosing { get; set; }
    public double StandardOutbound { get; set; }
    public long TotalRows { get; set; }
    public long MatchedRows { get; set; }
    public long MissingMappingRows { get; set; }
    public long MissingCostRows { get; set; }
    public long AmbiguousCostRows { get; set; }
}
sealed class InventoryAgingCostRow
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Wh { get; set; } = "";
    public string Type { get; set; } = "";
    public double Q30 { get; set; }
    public double Q3090 { get; set; }
    public double Q90180 { get; set; }
    public double Q180360 { get; set; }
    public double Q360 { get; set; }
    public double B30 { get; set; }
    public double B3090 { get; set; }
    public double B90180 { get; set; }
    public double B180360 { get; set; }
    public double B360 { get; set; }
    public double Qty { get; set; }
    public double Amt { get; set; }
    public double? StandardB30 { get; set; }
    public double? StandardB3090 { get; set; }
    public double? StandardB90180 { get; set; }
    public double? StandardB180360 { get; set; }
    public double? StandardB360 { get; set; }
    public double? StandardAmt { get; set; }
    public string? StandardCostCode { get; set; }
    public double? StandardUnitCost { get; set; }
    public string CostStatus { get; set; } = "";
}
record SkuRow(string Sku2, long Qty, double Rev, double Var);
record SkuProfitBase(string Sku, string Name, string Category, double Qty, double Revenue, double OriginalRevenue, double Material, double Outsourcing, double Machining, double Packaging, double MinPrice, double MaxPrice, double? StandardUnitCost, long RowCount, int ActiveMonths);
record SkuProductMatchSummary(long RowCount, int SkuCount);
record SalesAnalysisSummary(double Revenue, double Qty, long RowCount, int SkuCount, long MatchedRows, long VarianceRows, double ComparableRevenue, double StandardAmount, double VarianceAmount, double PremiumAmount, double DiscountAmount, double UnmatchedRevenue, double MatchedAbsoluteRevenue, double AbsoluteRevenue);
record SalesAnalysisTrend(string Ym, double Revenue, double ComparableRevenue, double StandardAmount, double VarianceAmount, double MatchedAbsoluteRevenue, double AbsoluteRevenue);
record SalesAnalysisRow(string Sku, string Name, string Category, string FinishedCategory, double Qty, double Revenue, double MatchedQty, double ComparableRevenue, double StandardAmount, double VarianceAmount, double? ActualUnitPrice, double? StandardUnitPrice, double? VarianceRate, double MatchedAbsoluteRevenue, double AbsoluteRevenue, long MatchedRows, long RowCount);
record SalesAnalysisRevenueSource(string Source, long RowCount, double Revenue, double AbsoluteRevenue);
record SalesCategoryTrend(string Category, string Ym, double? Revenue, double? Profit, long IncompleteProfitRows, double Qty, double AbsoluteRevenue, long RowCount, long UnpricedRows);
record SkuPriceImpactBase(string Sku, double WeightedQty, double CurrentPriceAmount, double PreviousPriceAmount, double PriceChangeImpact, double DiscountImpact, double NetPriceImpact, double SalesDetailRevenue, double CurrentBaselineRevenue, double PreviousBaselineRevenue, double MatchedRevenue, double AbsoluteRevenue, long MatchedRows, long RowCount, long PriceHistoryBaselineRows, long OriginalPriceFallbackRows, int PriceVersionCount);
record SkuPriceImpactTrend(string Ym, double PriceChangeImpact, double DiscountImpact, double NetPriceImpact, double MatchedRevenue, double AbsoluteRevenue);
record PriceImpactRevenueSource(string Source, long RowCount, double Revenue, double AbsoluteRevenue);
record SkuProfitExpense(double Manufacturing, double PeriodExpense);
record SkuProfitMonthlyBase(string Ym, double Revenue, double Qty, double DirectCost, int SkuCount);
record SkuProfitMonthlyExpense(string Ym, double Manufacturing, double PeriodExpense);
record TrendRow(string Ym, double StdH, double ActH);
record DiffRow(string Sku2, double Actual, double Standard);
record ProductionReceiptSummary(double OutputValue, double ReceiptQty, double DirectMaterial, double Outsourcing, double PackagingLabor, double MachiningLabor, double StandardLabor, double PriceMatchedQty, double PriceUnmatchedQty, double CostMatchedQty, double CostUnmatchedQty);
record PayrollProductionRow(string Month, string EmploymentType, double PackagingAmount, double MachiningAmount, double MachiningAttendanceHours, double PackagingAttendanceHours, long MachiningHeadcount, long PackagingHeadcount);
record PayrollLaborPool(double Amount, double AttendanceHours);
record LaborAllocationRow(string Month, string SourceGroup, string EmploymentType, string ActivityCode, string ActivityName, string CostDestination, bool IncludeInMachining, double Hours);
record ProductionEfficiencyBase(string Ym, double StandardHours, double MatchedQty, double UnmatchedQty);
record ProductionValueTrend(string Ym, double FinishedOutputValue, double FinishedDirectMaterial, double FinishedOutsourcing, double FinishedStandardLabor, double SemiOutputValue, double SemiDirectMaterial, double SemiMachiningLabor);
record CashSummary(double Income, double Payment, double Net, double ExTax, double OperatingNet, long Rows);
record CashTrendRow(string Ym, double Income, double Payment, double Net);
record CashBreakdownRow(string Name, double Income, double Payment, double Net, long RowCount);
record CashItemRow(string Name, string Category, double Income, double Payment, double Net, long RowCount);
record CashDetailRow(string Month, string Company, string Category, string Item, string Counterparty, string Summary, double Income, double Payment, double Net);
record PurchaseAnalysisSummary(
    double NetAmount, double TaxInclusiveAmount, double ReceiptAmount, double ReturnAmount,
    double InvoicedAmount, double PaymentHoldAmount, double NetQuantity, double QualityQuantity,
    long RowCount, int SupplierCount, int ItemCount, int ComparableItemCount);
record PurchaseAnalysisMonth(
    string Ym, double NetAmount, double ReceiptAmount, double ReturnAmount, double InvoicedAmount,
    int SupplierCount, int ItemCount, double? MomRate);
record PurchaseSupplierRow(
    string SupplierCode, string SupplierName, double Amount, double ReceiptAmount, double ReturnAmount,
    double InvoicedAmount, int ItemCount, int ActiveMonths, long RowCount,
    string? CurrentMonth, double CurrentAmount, string? PreviousMonth, double PreviousAmount);
record PurchasePriceRow(
    string ItemCode, string ItemName, string Specification, string Unit,
    string SupplierCode, string SupplierName, int ComparableMonths,
    string CurrentMonth, double CurrentPrice, double CurrentQuantity, int CurrentSupplierCount,
    string PreviousMonth, double PreviousPrice, double PreviousQuantity, int PreviousSupplierCount,
    double? ChangeRate, double PriceImpact, double Amount);
record CvpSkuMetric(string Sku2, long Qty, double Rev, double VarCost, double Cm, double CmRatio);
record CvpResult(
    string Period, string Company, double Revenue, double VarCost, double SalesVariableCost,
    double FixedCost, long Qty, double Contribution, double CmRatio, double? BreakevenRev, double? BreakevenQty,
    double? SafetyMargin, double UnitPrice, double UnitVar, double UnitCm, double OperatingLeverage,
    double OperatingProfit, IReadOnlyList<CvpSkuMetric> Skus, string Calculation, IReadOnlyList<string> DataSources,
    object SalesQuality);
record LlmDto(int Id, string Provider, string Model, string BaseUrl, string ApiKey, double? Temperature, int? MaxTokens, double? TopP, string? Thinking);
record EnabledDto(bool Value);
record RoleDto(string Role);
record DesignDto(
    string Question,
    string Analysis,
    bool? Refine,
    string? Instruction,
    string? CurrentHtml,
    bool? Economy,
    bool? ForceRestart,
    string? Mode,
    int[]? RetryBatches,
    string? ScreenshotDataUrl,
    int? SlideIndex,
    string[]? RepairHistory);
record DesignDraftRow(
    string Content,
    int CompletedBatches,
    int TotalBatches,
    int SourceUnits,
    int PageCount,
    string Status);
record LoginDto(string Username, string Password);
record ChangePasswordDto(string CurrentPassword, string NewPassword);
record AskDto(string Question, string? Period, string? Company, int? ConvId, string? SourcePage, string[]? Images = null);
record ReportDto(string Title, string Question, string Content, string Kind);
record BudgetDto(int Id, string Company, string AccountL1, string AccountL2, string Period, double Amount, string Submitter);
record StatusDto(string Status);
record UserDto(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string Status, string? Password);
