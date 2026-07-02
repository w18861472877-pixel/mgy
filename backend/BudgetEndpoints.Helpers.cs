using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

// BudgetEndpoints（partial）：AI 提示词、scope 助手、行构建器、维度物化、JSON 提取等工具函数。
public static partial class BudgetEndpoints
{
    static readonly string[] Versions = { "年初预算", "Q1调整", "Q2调整", "Q3调整" };
    static readonly JsonSerializerOptions J = new() { PropertyNameCaseInsensitive = true };

    // 模板维度/度量解析模型
    public class DimOpt { public string value { get; set; } = ""; public string label { get; set; } = ""; public List<string>? labels { get; set; } }
    public class DimDef { public string key { get; set; } = ""; public string label { get; set; } = ""; public List<string>? columns { get; set; } public List<DimOpt> options { get; set; } = new(); }
    public class MeasureDef { public string key { get; set; } = ""; public string label { get; set; } = ""; public string? unit { get; set; } }

    // ── AI 填报助手的 system 提示 ──
    const string FillDelegateHint = "\n\n# 子代理派发（可选，应对大型/多板块填报）\n当填报任务很大且可按【互不重叠的切片】拆分时，调用 delegate_subtasks(subtasks)：每个子任务由一个独立子代理并行测算并写入它那一片。各子任务范围必须互不重叠；每条描述要自包含（填哪片、用什么口径、目标度量与月份）；子代理各自 write_budget，你最后汇总。简单任务直接自己一条 write_budget，不必派发。";

    public static string FillPrompt(string skill, string name, string scope, string srcType, int templateId, int year, string version, string slice, bool distributed, string? partKey, bool isAdmin, bool locked, List<DimDef> dims, List<MeasureDef> measures, JsonNode? am)
    {
        var sb = new StringBuilder();
        sb.AppendLine(skill);
        sb.AppendLine("\n# 你的角色：预算填报 AI 助手");
        sb.AppendLine("帮业务在【当前编制任务】里把预算填好。方法论由你自定(可按上年实际×增长、按驱动因子、按编制人数×人均等，视模板而定)，但所有数字必须来自真实数据(用工具查出来再算)，不得凭空捏造。");
        sb.AppendLine($"\n# 当前任务\n模板：{name}（{ScopeCn(scope)}类，来源={srcType}）　预算年度={year}　版本={version}" + (distributed ? $"　填报范围(切片)={slice}" : "　(整表，无分发)"));
        if (locked) sb.AppendLine("注意：本任务已提交/批准，当前只读，不能写入(可解答疑问，但不要尝试写)。");
        sb.AppendLine("\n# 要填的结构（每个维度组合 × 12 个月 × 各度量 = 一格）");
        sb.AppendLine("维度(写入时 dims 必须含全部维度键)：");
        foreach (var d in dims)
        {
            var opts = d.options ?? new();
            var shown = opts.Take(30).Select(o => o.value + (string.IsNullOrEmpty(o.label) || o.label == o.value ? "" : $"({o.label})"));
            var more = opts.Count > 30 ? $" …共{opts.Count}个" : "";
            sb.AppendLine($"  - 键 {d.key}（{d.label}）取值：{(opts.Count == 0 ? "(开放，用 query_data 查实际值)" : string.Join("、", shown) + more)}");
        }
        sb.AppendLine("度量(写入时 measure 用键)：" + string.Join("、", measures.Select(m => $"{m.key}（{m.label}{(string.IsNullOrEmpty(m.unit) ? "" : "/" + m.unit)}）")));
        sb.AppendLine($"期间：{year}-01 … {year}-12（period 格式 YYYY-MM）");
        if (distributed && partKey != null) sb.AppendLine($"本任务按「{partKey}」分发：你只能写该维度={slice} 的行。");
        if (am is JsonObject amo && amo["table"]?.GetValue<string>() is string atbl)
        {
            sb.AppendLine($"\n# 实际数据线索\n本模板对齐的实际表：{atbl}（金额列={amo["amountCol"]?.GetValue<string>()}，日期列={amo["dateCol"]?.GetValue<string>()}）。可据此取上年实际、算同比/季节性。");
        }
        else sb.AppendLine("\n# 实际数据线索\n本模板未显式配置 actual_map。用 get_table_schema 浏览可用表，自行找到合适的实际数据来测算。");
        sb.AppendLine("\n# 工具(精简)");
        sb.AppendLine("- get_table_schema(tables)：看表的字段业务含义；");
        sb.AppendLine("- query_data(sql)：只读 SELECT 探索实际数据(返回前 500 行 + 总行数)。优先用聚合看规律；");
        sb.AppendLine("- get_current_draft()：看当前已填(增量调整前先看)；");
        sb.AppendLine($"- write_budget(selectSql)：【最快】一步把预算写入草稿。你只给一条 SELECT，输出列必须是：{string.Join("、", dims.Select(d => d.key))}、period('{year}-MM')、measure(度量键)、amount(数值)。后端自动套上模板/年度/版本，并按(组合,期间,度量)去重覆盖。");
        sb.AppendLine("\n# 推荐流程(快)");
        sb.AppendLine("①用 query_data 跑几条聚合摸清规律(同比增长、月度占比)；②用【一条】 write_budget 让数据库一次算好并写入(覆盖所有组合×12月)。");
        var selCols = string.Join(", ", dims.Select(d => $"<{d.key}列> AS \"{d.key}\""));
        sb.AppendLine($"  selectSql 形如：SELECT {selCols}, '{year}-'||lpad(<月>::text,2,'0') AS period, '<度量键>' AS measure, <金额> AS amount FROM (…) …");
        if (distributed && partKey != null) sb.AppendLine($"  本任务按「{partKey}」分发：照常输出该维度列即可，后端只会写 ={slice} 的行。");
        sb.AppendLine("写完用 1~2 句中文说明方法、关键假设与全年合计；回复别贴大段表格或 SQL。");
        return sb.ToString();
    }

    // ── 年度级串行锁 ──
    public static async Task<IAsyncDisposable> YearLock(NpgsqlConnection c, int year)
    {
        await using var lk = new NpgsqlCommand("SELECT pg_advisory_lock(987654, @y)", c);
        lk.Parameters.AddWithValue("y", year);
        await lk.ExecuteScalarAsync();
        return new YearUnlocker(c, year);
    }
    sealed class YearUnlocker(NpgsqlConnection c, int year) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        { try { await using var u = new NpgsqlCommand("SELECT pg_advisory_unlock(987654, @y)", c); u.Parameters.AddWithValue("y", year); await u.ExecuteScalarAsync(); } catch { } }
    }

    // ── 请求体读取 ──
    public static async Task<JsonNode?> ReadBody(HttpContext ctx)
    { try { return JsonNode.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync()); } catch { return null; } }

    // 历史导入配置错配异常
    public class BudgetConfigException(string m) : Exception(m);

    public static string ScopeCn(string? s) => s switch { "expense" => "费用预算", "revenue" => "收入预算", "cost" => "成本预算", "comprehensive" => "综合预算", _ => "预算" };

    // ── 取切片当前状态 ──
    public static async Task<string> CurStatus(NpgsqlConnection c, int t, int y, string v, string slice = "")
    {
        await using var cmd = new NpgsqlCommand("SELECT status FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@s", c);
        cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("s", slice);
        return await cmd.ExecuteScalarAsync() as string ?? "draft";
    }

    // ── AI 填报访问门 ──
    public static async Task<string?> FillAccessDenied(NpgsqlConnection c, int templateId, string slice, string user, bool isAdmin)
    {
        if (isAdmin) return null;
        var (_, allowed, distributed) = await GetScope(c, templateId, user, isAdmin);
        if (distributed)
        {
            if (allowed == null || allowed.Count == 0) return "尚未给你分发填报范围，请联系管理员";
            if (string.IsNullOrEmpty(slice) || !allowed.Contains(slice)) return "无权访问该填报范围";
            return null;
        }
        return await NonDistributedOwnerDenied(c, templateId, user);
    }

    // ── 非分发模板归属门 ──
    public static async Task<string?> NonDistributedOwnerDenied(NpgsqlConnection c, int templateId, string user, string verbCn = "访问")
    {
        string? createdBy = null;
        await using (var oc = new NpgsqlCommand("SELECT created_by FROM budget_template WHERE id=@id AND status='active'", c))
        { oc.Parameters.AddWithValue("id", templateId); createdBy = await oc.ExecuteScalarAsync() as string; }
        return createdBy == user ? null : $"无权{verbCn}该模板（非分发模板仅创建人或管理员可用）";
    }

    // ── 行级分发 scope ──
    public static async Task<(string? dimKey, HashSet<string>? allowed, bool distributed)> GetScope(NpgsqlConnection c, int templateId, string username, bool isAdmin)
    {
        string? dk = null;
        await using (var cmd = new NpgsqlCommand("SELECT dim_key FROM budget_assignment WHERE template_id=@t LIMIT 1", c))
        { cmd.Parameters.AddWithValue("t", templateId); dk = await cmd.ExecuteScalarAsync() as string; }
        if (string.IsNullOrEmpty(dk)) return (null, null, false);
        if (isAdmin) return (dk, null, true);
        var set = new HashSet<string>();
        await using (var cmd = new NpgsqlCommand("SELECT dim_value FROM budget_assignment WHERE template_id=@t AND dim_key=@dk AND username=@u", c))
        {
            cmd.Parameters.AddWithValue("t", templateId); cmd.Parameters.AddWithValue("dk", dk); cmd.Parameters.AddWithValue("u", username);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) set.Add(rd.GetString(0));
        }
        return (dk, set, true);
    }

    // ── 键白名单校验 ──
    static readonly Regex KeyRe = new(@"^[\p{L}\p{N}_]{1,64}$", RegexOptions.Compiled);
    public static bool ValidKey(string? k) => k != null && KeyRe.IsMatch(k);

    // ── 列白名单 ──
    public static async Task<HashSet<string>> GetCols(NpgsqlConnection c, string table)
    {
        var set = new HashSet<string>();
        await using var cmd = new NpgsqlCommand("SELECT column_name FROM information_schema.columns WHERE table_name=@t", c);
        cmd.Parameters.AddWithValue("t", table);
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) set.Add(rd.GetString(0));
        return set;
    }

    // ── 维度选项物化（从真实表查 distinct 取值）──
    public static async Task MaterializeDims(NpgsqlConnection c, AppState state, JsonArray dims)
    {
        foreach (var dn in dims)
        {
            if (dn is not JsonObject node) continue;
            if (node["source"] is not JsonObject src) continue;
            var table = src["table"]?.GetValue<string>();
            var valueCol = src["valueCol"]?.GetValue<string>();
            if (table is null || valueCol is null) { node["options"] = new JsonArray(); node["warn"] = "缺少表名或取值列"; continue; }
            var cols = await GetCols(c, table);
            if (!cols.Contains(valueCol)) { node["options"] = new JsonArray(); node["warn"] = "未知取值列"; continue; }
            // 显示列
            var labelCols = new List<string>();
            if (src["labelCols"] is JsonArray lca)
                foreach (var x in lca) { var s = x?.GetValue<string>(); if (!string.IsNullOrEmpty(s)) labelCols.Add(s!); }
            if (labelCols.Count == 0) labelCols.Add(src["labelCol"]?.GetValue<string>() ?? valueCol);
            var badCol = labelCols.FirstOrDefault(lc => !cols.Contains(lc));
            if (badCol != null) { node["options"] = new JsonArray(); node["warn"] = $"未知显示列：{badCol}"; continue; }
            var multi = labelCols.Count > 1;
            if (multi) { var cj = new JsonArray(); foreach (var lc in labelCols) cj.Add(lc); node["columns"] = cj; }
            string selCols = string.Join(", ", labelCols.Select(lc => $"\"{lc}\""));
            string sql = $"SELECT DISTINCT \"{valueCol}\" v, {selCols} FROM \"{table}\" WHERE \"{valueCol}\" IS NOT NULL";
            if (src["filter"] is JsonObject f && f["col"]?.GetValue<string>() is string fcol && cols.Contains(fcol) && f["vals"] is JsonArray fvals)
            {
                var vals = fvals.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray();
                if (vals.Length > 0) sql += $" AND CAST(\"{fcol}\" AS TEXT) = ANY(@vals)";
                var opts = new JsonArray();
                try
                {
                    await using var cmd = new NpgsqlCommand(sql + " ORDER BY 1 LIMIT 300", c);
                    cmd.Parameters.AddWithValue("vals", vals);
                    await using var rd = await cmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                    {
                        var v = rd.IsDBNull(0) ? "" : Convert.ToString(rd.GetValue(0)) ?? "";
                        var lbls = new List<string>();
                        for (int k = 0; k < labelCols.Count; k++) { var lv = rd.IsDBNull(k + 1) ? "" : Convert.ToString(rd.GetValue(k + 1)) ?? ""; lbls.Add(lv); }
                        var opt = new JsonObject { ["value"] = v, ["label"] = string.Join(" · ", lbls.Where(x => x.Length > 0).DefaultIfEmpty(v)) };
                        if (multi) { var la = new JsonArray(); foreach (var lb in lbls) la.Add(lb); opt["labels"] = la; }
                        opts.Add(opt);
                    }
                    node.Remove("warn");
                }
                catch { node["warn"] = "选项加载失败"; }
                node["options"] = opts;
                continue;
            }
            // 无 filter
            var opts2 = new JsonArray();
            try
            {
                await using var cmd = new NpgsqlCommand(sql + " ORDER BY 1 LIMIT 300", c);
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                {
                    var v = rd.IsDBNull(0) ? "" : Convert.ToString(rd.GetValue(0)) ?? "";
                    var lbls = new List<string>();
                    for (int k = 0; k < labelCols.Count; k++) { var lv = rd.IsDBNull(k + 1) ? "" : Convert.ToString(rd.GetValue(k + 1)) ?? ""; lbls.Add(lv); }
                    var opt = new JsonObject { ["value"] = v, ["label"] = string.Join(" · ", lbls.Where(x => x.Length > 0).DefaultIfEmpty(v)) };
                    if (multi) { var la = new JsonArray(); foreach (var lb in lbls) la.Add(lb); opt["labels"] = la; }
                    opts2.Add(opt);
                }
                node.Remove("warn");
            }
            catch { node["warn"] = "选项加载失败"; }
            node["options"] = opts2;
        }
    }

    // ── 自动补 actual_map.dims ──
    public static async Task AutoWireActualDims(NpgsqlConnection c, AppState state, JsonArray dims, JsonNode? actualMap)
    {
        if (actualMap is not JsonObject am) return;
        var atbl = am["table"]?.GetValue<string>();
        if (atbl is null) return;
        var acols = await GetCols(c, atbl);
        if (acols.Count == 0) return;
        if (am["dims"] is not JsonArray amDims) { amDims = new JsonArray(); am["dims"] = amDims; }
        var existing = new HashSet<string>();
        foreach (var x in amDims) if (x is JsonObject xo && xo["key"]?.GetValue<string>() is string k) existing.Add(k);
        foreach (var dn in dims)
        {
            if (dn is not JsonObject node) continue;
            var key = node["key"]?.GetValue<string>();
            var vc = (node["source"] as JsonObject)?["valueCol"]?.GetValue<string>();
            if (key is null || vc is null || existing.Contains(key)) continue;
            if (acols.Contains(vc)) { amDims.Add(new JsonObject { ["key"] = key, ["col"] = vc }); existing.Add(key); }
        }
    }

    // ── JSON 提取 ──
    public static string ExtractJson(string s)
    {
        if (string.IsNullOrEmpty(s)) return "{}";
        int i = s.IndexOf('{'); int j = s.LastIndexOf('}');
        return (i >= 0 && j > i) ? s.Substring(i, j - i + 1) : s;
    }

    // ── 网格行构建 ──
    public class RowDef { public string key { get; set; } = ""; public string label { get; set; } = ""; public List<string> labels { get; set; } = new(); public Dictionary<string, string> dimValues { get; set; } = new(); }

    public static List<RowDef> BuildRows(List<DimDef> dims)
    {
        var combos = new List<List<DimOpt>> { new() };
        foreach (var d in dims)
        {
            if (d.options.Count == 0) continue;
            var next = new List<List<DimOpt>>();
            foreach (var combo in combos)
                foreach (var opt in d.options)
                    next.Add(new List<DimOpt>(combo) { opt });
            combos = next;
        }
        var rows = new List<RowDef>();
        foreach (var combo in combos)
        {
            var dv = new Dictionary<string, string>();
            for (int i = 0; i < dims.Count && i < combo.Count; i++) dv[dims[i].key] = combo[i].value;
            rows.Add(new RowDef { key = string.Join("∥", combo.Select(o => o.value)), label = string.Join(" · ", combo.Select(o => o.label)), labels = combo.SelectMany(o => (o.labels != null && o.labels.Count > 0) ? o.labels : new List<string> { o.label }).ToList(), dimValues = dv });
        }
        return rows;
    }

    public static string RowKey(List<DimDef> dims, Dictionary<string, string> dv) =>
        string.Join("∥", dims.Select(d => dv.TryGetValue(d.key, out var v) ? v : ""));
}
