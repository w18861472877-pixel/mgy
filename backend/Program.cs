using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.ClientModel;
using System.Security.Principal;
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
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var connStr = builder.Configuration.GetConnectionString("Pg")
    ?? "Host=127.0.0.1;Port=5433;Database=postgres;Username=postgres;Password=postgres";
// 技能(Skill)目录：业务知识(SKILL.md + reference/*.md)存于此，运行时按需读取，改规则无需重新编译
var skillDir = builder.Configuration["Skill:Path"] ?? @"d:\mgy\mfg-cost-data";
// 设计技能(slide-skill)：B(设计)角色专用，运行时按需读取，仅注入给设计AI，不给分析AI
var designSkillFile = builder.Configuration["Design:SkillFile"] ?? @"d:\mgy\slide-skill.md";

var app = builder.Build();
app.UseCors();

// 轻量鉴权模拟：从请求头 X-User / X-Role 读取当前用户（前端 localStorage 注入），无头时默认 admin
app.Use(async (ctx, next) =>
{
    var user = ctx.Request.Headers["X-User"].FirstOrDefault();
    var role = ctx.Request.Headers["X-Role"].FirstOrDefault();
    if (!string.IsNullOrEmpty(user))
    {
        var identity = new GenericIdentity(user);
        ctx.User = new GenericPrincipal(identity, new[] { role ?? "admin" });
    }
    else
    {
        var identity = new GenericIdentity("admin");
        ctx.User = new GenericPrincipal(identity, new[] { "admin" });
    }
    await next();
});
NpgsqlConnection Db() => new(connStr);
var httpRaw = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 原生流式：超时由请求取消令牌控制

// 启动迁移：llm_config.enabled（卡片「启用」开关）、app_user.password（登录，默认 123456）
using (var initDb = Db())
    try
    {
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS enabled boolean NOT NULL DEFAULT false");
        // 多角色模型：分析角色(A) / 设计角色(B) 可各自指向不同模型服务商
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS is_analyst boolean NOT NULL DEFAULT false");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS is_designer boolean NOT NULL DEFAULT false");
        // 每模型调用参数（NULL/留空=用模型默认，不下发该字段）；thinking: auto(不下发)/enabled/disabled
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS temperature double precision");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS max_tokens integer");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS top_p double precision");
        await initDb.ExecuteAsync("ALTER TABLE llm_config ADD COLUMN IF NOT EXISTS thinking text NOT NULL DEFAULT 'auto'");
        await initDb.ExecuteAsync("ALTER TABLE app_user ADD COLUMN IF NOT EXISTS password text NOT NULL DEFAULT '123456'");
        // AI 历史对话：会话表(含滚动摘要) + 消息表(全量保留，evicted 标记是否已挤出窗口)
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_conversation(
            id serial PRIMARY KEY, title text DEFAULT '新对话', summary text DEFAULT '',
            created_at timestamp DEFAULT now(), updated_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync(@"CREATE TABLE IF NOT EXISTS ai_message(
            id serial PRIMARY KEY, conversation_id int, role text, content text,
            evicted boolean DEFAULT false, created_at timestamp DEFAULT now())");
        await initDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS idx_ai_message_conv ON ai_message(conversation_id, id)");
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
    catch { }

// ── 装配共享状态 + 启动种子模板 ──
var state = AppState.Build(app);
await BudgetEndpoints.SeedManufacturingTemplates(state);

static string NormPeriod(string? p)
{
    if (string.IsNullOrWhiteSpace(p) || p == "all") return "all";
    return Regex.IsMatch(p, @"^\d{4}(-\d{2})?$") ? p : "all";
}
static string Where(string period, string col)
{
    if (period == "all") return "1=1";
    int n = period.Length == 4 ? 4 : 7;
    return $"substring(\"{col}\",1,{n})='{period}'";
}
static string NormCompany(string? c) => string.IsNullOrWhiteSpace(c) || c == "all" ? "all" : c.Trim();
// 公司过滤片段：返回 " AND \"公司\"='X'"（单引号转义防注入），全部时返回空
static string CompanyAnd(string company, string col = "公司")
    => company == "all" ? "" : $" AND \"{col}\"='{company.Replace("'", "''")}'";

app.MapGet("/", () => Results.Ok(new { ok = true, service = "FinanceApi v0.2" }));
app.MapGet("/api/health", async () =>
{
    try { using var db = Db(); await db.ExecuteScalarAsync<int>("SELECT 1"); return Results.Ok(new { db = "ok" }); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
});
app.MapGet("/api/overview/periods", async () =>
{
    using var db = Db();
    // 取所有事实表日期列的并集，覆盖完整数据区间（销售只到 2026-04，但费用等到 2026-12）
    return Results.Ok(await db.QueryAsync<string>(@"
        SELECT DISTINCT ym FROM (
            SELECT substring(""订单时间"",1,7) ym FROM fact_sales WHERE ""订单时间"" IS NOT NULL
            UNION SELECT substring(""月份"",1,7) FROM fact_expense WHERE ""月份"" IS NOT NULL
            UNION SELECT substring(""日期"",1,7) FROM fact_finished_goods_receipt WHERE ""日期"" IS NOT NULL
            UNION SELECT substring(""日期"",1,7) FROM fact_semi_finished_receipt WHERE ""日期"" IS NOT NULL
            UNION SELECT substring(""验收/退货日"",1,7) FROM fact_outsourcing_receipt WHERE ""验收/退货日"" IS NOT NULL
            UNION SELECT substring(""月份"",1,7) FROM fact_payroll WHERE ""月份"" IS NOT NULL
        ) t WHERE ym ~ '^\d{4}-\d{2}$' ORDER BY ym DESC"));
});
// 公司/事业部切片器选项（取实际有数据的公司）
app.MapGet("/api/overview/companies", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync<string>(@"
        SELECT DISTINCT c FROM (
            SELECT ""公司"" c FROM fact_sales WHERE COALESCE(""公司"",'')<>''
            UNION SELECT ""公司"" FROM fact_expense WHERE COALESCE(""公司"",'')<>''
        ) t ORDER BY c"));
});

static string QuoteIdent(string ident) => "\"" + (ident ?? "").Replace("\"", "\"\"") + "\"";
static string TableCnName(string table) => table switch
{
    "fact_sales" => "销售明细",
    "fact_standard_cost" => "标准成本",
    "fact_finished_goods_receipt" => "成品入库(实际)",
    "fact_semi_finished_receipt" => "半成品入库",
    "fact_semi_finished_cost" => "半成品成本BOM",
    "fact_outsourcing_receipt" => "委外进货",
    "fact_payroll" => "薪资明细",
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

app.MapGet("/api/detail/tables", async () =>
{
    using var db = Db();
    var rows = await db.QueryAsync(@"
        SELECT
            t.table_name AS name,
            COALESCE(obj_description(c.oid, 'pg_class'), '') AS comment,
            GREATEST(COALESCE(s.n_live_tup, 0), COALESCE(c.reltuples, 0))::bigint AS row_count,
            COUNT(cols.column_name)::int AS column_count
        FROM information_schema.tables t
        JOIN pg_namespace n ON n.nspname = t.table_schema
        JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = t.table_name
        LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
        LEFT JOIN information_schema.columns cols
            ON cols.table_schema = t.table_schema
           AND cols.table_name = t.table_name
        WHERE t.table_schema = 'public' AND t.table_type = 'BASE TABLE'
        GROUP BY t.table_name, c.oid, s.n_live_tup, c.reltuples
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
            category = TableCategory(name)
        };
    });

    return Results.Ok(result);
});

app.MapGet("/api/detail/preview", async (string table, int? page, int? pageSize) =>
{
    if (string.IsNullOrWhiteSpace(table)) return Results.BadRequest(new { message = "请选择数据表" });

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
        ORDER BY ordinal_position", new { table }))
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

// ============ 经营概览 ============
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
    double cost = mat + os + mac + pak, gross = rev - cost;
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
    // 期间费用只取营业类三科目（制造/管理/销售）；营业外收支、税金及附加、资产减值、财务费用属线下/营业外项，不计入营业利润
    double mfg = E("制造费用"), adm = E("管理费用"), sell = E("销售费用"), expTot = mfg + adm + sell;
    double tax = E("营业税金及附加"), fin = E("财务费用"), impair = E("资产减值损失"), nonOpIncome = E("营业外收入"), nonOpExpense = E("营业外支出");
    double op = gross - expTot;
    double net = op - tax - fin - impair + nonOpIncome - nonOpExpense;
    double grossMargin = rev == 0 ? 0 : gross / rev;
    double operatingMargin = rev == 0 ? 0 : op / rev;
    double netMargin = rev == 0 ? 0 : net / rev;
    double expenseRatio = rev == 0 ? 0 : expTot / rev;
    double healthScore =
        (grossMargin >= 0.25 ? 30 : grossMargin > 0 ? Math.Max(0, grossMargin / 0.25 * 30) : 0) +
        (netMargin >= 0.08 ? 30 : netMargin > 0 ? Math.Max(0, netMargin / 0.08 * 30) : 0) +
        (expenseRatio <= 0.20 ? 20 : Math.Max(0, (1 - Math.Min(expenseRatio, 0.50) - 0.20) / 0.30 * 20)) +
        (os == 0 || cost == 0 ? 20 : Math.Max(0, (1 - Math.Min(os / cost, 0.60) / 0.60) * 20));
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
        new { label = "营业税金及附加", amount = tax, polarity = "down" },
        new { label = "财务费用", amount = fin, polarity = "down" },
        new { label = "资产减值损失", amount = impair, polarity = "down" },
        new { label = "营业外收入", amount = nonOpIncome, polarity = "up" },
        new { label = "营业外支出", amount = nonOpExpense, polarity = "down" },
        new { label = "净利润", amount = net, polarity = net >= 0 ? "up" : "down", subtotal = true }
    };
    return new()
    {
        ["period"] = period, ["revenue"] = rev, ["qty"] = (long)s.qty,
        ["cost"] = new { material = mat, outsourcing = os, machining = mac, packaging = pak, total = cost },
        ["grossProfit"] = gross, ["grossMargin"] = grossMargin,
        ["expense"] = new Dictionary<string, double> { ["制造费用"] = mfg, ["管理费用"] = adm, ["销售费用"] = sell, ["营业税金及附加"] = tax, ["财务费用"] = fin, ["资产减值损失"] = impair, ["营业外收入"] = nonOpIncome, ["营业外支出"] = nonOpExpense, ["total"] = expTot },
        ["expenseBreakdown"] = expenseBreakdown,
        ["belowOperating"] = belowOperating,
        ["operatingProfit"] = op, ["operatingMargin"] = operatingMargin,
        ["netProfit"] = net, ["netMargin"] = netMargin,
        ["outsourcingRatio"] = cost == 0 ? 0 : os / cost,
        ["healthScore"] = Math.Round(Math.Max(0, Math.Min(100, healthScore)), 1),
        ["productLine"] = pl, ["company"] = co
    };
}
app.MapGet("/api/overview", async (string? period, string? company) =>
{
    try { using var db = Db(); return Results.Ok(await ComputeOverview(db, NormPeriod(period), NormCompany(company))); }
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

        string? ResolveInventoryPeriod(string requested)
        {
            if (requested == "all") return invPeriods.LastOrDefault();
            if (Regex.IsMatch(requested, @"^\d{4}$"))
                return invPeriods.Where(x => x.StartsWith(requested + "-")).LastOrDefault();
            if (Regex.IsMatch(requested, @"^\d{4}-\d{2}$"))
            {
                if (invPeriods.Contains(requested)) return requested;
                return invPeriods.Where(x => string.CompareOrdinal(x, requested) <= 0).LastOrDefault();
            }
            return invPeriods.LastOrDefault();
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

        var anchor = ResolveInventoryPeriod(p) ?? invPeriods.Last();
        var momPeriod = ResolveInventoryPeriod(PrevMonth(anchor));
        var yearStartPeriod = invPeriods.FirstOrDefault(x => x.StartsWith(anchor[..4] + "-"));
        var currentSnapshot = await BuildInventorySnapshot(anchor);
        var momSnapshot = string.IsNullOrWhiteSpace(momPeriod) ? null : await BuildInventorySnapshot(momPeriod);
        var yearStartSnapshot = string.IsNullOrWhiteSpace(yearStartPeriod) ? null : await BuildInventorySnapshot(yearStartPeriod);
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
            WHERE {whf}
            ORDER BY Amt DESC")).Select(r => new { code = r.Code, name = r.Name, wh = r.Wh, type = r.Type, q30 = r.Q30, q3090 = r.Q3090, q90180 = r.Q90180, q180360 = r.Q180360, q360 = r.Q360, qty = r.Qty, b30 = r.B30, b3090 = r.B3090, b90180 = r.B90180, b180360 = r.B180360, b360 = r.B360, amt = r.Amt });
        return Results.Ok(new
        {
            period = anchor,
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
            staleTop
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

app.MapGet("/api/cvp", async (string? period, string? company) =>
{
    try
    {
        period = NormPeriod(period); var company2 = NormCompany(company); using var db = Db();
        var sw = Where(period, "订单时间"); var ew = Where(period, "月份");
        var sc = CompanyAnd(company2); var ec = CompanyAnd(company2);
        var s = await db.QuerySingleAsync($@"SELECT COALESCE(SUM(""销售价格""),0)::float8 rev,
            COALESCE(SUM(""直接材料""+""委外加工""+""包装人工""+""机加人工""),0)::float8 var, COALESCE(SUM(""数量""),0)::bigint qty
            FROM fact_sales WHERE {sw}{sc}");
        double rev = s.rev, varc = s.var; long qty = s.qty;
        double fixedCost = await db.ExecuteScalarAsync<double>($@"SELECT COALESCE(SUM(""金额""),0)::float8 FROM fact_expense WHERE {ew}{ec} AND ""一级科目"" IN ('制造费用','管理费用','销售费用')");
        double contrib = rev - varc, cmR = rev == 0 ? 0 : contrib / rev;
        double beRev = cmR == 0 ? 0 : fixedCost / cmR;
        double price = qty == 0 ? 0 : rev / qty, uVar = qty == 0 ? 0 : varc / qty, uCm = price - uVar;
        double beQty = uCm == 0 ? 0 : fixedCost / uCm;
        double op = contrib - fixedCost;
        var skus = (await db.QueryAsync<SkuRow>($@"SELECT ""SKU2"" Sku2, SUM(""数量"")::bigint Qty,
            SUM(""销售价格"")::float8 Rev, SUM(""直接材料""+""委外加工""+""包装人工""+""机加人工"")::float8 Var
            FROM fact_sales WHERE {sw}{sc} GROUP BY ""SKU2"" ORDER BY Rev DESC LIMIT 12"))
            .Select(r => new { sku2 = r.Sku2, qty = r.Qty, rev = r.Rev, varCost = r.Var, cm = r.Rev - r.Var, cmRatio = r.Rev == 0 ? 0 : (r.Rev - r.Var) / r.Rev });
        return Results.Ok(new
        {
            period, revenue = rev, varCost = varc, fixedCost, qty, contribution = contrib, cmRatio = cmR,
            breakevenRev = beRev, breakevenQty = beQty,
            safetyMargin = rev == 0 ? 0 : (rev - beRev) / rev,
            unitPrice = price, unitVar = uVar, unitCm = uCm,
            operatingLeverage = op == 0 ? 0 : contrib / op, operatingProfit = op,
            skus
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
        var fw = Where(period, "日期"); var ow = Where(period, "验收/退货日");
        // 实际成本 & 单位成本（成品入库）
        var act = await db.QuerySingleAsync($@"SELECT COALESCE(SUM(""生产成本""),0)::float8 cost,
            COALESCE(SUM(""生产入库""),0)::float8 qty, COALESCE(SUM(""材料成本""),0)::float8 mat,
            COALESCE(SUM(""人工成本""),0)::float8 lab, COALESCE(SUM(""制造费用""),0)::float8 ovh, COALESCE(SUM(""加工费用""),0)::float8 osc
            FROM fact_finished_goods_receipt WHERE {fw}");
        double aCost = act.cost, aQty = act.qty;
        // 标准 vs 实际（同一匹配行集，口径一致）
        var std = await db.QuerySingleAsync($@"SELECT
            COALESCE(SUM(r.""生产入库"" * c.""单位成本""),0)::float8 stdcost,
            COALESCE(SUM(r.""材料成本""+r.""人工成本""+r.""加工费用""),0)::float8 actcost,  -- 主成本口径(不含制造费用)，与标准对齐
            COALESCE(SUM(r.""生产入库"" * c.""直接材料""),0)::float8 stdmat,
            COALESCE(SUM(r.""材料成本""),0)::float8 actmat,
            COALESCE(SUM(r.""生产入库"" * (c.""机加人工""+c.""包装人工"")),0)::float8 stdlab,
            COALESCE(SUM(r.""人工成本""),0)::float8 actlab,
            COALESCE(SUM(r.""生产入库"" * c.""委外加工""),0)::float8 stdosc,
            COALESCE(SUM(r.""加工费用""),0)::float8 actosc
            FROM fact_finished_goods_receipt r JOIN fact_standard_cost c ON r.""SKU2""=c.""SKU2"" WHERE {fw.Replace("\"日期\"", "r.\"日期\"")}");
        double sCost = std.stdcost, mCost = std.actcost;
        // 机加效率（按月）；按所选期间过滤半成品入库(日期)与机加组工时(月份)
        var shW = Where(period, "日期").Replace("\"日期\"", "r.\"日期\"");
        var ahW = Where(period, "月份");
        var trend = (await db.QueryAsync<TrendRow>($@"
            WITH std AS (SELECT ""元件品号"" cc, SUM(""单位工时"") hpu FROM dim_standard_hours GROUP BY 1),
            sh AS (SELECT substring(r.""日期"",1,7) ym, SUM(r.""生产入库""*COALESCE(std.hpu,0))::float8 sh
                   FROM fact_semi_finished_receipt r LEFT JOIN std ON r.""产品品号""=std.cc WHERE {shW} GROUP BY 1),
            ah AS (SELECT substring(""月份"",1,7) ym, SUM(""总工时"")::float8 ah FROM fact_payroll
                   WHERE ""分组""='机加组' AND ""归集"" LIKE '生产-直接人工%' AND {ahW} GROUP BY 1)
            SELECT COALESCE(sh.ym,ah.ym) Ym, COALESCE(sh.sh,0) StdH, COALESCE(ah.ah,0) ActH
            FROM sh FULL JOIN ah ON sh.ym=ah.ym WHERE COALESCE(sh.ym,ah.ym) IS NOT NULL ORDER BY Ym"))
            .Select(r => new { ym = r.Ym, stdH = r.StdH, actH = r.ActH, util = r.ActH == 0 ? 0 : r.StdH / r.ActH }).ToList();
        // 头条利用率只在「既有产出标准工时、又有实际工时」的重叠月聚合，避免单边月份(如有工时无产出)拉低
        var ovlap = trend.Where(t => t.stdH > 0 && t.actH > 0).ToList();
        double totStd = ovlap.Sum(t => t.stdH), totAct = ovlap.Sum(t => t.actH);
        // 委外报废：报废件数/验收件数只能从委外进货表本身汇总，
        // 扣款金额再单独关联已按元件品号归并后的单位成本，避免 BOM 多行放大统计结果。
        var scrap = await db.QuerySingleAsync($@"SELECT
            COALESCE(SUM(o.""报废数量""),0)::float8 scrap,
            COALESCE(SUM(o.""验收/退货数量""),0)::float8 recv
            FROM fact_outsourcing_receipt o
            WHERE {ow}");
        var scrapDeduct = await db.ExecuteScalarAsync<double>($@"
            WITH cost AS (
                SELECT
                    ""元件品号"",
                    MAX(""合计"")::float8 unit_cost
                FROM fact_semi_finished_cost
                GROUP BY ""元件品号""
            )
            SELECT COALESCE(SUM(o.""报废数量"" * COALESCE(c.unit_cost, 0)),0)::float8
            FROM fact_outsourcing_receipt o
            LEFT JOIN cost c ON o.""品号"" = c.""元件品号""
            WHERE {ow}");
        double scrapQ = scrap.scrap, recvQ = scrap.recv;
        // 成本差异 TOP SKU
        var diff = (await db.QueryAsync<DiffRow>($@"SELECT r.""SKU2"" Sku2,
            (SUM(r.""材料成本""+r.""人工成本""+r.""加工费用"")/NULLIF(SUM(r.""生产入库""),0))::float8 Actual,
            MAX(c.""单位成本"")::float8 Standard
            FROM fact_finished_goods_receipt r JOIN fact_standard_cost c ON r.""SKU2""=c.""SKU2""
            WHERE {fw.Replace("\"日期\"", "r.\"日期\"")} GROUP BY r.""SKU2""
            HAVING MAX(c.""单位成本"")>0 AND SUM(r.""生产入库"")>0
            ORDER BY (SUM(r.""材料成本""+r.""人工成本""+r.""加工费用"")/NULLIF(SUM(r.""生产入库""),0)-MAX(c.""单位成本""))/MAX(c.""单位成本"") DESC LIMIT 10"))
            .Select(r => new { sku2 = r.Sku2, actual = r.Actual, standard = r.Standard, diffRate = r.Standard == 0 ? 0 : (r.Actual - r.Standard) / r.Standard });
        return Results.Ok(new
        {
            period,
            unitCost = aQty == 0 ? 0 : aCost / aQty,
            actualCost = mCost, standardCost = sCost,
            costDiffRate = sCost == 0 ? 0 : (mCost - sCost) / sCost,
            utilization = totAct == 0 ? 0 : totStd / totAct,
            scrapQty = scrapQ, scrapRate = recvQ == 0 ? 0 : scrapQ / recvQ, scrapDeduct = scrapDeduct,
            variance = new[] {
                new{ name="直接材料", std=(double)std.stdmat, act=(double)std.actmat },
                new{ name="人工", std=(double)std.stdlab, act=(double)std.actlab },
                new{ name="委外加工", std=(double)std.stdosc, act=(double)std.actosc }
            },
            trend, diffTop = diff
        });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// ============ 大模型配置 ============
app.MapGet("/api/llm", async () => { using var db = Db(); return Results.Ok(await db.QueryAsync("SELECT id, provider, model, base_url, CASE WHEN api_key='' THEN '' ELSE '****' END api_key_masked, is_default, is_analyst, is_designer, enabled, status, temperature, max_tokens, top_p, thinking FROM llm_config ORDER BY id")); });
app.MapPost("/api/llm", async (LlmDto d) =>
{
    using var db = Db();
    var th = d.Thinking == "enabled" || d.Thinking == "disabled" ? d.Thinking : "auto";
    var p = new { d.Id, d.Provider, d.Model, d.BaseUrl, d.ApiKey, d.Temperature, d.MaxTokens, d.TopP, Thinking = th };
    if (d.Id > 0) await db.ExecuteAsync("UPDATE llm_config SET provider=@Provider,model=@Model,base_url=@BaseUrl,api_key=CASE WHEN @ApiKey='' THEN api_key ELSE @ApiKey END,temperature=@Temperature,max_tokens=@MaxTokens,top_p=@TopP,thinking=@Thinking,status='未测试' WHERE id=@Id", p);
    else await db.ExecuteAsync("INSERT INTO llm_config(provider,model,base_url,api_key,temperature,max_tokens,top_p,thinking) VALUES(@Provider,@Model,@BaseUrl,@ApiKey,@Temperature,@MaxTokens,@TopP,@Thinking)", p);
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/llm/{id}/default", async (int id) => { using var db = Db(); await db.ExecuteAsync("UPDATE llm_config SET is_default=(id=@id), enabled=CASE WHEN id=@id THEN true ELSE enabled END", new { id }); return Results.Ok(new { ok = true }); });
// 指派角色模型：role=analyst(分析A) / designer(设计B)，独占设置并自动启用
app.MapPost("/api/llm/{id}/role", async (int id, RoleDto d) =>
{
    var col = d.Role == "designer" ? "is_designer" : d.Role == "analyst" ? "is_analyst" : null;
    if (col == null) return Results.BadRequest(new { ok = false, message = "role 必须为 analyst 或 designer" });
    using var db = Db();
    await db.ExecuteAsync($"UPDATE llm_config SET {col}=(id=@id), enabled=CASE WHEN id=@id THEN true ELSE enabled END", new { id });
    return Results.Ok(new { ok = true });
});
app.MapPost("/api/llm/{id}/enabled", async (int id, EnabledDto d) => { using var db = Db(); await db.ExecuteAsync("UPDATE llm_config SET enabled=@v WHERE id=@id", new { id, v = d.Value }); return Results.Ok(new { ok = true }); });
app.MapDelete("/api/llm/{id}", async (int id) => { using var db = Db(); await db.ExecuteAsync("DELETE FROM llm_config WHERE id=@id", new { id }); return Results.Ok(new { ok = true }); });
app.MapPost("/api/llm/{id}/test", async (int id) =>
{
    using var db = Db();
    var c = await db.QueryFirstOrDefaultAsync("SELECT base_url, api_key, model FROM llm_config WHERE id=@id", new { id });
    if (c == null) return Results.NotFound(new { ok = false, message = "模型不存在" });
    if (string.IsNullOrWhiteSpace((string)c.api_key))
    { await db.ExecuteAsync("UPDATE llm_config SET status='未配置Key' WHERE id=@id", new { id }); return Results.Ok(new { ok = false, status = "未配置Key", message = "请先填写 API Key" }); }
    try
    {
        using var client = BuildChatClient((string)c.base_url, (string)c.api_key, (string)c.model);
        var r = await client.GetResponseAsync(new List<ChatMessage> { new(ChatRole.User, "请只回复两个字：正常") }, new ChatOptions { ModelId = (string)c.model, MaxOutputTokens = 32 });
        await db.ExecuteAsync("UPDATE llm_config SET status='正常' WHERE id=@id", new { id });
        return Results.Ok(new { ok = true, status = "正常", message = "连通正常", reply = Trunc(r.Text, 80) });
    }
    catch (Exception ex)
    { await db.ExecuteAsync("UPDATE llm_config SET status='连接失败' WHERE id=@id", new { id }); return Results.Ok(new { ok = false, status = "连接失败", message = ex.Message }); }
});

// ============ AI 分析 ============
// ===== 技能(Skill)渐进披露：业务知识全部存于 SKILL.md + reference/*.md，运行时按需读取；改规则只改文件、无需重新编译 =====
string SkillFile(params string[] parts) => Path.Combine(new[] { skillDir }.Concat(parts).ToArray());
// 解析 SKILL.md：YAML frontmatter 的 name/description（L1 常驻摘要）+ 正文（L2 完整方法论）
(string name, string desc, string body) LoadSkill()
{
    try
    {
        var md = File.ReadAllText(SkillFile("SKILL.md"));
        var m = Regex.Match(md, @"^﻿?---\s*\r?\n(.*?)\r?\n---\s*\r?\n(.*)$", RegexOptions.Singleline);
        if (!m.Success) return ("mfg-cost-data", "", md.Trim());
        var fm = m.Groups[1].Value;
        string name = Regex.Match(fm, @"(?m)^name:\s*(.+?)\s*$").Groups[1].Value.Trim();
        string desc = Regex.Match(fm, @"(?m)^description:\s*(.+?)\s*$").Groups[1].Value.Trim();
        return (string.IsNullOrEmpty(name) ? "mfg-cost-data" : name, desc, m.Groups[2].Value.Trim());
    }
    catch (Exception ex) { return ("mfg-cost-data", "读取技能失败: " + ex.Message, ""); }
}
// L2：返回 SKILL.md 完整正文
string ReadSkillBody()
{
    var (_, _, body) = LoadSkill();
    return string.IsNullOrWhiteSpace(body) ? "ERROR: SKILL.md 正文为空或读取失败" : body;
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
// L1 系统提示词（常驻、极小）：仅技能元数据 + 渐进披露纪律；完整方法论/口径靠 read_skill 按需加载，不在代码里硬编码
string AiSys()
{
    var (name, desc, _) = LoadSkill();
    return $@"你是一家汽车外饰件代工(OEM)工厂的经营分析助手。你的业务方法论、指标口径、判断标尺、输出范式与字段级数据字典，全部封装在一个名为「{name}」的技能里，通过工具按需加载——不要凭记忆臆断口径，一切以技能内容为准。
技能简介：{desc}

【渐进披露 · 使用纪律】
1. 收到分析类问题，先调用 read_skill 加载该技能的完整方法论与口径，并严格按其『输出范式』组织回答、按其『核心业务口径』取数后再下结论。
2. 需要某张表的字段含义/取值/关联键时，调用 list_skill_references 看有哪些字典，再用 read_skill_reference(file) 读取（如 dimensions.md / facts.md）。
3. 取数用只读数据库工具：list_tables / get_table_schema / run_sql。本库为中文列名，SQL 中列名必须加双引号（如 ""销售价格""、""订单时间""）；年月是文本列，按年 substring(列,1,4)='2026'、按月 substring(列,1,7)='2026-04'；金额单位元，自行换算万/亿；只读，禁止任何写操作。
4. 复杂且可拆分的大任务（如同时诊断成本/效率/库存/回款、逐产品线深挖），可调用 dispatch_subagents 一次派出≤8个子代理并行执行，再汇总；简单问题自己查，不要滥用。
不得编造数据；需要具体数字时务必查库求证。下方【实时经营数据】只是起点摘要，更多维度请自行查询。";
}

// 组装最终发给模型的消息：系统提示 + 历史摘要 + 最近完整轮次 + 本轮(问题+实时数据)
List<ChatMessage> BuildMsgsH(string summaryNote, List<ChatMessage> turns, string question, string ctx)
{
    var list = new List<ChatMessage> { new(ChatRole.System, AiSys()) };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new ChatMessage(ChatRole.System, summaryNote));
    list.AddRange(turns);
    list.Add(new ChatMessage(ChatRole.User, question + "\n\n【实时经营数据】\n" + ctx));
    return list;
}

// 确保会话存在（无则按首个问题建标题）
async Task<int> EnsureConversation(NpgsqlConnection db, int convId, string question)
{
    if (convId > 0 && await db.ExecuteScalarAsync<int?>("SELECT id FROM ai_conversation WHERE id=@convId", new { convId }) != null)
        return convId;
    string title = Regex.Replace(question ?? "", @"\s+", " ").Trim();
    title = title.Length == 0 ? "新对话" : (title.Length > 30 ? title.Substring(0, 30) : title);
    return await db.ExecuteScalarAsync<int>("INSERT INTO ai_conversation(title) VALUES(@title) RETURNING id", new { title });
}

// 窗口上下文管理：从最新往回累计 ≤80000 字符；超额老轮挤出、压成 ≤200 字并入摘要（成本恒定、不硬忘）
async Task<(string summaryNote, List<ChatMessage> turns)> BuildHistory(NpgsqlConnection db, int convId)
{
    const int BUDGET = 80000, DIGEST = 200;
    if (convId <= 0) return ("", new List<ChatMessage>());
    var conv = await db.QueryFirstOrDefaultAsync("SELECT summary FROM ai_conversation WHERE id=@convId", new { convId });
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
    ["fact_payroll"] = "薪资明细", ["fact_expense"] = "期间费用", ["fact_cash_flow"] = "资金流水", ["fact_inventory_aging"] = "存货库龄",
    ["fact_raw_material_inventory"] = "原材料进销存", ["fact_semi_finished_inventory"] = "半成品进销存", ["fact_finished_goods_inventory"] = "成品进销存",
    ["dim_date"] = "日期维度", ["dim_company"] = "事业部", ["dim_warehouse"] = "仓库", ["dim_inventory_category"] = "存货类别",
    ["dim_product"] = "成品SKU", ["dim_standard_hours"] = "半成品单位工时", ["dim_outsourcing_price"] = "委外工艺单价", ["dim_outsourcing_weight"] = "委外子件重量",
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
var aiTools = new List<AITool>
{
    AIFunctionFactory.Create(ReadSkillBody, "read_skill", "加载本业务技能(mfg-cost-data)的完整方法论：公司背景、指标体系与判断标尺、下钻归因框架、输出范式、核心业务口径与SQL规则。做分析前先调用。"),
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

// 组装原生 OpenAI 兼容消息列表（系统+摘要+历史+本轮）
List<Dictionary<string, object?>> RawMsgs(string summaryNote, List<ChatMessage> turns, string question, string ctx)
{
    var list = new List<Dictionary<string, object?>> { new() { ["role"] = "system", ["content"] = AiSys() } };
    if (!string.IsNullOrEmpty(summaryNote)) list.Add(new() { ["role"] = "system", ["content"] = summaryNote });
    foreach (var t in turns) list.Add(new() { ["role"] = t.Role == ChatRole.User ? "user" : "assistant", ["content"] = t.Text });
    list.Add(new() { ["role"] = "user", ["content"] = question + "\n\n【实时经营数据】\n" + ctx });
    return list;
}

// 工具定义（主代理与子代理共用）：技能三件套(渐进披露) + 数据库三件套(只读取数)
object[] DbToolDefs() => new object[]
{
    new { type = "function", function = new { name = "read_skill", description = "加载本业务技能的完整方法论与口径(公司背景/指标标尺/归因框架/输出范式/核心口径/SQL规则)，做分析前先调用", parameters = new { type = "object", properties = new { }, required = Array.Empty<string>() } } },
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

string SubSys()
{
    var (name, _, _) = LoadSkill();
    return $@"你是经营分析子代理，独立完成主代理交给你的一个子任务。
口径来源：调用 read_skill 加载「{name}」技能的方法论与口径，需要字段含义时用 list_skill_references / read_skill_reference 查字典——按技能口径取数，不要臆断。
取数工具：list_tables / get_table_schema / run_sql，可多轮自由查询（中文列名加双引号；年月文本列用 substring(列,1,7)='2026-04'；只读）。
聚焦你的子任务，查实数据后给出有数字支撑的简明结论（可含关键明细），不要展开成完整四段式报告，控制在要点范围内。";
}

// 子代理：非流式，拥有完整数据库工具(无 dispatch，不能再派子代理)，自主多轮取数后返回结论文本
async Task<string> RunSubagent(string baseUrl, string apiKey, string model, string task, string sharedCtx, Dictionary<string, object?> extra, CancellationToken ct)
{
    const int SUB_MAX = 20;
    var subTools = DbToolDefs();
    var msgs = new List<Dictionary<string, object?>>
    {
        new() { ["role"] = "system", ["content"] = SubSys() },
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

// 原生流式 Agent(OpenAI 兼容)：实时透出 reasoning(思考) 与 content(答案)，手动跑工具循环；支持派发子代理；返回最终答案文本
async Task<string> StreamOpenAiAgent(string baseUrl, string apiKey, string model, List<Dictionary<string, object?>> msgs, string sharedCtx, Dictionary<string, object?> extra, Func<object, Task> send, CancellationToken ct)
{
    const int MAX_ROUNDS = 24;
    object tools = DbToolDefs().Append(
        new { type = "function", function = new { name = "dispatch_subagents", description = "复杂且可拆分为多个独立子分析的大任务时，一次派出最多8个子代理并行执行；每个子代理拥有完整数据库工具、独立取数并返回结论，最后由你汇总。简单问题请自己查、不要滥用。", parameters = new { type = "object", properties = new { tasks = new { type = "array", items = new { type = "string" }, description = "子任务描述列表(1-8条，每条独立、自包含)" } }, required = new[] { "tasks" } } } }
    ).ToArray();

    // 发一次流式请求：实时透出 reasoning/content，累积工具调用；withTools=false 时强制收尾不再调工具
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
            if ((delta.TryGetProperty("reasoning_content", out var rc) || delta.TryGetProperty("reasoning", out rc)) && rc.ValueKind == JsonValueKind.String)
            { var s = rc.GetString(); if (!string.IsNullOrEmpty(s)) await send(new { reasoning = s }); }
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

// 组装喂给模型的实时经营上下文（概览 + 生产成本差异 + 机加效率 + 库存 + 产品线）
async Task<string> BuildContext(NpgsqlConnection db, string period, string company, Dictionary<string, object> ov)
{
    double rev = (double)ov["revenue"], gp = (double)ov["grossProfit"], gm = (double)ov["grossMargin"],
           op = (double)ov["operatingProfit"], opm = (double)ov["operatingMargin"];
    var cost = (dynamic)ov["cost"]; var exp = (Dictionary<string, double>)ov["expense"];
    long qty = (long)ov["qty"];
    double os = (double)cost.outsourcing, ctot = (double)cost.total;
    var sb = new StringBuilder();
    sb.AppendLine($"期间：{(period == "all" ? "全部" : period)}；公司/事业部：{(company == "all" ? "全部" : company)}（生产/库存口径不含公司维度）");
    sb.AppendLine($"销售收入 {rev / 1e4:F1}万；销量 {qty:N0}件；销售成本 {ctot / 1e4:F1}万(直接材料{(double)cost.material / 1e4:F1}/委外加工{os / 1e4:F1}/机加人工{(double)cost.machining / 1e4:F1}/包装人工{(double)cost.packaging / 1e4:F1})；委外占成本 {(ctot == 0 ? 0 : os / ctot):P1}。");
    sb.AppendLine($"毛利 {gp / 1e4:F1}万，毛利率 {gm:P1}；期间费用 {exp["total"] / 1e4:F1}万(制造{exp["制造费用"] / 1e4:F1}/管理{exp["管理费用"] / 1e4:F1}/销售{exp["销售费用"] / 1e4:F1})；营业利润 {op / 1e4:F1}万，营业利润率 {opm:P1}。");
    var sw = Where(period, "订单时间"); var sc = CompanyAnd(company);
    var plTop = (await db.QueryAsync<NameVal>($@"SELECT COALESCE(NULLIF(""产品类别"",''),'未分类') Name, COALESCE(SUM(""销售价格""),0)::float8 Value FROM fact_sales WHERE {sw}{sc} GROUP BY ""产品类别"" ORDER BY Value DESC LIMIT 4")).ToList();
    if (plTop.Count > 0) sb.AppendLine("产品线Top：" + string.Join("，", plTop.Select(x => $"{x.Name} {x.Value / 1e4:F0}万")));
    var fwr = Where(period, "日期").Replace("\"日期\"", "r.\"日期\"");
    var pc = await db.QuerySingleAsync($@"SELECT
        COALESCE(SUM(r.""生产入库""*c.""单位成本""),0)::float8 std,
        COALESCE(SUM(r.""材料成本""+r.""人工成本""+r.""加工费用""),0)::float8 act,
        COALESCE(SUM(r.""生产入库""),0)::float8 qty
        FROM fact_finished_goods_receipt r JOIN fact_standard_cost c ON r.""SKU2""=c.""SKU2"" WHERE {fwr}");
    double pstd = pc.std, pact = pc.act, pqty = pc.qty;
    if (pqty > 0) sb.AppendLine($"成品入库 {pqty:N0}件；实际主成本(料+工+委外) {pact / 1e4:F1}万 vs 标准 {pstd / 1e4:F1}万，成本差异率 {(pstd == 0 ? 0 : (pact - pstd) / pstd):P1}(>0为超支)。");
    var shW = Where(period, "日期").Replace("\"日期\"", "r.\"日期\"");
    var ahW = Where(period, "月份");
    double util = await db.ExecuteScalarAsync<double>($@"
        WITH std AS (SELECT ""元件品号"" cc, SUM(""单位工时"") hpu FROM dim_standard_hours GROUP BY 1),
        sh AS (SELECT substring(r.""日期"",1,7) ym, SUM(r.""生产入库""*COALESCE(std.hpu,0))::float8 sh FROM fact_semi_finished_receipt r LEFT JOIN std ON r.""产品品号""=std.cc WHERE {shW} GROUP BY 1),
        ah AS (SELECT substring(""月份"",1,7) ym, SUM(""总工时"")::float8 ah FROM fact_payroll WHERE ""分组""='机加组' AND ""归集"" LIKE '生产-直接人工%' AND {ahW} GROUP BY 1)
        SELECT COALESCE(SUM(sh.sh)/NULLIF(SUM(ah.ah),0),0)::float8 FROM sh JOIN ah ON sh.ym=ah.ym");
    if (util > 0) sb.AppendLine($"机加产能利用率(重叠月) {util:P1}（标准工时÷实际工时，越接近/超过100%越高效）。");
    var inv = await db.QuerySingleAsync(@"SELECT
        COALESCE(SUM(""30日以内库存金额""+""30 至 60日库存金额""+""60 至 90日库存金额""+""90 至 180日库存金额""+""180 至 360日库存金额""+""360日以上库存金额""),0)::float8 total,
        COALESCE(SUM(""180 至 360日库存金额""+""360日以上库存金额""),0)::float8 stale
        FROM fact_inventory_aging");
    double itot = inv.total, istale = inv.stale;
    sb.AppendLine($"存货合计 {itot / 1e4:F1}万(全库快照)，呆滞(>180天) {istale / 1e4:F1}万，呆滞率 {(itot == 0 ? 0 : istale / itot):P1}。");
    return sb.ToString();
}

async Task<(string period, Dictionary<string, object> ov, string ctx)> PrepAi(NpgsqlConnection db, string? askPeriod, string? askCompany)
{
    var periods = (await db.QueryAsync<string>("SELECT DISTINCT substring(\"订单时间\",1,7) ym FROM fact_sales WHERE \"订单时间\" IS NOT NULL ORDER BY ym DESC")).ToList();
    string period = string.IsNullOrEmpty(askPeriod) ? (periods.FirstOrDefault() ?? "all") : NormPeriod(askPeriod);
    string company = NormCompany(askCompany);
    var ov = await ComputeOverview(db, period, company);
    return (period, ov, await BuildContext(db, period, company, ov));
}

string RuleFromOv(string period, Dictionary<string, object> ov)
{
    double rev = (double)ov["revenue"], op = (double)ov["operatingProfit"], gm = (double)ov["grossMargin"], opm = (double)ov["operatingMargin"];
    var cost = (dynamic)ov["cost"]; var exp = (Dictionary<string, double>)ov["expense"];
    return RuleAnalysis(period, rev, op, gm, opm, cost, exp);
}

// 按角色挑选模型：analyst(分析A)/designer(设计B) 优先各自指派的模型，未指派则回退到默认模型
async Task<dynamic?> PickModel(NpgsqlConnection db, string role)
{
    string col = role == "designer" ? "is_designer" : "is_analyst";
    return await db.QueryFirstOrDefaultAsync($"SELECT * FROM llm_config WHERE {col}=true AND api_key<>'' LIMIT 1")
        ?? await db.QueryFirstOrDefaultAsync("SELECT * FROM llm_config WHERE is_default=true AND api_key<>'' LIMIT 1");
}

// 加载设计技能(slide-skill)正文：作为设计(B)角色的系统提示词，运行时读取、改文件即生效
string LoadDesignSkill()
{
    try
    {
        var md = File.ReadAllText(designSkillFile);
        return string.IsNullOrWhiteSpace(md) ? "你是资深财务研报设计师，把分析结论排成 16:9 幻灯片(若干 <section class=\"slide\">)。" : md.Trim();
    }
    catch (Exception ex) { return "（设计技能读取失败，按通用规则设计）错误：" + ex.Message; }
}

app.MapPost("/api/ai/analyze", async (AskDto ask) =>
{
    try
    {
        using var db = Db();
        var (period, ov, ctx) = await PrepAi(db, ask.Period, ask.Company);
        int convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question);
        var (summaryNote, turns) = await BuildHistory(db, convId);
        var def = await PickModel(db, "analyst");
        string answer, model;
        if (def != null)
        {
            model = (string)def.provider + "/" + (string)def.model;
            try
            {
                using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
                var r = await client.GetResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, ctx), AgentOpts((string)def.model));
                answer = string.IsNullOrWhiteSpace(r.Text) ? "(空)" : r.Text;
            }
            catch (Exception ex) { answer = "调用大模型失败，已回退到规则分析。\n\n" + RuleFromOv(period, ov) + "\n\n(错误: " + ex.Message + ")"; }
        }
        else { model = "内置规则引擎(未配置大模型Key)"; answer = RuleFromOv(period, ov); }
        await StoreTurn(db, convId, ask.Question, answer);
        return Results.Ok(new { period, model, context = ctx, answer, conversationId = convId });
    }
    catch (Exception ex) { return Results.Problem(ex.ToString()); }
});

// 流式分析（SSE）：data: {meta|tool|delta|done}
app.MapPost("/api/ai/stream", async (HttpContext httpCtx, AskDto ask) =>
{
    using var db = Db();
    var (period, ov, ctx) = await PrepAi(db, ask.Period, ask.Company);
    int convId = await EnsureConversation(db, ask.ConvId ?? 0, ask.Question);
    var (summaryNote, turns) = await BuildHistory(db, convId);
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    var def = await PickModel(db, "analyst");
    string model = def == null ? "内置规则引擎(未配置大模型Key)" : (string)def.provider + "/" + (string)def.model;
    await Send(new { meta = new { period, model, context = ctx, conversationId = convId } });

    if (def == null)
    {
        var ans = RuleFromOv(period, ov);
        await Send(new { delta = ans });
        await StoreTurn(db, convId, ask.Question, ans);
        await Send(new { done = true }); return;
    }
    bool anthropic = ((string)def.base_url ?? "").Contains("anthropic", StringComparison.OrdinalIgnoreCase);
    var full = new StringBuilder();   // 只累积最终答案文本（不含思考/工具过程）
    try
    {
        if (anthropic)
        {
            using var client = BuildAgentClient((string)def.base_url, (string)def.api_key, (string)def.model);
            await foreach (var upd in client.GetStreamingResponseAsync(BuildMsgsH(summaryNote, turns, ask.Question, ctx), AgentOpts((string)def.model), httpCtx.RequestAborted))
            {
                foreach (var content in upd.Contents)
                    if (content is Microsoft.Extensions.AI.FunctionCallContent fc) await Send(new { tool = fc.Name });
                if (!string.IsNullOrEmpty(upd.Text)) { full.Append(upd.Text); await Send(new { delta = upd.Text }); }
            }
        }
        else   // OpenAI 兼容(DeepSeek/通义/GLM/Ollama)：原生流式，透出 reasoning 思考过程
        {
            var ans = await StreamOpenAiAgent((string)def.base_url, (string)def.api_key, (string)def.model,
                RawMsgs(summaryNote, turns, ask.Question, ctx), ctx, OaiExtra(def), Send, httpCtx.RequestAborted);
            full.Append(ans);
        }
        await StoreTurn(db, convId, ask.Question, full.Length > 0 ? full.ToString() : "(空)");
        await Send(new { done = true });
    }
    catch (OperationCanceledException) { if (full.Length > 0) await StoreTurn(db, convId, ask.Question, full.ToString()); }
    catch (Exception ex)
    {
        var fb = "调用大模型失败，已回退规则分析。\n\n" + RuleFromOv(period, ov) + "\n\n(错误: " + ex.Message + ")";
        try { await Send(new { delta = fb }); await StoreTurn(db, convId, ask.Question, fb); await Send(new { done = true }); } catch { }
    }
});

// ============ AB 角色编排：设计(B)角色 —— 把 A 的分析结论排成研报幻灯片 ============
// SSE 流：data: {meta|delta|done}；系统提示词=slide-skill(仅此处注入)，模型=设计角色；不带数据库工具(铁律:数字照搬A)
app.MapPost("/api/ai/design", async (HttpContext httpCtx, DesignDto d) =>
{
    using var db = Db();
    var resp0 = httpCtx.Response;
    resp0.ContentType = "text/event-stream; charset=utf-8";
    resp0.Headers["Cache-Control"] = "no-cache";
    resp0.Headers["X-Accel-Buffering"] = "no";
    async Task Send(object o) { await resp0.WriteAsync("data: " + JsonSerializer.Serialize(o) + "\n\n"); await resp0.Body.FlushAsync(); }

    var dz = await PickModel(db, "designer");
    if (dz == null) { await Send(new { error = "未配置设计角色模型，请到「大模型配置」为设计角色指派一个已填 Key 的模型。" }); await Send(new { done = true }); return; }
    string model = (string)dz.provider + "/" + (string)dz.model;
    await Send(new { meta = new { model } });

    string skill = LoadDesignSkill();
    var sb = new StringBuilder();
    bool refine = d.Refine == true && !string.IsNullOrWhiteSpace(d.CurrentHtml);
    if (refine)
    {
        sb.AppendLine("【任务：微调现有幻灯片】保持所有数字与事实不变、风格与版式纪律一致，按修改要求重排并输出全部页。");
        sb.AppendLine("\n【修改要求】\n" + (d.Instruction ?? "").Trim());
        sb.AppendLine("\n【当前幻灯片 HTML】\n" + d.CurrentHtml);
        sb.AppendLine("\n【原始分析问题】\n" + (d.Question ?? "").Trim());
        sb.AppendLine("\n【A 的分析结论原文】\n" + (d.Analysis ?? "").Trim());
    }
    else
    {
        sb.AppendLine("【任务：首次设计】把下面 A 的财务分析设计成一整套研报幻灯片(封面+内容页+可选结论页)。");
        sb.AppendLine("\n【分析问题】\n" + (d.Question ?? "").Trim());
        sb.AppendLine("\n【A 的分析结论原文（所有数字必须逐字照搬，不得新增/推导）】\n" + (d.Analysis ?? "").Trim());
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
            var cms = new List<ChatMessage> { new(ChatRole.System, skill), new(ChatRole.User, userText) };
            await foreach (var upd in client.GetStreamingResponseAsync(cms, opts, ct))
                if (!string.IsNullOrEmpty(upd.Text)) await Send(new { delta = upd.Text });
        }
        else             // OpenAI 兼容：原生流式，可注入 thinking/enable_thinking/think 等真实字段
        {
            var extra = OaiExtra(dz);
            if (!extra.ContainsKey("max_tokens")) extra["max_tokens"] = 8192;   // 研报输出较长，给足额度
            var rawMsgs = new List<Dictionary<string, object?>> {
                new() { ["role"] = "system", ["content"] = skill },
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
app.MapGet("/api/ai/conversations", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync(@"SELECT c.id, c.title, to_char(c.updated_at,'MM-DD HH24:MI') updated_at,
        (SELECT count(*) FROM ai_message m WHERE m.conversation_id=c.id) msg_count
        FROM ai_conversation c ORDER BY c.updated_at DESC"));
});
app.MapGet("/api/ai/conversations/{id}", async (int id) =>
{
    using var db = Db();
    var conv = await db.QueryFirstOrDefaultAsync("SELECT id, title FROM ai_conversation WHERE id=@id", new { id });
    if (conv == null) return Results.NotFound(new { message = "会话不存在" });
    var msgs = await db.QueryAsync("SELECT role, content FROM ai_message WHERE conversation_id=@id ORDER BY id", new { id });
    return Results.Ok(new { id = (int)conv.id, title = (string)conv.title, messages = msgs });
});
app.MapDelete("/api/ai/conversations/{id}", async (int id) =>
{
    using var db = Db();
    await db.ExecuteAsync("DELETE FROM ai_message WHERE conversation_id=@id", new { id });
    await db.ExecuteAsync("DELETE FROM ai_conversation WHERE id=@id", new { id });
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

static string RuleAnalysis(string period, double rev, double op, double gm, double opm, dynamic cost, Dictionary<string, double> exp)
{
    string verdict = op >= 0 ? $"实现盈利 {op / 1e4:F1} 万（利润率 {opm:P1}）" : $"出现亏损 {op / 1e4:F1} 万（利润率 {opm:P1}）";
    double machine = cost.machining, mat = cost.material, ostot = cost.outsourcing;
    return $@"【结论先行】{period} 销售收入 {rev / 1e4:F1} 万，{verdict}。

【量化归因】
· 销售成本合计 {(double)cost.total / 1e4:F1} 万，其中直接材料 {mat / 1e4:F1} 万为大头、机加人工 {machine / 1e4:F1} 万、委外加工 {ostot / 1e4:F1} 万。
· 毛利率 {gm:P1}；期间费用 {exp["total"] / 1e4:F1} 万（制造费用 {exp["制造费用"] / 1e4:F1} 万占比最高）。
· 营业利润 = 毛利 − 期间费用 = {op / 1e4:F1} 万。{(exp["total"] > rev * gm ? "期间费用已超过毛利，是亏损/利润承压主因。" : "期间费用控制在毛利之内。")}

【对标判断】代工厂无定价权、毛利薄，{(gm < 0.2 ? "毛利率偏低，需向成本与效率要利润" : "毛利率尚可，关注成本差异")}；建议对标本厂标准成本与上期环比。

【建议】
1. 核查机加人工/委外是否超标准成本，定位超支 SKU；
2. 期间费用（尤其制造费用）按月归属是否合理，避免折旧/房租集中入账失真；
3. 处理呆滞库存，释放占用资金。";
}

// ============ 报告中心 ============
app.MapGet("/api/reports", async () => { using var db = Db(); return Results.Ok(await db.QueryAsync("SELECT id,title,question,content,kind,to_char(created_at,'YYYY-MM-DD HH24:MI') created_at FROM ai_report ORDER BY id DESC")); });
app.MapPost("/api/reports", async (ReportDto d) => { using var db = Db(); var id = await db.ExecuteScalarAsync<int>("INSERT INTO ai_report(title,question,content,kind) VALUES(@Title,@Question,@Content,COALESCE(NULLIF(@Kind,''),'AI结论')) RETURNING id", d); return Results.Ok(new { ok = true, id }); });
app.MapDelete("/api/reports/{id}", async (int id) => { using var db = Db(); await db.ExecuteAsync("DELETE FROM ai_report WHERE id=@id", new { id }); return Results.Ok(new { ok = true }); });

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
app.MapGet("/api/auth/accounts", async () =>
{
    using var db = Db();
    return Results.Ok(await db.QueryAsync("SELECT id,username,display_name,role FROM app_user WHERE status='启用' ORDER BY id"));
});
app.MapPost("/api/auth/login", async (LoginDto d) =>
{
    using var db = Db();
    var u = await db.QueryFirstOrDefaultAsync(
        "SELECT id,username,display_name,role,modules,data_scope,status FROM app_user WHERE username=@Username AND password=@Password",
        new { d.Username, d.Password });
    if (u == null) return Results.Json(new { ok = false, message = "用户名或密码错误" }, statusCode: 401);
    if ((string)u.status != "启用") return Results.Json(new { ok = false, message = "该账号已停用，请联系管理员" }, statusCode: 403);
    return Results.Ok(new { ok = true, user = u });
});

// ============ 账号设置 ============
app.MapGet("/api/users", async () => { using var db = Db(); return Results.Ok(await db.QueryAsync("SELECT id,username,display_name,role,modules,data_scope,status FROM app_user ORDER BY id")); });
app.MapPost("/api/users", async (UserDto d) =>
{
    using var db = Db();
    if (d.Id > 0) await db.ExecuteAsync("UPDATE app_user SET display_name=@DisplayName,role=@Role,modules=@Modules,data_scope=@DataScope,status=@Status WHERE id=@Id", d);
    else await db.ExecuteAsync("INSERT INTO app_user(username,display_name,role,modules,data_scope,status) VALUES(@Username,@DisplayName,@Role,@Modules,@DataScope,COALESCE(NULLIF(@Status,''),'启用'))", d);
    return Results.Ok(new { ok = true });
});

// ── 挂载预算引擎端点 ──
app.MapBudgetEndpoints(state);

app.Run();

record ExpRow(string Cat, double Amt);
record ExpDetailRow(string Cat, string SubCat, double Amt);
record NameVal(string Name, double Value);
record InvRow(string Type, double B30, double B3090, double B90180, double B180360, double B360);
record StaleRow(string Code, string Name, string Wh, string Type, double Q30, double Q3090, double Q90180, double Q180360, double Q360, double B30, double B3090, double B90180, double B180360, double B360, double Qty, double Amt);
record SkuRow(string Sku2, long Qty, double Rev, double Var);
record TrendRow(string Ym, double StdH, double ActH);
record DiffRow(string Sku2, double Actual, double Standard);
record LlmDto(int Id, string Provider, string Model, string BaseUrl, string ApiKey, double? Temperature, int? MaxTokens, double? TopP, string? Thinking);
record EnabledDto(bool Value);
record RoleDto(string Role);
record DesignDto(string Question, string Analysis, bool? Refine, string? Instruction, string? CurrentHtml);
record LoginDto(string Username, string Password);
record AskDto(string Question, string? Period, string? Company, int? ConvId);
record ReportDto(string Title, string Question, string Content, string Kind);
record BudgetDto(int Id, string Company, string AccountL1, string AccountL2, string Period, double Amount, string Submitter);
record StatusDto(string Status);
record UserDto(int Id, string Username, string DisplayName, string Role, string Modules, string DataScope, string Status);
