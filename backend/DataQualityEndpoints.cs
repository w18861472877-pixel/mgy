using Dapper;
using Npgsql;

public static class DataQualityEndpoints
{
    sealed record QualityRule(
        string Code,
        string Table,
        string TableName,
        string Category,
        string Severity,
        string Title,
        string Description,
        string Suggestion,
        string CountSql,
        string SampleSql);

    sealed record QualityResult(
        string Code,
        string Table,
        string TableName,
        string Category,
        string Severity,
        string Title,
        string Description,
        string Suggestion,
        long IssueCount,
        string Status,
        List<object> Samples);

    static string Q(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    static QualityRule WhereRule(string code, string table, string tableName, string category, string severity,
        string title, string description, string suggestion, string condition, string sampleColumns)
        => new(code, table, tableName, category, severity, title, description, suggestion,
            $"SELECT COUNT(*)::bigint FROM {Q(table)} WHERE {condition}",
            $"SELECT {sampleColumns} FROM {Q(table)} WHERE {condition} LIMIT 10");

    static QualityRule DuplicateRule(string code, string table, string tableName, string severity,
        string title, string description, string suggestion, string groupColumns, string sampleColumns)
        => new(code, table, tableName, "duplicate", severity, title, description, suggestion,
            $"SELECT COALESCE(SUM(cnt-1),0)::bigint FROM (SELECT COUNT(*) cnt FROM {Q(table)} GROUP BY {groupColumns} HAVING COUNT(*)>1) d",
            $"SELECT {sampleColumns}, COUNT(*)::int AS \"重复次数\" FROM {Q(table)} GROUP BY {groupColumns} HAVING COUNT(*)>1 ORDER BY COUNT(*) DESC LIMIT 10");

    static string InvalidDate(string column)
    {
        var q = Q(column);
        return $@"COALESCE(TRIM({q}), '') = '' OR NOT CASE
            WHEN {q} ~ '^\d{{4}}(0[1-9]|1[0-2])$' THEN true
            WHEN {q} ~ '^\d{{4}}-(0?[1-9]|1[0-2])$' THEN true
            WHEN {q} ~ '^\d{{4}}-(0?[1-9]|1[0-2])-(0?[1-9]|[12]\d|3[01])([ T]\d{{2}}:\d{{2}}:\d{{2}})?$' THEN true
            ELSE false END";
    }

    static string NumericText(string column)
        => $"COALESCE(NULLIF(regexp_replace(COALESCE({Q(column)}::text,''), ',', '', 'g'), '')::numeric,0)";

    static string FutureMonth(string column)
    {
        var q = Q(column);
        return $@"CASE
            WHEN {q} ~ '^\d{{6}}$' THEN substring({q},1,4)||'-'||substring({q},5,2)
            WHEN {q} ~ '^\d{{4}}-\d{{2}}' THEN substring({q},1,7)
            ELSE '' END > to_char(current_date, 'YYYY-MM')";
    }

    static List<QualityRule> BuildRules()
    {
        var cashIncome = NumericText("收入金额（元）");
        var cashPayment = NumericText("付款金额(元)");
        var rules = new List<QualityRule>
        {
            // 完整性
            WhereRule("sales_required", "fact_sales", "销售明细", "missing", "error", "销售关键字段缺失",
                "订单日期、SKU、公司、销量或销售额为空，无法形成可靠的收入和利润分析。", "补齐源单据关键字段后重新导入。",
                @"COALESCE(TRIM(""订单时间""),'')='' OR COALESCE(TRIM(""SKU2""),'')='' OR COALESCE(TRIM(""公司""),'')='' OR ""数量"" IS NULL OR ""销售价格"" IS NULL",
                @"""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",""销售价格"""),
            WhereRule("expense_required", "fact_expense", "期间费用", "missing", "error", "费用归属字段缺失",
                "费用缺少期间、公司、一级/二级科目或金额，无法归集到利润表。", "补齐费用归属维度和金额。",
                @"COALESCE(TRIM(""月份""),'')='' OR COALESCE(TRIM(""公司""),'')='' OR COALESCE(TRIM(""一级科目""),'')='' OR COALESCE(TRIM(""二级科目""),'')='' OR ""金额"" IS NULL",
                @"""月份"",""公司"",""一级科目"",""二级科目"",""金额"""),
            WhereRule("cash_required", "fact_cash_flow", "资金流水", "missing", "error", "现金流分类缺失",
                "资金流水缺少月份、公司或现金流分类，无法正确汇总现金流量。", "补齐公司、月份和现金流量大类/明细。",
                @"COALESCE(TRIM(""月""),'')='' OR COALESCE(TRIM(""公司""),'')='' OR COALESCE(TRIM(""现金流量大类""),'')='' OR COALESCE(TRIM(""现金流量明细""),'')=''",
                @"""月"",""公司"",""现金流量大类"",""现金流量明细"",""摘要"""),
            WhereRule("finished_required", "fact_finished_goods_receipt", "成品入库", "missing", "error", "成品入库关键字段缺失",
                "成品入库缺少日期、SKU、工单、数量或生产成本。", "回查生产入库单并补齐关键字段。",
                @"COALESCE(TRIM(""日期""),'')='' OR COALESCE(TRIM(""SKU2""),'')='' OR COALESCE(TRIM(""工单编号""),'')='' OR ""生产入库"" IS NULL OR ""生产成本"" IS NULL",
                @"""日期"",""SKU2"",""工单编号"",""生产入库"",""生产成本"""),
            WhereRule("semi_required", "fact_semi_finished_receipt", "半成品入库", "missing", "error", "半成品入库关键字段缺失",
                "半成品入库缺少日期、产品品号、工单、数量或成本。", "回查半成品入库单并补齐关键字段。",
                @"COALESCE(TRIM(""日期""),'')='' OR COALESCE(TRIM(""产品品号""),'')='' OR COALESCE(TRIM(""工单编号""),'')='' OR ""生产入库"" IS NULL",
                @"""日期"",""产品品号"",""工单编号"",""生产入库"""),
            WhereRule("outsourcing_required", "fact_outsourcing_receipt", "委外进货", "missing", "error", "委外计费字段缺失",
                "委外记录缺少供应商、验收日期、品号、工艺或验收数量。", "补齐委外计费和供应商匹配字段。",
                @"COALESCE(TRIM(""委外供应商""),'')='' OR COALESCE(TRIM(""验收/退货日""),'')='' OR COALESCE(TRIM(""品号""),'')='' OR ""工艺"" IS NULL OR ""验收/退货数量"" IS NULL",
                @"""委外供应商"",""验收/退货日"",""品号"",""工艺"",""验收/退货数量"""),
            WhereRule("aging_required", "fact_inventory_aging", "存货库龄", "missing", "warning", "库龄主数据缺失",
                "库龄记录缺少品号、品名或仓库，影响库存责任定位。", "补齐物料和仓库主数据。",
                @"COALESCE(TRIM(""品号""),'')='' OR COALESCE(TRIM(""品名""),'')='' OR COALESCE(TRIM(""仓库名称""),'')=''",
                @"""品号"",""品名"",""仓库"",""仓库名称"""),

            // 重复数据
            DuplicateRule("sales_duplicate", "fact_sales", "销售明细", "warning", "疑似重复销售记录",
                "相同期间、SKU、公司、数量、收入和成本完全一致，可能被重复导入。", "结合原始销售单据确认，保留一条有效记录。",
                @"""订单时间"",""SKU2"",""公司"",""数量"",""销售价格"",""直接材料"",""委外加工"",""机加人工"",""包装人工""",
                @"""订单时间"",""SKU2"",""公司"",""数量"",""销售价格"""),
            DuplicateRule("expense_duplicate", "fact_expense", "期间费用", "error", "费用粒度重复",
                "同一公司、科目和月份出现多行，可能造成费用重复汇总。", "核对是否为重复导入；如为合法明细，应增加单据号。",
                @"""公司"",""一级科目"",""二级科目"",""月份""",
                @"""公司"",""一级科目"",""二级科目"",""月份"""),
            DuplicateRule("standard_cost_duplicate", "fact_standard_cost", "标准成本", "error", "标准成本 SKU 重复",
                "同一 SKU2 存在多套标准成本，关联时可能放大成本。", "保留当前有效标准或增加版本/生效日期。",
                @"""SKU2""", @"""SKU2"""),
            DuplicateRule("product_duplicate", "dim_product", "成品SKU", "error", "产品唯一编码重复",
                "产品维度中的 SKU 唯一编码重复。SKU2 允许复用，但 SKU 应保持唯一。", "合并重复产品主数据。",
                @"""SKU""", @"""SKU"""),
            DuplicateRule("outsourcing_price_duplicate", "dim_outsourcing_price", "委外工艺单价", "error", "委外价格键重复",
                "相同工艺、供应商和生效日期存在多条价格。", "保留一条有效价格记录。",
                @"""工艺编号"",""委外供应商"",""生效日期""", @"""工艺编号"",""委外供应商"",""生效日期"""),
            DuplicateRule("outsourcing_weight_duplicate", "dim_outsourcing_weight", "委外子件重量", "warning", "委外品名单重重复",
                "同一品名存在多个单重，委外加工费可能采用不确定值。", "统一品名对应的有效单重。",
                @"""品名""", @"""品名"""),
        };

        foreach (var (table, name) in new[]
        {
            ("fact_raw_material_inventory", "原材料进销存"),
            ("fact_semi_finished_inventory", "半成品进销存"),
            ("fact_finished_goods_inventory", "成品进销存")
        })
        {
            rules.Add(DuplicateRule($"{table}_duplicate", table, name, "error", $"{name}快照重复",
                "同一日期、品号、仓库出现多条快照，会重复计算库存。", "按日期、品号和仓库去重。",
                @"""日期"",""品号"",""仓库""", @"""日期"",""品号"",""仓库"",""仓库名称"""));
        }

        // 日期格式与未来月份
        foreach (var (code, table, name, column) in new[]
        {
            ("sales", "fact_sales", "销售明细", "订单时间"),
            ("expense", "fact_expense", "期间费用", "月份"),
            ("cash", "fact_cash_flow", "资金流水", "月"),
            ("finished", "fact_finished_goods_receipt", "成品入库", "日期"),
            ("semi", "fact_semi_finished_receipt", "半成品入库", "日期"),
            ("outsourcing", "fact_outsourcing_receipt", "委外进货", "验收/退货日"),
            ("payroll", "fact_payroll", "薪资明细", "月份"),
            ("raw_inventory", "fact_raw_material_inventory", "原材料进销存", "日期"),
            ("semi_inventory", "fact_semi_finished_inventory", "半成品进销存", "日期"),
            ("finished_inventory", "fact_finished_goods_inventory", "成品进销存", "日期")
        })
        {
            rules.Add(WhereRule($"{code}_date_invalid", table, name, "date", "error", $"{name}日期格式异常",
                $"{column} 为空、月份越界或不是支持的 YYYYMM / YYYY-MM / YYYY-MM-DD 格式。", "修正日期后重新导入。",
                InvalidDate(column), $"{Q(column)}, ctid::text AS \"行定位\""));
        }
        foreach (var (code, table, name, column) in new[]
        {
            ("sales", "fact_sales", "销售明细", "订单时间"),
            ("expense", "fact_expense", "期间费用", "月份"),
            ("cash", "fact_cash_flow", "资金流水", "月")
        })
        {
            rules.Add(WhereRule($"{code}_future", table, name, "date", "warning", $"{name}存在未来月份",
                "业务数据月份晚于当前月份，需确认是否为预测/预算数据误入实际表。", "确认数据性质；预测数据应进入独立预测表。",
                FutureMonth(column), $"{Q(column)}, ctid::text AS \"行定位\""));
        }

        // 金额与数量勾稽
        rules.AddRange(new[]
        {
            WhereRule("sales_amount_balance", "fact_sales", "销售明细", "amount", "error", "销售额勾稽不平",
                "销售价格与销售单价×数量的差异超过 1 元或千分之一。", "核对单价、数量、折扣和销售额。",
                @"ABS(COALESCE(""销售价格"",0)-COALESCE(""销售单价"",0)*COALESCE(""数量"",0)) > GREATEST(1,ABS(COALESCE(""销售价格"",0))*0.001)",
                @"""订单时间"",""SKU2"",""销售单价"",""数量"",""销售价格"",(""销售单价""*""数量"") AS ""计算销售额"""),
            WhereRule("sales_negative", "fact_sales", "销售明细", "amount", "warning", "销售数量或金额为负",
                "存在负销量、负收入或负直接成本，需确认是否为退货/冲销。", "为退货增加业务类型标识，否则修正符号。",
                @"COALESCE(""数量"",0)<0 OR COALESCE(""销售价格"",0)<0 OR COALESCE(""直接材料"",0)<0 OR COALESCE(""委外加工"",0)<0 OR COALESCE(""机加人工"",0)<0 OR COALESCE(""包装人工"",0)<0",
                @"""订单时间"",""SKU2"",""数量"",""销售价格"",""直接材料"",""委外加工"",""机加人工"",""包装人工"""),
            WhereRule("finished_cost_balance", "fact_finished_goods_receipt", "成品入库", "amount", "error", "成品生产成本勾稽不平",
                "生产成本不等于材料成本、人工成本、制造费用和加工费用合计。", "核对成本组成或总成本字段。",
                @"ABS(COALESCE(""生产成本"",0)-(COALESCE(""材料成本"",0)+COALESCE(""人工成本"",0)+COALESCE(""制造费用"",0)+COALESCE(""加工费用"",0))) > GREATEST(1,ABS(COALESCE(""生产成本"",0))*0.001)",
                @"""日期"",""SKU2"",""工单编号"",""材料成本"",""人工成本"",""制造费用"",""加工费用"",""生产成本"""),
            WhereRule("standard_cost_balance", "fact_standard_cost", "标准成本", "amount", "error", "标准单位成本勾稽不平",
                "单位成本不等于直接材料、委外加工、机加人工和包装人工合计。", "重新计算或修正标准成本组成。",
                @"ABS(COALESCE(""单位成本"",0)-(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0))) > GREATEST(0.02,ABS(COALESCE(""单位成本"",0))*0.001)",
                @"""SKU2"",""直接材料"",""委外加工"",""机加人工"",""包装人工"",""单位成本"""),
            WhereRule("cash_empty_or_both", "fact_cash_flow", "资金流水", "amount", "warning", "资金流水收付方向异常",
                "同一行同时存在收入和付款，或收入付款均为零。", "拆分收付款或补齐发生金额。",
                $@"({cashIncome}=0 AND {cashPayment}=0) OR ({cashIncome}<>0 AND {cashPayment}<>0)",
                @"""月"",""公司"",""摘要"",""收入金额（元）"",""付款金额(元)"""),
            WhereRule("cash_negative", "fact_cash_flow", "资金流水", "amount", "error", "现金流金额为负",
                "收入或付款金额为负，可能造成现金流方向反转。", "使用收付方向字段表达方向，金额保持非负。",
                $@"{cashIncome}<0 OR {cashPayment}<0",
                @"""月"",""公司"",""摘要"",""收入金额（元）"",""付款金额(元)"""),
            WhereRule("aging_negative", "fact_inventory_aging", "存货库龄", "amount", "warning", "库龄数量或金额为负",
                "库龄区间出现负数量或负金额，需确认是否为冲销。", "核对库存快照和冲销口径。",
                @"COALESCE(""30日以内库存数量"",0)<0 OR COALESCE(""30日以内库存金额"",0)<0 OR COALESCE(""30 至 60日库存数量"",0)<0 OR COALESCE(""30 至 60日库存金额"",0)<0 OR COALESCE(""60 至 90日库存数量"",0)<0 OR COALESCE(""60 至 90日库存金额"",0)<0 OR COALESCE(""90 至 180日库存数量"",0)<0 OR COALESCE(""90 至 180日库存金额"",0)<0 OR COALESCE(""180 至 360日库存数量"",0)<0 OR COALESCE(""180 至 360日库存金额"",0)<0 OR COALESCE(""360日以上库存数量"",0)<0 OR COALESCE(""360日以上库存金额"",0)<0",
                @"""品号"",""品名"",""仓库名称"",""30日以内库存数量"",""30日以内库存金额"",""360日以上库存数量"",""360日以上库存金额"""),
        });

        // 跨表关联完整性
        rules.Add(new QualityRule("sales_product_missing", "fact_sales", "销售明细", "reference", "warning", "销售 SKU 缺少产品主数据",
            "销售 SKU2 无法匹配成品维度，产品名称和类别可能缺失。", "在成品维度补充对应 SKU2。",
            @"SELECT COUNT(*)::bigint FROM fact_sales s WHERE COALESCE(TRIM(s.""SKU2""),'')<>'' AND NOT EXISTS(SELECT 1 FROM dim_product p WHERE p.""SKU2""=s.""SKU2"")",
            @"SELECT s.""订单时间"",s.""SKU"",s.""SKU2"",s.""产品类别"" FROM fact_sales s WHERE COALESCE(TRIM(s.""SKU2""),'')<>'' AND NOT EXISTS(SELECT 1 FROM dim_product p WHERE p.""SKU2""=s.""SKU2"") LIMIT 10"));
        rules.Add(new QualityRule("expense_structure_missing", "fact_expense", "期间费用", "reference", "error", "费用科目缺少结构映射",
            "费用一级/二级科目无法匹配费用结构，CVP 固定变动分类会遗漏。", "在费用结构维度补充科目映射。",
            @"SELECT COUNT(*)::bigint FROM fact_expense e WHERE NOT EXISTS(SELECT 1 FROM dim_expense_structure d WHERE d.""一级科目""=e.""一级科目"" AND d.""二级科目""=e.""二级科目"")",
            @"SELECT e.""月份"",e.""公司"",e.""一级科目"",e.""二级科目"",e.""金额"" FROM fact_expense e WHERE NOT EXISTS(SELECT 1 FROM dim_expense_structure d WHERE d.""一级科目""=e.""一级科目"" AND d.""二级科目""=e.""二级科目"") LIMIT 10"));
        rules.Add(new QualityRule("outsourcing_weight_missing", "fact_outsourcing_receipt", "委外进货", "reference", "error", "委外品名缺少单位重量",
            "委外品名无法匹配单位重量，按重量计算的加工费会变为零。", "在委外子件重量维度补充品名和重量。",
            @"SELECT COUNT(*)::bigint FROM fact_outsourcing_receipt o WHERE NOT EXISTS(SELECT 1 FROM dim_outsourcing_weight w WHERE w.""品名""=o.""品名"")",
            @"SELECT o.""验收/退货日"",o.""品号"",o.""品名"",o.""委外供应商"",o.""工艺"" FROM fact_outsourcing_receipt o WHERE NOT EXISTS(SELECT 1 FROM dim_outsourcing_weight w WHERE w.""品名""=o.""品名"") LIMIT 10"));

        return rules;
    }

    public static void MapDataQualityEndpoints(this WebApplication app, string connStr)
    {
        app.MapGet("/api/data-quality", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin"))
                return Results.Json(new { message = "仅财务总监可执行数据质量检查" }, statusCode: 403);

            var started = DateTime.UtcNow;
            var rules = BuildRules();
            var tables = rules.Select(x => x.Table).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            await using var db = new NpgsqlConnection(connStr);
            await db.OpenAsync();

            var rowCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
                rowCounts[table] = await db.ExecuteScalarAsync<long>($"SELECT COUNT(*)::bigint FROM {Q(table)}");

            var results = new List<QualityResult>();
            foreach (var rule in rules)
            {
                try
                {
                    var count = await db.ExecuteScalarAsync<long>(rule.CountSql);
                    var samples = count > 0
                        ? (await db.QueryAsync(rule.SampleSql)).Take(10).Cast<object>().ToList()
                        : new List<object>();
                    results.Add(new QualityResult(rule.Code, rule.Table, rule.TableName, rule.Category, rule.Severity,
                        rule.Title, rule.Description, rule.Suggestion, count, count == 0 ? "passed" : "issue", samples));
                }
                catch (Exception ex)
                {
                    results.Add(new QualityResult(rule.Code, rule.Table, rule.TableName, rule.Category, "error",
                        rule.Title, rule.Description, "规则执行失败，请检查表结构。", 1, "failed",
                        new List<object> { new { error = ex.Message } }));
                }
            }

            double score = 100;
            foreach (var result in results.Where(x => x.Status != "passed"))
            {
                var denominator = Math.Max(1, rowCounts.GetValueOrDefault(result.Table, 1));
                var rate = Math.Min(1d, (double)result.IssueCount / denominator);
                score -= result.Severity == "error" ? Math.Min(12, 3 + rate * 25) : Math.Min(6, 1 + rate * 15);
            }
            score = Math.Round(Math.Max(0, score), 1);

            var categoryNames = new Dictionary<string, string>
            {
                ["missing"] = "缺失字段",
                ["duplicate"] = "重复数据",
                ["date"] = "日期异常",
                ["amount"] = "金额勾稽",
                ["reference"] = "关联完整性"
            };
            var categories = results.GroupBy(x => x.Category).Select(group => new
            {
                code = group.Key,
                name = categoryNames.GetValueOrDefault(group.Key, group.Key),
                rules = group.Count(),
                passed = group.Count(x => x.Status == "passed"),
                issues = group.Count(x => x.Status != "passed"),
                issueRows = group.Where(x => x.Status != "passed").Sum(x => x.IssueCount)
            }).OrderBy(x => x.code).ToList();
            var tableStats = tables.Select(table => new
            {
                table,
                name = results.First(x => x.Table == table).TableName,
                rows = rowCounts[table],
                rules = results.Count(x => x.Table == table),
                issueRules = results.Count(x => x.Table == table && x.Status != "passed"),
                issueRows = results.Where(x => x.Table == table && x.Status != "passed").Sum(x => x.IssueCount)
            }).OrderByDescending(x => x.issueRules).ThenBy(x => x.table).ToList();

            return Results.Ok(new
            {
                checkedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                durationMs = (long)(DateTime.UtcNow - started).TotalMilliseconds,
                summary = new
                {
                    score,
                    totalRules = results.Count,
                    passedRules = results.Count(x => x.Status == "passed"),
                    issueRules = results.Count(x => x.Status != "passed"),
                    errorRules = results.Count(x => x.Status != "passed" && x.Severity == "error"),
                    warningRules = results.Count(x => x.Status != "passed" && x.Severity == "warning"),
                    issueRows = results.Where(x => x.Status != "passed").Sum(x => x.IssueCount),
                    scannedTables = tables.Count,
                    scannedRows = rowCounts.Values.Sum()
                },
                categories,
                tables = tableStats,
                rules = results.OrderBy(x => x.Status == "passed" ? 1 : 0).ThenBy(x => x.Severity == "error" ? 0 : 1).ThenByDescending(x => x.IssueCount)
            });
        });
    }
}
