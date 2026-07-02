using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// BudgetEndpoints（partial）：预算聚合、实际数据查询、管报并表、系统预设模板种子。
public static partial class BudgetEndpoints
{
    // ── 系统预设：制造业预算模板（替代 SaaS 的 SeedHistoricalTemplates）──
    public static async Task SeedManufacturingTemplates(AppState state)
    {
        await using var c = new NpgsqlConnection(state.ConnStr); await c.OpenAsync();

        // 先清理旧的内置模板（幂等：每次启动重新物化维度选项）
        try
        {
            await using var delEntry = new NpgsqlCommand("DELETE FROM budget_entry WHERE template_id IN (SELECT id FROM budget_template WHERE builtin=true)", c);
            await delEntry.ExecuteNonQueryAsync();
            await using var delBatch = new NpgsqlCommand("DELETE FROM budget_batch WHERE template_id IN (SELECT id FROM budget_template WHERE builtin=true)", c);
            await delBatch.ExecuteNonQueryAsync();
            await using var delAssign = new NpgsqlCommand("DELETE FROM budget_assignment WHERE template_id IN (SELECT id FROM budget_template WHERE builtin=true)", c);
            await delAssign.ExecuteNonQueryAsync();
            await using var delTpl = new NpgsqlCommand("DELETE FROM budget_template WHERE builtin=true", c);
            await delTpl.ExecuteNonQueryAsync();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[seed] cleanup failed: {ex.Message}"); }

        // 费用预算模板（默认）
        try
        {
            await using var chk = new NpgsqlCommand("SELECT 1 FROM budget_template WHERE builtin=true AND scope='expense' AND status='active' LIMIT 1", c);
            if (await chk.ExecuteScalarAsync() == null)
            {
                var dims = new JsonArray
                {
                    new JsonObject { ["key"] = "公司", ["label"] = "事业部", ["source"] = new JsonObject { ["table"] = "dim_company", ["valueCol"] = "公司" } },
                    new JsonObject { ["key"] = "一级科目", ["label"] = "费用大类", ["source"] = new JsonObject { ["table"] = "fact_expense", ["valueCol"] = "一级科目" } }
                };
                await MaterializeDims(c, state, dims);
                var measures = new JsonArray { new JsonObject { ["key"] = "金额", ["label"] = "预算金额", ["unit"] = "元" } };
                var actualMap = new JsonObject { ["table"] = "fact_expense", ["amountCol"] = "金额", ["dateCol"] = "月份", ["dims"] = new JsonArray { new JsonObject { ["key"] = "公司", ["col"] = "公司" }, new JsonObject { ["key"] = "一级科目", ["col"] = "一级科目" } } };
                await using var ins = new NpgsqlCommand(@"INSERT INTO budget_template(name,scope,dims,measures,period,actual_map,source_type,builtin,published,created_by)
                    VALUES('费用预算','expense',@d::jsonb,@m::jsonb,'month',@am::jsonb,'系统新建',true,true,'system')", c);
                ins.Parameters.AddWithValue("d", dims.ToJsonString());
                ins.Parameters.AddWithValue("m", measures.ToJsonString());
                ins.Parameters.AddWithValue("am", actualMap.ToJsonString());
                await ins.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[seed/expense] {ex.Message}"); }

        // 收入预算模板（可选，按产品线×事业部）
        try
        {
            await using var chk = new NpgsqlCommand("SELECT 1 FROM budget_template WHERE builtin=true AND scope='revenue' AND status='active' LIMIT 1", c);
            if (await chk.ExecuteScalarAsync() == null)
            {
                var dims = new JsonArray
                {
                    new JsonObject { ["key"] = "公司", ["label"] = "事业部", ["source"] = new JsonObject { ["table"] = "dim_company", ["valueCol"] = "公司" } },
                    new JsonObject { ["key"] = "产品类别", ["label"] = "产品大类", ["source"] = new JsonObject { ["table"] = "fact_sales", ["valueCol"] = "产品类别" } }
                };
                await MaterializeDims(c, state, dims);
                var measures = new JsonArray { new JsonObject { ["key"] = "金额", ["label"] = "预算收入", ["unit"] = "元" } };
                var actualMap = new JsonObject { ["table"] = "fact_sales", ["amountCol"] = "销售价格", ["dateCol"] = "订单时间", ["dims"] = new JsonArray { new JsonObject { ["key"] = "公司", ["col"] = "公司" }, new JsonObject { ["key"] = "产品类别", ["col"] = "产品类别" } } };
                await using var ins = new NpgsqlCommand(@"INSERT INTO budget_template(name,scope,dims,measures,period,actual_map,source_type,builtin,published,created_by)
                    VALUES('收入预算','revenue',@d::jsonb,@m::jsonb,'month',@am::jsonb,'系统新建',true,true,'system')", c);
                ins.Parameters.AddWithValue("d", dims.ToJsonString());
                ins.Parameters.AddWithValue("m", measures.ToJsonString());
                ins.Parameters.AddWithValue("am", actualMap.ToJsonString());
                await ins.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"[seed/revenue] {ex.Message}"); }
    }

    // ── 某批次预算合计 ──
    public static async Task<double> SumBudget(NpgsqlConnection c, int t, int y, string v, string measureKey, string? pk, string slice)
    {
        var sql = "SELECT COALESCE(SUM(amount),0) FROM budget_entry WHERE template_id=@t AND year=@y AND version=@v AND measure=@m"
            + (slice != "" && pk != null ? " AND dim_values->>@pk=@s" : "");
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("m", measureKey);
        if (slice != "" && pk != null) { cmd.Parameters.AddWithValue("pk", pk); cmd.Parameters.AddWithValue("s", slice); }
        var o = await cmd.ExecuteScalarAsync(); return o is null or DBNull ? 0 : Convert.ToDouble(o);
    }

    // ── 按 actual_map 取该切片上年同口径实际 ──
    public static async Task<double?> PrevActualForSlice(NpgsqlConnection c, JsonObject? am, int py, string? pk, string slice)
    {
        if (am == null) return null;
        var table = am["table"]?.GetValue<string>(); var amountCol = am["amountCol"]?.GetValue<string>(); var dateCol = am["dateCol"]?.GetValue<string>();
        if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(amountCol) || string.IsNullOrEmpty(dateCol)) return null;
        var cols = await GetCols(c, table);
        if (!cols.Contains(amountCol) || !cols.Contains(dateCol)) return null;
        await using var cmd = new NpgsqlCommand { Connection = c };
        var where = new List<string> { $"substring(\"{dateCol}\",1,4)=@py" };
        cmd.Parameters.AddWithValue("py", py.ToString());
        if (slice != "" && pk != null)
        {
            string? partCol = null;
            if (am["dims"] is JsonArray dims)
                foreach (var d in dims) if (d is JsonObject dj && dj["key"]?.GetValue<string>() == pk && dj["join"] == null) { partCol = dj["col"]?.GetValue<string>(); break; }
            if (partCol == null || !cols.Contains(partCol)) return null;
            where.Add($"CAST(\"{partCol}\" AS TEXT)=@s"); cmd.Parameters.AddWithValue("s", slice);
        }
        cmd.CommandText = $"SELECT COALESCE(SUM(\"{amountCol}\"),0) FROM \"{table}\" WHERE {string.Join(" AND ", where)}";
        var o = await cmd.ExecuteScalarAsync(); return o is null or DBNull ? (double?)null : Convert.ToDouble(o);
    }

    // ── 按分类维度把预算分组 ──
    public static async Task<Dictionary<string, double>> BudgetByCat(NpgsqlConnection c, int t, int y, string v, string measureKey, string? pk, string slice, string catDim, PnlJoin? catJoin, string? catDefault)
    {
        var res = new Dictionary<string, double>();
        bool sliceF = slice != "" && pk != null;
        string sql;
        if (catJoin is PnlJoin j)
        {
            string catCol = catDefault != null ? $"COALESCE(j.\"{j.col}\", @cdef)" : $"j.\"{j.col}\"";
            sql = $@"SELECT {catCol} cat, COALESCE(SUM(be.amount),0) s
                FROM budget_entry be
                LEFT JOIN (
                    SELECT ""{j.on}""::text AS join_key, MAX(""{j.col}"") AS ""{j.col}""
                    FROM ""{j.table}""
                    GROUP BY ""{j.on}""
                ) j ON be.dim_values->>@cd = j.join_key"
                + " WHERE be.template_id=@t AND be.year=@y AND be.version=@v AND be.measure=@m"
                + (sliceF ? " AND be.dim_values->>@pk=@s" : "") + " GROUP BY 1";
        }
        else
        {
            string catExpr = catDefault != null ? "COALESCE(dim_values->>@cd, @cdef)" : "dim_values->>@cd";
            sql = $"SELECT {catExpr} cat, COALESCE(SUM(amount),0) s FROM budget_entry WHERE template_id=@t AND year=@y AND version=@v AND measure=@m"
                + (sliceF ? " AND dim_values->>@pk=@s" : "") + " GROUP BY 1";
        }
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("t", t); cmd.Parameters.AddWithValue("y", y); cmd.Parameters.AddWithValue("v", v); cmd.Parameters.AddWithValue("m", measureKey);
        cmd.Parameters.AddWithValue("cd", catDim);
        if (catDefault != null) cmd.Parameters.AddWithValue("cdef", catDefault);
        if (sliceF) { cmd.Parameters.AddWithValue("pk", pk!); cmd.Parameters.AddWithValue("s", slice); }
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) res[rd.IsDBNull(0) ? "" : rd.GetString(0)] = rd.IsDBNull(1) ? 0 : Convert.ToDouble(rd.GetValue(1));
        return res;
    }

    // ── 据 pnl.json 取某行上年实际 ──
    public static async Task<double> ActualForLine(NpgsqlConnection c, PnlLine ln, int py)
    {
        var a = ln.actual;
        if (a.amortize is PnlAmortize am)
        {
            var sqlA = $"SELECT COALESCE(SUM(t.\"{a.amount}\" * GREATEST(0, (LEAST(t.\"{am.endDate}\", make_date(@py,12,31)) - GREATEST(t.\"{a.date}\", make_date(@py,1,1)) + 1))::numeric / NULLIF((t.\"{am.endDate}\" - t.\"{a.date}\" + 1), 0)), 0) FROM \"{a.table}\" t WHERE t.\"{a.date}\" <= make_date(@py,12,31) AND t.\"{am.endDate}\" >= make_date(@py,1,1)";
            await using var cmdA = new NpgsqlCommand(sqlA, c);
            cmdA.Parameters.AddWithValue("py", py);
            var oA = await cmdA.ExecuteScalarAsync(); return oA is null or DBNull ? 0 : Convert.ToDouble(oA);
        }
        string sql = $"SELECT COALESCE(SUM(t.\"{a.amount}\"),0) FROM \"{a.table}\" t";
        string? catCol = null;
        if (a.join is PnlJoin j)
        {
            sql += $@" JOIN (
                SELECT ""{j.on}"" AS join_key, MAX(""{j.col}"") AS ""{j.col}""
                FROM ""{j.table}""
                GROUP BY ""{j.on}""
            ) j ON t.""{j.on}"" = j.join_key";
            catCol = $"j.\"{j.col}\"";
        }
        else if (a.catCol != null) catCol = $"t.\"{a.catCol}\"";
        // 制造项目日期列为文本，用 substring 切片
        sql += $" WHERE substring(t.\"{a.date}\",1,4)=@py" + (catCol != null ? $" AND {catCol}=@cat" : "");
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("py", py.ToString());
        if (catCol != null) cmd.Parameters.AddWithValue("cat", ln.cat);
        var o = await cmd.ExecuteScalarAsync(); return o is null or DBNull ? 0 : Convert.ToDouble(o);
    }
}
