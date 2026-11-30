using System.Globalization;

public sealed record BomMaterialPrice(string PartNo, string Unit, decimal? Price, string EffectiveFrom, string? EffectiveTo, string ReceiptNo, string Supplier, string InvoiceType, decimal GrossPrice, string SourceFile, int SourceRow);
public sealed record BomHours(string PartNo, string ProcessName, decimal? Hours, string ProcessCode = "");
public sealed record BomLaborRate(string ProcessCode, string ProcessName, string Category, string Unit, decimal? Price, string EffectiveFrom, string EffectiveTo);
public sealed record BomRoute(string PartNo, string ProcessCode, string ProcessName, string Type);
public sealed record BomOutsourcePrice(string ProcessCode, string ProcessName, string Supplier, string Name, string Method, string Unit, decimal? Price, string EffectiveFrom, string EffectiveTo, string Version, string Status);
public sealed record BomWeight(string PartNo, string Name, decimal? Weight, string Unit, string Status);
public sealed class BomCostData
{
    public List<BomMaterialPrice> Materials { get; set; } = [];
    public List<BomHours> Hours { get; set; } = [];
    public List<BomLaborRate> Rates { get; set; } = [];
    public List<BomRoute> Routes { get; set; } = [];
    public List<BomOutsourcePrice> Outsourcing { get; set; } = [];
    public List<BomWeight> Weights { get; set; } = [];
}
public sealed record BomCostIssue(int Row, string PartNo, string Category, string Code, string Message);
public sealed record BomCostLine(int SourceRow, int Level, string PartNo, string Name, string Category, string Process,
    decimal Quantity, string Unit, decimal? UnitPrice, decimal? Hours, decimal? Weight, decimal? Amount, string Source);
public sealed record BomCostCategory(string Name, decimal? Amount, decimal KnownAmount, int PendingCount);
public sealed record BomCostResult(bool Complete, decimal? Total, List<BomCostCategory> Categories, List<BomCostLine> Lines, List<BomCostIssue> Issues, string[] Notes);

public static class BomCostCalculator
{
    public static readonly string[] CategoryNames = ["材料成本", "委外加工", "机加人工", "包装人工"];
    static string S(string? value) => value?.Trim() ?? "";
    static bool SameUnit(string? a, string? b) => S(a) != "" && string.Equals(S(a), S(b), StringComparison.OrdinalIgnoreCase);
    static bool Date(string? value, out DateOnly date) => DateOnly.TryParseExact(S(value), ["yyyy-MM-dd", "yyyy-M-d", "yyyy/M/d", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    static bool ValidDates(string? from, string? to) => Date(from, out var start) && (S(to) == "" || (Date(to, out var end) && end > start));
    static bool Active(string? from, string? to, DateOnly date) => ValidDates(from, to) && Date(from, out var start) && start <= date && (S(to) == "" || (Date(to, out var end) && date < end));
    static bool Enabled(string? status) => S(status) is "" or "启用";
    static decimal Round(decimal value) => decimal.Round(value, 6, MidpointRounding.AwayFromZero);

    public static BomCostResult Calculate(IReadOnlyList<BomLine> bom, BomCostData data, DateOnly date, string taxBasis)
    {
        if (taxBasis != "purchase") throw new InvalidDataException("材料成本采用采购进货价：专票扣税、普票全额计入。");
        if (bom.Count == 0 || bom[0].Level != 0) throw new InvalidDataException("BOM 缺少主件");
        var issues = new List<BomCostIssue>();
        var details = new List<BomCostLine>();
        var quantities = new decimal[bom.Count];
        var outQuantities = new decimal[bom.Count];
        var materials = data.Materials.ToLookup(x => S(x.PartNo));
        var hours = data.Hours.ToLookup(x => S(x.PartNo));
        var routes = data.Routes.ToLookup(x => S(x.PartNo));
        var weightsByPart = data.Weights.Where(x => Enabled(x.Status) && S(x.PartNo) != "").ToLookup(x => S(x.PartNo));
        var weightsByName = data.Weights.Where(x => Enabled(x.Status) && S(x.PartNo) == "").ToLookup(x => S(x.Name));
        void Issue(BomLine node, string category, string code, string message) => issues.Add(new(node.SourceRow, node.PartNo, category, code, message));
        void Detail(BomLine node, string category, string process, decimal quantity, string unit, decimal? price, decimal? time, decimal? weight, decimal? amount, string source)
            => details.Add(new(node.SourceRow, node.Level, node.PartNo, node.Name, category, process, quantity, unit, price, time, weight, amount, source));

        for (var index = 0; index < bom.Count; index++)
        {
            var node = bom[index];
            if (index == 0) quantities[index] = outQuantities[index] = 1;
            else
            {
                if (node.Parent is not int parent || parent < 0 || parent >= index || node.Level != bom[parent].Level + 1 || node.Quantity is null or < 0 || node.BaseQuantity is null or <= 0 || node.LossPercent is null or < 0)
                    throw new InvalidDataException($"源行 {node.SourceRow} 的 BOM 层级或用量无效，请重新导入校验");
                // User chose legacy aggregation: base quantities do not divide ancestor usage.
                quantities[index] = quantities[parent] * node.Quantity.Value;
                outQuantities[index] = outQuantities[parent] * node.Quantity.Value * (1 + node.LossPercent.Value / 100);
            }
            var quantity = quantities[index];
            if (quantity == 0) continue;
            var ownRoutes = routes[node.PartNo].ToList();
            if (node.Attribute.Contains("采购")) Material(node, quantity);
            else if (node.Attribute.Contains("自制"))
            {
                Labor(node, quantity, ownRoutes);
                Outsource(node, outQuantities[index], ownRoutes);
                if (ownRoutes.Count == 0 && !hours[node.PartNo].Any())
                    Issue(node, "全部", "ROUTE_MISSING", "自制件没有工艺路线和单位工时，无法确认是否漏计人工或委外；请补齐路线。");
            }
            else if (node.Attribute.Contains("委外"))
            {
                Outsource(node, outQuantities[index], ownRoutes);
                if (!ownRoutes.Any(x => x.Type == "委外")) Issue(node, "委外加工", "OUTSOURCE_ROUTE_MISSING", "委外加工件缺少委外工艺路线。");
            }
            else Issue(node, "全部", "ATTRIBUTE_UNKNOWN", $"属性“{node.Attribute}”没有明确计费规则；子件仍按旧算法展开，本行需确认。");
        }
        var categories = CategoryNames.Select(category =>
        {
            var pending = issues.Count(x => x.Category == category || x.Category == "全部" || (x.Category == "人工待分类" && category is "机加人工" or "包装人工"));
            var known = Round(details.Where(x => x.Category == category && x.Amount.HasValue).Sum(x => x.Amount!.Value));
            return new BomCostCategory(category, pending == 0 ? known : null, known, pending);
        }).ToList();
        return new(issues.Count == 0, issues.Count == 0 ? categories.Sum(x => x.Amount!.Value) : null, categories, details, issues,
        [
            "试算 1 单位主件。沿用旧核价算法：每层乘组成用量；仅采购本行用量不等于底数且底数大于 0 时除底数。用量等于底数时仍乘用量。",
            "材料仅计采购本行损耗；委外逐层计子件损耗；人工不计损耗。根行用量不放大总额，根行委外损耗不另计。采购件的子层也继续归集。",
            "人工仅按本品号工艺路线中的厂内工序计算，匹配同工序单位工时及同工艺编号、名称的有效费率。路线外工时不计人工；路线有工序但缺工时或费率时列为待补全。",
            "材料优先按材料单价模板的单价及有效期取价，未维护模板的品号、单位沿用进货价。进货明细取本币成本价：按已确认ERP规则，有税额为专票，取本币金额÷验收量；无税额为普票，取本币合计÷验收量。成本单价保留6位。委外沿用经营系统单价。",
            "材料以采购日期生效，同日按验收日期、进货单号取最后一笔；成本价与票种相同则延续原版本。有效期按 [生效日, 失效日)。工时或委外缺项继续显示已知部分，不按零成本处理。",
            "本结果不含制造费用及管理费用，不写入标准成本，不改变历史销售成本。"
        ]);

        void Material(BomLine node, decimal quantity)
        {
            const string category = "材料成本";
            var before = issues.Count;
            var all = materials[node.PartNo].ToList();
            if (all.Any(x => !ValidDates(x.EffectiveFrom, x.EffectiveTo))) Issue(node, category, "MATERIAL_DATE", "采购价格日期无效，请核对进货明细。");
            var active = all.Where(x => Active(x.EffectiveFrom, x.EffectiveTo, date)).ToList();
            var eligible = active.Where(x => SameUnit(node.Unit, x.Unit)).ToList();
            if (active.Count == 0) Issue(node, category, "MATERIAL_PRICE_MISSING", "核价日没有材料采购价，请导入材料单价模板。");
            else if (eligible.Count == 0) Issue(node, category, "MATERIAL_UNIT", $"BOM 单位“{node.Unit}”与进货单位不一致，请确认换算关系。");
            if (eligible.Count > 1) Issue(node, category, "MATERIAL_PRICE_AMBIGUOUS", "同品号、单位的采购价格有效期重叠，请核对价格历史。");
            var price = eligible.Count == 1 ? eligible[0] : null;
            decimal? unitPrice = price?.Price;
            if (price != null)
            {
                if (price.InvoiceType is not ("专票" or "普票" or "模板单价")) Issue(node, category, "MATERIAL_TAX_MISSING", "采购记录的专普票口径未确认。");
                if (price.InvoiceType != "模板单价" && S(price.Supplier) == "") Issue(node, category, "MATERIAL_SUPPLIER", "进货记录供应商缺失。");
                if (price.Price is null or < 0) Issue(node, category, "MATERIAL_PRICE_INVALID", "材料成本单价为空或为负数。");
            }
            var multiplier = (1 + (node.LossPercent ?? 0) / 100) / (node.BaseQuantity > 0 && node.Quantity != node.BaseQuantity ? node.BaseQuantity.Value : 1);
            var effectiveQuantity = quantity * multiplier;
            Detail(node, category, "采购", effectiveQuantity, node.Unit, unitPrice, null, null,
                issues.Count == before ? effectiveQuantity * unitPrice!.Value : null,
                price == null ? "" : price.InvoiceType == "模板单价" ? $"材料模板单价 {price.Price}；生效 {price.EffectiveFrom} 至 {price.EffectiveTo}；来源 {price.SourceFile} 第 {price.SourceRow} 行" : $"材料进货 {price.ReceiptNo}；供应商 {price.Supplier}；生效 {price.EffectiveFrom} 至 {price.EffectiveTo}；{price.InvoiceType}（按ERP税额规则）；原币含税单价 {price.GrossPrice}；本币成本单价 {price.Price}；来源 {price.SourceFile} 第 {price.SourceRow} 行");
        }
        void Labor(BomLine node, decimal quantity, List<BomRoute> ownRoutes)
        {
            var ownHours = hours[node.PartNo].ToList();
            var processes = ownRoutes.Where(x => x.Type == "厂内").Select(x => S(x.ProcessName)).Distinct().ToList();
            foreach (var process in processes)
            {
                var routeCodes = ownRoutes.Where(x => x.Type == "厂内" && S(x.ProcessName) == process).Select(x => S(x.ProcessCode)).Distinct().ToList();
                var allRates = data.Rates.Where(x => S(x.ProcessName) == process && routeCodes.Contains(S(x.ProcessCode))).ToList();
                var activeRates = allRates.Where(x => Active(x.EffectiveFrom, x.EffectiveTo, date)).ToList();
                var classifications = (activeRates.Count > 0 ? activeRates : allRates).Select(x => x.Category).Distinct().ToList();
                var category = classifications.Count == 1 && classifications[0] is "机加人工" or "包装人工" ? classifications[0] : "人工待分类";
                var before = issues.Count;
                if (category == "人工待分类") Issue(node, category, "LABOR_CATEGORY", $"工序“{process}”缺少唯一人工类别及费率配置。");
                if (routeCodes.Count != 1 || routeCodes[0] == "") Issue(node, category, "LABOR_PROCESS_CONFLICT", $"工序“{process}”名称对应的工艺编号不唯一或与路线不一致。");
                if (allRates.Any(x => !ValidDates(x.EffectiveFrom, x.EffectiveTo))) Issue(node, category, "LABOR_RATE_DATE", $"工序“{process}”人工费率生效日期未填或日期无效。");
                var validRates = activeRates;
                if (validRates.Count != 1) Issue(node, category, "LABOR_RATE_MATCH", $"工序“{process}”核价日有效人工费率为 {validRates.Count} 条，需要唯一费率。");
                var rate = validRates.Count == 1 ? validRates[0] : null;
                // Duplicate rows may be repeated operations: do not change the legacy sum silently.
                var codedHours = ownHours.Where(x => S(x.ProcessCode) != "" && routeCodes.Contains(S(x.ProcessCode))).ToList();
                var values = (codedHours.Count > 0 ? codedHours
                    : ownHours.Where(x => S(x.ProcessCode) == "" && S(x.ProcessName) == process)).Select(x => x.Hours).ToList();
                decimal? time = values.Count == 1 ? values[0] : null;
                if (values.Count != 1 || time is null or < 0) Issue(node, category, "LABOR_HOURS", $"工序“{process}”（编号 {string.Join('/', routeCodes)}）单位工时缺失、冲突或无效，请按品号和工序编号维护小时数。");
                if (rate != null && (rate.Unit != "元/小时" || rate.Price is null or < 0)) Issue(node, category, "LABOR_RATE_INVALID", $"工序“{process}”费率须为非负数且单位为元/小时。");
                Detail(node, category, process, quantity, node.Unit, rate?.Price, time, null,
                    issues.Count == before ? quantity * time!.Value * rate!.Price!.Value : null,
                    $"厂内工艺路线：{node.PartNo} / {string.Join('/', routeCodes)} / {process}；半成品单位工时：{node.PartNo} / {string.Join('/', routeCodes)} / {process}；人工费率：{rate?.ProcessCode ?? string.Join('/', allRates.Select(x => x.ProcessCode).Distinct())}；{rate?.EffectiveFrom} 至 {rate?.EffectiveTo}");
            }
        }
        void Outsource(BomLine node, decimal quantity, List<BomRoute> ownRoutes)
        {
            const string category = "委外加工";
            foreach (var route in ownRoutes.Where(x => x.Type == "委外"))
            {
                var before = issues.Count;
                var all = data.Outsourcing.Where(x => x.ProcessCode == route.ProcessCode && Enabled(x.Status) && (S(x.Name) == "" || S(x.Name) == node.Name)).ToList();
                if (all.Any(x => !ValidDates(x.EffectiveFrom, x.EffectiveTo))) Issue(node, category, "OUTSOURCE_DATE", $"{route.ProcessName} 委外报价日期缺失或无效。");
                var eligible = all.Where(x => Active(x.EffectiveFrom, x.EffectiveTo, date)).ToList();
                // Choose a product-specific quote within each supplier, never across suppliers.
                eligible = eligible.GroupBy(x => S(x.Supplier)).SelectMany(g => g.Any(x => S(x.Name) == node.Name) ? g.Where(x => S(x.Name) == node.Name) : g).ToList();
                if (eligible.Count != 1) Issue(node, category, "OUTSOURCE_PRICE_MATCH", $"{route.ProcessName} 有效报价为 {eligible.Count} 条（供应商：{string.Join('、', eligible.Select(x => x.Supplier).Distinct())}），需要唯一报价，未自动选择供应商。");
                var price = eligible.Count == 1 ? eligible[0] : null;
                decimal? weight = null;
                if (price != null)
                {
                    if (S(price.Supplier) == "") Issue(node, category, "OUTSOURCE_SUPPLIER", $"{route.ProcessName} 缺少委外供应商。");
                    if (price.Price is null or < 0) Issue(node, category, "OUTSOURCE_PRICE_INVALID", $"{route.ProcessName} 委外单价为空或为负数。");
                    if (price.Method == "按重量")
                    {
                        var candidates = weightsByPart[node.PartNo].ToList();
                        if (candidates.Count == 0) candidates = weightsByName[node.Name].ToList();
                        if (candidates.Count != 1 || candidates[0].Weight is null or <= 0) Issue(node, category, "OUTSOURCE_WEIGHT", $"{route.ProcessName} 缺少唯一且大于零的单件重量。");
                        else
                        {
                            weight = candidates[0].Weight;
                            if (!SameUnit(candidates[0].Unit, price.Unit)) Issue(node, category, "OUTSOURCE_WEIGHT_UNIT", $"重量单位“{candidates[0].Unit}”与计价单位“{price.Unit}”不一致。");
                        }
                    }
                    else if (price.Method == "按件")
                    {
                        if (!SameUnit(node.Unit, price.Unit)) Issue(node, category, "OUTSOURCE_UNIT", $"BOM 单位“{node.Unit}”与按件报价单位“{price.Unit}”不一致。");
                    }
                    else Issue(node, category, "OUTSOURCE_METHOD", $"{route.ProcessName} 计价方式“{price.Method}”尚无明确的按件/重量计算规则。");
                }
                Detail(node, category, $"{route.ProcessCode} {route.ProcessName}", quantity, node.Unit, price?.Price, null, weight,
                    issues.Count == before ? quantity * price!.Price!.Value * (price.Method == "按重量" ? weight!.Value : 1) : null,
                    price == null ? string.Join("；", eligible.Select(x => $"供应商 {x.Supplier} / {x.Version}")) : $"委外工艺单价：{price.Supplier} / {price.Version} / {(S(price.Name) == "" ? "工艺通用价" : "品名专价")} / {price.Method}；{price.EffectiveFrom} 至 {price.EffectiveTo}；计价单位 {price.Unit}");
            }
        }
    }
}
