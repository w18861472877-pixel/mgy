using System.Text;
using Dapper;
using Npgsql;

public sealed record AiInsight(
    int Rank,
    string Id,
    string Category,
    string Severity,
    double Score,
    string Title,
    string Conclusion,
    string ValueText,
    IReadOnlyList<string> DataSources,
    string Calculation,
    string TargetModule,
    string TargetLabel,
    IReadOnlyDictionary<string, string> TargetParams);

public sealed record AiInsightReport(
    DateTime GeneratedAt,
    string Period,
    string Company,
    int Count,
    int CriticalCount,
    IReadOnlyList<AiInsight> Items)
{
    public string ScanStatus { get; init; } = "complete";
    public string ScopeMessage { get; init; } = "";
    public IReadOnlyList<string> CoveredCategories { get; init; } = [];
    public IReadOnlyList<string> OmittedCategories { get; init; } = [];
}

public sealed class AiInsightService
{
    readonly string _connectionString;

    public AiInsightService(string connectionString) => _connectionString = connectionString;

    public Task<AiInsightReport> GenerateAsync(
        string? requestedPeriod,
        string? requestedCompany,
        CancellationToken cancellationToken = default)
        => GenerateAsync(
            requestedPeriod,
            requestedCompany,
            new DataScopePolicy(DataScopeKind.All, "全部厂区 / 全部事业部"),
            cancellationToken);

    public async Task<AiInsightReport> GenerateAsync(
        string? requestedPeriod,
        string? requestedCompany,
        DataScopePolicy dataScope,
        CancellationToken cancellationToken = default)
    {
        var period = NormalizePeriod(requestedPeriod);
        var requestedCompanyValue = string.IsNullOrWhiteSpace(requestedCompany) ? "all" : requestedCompany.Trim();
        var company = dataScope.Kind switch
        {
            DataScopeKind.Company => dataScope.Value ?? dataScope.Label,
            DataScopeKind.Site => dataScope.Label,
            _ => requestedCompanyValue
        };
        var canScanCompanyData = dataScope.Kind is DataScopeKind.All or DataScopeKind.Company;
        var canScanGlobalOnlyData = dataScope.Kind == DataScopeKind.All
                                    && company.Equals("all", StringComparison.OrdinalIgnoreCase);
        var canScanSiteOutsourcing = dataScope.Kind == DataScopeKind.Site
                                     && !string.IsNullOrWhiteSpace(dataScope.Value);
        var companyFilter = dataScope.Kind == DataScopeKind.Site ? "all" : company;
        var sitePrefix = canScanSiteOutsourcing ? dataScope.Value + "%" : null;
        var args = new { period, company = companyFilter, sitePrefix };
        var candidates = new List<AiInsight>();
        await using var db = new NpgsqlConnection(_connectionString);
        await db.OpenAsync(cancellationToken);

        if (canScanCompanyData)
        {
            var overview = await db.QuerySingleAsync<OverviewRow>(new CommandDefinition($@"
            WITH sales AS (
                SELECT
                    COALESCE(SUM(""销售价格""),0)::float8 AS Revenue,
                    COALESCE(SUM(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0)),0)::float8 AS DirectCost,
                    COALESCE(SUM(""委外加工""),0)::float8 AS Outsourcing
                FROM fact_sales
                WHERE {PeriodFilter("订单时间")} AND {CompanyFilter()}
            ), expense AS (
                SELECT
                    COALESCE(SUM(CASE WHEN ""一级科目""='制造费用' THEN ""金额"" ELSE 0 END),0)::float8 AS Manufacturing,
                    COALESCE(SUM(CASE WHEN ""一级科目"" IN ('营业税金及附加','管理费用','销售费用','财务费用') THEN ""金额"" ELSE 0 END),0)::float8 AS PeriodExpense
                FROM fact_expense
                WHERE {PeriodFilter("月份")} AND {CompanyFilter()}
            )
            SELECT Revenue, DirectCost, Outsourcing, Manufacturing, PeriodExpense,
                   Revenue-DirectCost-Manufacturing AS GrossProfit,
                   Revenue-DirectCost-Manufacturing-PeriodExpense AS OperatingProfit
            FROM sales CROSS JOIN expense", args, cancellationToken: cancellationToken));

            AddOverviewInsights(candidates, overview, period, company);

            var cash = await db.QuerySingleAsync<CashRow>(new CommandDefinition($@"
            SELECT
                COALESCE(SUM(NULLIF(regexp_replace(COALESCE(""收入金额（元）""::text,''),',','','g'),'')::numeric),0)::float8 AS Income,
                COALESCE(SUM(NULLIF(regexp_replace(COALESCE(""付款金额(元)""::text,''),',','','g'),'')::numeric),0)::float8 AS Payment
            FROM fact_cash_flow
            WHERE {PeriodFilter("月")} AND {CompanyFilter()}", args, cancellationToken: cancellationToken));
            AddCashInsights(candidates, cash, period, company);
        }

        if (canScanGlobalOnlyData)
        {
            var inventory = await db.QuerySingleAsync<InventoryRow>(new CommandDefinition(@"
            SELECT
                COALESCE(SUM(""30日以内库存金额""+""30 至 60日库存金额""+""60 至 90日库存金额""+""90 至 180日库存金额""+""180 至 360日库存金额""+""360日以上库存金额""),0)::float8 AS Total,
                COALESCE(SUM(""180 至 360日库存金额""+""360日以上库存金额""),0)::float8 AS Stale
            FROM fact_inventory_aging", cancellationToken: cancellationToken));
            AddInventorySummary(candidates, inventory, period, company);

            var staleItems = await db.QueryAsync<StaleItemRow>(new CommandDefinition(@"
            SELECT COALESCE(NULLIF(""品号"",''),'未编码') AS Sku,
                   COALESCE(NULLIF(""品名"",''),NULLIF(""品号"",''),'未命名') AS Name,
                   COALESCE(NULLIF(""仓库名称"",''),NULLIF(""仓库"",''),'未分类') AS Warehouse,
                   COALESCE(SUM(""180 至 360日库存金额""+""360日以上库存金额""),0)::float8 AS Stale
            FROM fact_inventory_aging
            GROUP BY COALESCE(NULLIF(""品号"",''),'未编码'), COALESCE(NULLIF(""品名"",''),NULLIF(""品号"",''),'未命名'), COALESCE(NULLIF(""仓库名称"",''),NULLIF(""仓库"",''),'未分类')
            HAVING COALESCE(SUM(""180 至 360日库存金额""+""360日以上库存金额""),0) > 0
            ORDER BY Stale DESC LIMIT 4", cancellationToken: cancellationToken));
            foreach (var item in staleItems)
                candidates.Add(Build("inventory", "库存", item.Stale >= 100000 ? "high" : "medium", 62 + Math.Min(18, item.Stale / 100000),
                    $"{item.Sku} 呆滞库存占用较高", $"{item.Name} 在{item.Warehouse}的 180 天以上库存金额为 {Wan(item.Stale)}。", Wan(item.Stale),
                    ["fact_inventory_aging.品号/仓库/180 至 360日库存金额/360日以上库存金额"],
                    "呆滞金额 = 180至360日库存金额 + 360日以上库存金额", "inv", "查看库存明细",
                    new Dictionary<string, string> { ["sku"] = item.Sku, ["warehouse"] = item.Warehouse }));
        }

        if (canScanCompanyData)
        {
            var skuRows = await db.QueryAsync<SkuRow>(new CommandDefinition($@"
            WITH sales AS (
                SELECT COALESCE(NULLIF(""SKU2"",''),NULLIF(""SKU"",''),'未编码') AS Sku,
                       COALESCE(SUM(""销售价格""),0)::float8 AS Revenue,
                       COALESCE(SUM(COALESCE(""直接材料"",0)+COALESCE(""委外加工"",0)+COALESCE(""机加人工"",0)+COALESCE(""包装人工"",0)),0)::float8 AS DirectCost
                FROM fact_sales
                WHERE {PeriodFilter("订单时间")} AND {CompanyFilter()}
                GROUP BY COALESCE(NULLIF(""SKU2"",''),NULLIF(""SKU"",''),'未编码')
            ), totals AS (SELECT COALESCE(SUM(Revenue),0) Revenue, COALESCE(SUM(DirectCost),0) DirectCost FROM sales),
            expense AS (
                SELECT COALESCE(SUM(CASE WHEN ""一级科目""='制造费用' THEN ""金额"" ELSE 0 END),0)::float8 Manufacturing,
                       COALESCE(SUM(CASE WHEN ""一级科目"" IN ('营业税金及附加','管理费用','销售费用','财务费用') THEN ""金额"" ELSE 0 END),0)::float8 PeriodExpense
                FROM fact_expense WHERE {PeriodFilter("月份")} AND {CompanyFilter()}
            )
            SELECT s.Sku, s.Revenue, s.DirectCost,
                   (s.Revenue-s.DirectCost
                    - e.Manufacturing * CASE WHEN t.DirectCost=0 THEN CASE WHEN t.Revenue=0 THEN 0 ELSE s.Revenue/t.Revenue END ELSE s.DirectCost/t.DirectCost END
                    - e.PeriodExpense * CASE WHEN t.Revenue=0 THEN 0 ELSE s.Revenue/t.Revenue END)::float8 AS OperatingProfit
            FROM sales s CROSS JOIN totals t CROSS JOIN expense e
            WHERE s.Revenue <> 0
            ORDER BY OperatingProfit ASC LIMIT 12", args, cancellationToken: cancellationToken));
            foreach (var sku in skuRows.Where(x => x.OperatingProfit < 0 || Margin(x.OperatingProfit, x.Revenue) < .05).Take(7))
            {
                var margin = Margin(sku.OperatingProfit, sku.Revenue);
                var materialLoss = sku.OperatingProfit <= -5000;
                candidates.Add(Build("sku", "SKU盈利", sku.OperatingProfit < 0 ? (materialLoss ? "critical" : "high") : "high",
                    sku.OperatingProfit < 0 ? (materialLoss ? 88 + Math.Min(12, Math.Abs(sku.OperatingProfit) / 100000) : 76 + Math.Min(10, Math.Abs(margin) * 20)) : 72 + Math.Min(10, (.05 - margin) * 100),
                    sku.OperatingProfit < 0 ? $"{sku.Sku} 分摊后经营亏损" : $"{sku.Sku} 经营利润率偏低",
                    $"SKU {sku.Sku} 收入 {Wan(sku.Revenue)}，分摊后经营利润 {Wan(sku.OperatingProfit)}，经营利润率 {Pct(margin)}。",
                    $"{Wan(sku.OperatingProfit)} / {Pct(margin)}",
                    ["fact_sales.SKU2/销售价格/直接材料/委外加工/机加人工/包装人工", "fact_expense.一级科目/金额"],
                    "经营利润 = 收入 - 直接成本 - 按直接成本比分摊制造费用 - 按收入比分摊营业税金及附加/管理费用/销售费用/财务费用；经营利润率 = 经营利润 ÷ 收入",
                    "sku-profitability", "查看 SKU 盈利明细",
                    new Dictionary<string, string> { ["sku"] = sku.Sku, ["period"] = period, ["company"] = company }));
            }
        }

        if (canScanGlobalOnlyData)
        {
            var production = await db.QueryAsync<ProductionVarianceRow>(new CommandDefinition($@"
            SELECT r.""SKU2"" AS Sku,
                   COALESCE(SUM(r.""材料成本""+r.""加工费用""),0)::float8 AS Actual,
                   COALESCE(SUM(r.""生产入库""*(COALESCE(c.""直接材料"",0)+COALESCE(c.""委外加工"",0))),0)::float8 AS Standard
            FROM fact_finished_goods_receipt r
            JOIN LATERAL (
                SELECT c.""直接材料"", c.""委外加工""
                FROM fact_standard_cost c
                WHERE r.""SKU2""=c.""SKU2""
                  AND COALESCE(c.""状态"",'启用')='启用'
                  AND c.""生效日期""<=CASE
                        WHEN r.""日期"" ~ '^\d{{8}}$' THEN to_date(r.""日期"",'YYYYMMDD')
                        WHEN r.""日期"" ~ '^\d{{4}}-\d{{1,2}}-\d{{1,2}}' THEN to_date(substring(r.""日期"",1,10),'YYYY-MM-DD')
                        WHEN r.""日期"" ~ '^\d{{4}}-\d{{1,2}}$' THEN to_date(r.""日期""||'-01','YYYY-MM-DD')
                        ELSE NULL END
                  AND (c.""失效日期"" IS NULL OR CASE
                        WHEN r.""日期"" ~ '^\d{{8}}$' THEN to_date(r.""日期"",'YYYYMMDD')
                        WHEN r.""日期"" ~ '^\d{{4}}-\d{{1,2}}-\d{{1,2}}' THEN to_date(substring(r.""日期"",1,10),'YYYY-MM-DD')
                        WHEN r.""日期"" ~ '^\d{{4}}-\d{{1,2}}$' THEN to_date(r.""日期""||'-01','YYYY-MM-DD')
                        ELSE NULL END<c.""失效日期"")
                ORDER BY c.""生效日期"" DESC LIMIT 1
            ) c ON true
            WHERE {PeriodFilter("日期", "r")}
            GROUP BY r.""SKU2""
            HAVING COALESCE(SUM(r.""生产入库""*(COALESCE(c.""直接材料"",0)+COALESCE(c.""委外加工"",0))),0) > 0
            ORDER BY (COALESCE(SUM(r.""材料成本""+r.""加工费用""),0)-COALESCE(SUM(r.""生产入库""*(COALESCE(c.""直接材料"",0)+COALESCE(c.""委外加工"",0))),0)) DESC
            LIMIT 5", args, cancellationToken: cancellationToken));
            foreach (var row in production.Where(x => Margin(x.Actual - x.Standard, x.Standard) > .02).Take(4))
            {
                var variance = row.Actual - row.Standard;
                var rate = Margin(variance, row.Standard);
                candidates.Add(Build("production", "生产成本", rate >= .1 ? "high" : "medium", 65 + Math.Min(20, rate * 100),
                    $"{row.Sku} 材料+委外成本超过标准", $"SKU {row.Sku} 材料+委外实际成本比标准高 {Wan(variance)}，超支率 {Pct(rate)}。人工与制造费用因 ERP 工时不准，不纳入 SKU 级成本差异，请改看机加效率与期间人工。",
                    $"+{Wan(variance)} / {Pct(rate)}", ["fact_finished_goods_receipt.SKU2/生产入库/材料成本/加工费用", "fact_standard_cost.SKU2/直接材料/委外加工"],
                    "可比成本差异 = 实际(材料成本+加工费用) - 生产入库数量×(标准直接材料+委外加工)；差异率 = 差异 ÷ 标准。ERP 入库表人工/制造费用按错误工时分摊，不纳入 SKU 级差异",
                    "prod", "查看生产成本明细", new Dictionary<string, string> { ["sku"] = row.Sku }));
            }
        }

        if (canScanGlobalOnlyData || canScanSiteOutsourcing)
        {
            var outsourcing = await db.QueryAsync<OutsourcingRow>(new CommandDefinition($@"
            SELECT COALESCE(NULLIF(o.""供应商简称"",''),NULLIF(o.""委外供应商"",''),'未分类') AS Supplier,
                   COALESCE(SUM(ABS(o.receipt_qty)),0)::float8 AS ReceiptQty,
                   COALESCE(SUM(o.""报废数量""),0)::float8 AS ScrapQty,
                   COALESCE(SUM(COALESCE(o.""报废数量"",0)*COALESCE(o.scrap_unit_cost,0)),0)::float8 AS ShouldDeduct
            FROM vw_outsourcing_payment_base o
            WHERE {PeriodFilter("验收/退货日", "o")}
              AND (@sitePrefix IS NULL OR o.""仓库名称"" LIKE @sitePrefix)
            GROUP BY COALESCE(NULLIF(o.""供应商简称"",''),NULLIF(o.""委外供应商"",''),'未分类')
            HAVING COALESCE(SUM(ABS(o.receipt_qty)),0) > 0
            ORDER BY COALESCE(SUM(o.""报废数量""),0)/NULLIF(COALESCE(SUM(ABS(o.receipt_qty)),0),0) DESC
            LIMIT 5", args, cancellationToken: cancellationToken));
            foreach (var row in outsourcing.Where(x => Margin(x.ScrapQty, x.ReceiptQty) > .005).Take(3))
            {
                var rate = Margin(row.ScrapQty, row.ReceiptQty);
                candidates.Add(Build("outsourcing", "委外", rate >= .02 ? "high" : "medium", 60 + Math.Min(25, rate * 500),
                    $"{row.Supplier} 委外报废率偏高", $"验收数量 {row.ReceiptQty:N0}，报废 {row.ScrapQty:N0}，报废率 {Pct(rate)}，按半成品成本测算应扣供应商货款 {Wan(row.ShouldDeduct)}；该金额不代表已扣或已追回。",
                    Pct(rate), ["fact_outsourcing_receipt.供应商简称/验收退货数量/报废数量/品号/仓库名称", "fact_semi_finished_cost.元件品号/合计"],
                    "委外报废率 = 报废数量 ÷ 验收/退货数量绝对值；应扣供应商货款 = 报废数量 × 半成品单位成本。该金额是应扣测算额，实际扣款/追回完成额未在本指标中提供，不得据此计算追偿率或评价追偿力度",
                    "outsourcing-payment", "查看委外付款明细",
                    new Dictionary<string, string> { ["supplier"] = row.Supplier, ["period"] = period }));
            }
        }

        var ordered = candidates
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Category, StringComparer.Ordinal)
            .ToList();
        var balanced = new List<AiInsight>();
        var categoryCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in ordered)
        {
            categoryCounts.TryGetValue(item.Category, out var categoryCount);
            if (categoryCount >= 3) continue;
            balanced.Add(item);
            categoryCounts[item.Category] = categoryCount + 1;
            if (balanced.Count == 10) break;
        }
        var top = balanced
            .Select((item, index) => item with { Rank = index + 1, Score = Math.Round(item.Score, 1) })
            .ToList();
        var coveredCategories = new List<string>();
        if (canScanCompanyData) coveredCategories.AddRange(["经营", "现金流", "SKU盈利"]);
        if (canScanGlobalOnlyData) coveredCategories.AddRange(["库存", "生产成本", "委外"]);
        if (canScanSiteOutsourcing) coveredCategories.Add("委外");
        var allCategories = new[] { "经营", "现金流", "SKU盈利", "库存", "生产成本", "委外" };
        var omittedCategories = allCategories.Except(coveredCategories, StringComparer.Ordinal).ToList();
        var scanStatus = coveredCategories.Count == 0
            ? "unsupported"
            : omittedCategories.Count == 0 ? "complete" : "partial";
        var scopeMessage = dataScope.Kind switch
        {
            DataScopeKind.Company =>
                $"已按“{company}”扫描可可靠隔离的经营、现金流和 SKU 盈利数据；库存、生产成本和委外数据缺少公司维度，未纳入本次异常结论。",
            DataScopeKind.Site when canScanSiteOutsourcing =>
                $"已按“{dataScope.Label}”扫描可按仓库隔离的委外数据；其他模块缺少可靠厂区维度，未纳入本次异常结论。",
            DataScopeKind.All when !canScanGlobalOnlyData =>
                $"已按“{company}”扫描可可靠隔离的经营、现金流和 SKU 盈利数据；库存、生产成本和委外数据缺少公司维度，未纳入本次异常结论。",
            DataScopeKind.All => "已完成全部可用数据的异常扫描。",
            _ => "当前账号的数据范围没有可可靠隔离的异常扫描数据源，未执行扫描。"
        };
        return new AiInsightReport(DateTime.Now, period, company, top.Count,
            top.Count(x => x.Severity == "critical"), top)
        {
            ScanStatus = scanStatus,
            ScopeMessage = scopeMessage,
            CoveredCategories = coveredCategories,
            OmittedCategories = omittedCategories
        };
    }

    public string ToPromptContext(AiInsightReport report)
    {
        var coverage = report.CoveredCategories.Count == 0
            ? "无"
            : string.Join("、", report.CoveredCategories);
        if (report.Items.Count == 0)
            return $"{report.ScopeMessage}\n自动异常扫描覆盖：{coverage}。在上述已覆盖范围内未发现达到阈值的项目；不得表述为全局无异常。";
        var text = new StringBuilder($"【自动异常 Top10（固定口径，回答时优先引用）】\n扫描覆盖：{coverage}。{report.ScopeMessage}\n");
        foreach (var item in report.Items)
            text.AppendLine($"{item.Rank}. {item.Title}：{item.Conclusion}\n   数据来源：{string.Join("；", item.DataSources)}\n   计算口径：{item.Calculation}");
        return text.ToString();
    }

    static void AddOverviewInsights(List<AiInsight> list, OverviewRow row, string period, string company)
    {
        var operatingMargin = Margin(row.OperatingProfit, row.Revenue);
        var grossMargin = Margin(row.GrossProfit, row.Revenue);
        var expenseRate = Margin(row.PeriodExpense, row.Revenue);
        var outsourcingRate = Margin(row.Outsourcing, row.Revenue);
        if (operatingMargin < .10)
            list.Add(Build("operating-margin", "经营利润", operatingMargin < 0 ? "critical" : operatingMargin < .05 ? "high" : "medium",
                operatingMargin < 0 ? 100 : 72 + Math.Max(0, (.10 - operatingMargin) * 120), "整体经营利润率承压",
                $"销售收入 {Wan(row.Revenue)}，经营利润 {Wan(row.OperatingProfit)}，经营利润率 {Pct(operatingMargin)}。", Pct(operatingMargin),
                ["fact_sales.销售价格/直接成本字段", "fact_expense.一级科目/金额"],
                "经营利润 = 销售收入 - 四项直接成本 - 制造费用 - 营业税金及附加 - 管理费用 - 销售费用 - 财务费用；经营利润率 = 经营利润 ÷ 销售收入",
                "overview", "查看经营概览", Scope(period, company)));
        if (grossMargin < .20)
            list.Add(Build("gross-margin", "毛利", grossMargin < .10 ? "high" : "medium", 66 + Math.Max(0, (.20 - grossMargin) * 100),
                "整体毛利率低于 20% 关注线", $"制造费用归入成本后，毛利 {Wan(row.GrossProfit)}，毛利率 {Pct(grossMargin)}。", Pct(grossMargin),
                ["fact_sales.销售价格/直接材料/委外加工/机加人工/包装人工", "fact_expense.制造费用/金额"],
                "毛利 = 销售收入 - 四项直接成本 - 制造费用；毛利率 = 毛利 ÷ 销售收入", "overview", "查看利润表明细", Scope(period, company)));
        if (expenseRate > .08)
            list.Add(Build("expense-rate", "营业利润前费用", expenseRate > .15 ? "high" : "medium", 64 + Math.Min(22, expenseRate * 100),
                "营业利润前费用率偏高", $"营业税金及附加、管理、销售、财务费用合计 {Wan(row.PeriodExpense)}，占收入 {Pct(expenseRate)}。", Pct(expenseRate),
                ["fact_expense.一级科目/金额", "fact_sales.销售价格"],
                "营业利润前费用率 =（营业税金及附加 + 管理费用 + 销售费用 + 财务费用）÷ 销售收入", "overview", "查看费用明细", Scope(period, company)));
        if (outsourcingRate > .20)
            list.Add(Build("outsourcing-rate", "成本结构", outsourcingRate > .35 ? "high" : "medium", 62 + Math.Min(22, outsourcingRate * 60),
                "委外加工占收入比重偏高", $"委外加工 {Wan(row.Outsourcing)}，占营业收入 {Pct(outsourcingRate)}。", Pct(outsourcingRate),
                ["fact_sales.委外加工/销售价格"],
                "委外占比 = 委外加工 ÷ 营业收入", "outsourcing-payment", "查看委外明细", Scope(period, company)));
    }

    static void AddCashInsights(List<AiInsight> list, CashRow row, string period, string company)
    {
        var net = row.Income - row.Payment;
        var ratio = Margin(row.Income, row.Payment);
        if (net < 0)
            list.Add(Build("cash-net", "现金流", "critical", 94 + Math.Min(6, Math.Abs(net) / 500000), "现金净流量为负",
                $"现金流入 {Wan(row.Income)}、流出 {Wan(row.Payment)}，净流量 {Wan(net)}。", Wan(net),
                ["fact_cash_flow.收入金额（元）/付款金额(元)"], "净现金流 = 收入金额 - 付款金额", "cashflow", "查看现金流明细", Scope(period, company)));
        if (row.Payment > 0 && ratio < 1)
            list.Add(Build("receipt-payment", "现金流", ratio < .8 ? "high" : "medium", 68 + Math.Min(20, (1 - ratio) * 80), "收付比低于 1",
                $"每支付 1 元仅形成 {ratio:F2} 元现金流入。", ratio.ToString("F2"),
                ["fact_cash_flow.收入金额（元）/付款金额(元)"], "收付比 = 现金流入 ÷ 现金流出", "cashflow", "查看收付结构", Scope(period, company)));
    }

    static void AddInventorySummary(List<AiInsight> list, InventoryRow row, string period, string company)
    {
        var rate = Margin(row.Stale, row.Total);
        if (row.Stale > 0 && rate > .10)
            list.Add(Build("stale-inventory", "库存", rate > .25 ? "high" : "medium", 66 + Math.Min(24, rate * 70), "180 天以上呆滞库存占比较高",
                $"库存总额 {Wan(row.Total)}，180 天以上呆滞金额 {Wan(row.Stale)}，呆滞率 {Pct(rate)}。", $"{Wan(row.Stale)} / {Pct(rate)}",
                ["fact_inventory_aging.各库龄库存金额"], "呆滞率 =（180至360日金额 + 360日以上金额）÷ 全库龄库存金额", "inv", "查看库龄明细", Scope(period, company)));
    }

    static AiInsight Build(string id, string category, string severity, double score, string title, string conclusion, string value,
        IReadOnlyList<string> sources, string calculation, string module, string targetLabel, IReadOnlyDictionary<string, string> parameters)
        => new(0, id + "-" + Math.Abs(title.GetHashCode(StringComparison.Ordinal)), category, severity, score, title, conclusion, value, sources, calculation, module, targetLabel, parameters);

    static Dictionary<string, string> Scope(string period, string company) => new() { ["period"] = period, ["company"] = company };
    static string PeriodFilter(string column, string? alias = null)
    {
        var name = (alias == null ? "" : alias + ".") + $"\"{column}\"";
        var month = $@"CASE
            WHEN {name} ~ '^\d{{6}}$' THEN substring({name},1,4)||'-'||substring({name},5,2)
            WHEN {name} ~ '^\d{{4}}-\d{{1,2}}([ T-].*)?$'
                THEN substring({name},1,4)||'-'||lpad(substring({name} from '^\d{{4}}-(\d{{1,2}})'),2,'0')
            ELSE substring({name},1,7)
        END";
        return $"(@period='all' OR EXISTS (SELECT 1 FROM unnest(string_to_array(@period, ',')) AS selected(value) WHERE (selected.value ~ '^\\d{{4}}$' AND substring({name},1,4)=selected.value) OR (selected.value ~ '^\\d{{4}}-\\d{{2}}$' AND {month}=selected.value)))";
    }
    static string CompanyFilter() => "(@company='all' OR \"公司\"=@company)";
    static string NormalizePeriod(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "all";
        if (value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return "none";
        var periods = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (periods.Count == 0 || periods.Contains("all", StringComparer.OrdinalIgnoreCase)) return "all";
        return periods.Count <= 120 && periods.All(period => System.Text.RegularExpressions.Regex.IsMatch(period, @"^\d{4}(-\d{2})?$"))
            ? string.Join(',', periods)
            : "all";
    }
    static double Margin(double numerator, double denominator) => denominator == 0 ? 0 : numerator / denominator;
    static string Wan(double value) => Math.Abs(value) < 1000 ? $"{value:N0} 元" : $"{value / 10000:N1} 万元";
    static string Pct(double value) => $"{value:P1}";

    sealed record OverviewRow(double Revenue, double DirectCost, double Outsourcing, double Manufacturing, double PeriodExpense, double GrossProfit, double OperatingProfit);
    sealed record CashRow(double Income, double Payment);
    sealed record InventoryRow(double Total, double Stale);
    sealed record StaleItemRow(string Sku, string Name, string Warehouse, double Stale);
    sealed record SkuRow(string Sku, double Revenue, double DirectCost, double OperatingProfit);
    sealed record ProductionVarianceRow(string Sku, double Actual, double Standard);
    sealed record OutsourcingRow(string Supplier, double ReceiptQty, double ScrapQty, double ShouldDeduct);
}

public static class AiInsightEndpoints
{
    public static void MapAiInsightEndpoints(this WebApplication app, AiInsightService insights)
    {
        app.MapGet("/api/ai/insights", async (
            HttpContext context,
            string? period,
            string? company,
            CancellationToken cancellationToken) =>
        {
            var scope = DataScopeGuard.Current(context);
            return Results.Ok(await insights.GenerateAsync(period, company, scope, cancellationToken));
        });
    }
}
