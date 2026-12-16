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

    static string InvalidPayrollMonth(string column)
    {
        var q = Q(column);
        return $@"COALESCE(TRIM({q}), '') = '' OR NOT (
            {q} ~ '^([1-9]|1[0-2])月$'
            OR {q} ~ '^\d{{4}}(0[1-9]|1[0-2])$'
            OR {q} ~ '^\d{{4}}[-/](0?[1-9]|1[0-2])([-/]\d{{1,2}})?$'
        )";
    }

    static string DateMonthExpression(string column)
    {
        var q = Q(column);
        return $@"CASE
            WHEN {q} ~ '^\d{{6}}$' THEN substring({q},1,4)||'-'||substring({q},5,2)
            WHEN {q} ~ '^\d{{4}}-(0?[1-9]|1[0-2])' THEN substring({q},1,4)||'-'||lpad(split_part({q},'-',2),2,'0')
            ELSE '' END";
    }

    static string PayrollMonthExpression(string dateColumn, string monthColumn)
    {
        var date = Q(dateColumn);
        var month = Q(monthColumn);
        return $@"CASE
            WHEN {month} ~ '^([1-9]|1[0-2])月$'
                THEN substring({date},1,4)||'-'||lpad(regexp_replace({month},'月$',''),2,'0')
            WHEN {month} ~ '^\d{{6}}$'
                THEN substring({month},1,4)||'-'||substring({month},5,2)
            WHEN {month} ~ '^\d{{4}}[-/](0?[1-9]|1[0-2])'
                THEN substring({month},1,4)||'-'||lpad(split_part(replace({month},'/','-'),'-',2),2,'0')
            ELSE '' END";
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
            new QualityRule("sales_required", "fact_sales", "销售明细", "missing", "error", "销售关键字段或有效收入缺失",
                "订单日期、SKU、公司、销量缺失，或按收入快照、成交单价、价格历史仍无法得到收入。", "补齐源单据关键字段或维护销售日期有效价格后重新导入。",
                @"SELECT COUNT(*)::bigint FROM vw_sales_profit_base WHERE COALESCE(TRIM(""订单时间""),'')='' OR COALESCE(TRIM(""SKU2""),'')='' OR COALESCE(TRIM(""公司""),'')='' OR ""数量"" IS NULL OR ""有效销售收入"" IS NULL",
                @"SELECT ""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",""销售价格"",""销售单价"",""有效销售收入"",""收入计算状态"" FROM vw_sales_profit_base WHERE COALESCE(TRIM(""订单时间""),'')='' OR COALESCE(TRIM(""SKU2""),'')='' OR COALESCE(TRIM(""公司""),'')='' OR ""数量"" IS NULL OR ""有效销售收入"" IS NULL LIMIT 10"),
            WhereRule("sales_zero_revenue", "vw_sales_profit_base", "销售盈利统一底表", "amount", "warning", "非零销量但有效收入为零",
                "存在销量但收入为零，系统会保留零收入快照，但利润可能被低估。", "确认是否为赠品、索赔或真实零收入；否则补录实际收入或成交单价。",
                @"COALESCE(""数量"",0)<>0 AND COALESCE(""有效销售收入"",0)=0",
                @"""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",""销售价格"",""有效销售收入"",""有效收入来源"""),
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
                "库龄记录缺少日期、品号或品名，无法按期间及品号主数据正确归类。", "补齐快照日期和物料标识；新版汇总库龄允许不提供仓库。",
                @"COALESCE(TRIM(""日期""),'')='' OR COALESCE(TRIM(""品号""),'')='' OR COALESCE(TRIM(""品名""),'')=''",
                @"""日期"",""品号"",""品名"",""仓库"",""仓库名称"""),

            // 重复数据
            DuplicateRule("sales_duplicate", "fact_sales", "销售明细", "warning", "疑似重复销售记录",
                "相同期间、SKU、公司、数量、收入和成本完全一致，可能被重复导入。", "结合原始销售单据确认，保留一条有效记录。",
                @"""订单时间"",""SKU2"",""公司"",""数量"",""销售价格"",""直接材料"",""委外加工"",""机加人工"",""包装人工""",
                @"""订单时间"",""SKU2"",""公司"",""数量"",""销售价格"""),
            DuplicateRule("expense_duplicate", "fact_expense", "期间费用", "error", "费用粒度重复",
                "同一公司、科目和月份出现多行，可能造成费用重复汇总。", "核对是否为重复导入；如为合法明细，应增加单据号。",
                @"""公司"",""一级科目"",""二级科目"",""月份""",
                @"""公司"",""一级科目"",""二级科目"",""月份"""),
            DuplicateRule("standard_cost_duplicate", "fact_standard_cost", "标准成本", "error", "标准成本版本键重复",
                "同一 SKU2、同一生效日期存在多条标准成本。", "每个 SKU2 在同一生效日期只保留一个版本。",
                @"""SKU2"",""生效日期""", @"""SKU2"",""生效日期"""),
            DuplicateRule("product_duplicate", "dim_product", "成品SKU", "error", "产品唯一编码重复",
                "产品维度中的 SKU 唯一编码重复。SKU2 允许复用，但 SKU 应保持唯一。", "合并重复产品主数据。",
                @"""SKU""", @"""SKU"""),
            WhereRule("item_master_category_unknown", "dim_item_master", "品号信息", "invalid", "warning", "品号类别编码未识别",
                "品号类别编码不在 ERP 当前有效类别表中；系统暂归入“其他”，库龄三分类可能遗漏。",
                "核对 ERP 品号类别；有效编码为 10/20/30/40/50/60/S101/S201/S301/S401/S501。",
                @"""品号类别名称""='未识别'",
                @"""品号"",""品名"",""主要仓库"",""品号类别编码"",""存货分类"""),
            WhereRule("product_price_version_missing", "dim_product_price", "成品销售价格历史", "missing", "warning", "启用价格缺少版本",
                "启用的销售价格没有价格版本，写入销售快照后无法追溯价格来源。", "为价格记录补充稳定的价格版本。",
                @"COALESCE(""状态"",'启用')='启用' AND COALESCE(TRIM(""价格版本""),'')=''",
                @"""SKU"",""SKU2"",""公司"",""未税单价"",""生效日期"",""失效日期"""),
            WhereRule("standard_cost_version_missing", "fact_standard_cost", "标准成本", "missing", "warning", "启用标准成本缺少版本",
                "启用的标准成本没有成本版本，销售成本快照无法追溯。", "为标准成本补充稳定的成本版本。",
                @"COALESCE(""状态"",'启用')='启用' AND COALESCE(TRIM(""成本版本""),'')=''",
                @"""SKU2"",""直接材料"",""委外加工"",""机加人工"",""包装人工"",""生效日期"",""失效日期"""),
            DuplicateRule("outsourcing_price_duplicate", "dim_outsourcing_price", "委外工艺单价", "error", "委外价格键重复",
                "相同工艺、供应商、品名适用范围和生效日期存在多条价格。", "保留一条有效价格记录。",
                @"""工艺编号"",""委外供应商"",""品名"",""生效日期""", @"""工艺编号"",""委外供应商"",""品名"",""计价方式"",""单位"",""单价"",""生效日期"""),
            WhereRule("outsourcing_pricing_method_invalid", "dim_outsourcing_price", "委外工艺单价", "invalid", "error", "委外计价方式未配置",
                "启用价格没有配置为按重量或按件，系统无法确定计费基数。", "在委外工艺单价表将计价方式维护为按重量或按件。",
                @"COALESCE(""状态"",'启用')='启用' AND COALESCE(TRIM(""计价方式""),'') NOT IN ('按重量','按件')",
                @"""工艺编号"",""项目名称"",""委外供应商"",""品名"",""计价方式"",""单位"",""单价"",""生效日期"""),
            WhereRule("outsourcing_price_version_missing", "dim_outsourcing_price", "委外工艺单价", "missing", "warning", "委外价格缺少版本",
                "启用的委外价格没有价格版本，付款明细无法稳定追溯。", "为价格记录补充稳定的价格版本。",
                @"COALESCE(""状态"",'启用')='启用' AND COALESCE(TRIM(""价格版本""),'')=''",
                @"""工艺编号"",""委外供应商"",""品名"",""计价方式"",""单价"",""生效日期"""),
            DuplicateRule("outsourcing_weight_duplicate", "dim_outsourcing_weight", "委外子件重量", "warning", "委外品名单重重复",
                "相同品号和品名存在多个单重，按重量计价可能采用不确定值。", "同一匹配键只保留一个有效单重。",
                @"""品号"",""品名""", @"""品号"",""品名"",""重量"",""单位"""),
            WhereRule("outsourcing_weight_key_missing", "dim_outsourcing_weight", "委外子件重量", "missing", "error", "委外重量缺少匹配键",
                "重量记录同时缺少品号和品名，无法与委外进货匹配。", "至少维护品号或品名；建议优先维护品号。",
                @"COALESCE(TRIM(""品号""),'')='' AND COALESCE(TRIM(""品名""),'')=''",
                @"""品号"",""品名"",""重量"",""单位"""),
            WhereRule("outsourcing_weight_nonpositive", "dim_outsourcing_weight", "委外子件重量", "invalid", "warning", "委外单重为空或不大于零",
                "按重量计价时，空值或非正数单重会使计算金额为零。", "核对并补充正确的KG单重；不再使用的记录可停用。",
                @"COALESCE(""状态"",'启用')='启用' AND (""重量"" IS NULL OR ""重量""<=0)",
                @"""品号"",""品名"",""重量"",""单位"",""状态"""),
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
            ("payroll", "fact_payroll", "薪资明细", "日期"),
            ("aging", "fact_inventory_aging", "存货库龄", "日期"),
            ("raw_inventory", "fact_raw_material_inventory", "原材料进销存", "日期"),
            ("semi_inventory", "fact_semi_finished_inventory", "半成品进销存", "日期"),
            ("finished_inventory", "fact_finished_goods_inventory", "成品进销存", "日期")
        })
        {
            rules.Add(WhereRule($"{code}_date_invalid", table, name, "date", "error", $"{name}日期格式异常",
                $"{column} 为空、月份越界或不是支持的 YYYYMM / YYYY-MM / YYYY-MM-DD 格式。", "修正日期后重新导入。",
                InvalidDate(column), $"{Q(column)}, ctid::text AS \"行定位\""));
        }
        rules.Add(WhereRule("payroll_month_invalid", "fact_payroll", "薪资明细", "date", "error", "薪资明细月份格式异常",
            "月份为空或不是支持的 N月 / YYYYMM / YYYY-MM / YYYY-MM-DD 格式。", "修正月份标签后重新导入。",
            InvalidPayrollMonth("月份"), $"{Q("日期")},{Q("月份")}, ctid::text AS \"行定位\""));
        rules.Add(WhereRule("payroll_month_date_mismatch", "fact_payroll", "薪资明细", "date", "error", "薪资日期与月份不一致",
            "日期对应的年月与月份标签不一致，可能导致薪资归入错误期间。", "核对日期和月份，确保两者指向同一期间。",
            $"NOT ({InvalidDate("日期")}) AND NOT ({InvalidPayrollMonth("月份")}) AND {DateMonthExpression("日期")} <> {PayrollMonthExpression("日期", "月份")}",
            $"{Q("日期")},{Q("月份")}, ctid::text AS \"行定位\""));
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
                @"""销售价格"" IS NOT NULL AND ""销售单价"" IS NOT NULL AND ABS(""销售价格""-""销售单价""*COALESCE(""数量"",0)) > GREATEST(1,ABS(""销售价格"")*0.001)",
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
            WhereRule("semi_finished_cost_balance", "fact_semi_finished_cost", "半成品成本BOM", "amount", "error", "半成品单位成本勾稽不平",
                "合计不等于材料成本、人工成本、委外成本、制造费用和管理费用合计。", "重新计算或修正半成品成本组成。",
                @"COALESCE(btrim(""元件品号""),'')='' OR ""合计"" IS NULL OR ABS(COALESCE(""合计"",0)-(COALESCE(""材料成本"",0)+COALESCE(""人工成本"",0)+COALESCE(""委外成本"",0)+COALESCE(""制造费用"",0)+COALESCE(""管理费用"",0))) > GREATEST(0.02,ABS(COALESCE(""合计"",0))*0.001)",
                @"""产品"",""阶次"",""元件品号"",""品名"",""材料成本"",""人工成本"",""委外成本"",""制造费用"",""管理费用"",""合计"""),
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
        rules.Add(new QualityRule("aging_item_master_missing", "fact_inventory_aging", "存货库龄", "reference", "warning", "库龄品号缺少品号信息",
            "库龄品号无法匹配品号信息；无仓库模板下系统不能可靠判定原材料、半成品或成品。",
            "先覆盖导入 ERP 品号信息，再导入同期间库龄；不要用品号前缀猜测类别。",
            @"SELECT COUNT(*)::bigint
              FROM fact_inventory_aging a
              WHERE COALESCE(btrim(a.""品号""),'')<>''
                AND NOT EXISTS (SELECT 1 FROM dim_item_master i WHERE i.""品号""=btrim(a.""品号""))",
            @"SELECT a.""日期"",a.""品号"",a.""品名"",a.""仓库"",a.""仓库名称""
              FROM fact_inventory_aging a
              WHERE COALESCE(btrim(a.""品号""),'')<>''
                AND NOT EXISTS (SELECT 1 FROM dim_item_master i WHERE i.""品号""=btrim(a.""品号""))
              LIMIT 10"));
        rules.Add(new QualityRule("product_price_overlap", "dim_product_price", "成品销售价格历史", "reference", "error", "销售价格生效期间重叠",
            "同一成品SKU和公司存在重叠的启用价格期间，自动定价可能采用错误版本。", "调整生效/失效日期，确保任意日期只有一条启用价格。",
            @"SELECT COUNT(*)::bigint FROM dim_product_price p WHERE COALESCE(p.""状态"",'启用')='启用' AND EXISTS (
                SELECT 1 FROM dim_product_price x
                WHERE x.ctid<>p.ctid AND x.""SKU""=p.""SKU"" AND x.""公司""=p.""公司""
                  AND COALESCE(x.""状态"",'启用')='启用'
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)'))",
            @"SELECT p.""SKU"",p.""SKU2"",p.""公司"",p.""未税单价"",p.""生效日期"",p.""失效日期"",p.""价格版本""
              FROM dim_product_price p WHERE COALESCE(p.""状态"",'启用')='启用' AND EXISTS (
                SELECT 1 FROM dim_product_price x
                WHERE x.ctid<>p.ctid AND x.""SKU""=p.""SKU"" AND x.""公司""=p.""公司""
                  AND COALESCE(x.""状态"",'启用')='启用'
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')) LIMIT 10"));
        rules.Add(new QualityRule("standard_cost_overlap", "fact_standard_cost", "标准成本", "reference", "error", "标准成本生效期间重叠",
            "同一 SKU2 存在重叠的启用标准成本期间，销售成本可能采用不确定版本。", "调整生效/失效日期，确保任意销售日期只有一个启用版本。",
            @"SELECT COUNT(*)::bigint FROM fact_standard_cost p WHERE COALESCE(p.""状态"",'启用')='启用' AND EXISTS (
                SELECT 1 FROM fact_standard_cost x
                WHERE x.ctid<>p.ctid AND x.""SKU2""=p.""SKU2""
                  AND COALESCE(x.""状态"",'启用')='启用'
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)'))",
            @"SELECT p.""SKU2"",p.""直接材料"",p.""委外加工"",p.""机加人工"",p.""包装人工"",p.""生效日期"",p.""失效日期"",p.""成本版本""
              FROM fact_standard_cost p WHERE COALESCE(p.""状态"",'启用')='启用' AND EXISTS (
                SELECT 1 FROM fact_standard_cost x
                WHERE x.ctid<>p.ctid AND x.""SKU2""=p.""SKU2""
                  AND COALESCE(x.""状态"",'启用')='启用'
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')) LIMIT 10"));
        rules.Add(new QualityRule("semi_finished_cost_overlap", "fact_semi_finished_cost", "半成品成本BOM", "reference", "error", "半成品成本生效期间重叠",
            "同一元件品号的不同成本版本存在重叠生效期间，库存和委外报废成本可能采用错误版本。", "调整生效/失效日期，确保不同版本的有效期间不重叠。",
            @"SELECT COUNT(*)::bigint FROM fact_semi_finished_cost p WHERE EXISTS (
                SELECT 1 FROM fact_semi_finished_cost x
                WHERE x.ctid<>p.ctid AND btrim(x.""元件品号"")=btrim(p.""元件品号"")
                  AND x.""生效日期""<>p.""生效日期""
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)'))",
            @"SELECT p.""产品"",p.""阶次"",p.""元件品号"",p.""品名"",p.""合计"",p.""生效日期"",p.""失效日期""
              FROM fact_semi_finished_cost p WHERE EXISTS (
                SELECT 1 FROM fact_semi_finished_cost x
                WHERE x.ctid<>p.ctid AND btrim(x.""元件品号"")=btrim(p.""元件品号"")
                  AND x.""生效日期""<>p.""生效日期""
                  AND daterange(x.""生效日期"",x.""失效日期"",'[)') && daterange(p.""生效日期"",p.""失效日期"",'[)')) LIMIT 10"));
        rules.Add(WhereRule("sales_price_baseline_missing", "vw_sales_profit_base", "销售盈利统一底表", "reference", "warning", "销售记录缺少价格基准",
            "销售收入可以计算，但没有匹配到销售日期有效价格，无法完整分析调价和折扣影响。", "维护成品销售价格历史；已有实际收入保持不变。",
            @"""收入基准价格"" IS NULL",
            @"""订单时间"",""SKU"",""SKU2"",""公司"",""销售单价"",""销售价格"",""有效销售收入"",""有效收入来源"",""收入价格匹配层级"""));
        rules.Add(WhereRule("sales_cost_snapshot_missing", "vw_sales_profit_base", "销售盈利统一底表", "missing", "error", "销售记录缺少四项成本快照",
            "销售利润必须使用销售时保存的四项标准成本快照；任一成本为空都会使利润不完整。", "补齐销售日期有效标准成本后，按指定月份执行销售成本重算。",
            @"""成本快照状态""='成本快照缺失'",
            @"""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",""利润直接材料"",""利润委外加工"",""利润机加人工"",""利润包装人工"",""成本快照状态"""));
        rules.Add(WhereRule("sales_standard_cost_missing", "vw_sales_profit_base", "销售盈利统一底表", "reference", "warning", "销售日期缺少有效标准成本版本",
            "成本快照仍会保留，但销售日期没有可追溯的标准成本版本，无法安全重算。", "补齐标准成本版本和生效期间后，再按指定月份重算。",
            @"""标准成本匹配状态""='未匹配标准成本'",
            @"""订单时间"",""SKU"",""SKU2"",""公司"",""数量"",""成本版本"",""匹配标准成本版本"",""成本快照状态"""));
        rules.Add(new QualityRule("expense_structure_missing", "fact_expense", "期间费用", "reference", "error", "费用科目缺少结构映射",
            "费用一级/二级科目无法匹配费用结构，CVP 固定成本归集可能遗漏。", "在费用结构维度补充科目映射。",
            @"SELECT COUNT(*)::bigint FROM fact_expense e WHERE NOT EXISTS(SELECT 1 FROM dim_expense_structure d WHERE d.""一级科目""=e.""一级科目"" AND d.""二级科目""=e.""二级科目"")",
            @"SELECT e.""月份"",e.""公司"",e.""一级科目"",e.""二级科目"",e.""金额"" FROM fact_expense e WHERE NOT EXISTS(SELECT 1 FROM dim_expense_structure d WHERE d.""一级科目""=e.""一级科目"" AND d.""二级科目""=e.""二级科目"") LIMIT 10"));
        rules.Add(new QualityRule("expense_detail_reconcile_mismatch", "fact_expense_detail", "期间费用发生明细", "reference", "warning", "费用明细与利润表汇总额存在差异",
            "已导入底层凭证/存货单据明细的科目，其明细合计数与 fact_expense 汇总额偏差超过 0.05 元。", "请重新执行该月费用明细导入或核对是否手工改动了 fact_expense。",
            @"SELECT COUNT(*)::bigint FROM (
                SELECT d.""月份"", d.""公司"", d.""一级科目"", d.""二级科目"",
                       SUM(d.""核算金额"")::numeric AS det_amt,
                       COALESCE((SELECT SUM(e.""金额"")::numeric FROM fact_expense e
                                 WHERE btrim(e.""月份"")=d.""月份"" AND btrim(e.""公司"")=d.""公司""
                                   AND btrim(e.""一级科目"")=d.""一级科目"" AND btrim(e.""二级科目"")=d.""二级科目""), 0) AS exp_amt
                FROM fact_expense_detail d
                GROUP BY 1,2,3,4
              ) t WHERE ABS(t.det_amt - t.exp_amt) > 0.05",
            @"SELECT ""月份"", ""公司"", ""一级科目"", ""二级科目"", det_amt AS ""明细合计"", exp_amt AS ""汇总金额"", (det_amt - exp_amt) AS ""差异"" FROM (
                SELECT d.""月份"", d.""公司"", d.""一级科目"", d.""二级科目"",
                       SUM(d.""核算金额"")::numeric AS det_amt,
                       COALESCE((SELECT SUM(e.""金额"")::numeric FROM fact_expense e
                                 WHERE btrim(e.""月份"")=d.""月份"" AND btrim(e.""公司"")=d.""公司""
                                   AND btrim(e.""一级科目"")=d.""一级科目"" AND btrim(e.""二级科目"")=d.""二级科目""), 0) AS exp_amt
                FROM fact_expense_detail d
                GROUP BY 1,2,3,4
              ) t WHERE ABS(t.det_amt - t.exp_amt) > 0.05 LIMIT 10"));
        rules.Add(new QualityRule("outsourcing_weight_missing", "fact_outsourcing_receipt", "委外进货", "reference", "error", "委外品名缺少单位重量",
            "委外品名无法匹配单位重量，按重量计算的加工费会变为零。", "在委外子件重量维度补充品名和重量。",
            @"SELECT COUNT(*)::bigint FROM fact_outsourcing_receipt o WHERE NOT EXISTS(SELECT 1 FROM dim_outsourcing_weight w WHERE w.""品名""=o.""品名"")",
            @"SELECT o.""验收/退货日"",o.""品号"",o.""品名"",o.""委外供应商"",o.""工艺"" FROM fact_outsourcing_receipt o WHERE NOT EXISTS(SELECT 1 FROM dim_outsourcing_weight w WHERE w.""品名""=o.""品名"") LIMIT 10"));
        rules.Add(new QualityRule("inventory_mapping_finished_cost_missing", "dim_inventory_cost_mapping", "库存标准成本映射", "reference", "warning",
            "成品映射编码暂缺有效标准成本",
            "允许先导入映射；这些成品标准成本编码在映射生效日尚无可用标准成本，不会阻止映射维护。",
            "后续在成品标准成本表补充对应 SKU2、单位成本和生效期间；补齐前相关库存金额标记为待维护。",
            @"SELECT COUNT(DISTINCT m.""标准成本编码"")::bigint
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='成品'
                AND NOT EXISTS (
                    SELECT 1 FROM fact_standard_cost c
                    WHERE btrim(c.""SKU2"")=btrim(m.""标准成本编码"")
                      AND COALESCE(c.""状态"",'启用')='启用'
                      AND c.""生效日期""<=m.""生效日期""
                      AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.""生效日期""))",
            @"SELECT m.""库存品号"",m.""库存品名"",m.""标准成本编码"",m.""生效日期""
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='成品'
                AND NOT EXISTS (
                    SELECT 1 FROM fact_standard_cost c
                    WHERE btrim(c.""SKU2"")=btrim(m.""标准成本编码"")
                      AND COALESCE(c.""状态"",'启用')='启用'
                      AND c.""生效日期""<=m.""生效日期""
                      AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.""生效日期""))
              ORDER BY m.""标准成本编码"",m.""库存品号"" LIMIT 10"));
        rules.Add(new QualityRule("inventory_mapping_semi_cost_missing", "dim_inventory_cost_mapping", "库存标准成本映射", "reference", "warning",
            "半成品映射编码暂缺单位成本",
            "允许先导入映射；这些半成品标准成本编码尚未在半成品成本表得到非空合计成本。",
            "后续在半成品成本表补充对应元件品号和合计成本；补齐前相关库存金额标记为待维护。",
            @"SELECT COUNT(DISTINCT m.""标准成本编码"")::bigint
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='半成品'
                AND NOT EXISTS (
                    SELECT 1 FROM fact_semi_finished_cost c
                    WHERE btrim(c.""元件品号"")=btrim(m.""标准成本编码"")
                      AND c.""合计"" IS NOT NULL
                      AND c.""生效日期""<=m.""生效日期""
                      AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.""生效日期""))",
            @"SELECT m.""库存品号"",m.""库存品名"",m.""标准成本编码"",m.""生效日期""
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='半成品'
                AND NOT EXISTS (
                    SELECT 1 FROM fact_semi_finished_cost c
                    WHERE btrim(c.""元件品号"")=btrim(m.""标准成本编码"")
                      AND c.""合计"" IS NOT NULL
                      AND c.""生效日期""<=m.""生效日期""
                      AND (c.""失效日期"" IS NULL OR c.""失效日期"">m.""生效日期""))
              ORDER BY m.""标准成本编码"",m.""库存品号"" LIMIT 10"));
        rules.Add(new QualityRule("inventory_mapping_product_sku2_missing", "dim_inventory_cost_mapping", "库存标准成本映射", "reference", "warning",
            "成品映射编码未进入成品 SKU2 维度",
            "映射表可以先维护且成品 SKU 表可以包含更多 SKU2；这里只提示映射目标尚未出现在成品 SKU 主数据中。",
            "确认编码无误后，在成品 SKU 主数据补充对应 SKU2；不要用库存品名替代标准成本编码。",
            @"SELECT COUNT(DISTINCT m.""标准成本编码"")::bigint
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='成品'
                AND NOT EXISTS (
                    SELECT 1 FROM dim_product p WHERE btrim(p.""SKU2"")=btrim(m.""标准成本编码""))",
            @"SELECT m.""库存品号"",m.""库存品名"",m.""标准成本编码"",m.""生效日期""
              FROM dim_inventory_cost_mapping m
              WHERE COALESCE(btrim(m.""状态""),'启用')='启用' AND m.""库存类别""='成品'
                AND NOT EXISTS (
                    SELECT 1 FROM dim_product p WHERE btrim(p.""SKU2"")=btrim(m.""标准成本编码""))
              ORDER BY m.""标准成本编码"",m.""库存品号"" LIMIT 10"));
        rules.Add(new QualityRule("finished_inventory_mapping_missing", "fact_finished_goods_inventory", "成品进销存", "reference", "warning",
            "成品事实 SKU 缺少库存成本映射",
            "成品进销存或成品库龄中存在库存品号，但映射表没有对应的启用库存品号。",
            "仅为实际进入库存事实表的品号补充映射；不要求成品 SKU 主数据与映射表数量一致。",
            @"WITH required AS (
                  SELECT DISTINCT btrim(""品号"") AS inventory_no
                  FROM fact_finished_goods_inventory WHERE COALESCE(btrim(""品号""),'')<>''
                  UNION
                  SELECT DISTINCT btrim(a.""品号"") AS inventory_no
                  FROM fact_inventory_aging a
                  LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
                  WHERE COALESCE(btrim(a.""品号""),'')<>''
                    AND COALESCE(i.""存货分类"",
                        CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%成品%' THEN '成品' ELSE '其他' END)='成品'
              )
              SELECT COUNT(*)::bigint FROM required r
              WHERE NOT EXISTS (
                  SELECT 1 FROM dim_inventory_cost_mapping m
                  WHERE COALESCE(btrim(m.""状态""),'启用')='启用'
                    AND m.""库存类别""='成品' AND btrim(m.""库存品号"")=r.inventory_no)",
            @"WITH required AS (
                  SELECT '成品进销存' AS source,btrim(""品号"") AS inventory_no,MAX(""品名"") AS inventory_name
                  FROM fact_finished_goods_inventory WHERE COALESCE(btrim(""品号""),'')<>'' GROUP BY btrim(""品号"")
                  UNION ALL
                  SELECT '库龄表' AS source,btrim(a.""品号"") AS inventory_no,MAX(a.""品名"") AS inventory_name
                  FROM fact_inventory_aging a
                  LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
                  WHERE COALESCE(btrim(a.""品号""),'')<>''
                    AND COALESCE(i.""存货分类"",
                        CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%成品%' THEN '成品' ELSE '其他' END)='成品'
                  GROUP BY btrim(a.""品号"")
              )
              SELECT r.source AS ""来源"",r.inventory_no AS ""库存品号"",r.inventory_name AS ""库存品名""
              FROM required r
              WHERE NOT EXISTS (
                  SELECT 1 FROM dim_inventory_cost_mapping m
                  WHERE COALESCE(btrim(m.""状态""),'启用')='启用'
                    AND m.""库存类别""='成品' AND btrim(m.""库存品号"")=r.inventory_no)
              ORDER BY r.inventory_no LIMIT 10"));
        rules.Add(new QualityRule("semi_inventory_mapping_missing", "fact_semi_finished_inventory", "半成品进销存", "reference", "warning",
            "半成品事实 SKU 缺少库存成本映射",
            "半成品进销存或半成品库龄中存在库存品号，但映射表没有对应的启用库存品号。",
            "仅为实际进入库存事实表的品号补充映射；标准成本可以随后维护。",
            @"WITH required AS (
                  SELECT DISTINCT btrim(""品号"") AS inventory_no
                  FROM fact_semi_finished_inventory WHERE COALESCE(btrim(""品号""),'')<>''
                  UNION
                  SELECT DISTINCT btrim(a.""品号"") AS inventory_no
                  FROM fact_inventory_aging a
                  LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
                  WHERE COALESCE(btrim(a.""品号""),'')<>''
                    AND COALESCE(i.""存货分类"",
                        CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%半成品%' THEN '半成品' ELSE '其他' END)='半成品'
              )
              SELECT COUNT(*)::bigint FROM required r
              WHERE NOT EXISTS (
                  SELECT 1 FROM dim_inventory_cost_mapping m
                  WHERE COALESCE(btrim(m.""状态""),'启用')='启用'
                    AND m.""库存类别""='半成品' AND btrim(m.""库存品号"")=r.inventory_no)",
            @"WITH required AS (
                  SELECT '半成品进销存' AS source,btrim(""品号"") AS inventory_no,MAX(""品名"") AS inventory_name
                  FROM fact_semi_finished_inventory WHERE COALESCE(btrim(""品号""),'')<>'' GROUP BY btrim(""品号"")
                  UNION ALL
                  SELECT '库龄表' AS source,btrim(a.""品号"") AS inventory_no,MAX(a.""品名"") AS inventory_name
                  FROM fact_inventory_aging a
                  LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")
                  WHERE COALESCE(btrim(a.""品号""),'')<>''
                    AND COALESCE(i.""存货分类"",
                        CASE WHEN COALESCE(a.""仓库名称"",'') LIKE '%半成品%' THEN '半成品' ELSE '其他' END)='半成品'
                  GROUP BY btrim(a.""品号"")
              )
              SELECT r.source AS ""来源"",r.inventory_no AS ""库存品号"",r.inventory_name AS ""库存品名""
              FROM required r
              WHERE NOT EXISTS (
                  SELECT 1 FROM dim_inventory_cost_mapping m
                  WHERE COALESCE(btrim(m.""状态""),'启用')='启用'
                    AND m.""库存类别""='半成品' AND btrim(m.""库存品号"")=r.inventory_no)
              ORDER BY r.inventory_no LIMIT 10"));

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
