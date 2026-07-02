using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;
using Npgsql;

// AI 填报助手工具层：让 agent 自主「探索→计算→一步写入」，快且安全。
// 安全边界（三层纵深）：
//   1) 最小权限 DB 连接（后续可配 budget_agent 角色）；
//   2) write_budget 把 agent 的 SELECT 包进固定的 INSERT…SELECT budget_entry（套牢模板/年度/版本、按 ON CONFLICT 去重覆盖）；
//   3) query_data 只读(IsReadOnly 校验)且禁止查 budget_entry/budget_batch。
public class BudgetFillPlugin
{
    readonly string _conn, _readConn;
    readonly int _t, _y; readonly string _v, _slice, _user;
    readonly HashSet<string> _dimKeys, _measureKeys;
    readonly Dictionary<string, string[]> _dimOpts;
    readonly string? _partKey; readonly bool _distributed, _isAdmin, _locked;
    readonly HashSet<string> _allowed;
    readonly AppState _state;
    readonly CancellationToken _ct;

    public int Written;

    public BudgetFillPlugin(string connStr, AppState state, int templateId, int year, string version, string slice, string user,
        IEnumerable<string> dimKeys, IEnumerable<string> measureKeys, IReadOnlyDictionary<string, string[]>? dimOptions,
        string? partitionKey, bool distributed, bool isAdmin, bool locked, IEnumerable<string>? allowed, CancellationToken ct = default)
    {
        _conn = _readConn = connStr; _state = state; _t = templateId; _y = year; _v = version; _slice = slice ?? ""; _user = user; _ct = ct;
        _dimKeys = new(dimKeys); _measureKeys = new(measureKeys); _dimOpts = dimOptions == null ? new() : new(dimOptions);
        _partKey = partitionKey; _distributed = distributed; _isAdmin = isAdmin; _locked = locked;
        _allowed = new(allowed ?? Enumerable.Empty<string>());
    }

    static readonly Regex KeyRe = new(@"^[\p{L}\p{N}_]{1,64}$", RegexOptions.Compiled);
    bool KeysSafe(out string why) { why = ""; foreach (var k in _dimKeys) if (!KeyRe.IsMatch(k)) { why = $"维度键「{k}」非法"; return false; } if (_partKey != null && !KeyRe.IsMatch(_partKey)) { why = $"分发维度键「{_partKey}」非法"; return false; } return true; }

    bool CanWrite(out string why)
    {
        why = "";
        if (_locked) { why = "当前任务已提交/批准，需先撤回/解锁才能改写"; return false; }
        if (_isAdmin) return true;
        if (_distributed && (string.IsNullOrEmpty(_slice) || !_allowed.Contains(_slice))) { why = "你没有该填报范围的写权限"; return false; }
        return true;
    }

    [KernelFunction("get_table_schema"), Description("获取某张/几张表的字段业务释义。写涉及该表的查询前先看，可逗号分隔多表。")]
    public string GetTableSchema([Description("表英文名，可逗号分隔")] string table)
    {
        var names = table.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder();
        foreach (var n in names) { if (_state.TableDocs.TryGetValue(n, out var doc)) sb.AppendLine(doc).AppendLine(); else sb.AppendLine($"未知表「{n}」（表名全小写英文，见系统提示里的表清单）。").AppendLine(); }
        return sb.ToString().TrimEnd();
    }

    [KernelFunction("query_data"), Description("执行只读 SELECT 探索实际数据。返回列名+数据行+总行数；优先用聚合看规律。出错会返回错误信息，据此修正重试。")]
    public async Task<string> QueryData([Description("一条 SELECT / WITH 查询")] string sql)
    {
        if (!AppState.IsReadOnly(sql)) return "已拒绝：只允许只读 SELECT 查询。";
        if (Regex.IsMatch(sql ?? "", @"\bbudget_(entry|batch)\b", RegexOptions.IgnoreCase))
            return "已拒绝：query_data 不能查询 budget_entry / budget_batch。查看草稿请用 get_current_draft。";
        try
        {
            await using var c = new NpgsqlConnection(_conn); await c.OpenAsync(_ct);
            await using var cmd = new NpgsqlCommand(sql, c);
            await using var rd = await cmd.ExecuteReaderAsync(_ct);
            var cols = Enumerable.Range(0, rd.FieldCount).Select(rd.GetName).ToList();
            var sb = new StringBuilder(); sb.AppendLine(string.Join(" | ", cols));
            const int MaxChars = 500_000; int total = 0, shown = 0;
            while (await rd.ReadAsync(_ct))
            {
                total++;
                if (sb.Length < MaxChars) { sb.AppendLine(string.Join(" | ", Enumerable.Range(0, rd.FieldCount).Select(i => rd.IsDBNull(i) ? "" : rd.GetValue(i)?.ToString() ?? ""))); shown++; }
            }
            if (shown < total) sb.AppendLine($"…（共 {total} 行，仅显示前 {shown}）");
            else if (total == 0) sb.AppendLine("（无数据）");
            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return "SQL 执行出错：" + ex.Message + "。请修正后重试。"; }
    }

    [KernelFunction("get_current_draft"), Description("查看当前填报任务已填的预算草稿：按 度量×月份 的合计与已填格数。增量调整前先调用。")]
    public async Task<string> GetCurrentDraft()
    {
        try
        {
            await using var c = new NpgsqlConnection(_conn); await c.OpenAsync(_ct);
            bool sliceF = _distributed && _slice != "" && _partKey != null;
            var sql = "SELECT measure, period, SUM(amount) s, COUNT(*) n FROM budget_entry WHERE template_id=@t AND year=@y AND version=@v"
                + (sliceF ? " AND dim_values->>@pk=@sv" : "") + " GROUP BY measure, period ORDER BY measure, period";
            await using var cmd = new NpgsqlCommand(sql, c);
            cmd.Parameters.AddWithValue("t", _t); cmd.Parameters.AddWithValue("y", _y); cmd.Parameters.AddWithValue("v", _v);
            if (sliceF) { cmd.Parameters.AddWithValue("pk", _partKey!); cmd.Parameters.AddWithValue("sv", _slice); }
            await using var rd = await cmd.ExecuteReaderAsync(_ct);
            var sb = new StringBuilder("当前草稿（度量 | 月份 | 合计 | 格数）：\n"); int rows = 0;
            while (await rd.ReadAsync(_ct)) { sb.AppendLine($"{rd.GetString(0)} | {rd.GetString(1)} | {(rd.IsDBNull(2) ? 0m : rd.GetDecimal(2)):0} | {rd.GetInt32(3)}"); rows++; }
            return rows == 0 ? "当前任务尚无已填预算（空草稿）。" : sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return "读取草稿出错：" + ex.Message; }
    }

    [KernelFunction("write_budget"), Description("【最快】把预算一步写入草稿。你只提供一条 SELECT(selectSql)，输出列必须：各维度键各一列(列名=维度键)、period(文本'YYYY-MM')、measure(度量键)、amount(数值)。后端自动套模板/年度/版本，按(组合,期间,度量)去重覆盖。返回写入行数；报错按提示改正重试。")]
    public async Task<string> WriteBudget([Description("一条 SELECT，输出 维度键各列 + period + measure + amount")] string selectSql)
    {
        if (!CanWrite(out var why)) return "拒绝写入：" + why;
        if (!KeysSafe(out var kw)) return "拒绝写入：" + kw;
        var s = (selectSql ?? "").Trim();
        while (s.EndsWith(";")) s = s[..^1].TrimEnd();
        if (s.Length == 0) return "selectSql 为空。";
        if (s.Contains(';')) return "拒绝：只允许一条 SELECT。";
        if (!Regex.IsMatch(s, @"^\s*(select|with)\b", RegexOptions.IgnoreCase)) return "拒绝：selectSql 必须是 SELECT/WITH 查询。";
        var jb = string.Join(", ", _dimKeys.Select(k => $"'{k}', s.\"{k}\"::text"));
        var validPeriods = Enumerable.Range(1, 12).Select(m => $"{_y}-{m:D2}").ToArray();
        var wheres = new List<string> { "s.\"measure\"::text = ANY(@meas)", "s.\"period\"::text = ANY(@periods)" };
        if (_distributed && _slice != "" && _partKey != null) wheres.Add($"s.\"{_partKey}\"::text = @slice");
        var optParams = new List<(string p, string[] v)>();
        foreach (var k in _dimKeys)
            if (_dimOpts.TryGetValue(k, out var vs) && vs.Length > 0)
            { var p = "opt" + optParams.Count; wheres.Add($"s.\"{k}\"::text = ANY(@{p})"); optParams.Add((p, vs)); }
        var sql = $@"INSERT INTO budget_entry(template_id,year,version,dim_values,period,measure,amount)
            SELECT {_t}, {_y}, @v, jsonb_build_object({jb}), s.""period""::text, s.""measure""::text, s.""amount""::numeric
            FROM ( {s} ) s WHERE {string.Join(" AND ", wheres)}
            ON CONFLICT (template_id,year,version,dim_values,period,measure) DO UPDATE SET amount=EXCLUDED.amount, updated_at=now()";
        try
        {
            await using var c = new NpgsqlConnection(_conn); await c.OpenAsync(_ct);
            await using var tx = await c.BeginTransactionAsync(_ct);
            await using (var lk = new NpgsqlCommand("SELECT status FROM budget_batch WHERE template_id=@t AND year=@y AND version=@v AND slice=@s FOR UPDATE", c, tx))
            { lk.Parameters.AddWithValue("t", _t); lk.Parameters.AddWithValue("y", _y); lk.Parameters.AddWithValue("v", _v); lk.Parameters.AddWithValue("s", _slice);
                if (await lk.ExecuteScalarAsync(_ct) is string st && (st == "submitted" || st == "approved"))
                { await tx.RollbackAsync(); return "拒绝写入：当前任务已" + (st == "approved" ? "批准锁定" : "提交待审") + "。"; } }
            int n;
            await using (var cmd = new NpgsqlCommand(sql, c, tx))
            {
                cmd.Parameters.AddWithValue("v", _v); cmd.Parameters.AddWithValue("meas", _measureKeys.ToArray()); cmd.Parameters.AddWithValue("periods", validPeriods);
                if (_distributed && _slice != "" && _partKey != null) cmd.Parameters.AddWithValue("slice", _slice);
                foreach (var (p, v) in optParams) cmd.Parameters.AddWithValue(p, v);
                n = await cmd.ExecuteNonQueryAsync(_ct);
            }
            await using (var ub = new NpgsqlCommand("INSERT INTO budget_batch(template_id,year,version,slice,status,owner,updated_at) VALUES(@t,@y,@v,@s,'draft',@u,now()) ON CONFLICT(template_id,year,version,slice) DO UPDATE SET status=CASE WHEN budget_batch.status='rejected' THEN 'draft' ELSE budget_batch.status END, updated_at=now()", c, tx))
            { ub.Parameters.AddWithValue("t", _t); ub.Parameters.AddWithValue("y", _y); ub.Parameters.AddWithValue("v", _v); ub.Parameters.AddWithValue("s", _slice); ub.Parameters.AddWithValue("u", _user); await ub.ExecuteNonQueryAsync(_ct); }
            await tx.CommitAsync(_ct);
            Written += n;
            return n == 0 ? "写入 0 行——请检查 selectSql 是否输出了全部维度列、period(YYYY-MM)、measure、amount，且 period 在本预算年内。" : $"已写入/更新 {n} 格。";
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return "写入失败：" + ex.Message + "。请确认 selectSql 输出列齐全后重试。"; }
    }
}
