using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

public sealed record ExpenseMappingRule(
    string SourceType,
    string ApplyCompany,
    string SourceCode,
    string SourceName,
    string MatchMode,
    string? TargetCompany,
    string Level1,
    string Level2,
    string AmountDirection,
    string Status,
    string? Remark);

public sealed record ParsedExpenseRawRow(
    string DataSource,        // 总账凭证 / 库存交易单 / 生产辅材验收 / 报废单 / 工艺转移损耗
    string MappingSourceType, // 总账科目 / 库存交易单别 / 采购辅材 / 报废单 / 工艺转移损耗
    string SourceCode,
    string SourceName,
    string BusinessDate,
    string DocNo,
    string Summary,
    string Counterparty,
    string PartNo,
    string PartName,
    string Spec,
    string Unit,
    decimal? Quantity,
    decimal? SourceUnitCost,
    decimal? DebitAmount,
    decimal? CreditAmount,
    decimal? SourceAmount,
    bool NeedsStandardCost,
    bool IsManualSubLedgerLine,
    string? SubLedgerTag,
    string SourceFile,
    int SourceRow);

public sealed record ParsedExpenseFileResult(
    string FileName,
    string DetectedType,
    int TotalReadRows,
    int ExtractedRows,
    int SkippedRows,
    int SkippedOutsourcingScrapRows,
    List<ParsedExpenseRawRow> Rows,
    List<string> Warnings);

public static class ExpenseDetailImport
{
    public static List<ParsedExpenseFileResult> ParseFile(byte[] bytes, string fileName, string defaultMonthEnd)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is not (".xls" or ".xlsx" or ".csv"))
            throw new InvalidDataException($"文件「{fileName}」格式不支持，仅支持 XLS / XLSX / CSV。");

        var rawSheets = ext == ".csv" ? [(fileName, ReadCsvRows(bytes))] : ReadExcelSheets(bytes, fileName);
        var results = new List<ParsedExpenseFileResult>();
        foreach (var (name, rows) in rawSheets)
        {
            if (rows.Count == 0) continue;
            var detected = DetectAndParseSheet(rows, name, defaultMonthEnd);
            if (detected != null) results.Add(detected);
            else if (rows.Any(r => r.Cells.Any(c => !string.IsNullOrWhiteSpace(c))))
                results.Add(new(name, "未识别", rows.Count, 0, rows.Count, 0, [], ["未匹配易飞表头，本表不参与导入"]));
        }
        if (results.Any(r => r.DetectedType != "未识别")) return results;

        throw new InvalidDataException(
            $"文件「{fileName}」未识别出支持的易飞表头（支持：总账科目明细表、1101/1102/1103/1190/1191 库存交易表、生产辅材采购验收表、报废单明细表、工艺转移明细表）。");
    }

    public static ExpenseMappingRule? MatchMapping(
        IReadOnlyList<ExpenseMappingRule> rules,
        string mappingSourceType,
        string importCompany,
        string sourceCode)
    {
        var code = CleanCode(sourceCode);
        if (string.IsNullOrEmpty(code)) return null;

        var candidates = rules
            .Where(r => string.Equals(r.Status, "启用", StringComparison.Ordinal)
                     && string.Equals(r.SourceType, mappingSourceType, StringComparison.Ordinal)
                     && (string.Equals(r.ApplyCompany, importCompany, StringComparison.Ordinal)
                         || string.Equals(r.ApplyCompany, "全部", StringComparison.Ordinal)))
            .ToList();

        // 优先级：公司专属 > 全部；精确匹配 > 前缀匹配；同为前缀时编码越长越优先
        return candidates
            .Where(r => r.MatchMode == "精确"
                ? string.Equals(r.SourceCode, code, StringComparison.OrdinalIgnoreCase)
                : code.StartsWith(r.SourceCode, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => string.Equals(r.ApplyCompany, importCompany, StringComparison.Ordinal) ? 1 : 0)
            .ThenByDescending(r => r.MatchMode == "精确" ? 1 : 0)
            .ThenByDescending(r => r.SourceCode.Length)
            .FirstOrDefault();
    }

    public static string NormalizeMonthEnd(string period)
    {
        var text = (period ?? "").Trim();
        var m = Regex.Match(text, @"^(\d{4})[-/](\d{1,2})(?:[-/]\d{1,2})?$");
        if (!m.Success) throw new InvalidDataException("归属月份格式必须为 YYYY-MM（例如 2026-11）。");
        var year = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (year < 2000 || year > 2100 || month < 1 || month > 12)
            throw new InvalidDataException("归属月份超出有效范围。");
        var days = DateTime.DaysInMonth(year, month);
        return $"{year:D4}-{month:D2}-{days:D2}";
    }

    public static string CleanCode(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text == "") return "";
        if (Regex.IsMatch(text, @"^\d+\.0+$"))
            text = text[..text.IndexOf('.')];
        return text.Trim();
    }

    static string CleanHeader(string? raw) => Regex.Replace((raw ?? "").TrimStart('\uFEFF'), @"\s+", "");

    static ParsedExpenseFileResult? DetectAndParseSheet(
        List<(int RowNum, List<string> Cells)> sheetRows,
        string fileName,
        string defaultMonthEnd)
    {
        var scanLimit = Math.Min(sheetRows.Count, 25);
        for (var i = 0; i < scanLimit; i++)
        {
            var headerRow = sheetRows[i];
            var map = BuildHeaderMap(headerRow.Cells);
            if (map.Count < 4) continue;

            // 1. 易飞工艺移转单明细表（67 列）
            if (map.ContainsKey("转移单号") && map.ContainsKey("移出类别") && map.ContainsKey("产品品号") && map.ContainsKey("报废数量"))
                return ParseProcessTransfer(sheetRows, i + 1, map, fileName, defaultMonthEnd);

            // 2. 易飞报废单明细表（36 列）
            if (map.ContainsKey("报废单号") && map.ContainsKey("品号") && map.ContainsKey("报废数量") && map.ContainsKey("报废原因"))
                return ParseScrapDetail(sheetRows, i + 1, map, fileName, defaultMonthEnd);

            // 3. 易飞生产辅材采购验收明细表（43 列）
            if (map.ContainsKey("供应商编号") && map.ContainsKey("验收/退货日") && map.ContainsKey("品号") && map.ContainsKey("本币税前金额"))
                return ParsePurchaseAux(sheetRows, i + 1, map, fileName, defaultMonthEnd);

            // 4. 易飞库存交易表（16 列：1101/1102/1103/1190/1191）
            if (map.ContainsKey("单别") && map.ContainsKey("品号") && map.ContainsKey("交易数量") && map.ContainsKey("材料-交易成本"))
                return ParseInventoryTx(sheetRows, i + 1, map, fileName, defaultMonthEnd);

            // 5. 易飞总账科目明细表
            if (map.ContainsKey("科目编号") && (map.ContainsKey("本币借方金额") || map.ContainsKey("借方金额")))
                return ParseGeneralLedger(sheetRows, i + 1, map, fileName, defaultMonthEnd);
        }

        return null;
    }

    static ParsedExpenseFileResult ParseGeneralLedger(
        List<(int RowNum, List<string> Cells)> rows,
        int startIndex,
        Dictionary<string, int> map,
        string fileName,
        string defaultMonthEnd)
    {
        var result = new List<ParsedExpenseRawRow>();
        var warnings = new List<string>();
        var totalRead = 0;
        var skipped = 0;

        var debitCol = map.ContainsKey("本币借方金额") ? "本币借方金额" : "借方金额";
        var creditCol = map.ContainsKey("本币贷方金额") ? "本币贷方金额" : "贷方金额";

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (rowNum, cells) = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            totalRead++;

            var code = CleanCode(Cell(cells, map, "科目编号"));
            if (string.IsNullOrEmpty(code) || code is "合计" or "总计" or "小计" or "本期合计" or "本年累计")
            {
                skipped++;
                continue;
            }

            var name = Cell(cells, map, "科目名称");
            var rawDate = Cell(cells, map, "日期");
            var bizDate = NormalizeDateText(rawDate, defaultMonthEnd, fileName, rowNum);
            var voucherNo = Cell(cells, map, "凭证号");
            var summary = Cell(cells, map, "摘要");
            var counterparty = Cell(cells, map, "对方科目");
            var debit = ParseDecimal(Cell(cells, map, debitCol), fileName, rowNum, debitCol) ?? 0m;
            var credit = ParseDecimal(Cell(cells, map, creditCol), fileName, rowNum, creditCol) ?? 0m;

            if (debit == 0m && credit == 0m && string.IsNullOrWhiteSpace(voucherNo) && string.IsNullOrWhiteSpace(summary))
            {
                skipped++;
                continue;
            }

            var (isSubLedger, subTag) = DetectManualSubLedgerRow(code, voucherNo, summary);

            result.Add(new ParsedExpenseRawRow(
                DataSource: "总账凭证",
                MappingSourceType: "总账科目",
                SourceCode: code,
                SourceName: name,
                BusinessDate: bizDate,
                DocNo: voucherNo,
                Summary: summary,
                Counterparty: counterparty,
                PartNo: "",
                PartName: "",
                Spec: "",
                Unit: "",
                Quantity: null,
                SourceUnitCost: null,
                DebitAmount: debit,
                CreditAmount: credit,
                SourceAmount: debit - credit,
                NeedsStandardCost: false,
                IsManualSubLedgerLine: isSubLedger,
                SubLedgerTag: subTag,
                SourceFile: fileName,
                SourceRow: rowNum));
        }

        return new ParsedExpenseFileResult(fileName, "总账科目明细", totalRead, result.Count, skipped, 0, result, warnings);
    }

    public static (bool IsSubLedger, string? Tag) DetectManualSubLedgerRow(string code, string voucherNo, string summary)
    {
        if (!string.IsNullOrWhiteSpace(voucherNo)) return (false, null);
        if (code == "5101007") return (true, "库存交易单:1101");
        if (code == "5101027") return (true, "生产辅材验收");
        if (code == "5101028") return (true, "工艺转移损耗");
        if (code == "1801") return (true, "报废单");
        if (code == "6601009") return (true, "库存交易单:1103");
        if (code == "1190") return (true, "库存交易单:1190");
        if (code == "1191") return (true, "库存交易单:1191");
        if (code == "6602009" && (summary.Contains("1102", StringComparison.OrdinalIgnoreCase) || summary.Contains("开发领料", StringComparison.OrdinalIgnoreCase)))
            return (true, "库存交易单:1102");
        return (false, null);
    }

    static ParsedExpenseFileResult ParseInventoryTx(
        List<(int RowNum, List<string> Cells)> rows,
        int startIndex,
        Dictionary<string, int> map,
        string fileName,
        string defaultMonthEnd)
    {
        var result = new List<ParsedExpenseRawRow>();
        var warnings = new List<string>();
        var totalRead = 0;
        var skipped = 0;

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (rowNum, cells) = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            totalRead++;

            var txCode = CleanCode(Cell(cells, map, "单别"));
            var partNo = Cell(cells, map, "品号");
            if (string.IsNullOrEmpty(txCode) || string.IsNullOrEmpty(partNo))
            {
                skipped++;
                continue;
            }

            var docName = Cell(cells, map, "单据名称");
            var partName = Cell(cells, map, "品名");
            var spec = Cell(cells, map, "规格");
            var unit = Cell(cells, map, "单位");
            var rawQty = ParseDecimal(Cell(cells, map, "交易数量"), fileName, rowNum, "交易数量")
                ?? throw new InvalidDataException($"「{fileName}」第 {rowNum} 行缺少交易数量。");
            var avgCost = ParseDecimal(Cell(cells, map, "平均成本"), fileName, rowNum, "平均成本");
            var matCost = ParseDecimal(Cell(cells, map, "材料-交易成本"), fileName, rowNum, "材料-交易成本") ?? 0m;
            var procCost = ParseDecimal(Cell(cells, map, "加工-交易成本"), fileName, rowNum, "加工-交易成本") ?? 0m;
            var txCost = ParseDecimal(Cell(cells, map, "交易成本"), fileName, rowNum, "交易成本");

            var isSurplus = txCode == "1190";
            // 领料/盘亏在易飞交易表里数量和金额为负，转为正向费用耗用（退料正数自动转为负数冲减）
            var effectiveQty = isSurplus ? rawQty : -rawQty;
            // 原材料/辅材来源金额：取材料+加工（与总交易成本在原材料行完全一致，且避免失真人工制费）
            var matPlusProc = matCost + procCost;
            var sourceAmt = isSurplus ? matPlusProc : -matPlusProc;
            if (sourceAmt == 0m && txCost.HasValue && txCost.Value != 0m)
                sourceAmt = isSurplus ? txCost.Value : -txCost.Value;

            result.Add(new ParsedExpenseRawRow(
                DataSource: "库存交易单",
                MappingSourceType: "库存交易单别",
                SourceCode: txCode,
                SourceName: string.IsNullOrEmpty(docName) ? $"库存交易单({txCode})" : docName,
                BusinessDate: NormalizeDateText(Cell(cells, map, "交易日期") is { Length: > 0 } date ? date : Cell(cells, map, "单据日期"), defaultMonthEnd, fileName, rowNum),
                DocNo: txCode,
                Summary: string.IsNullOrEmpty(docName) ? $"单别 {txCode}" : docName,
                Counterparty: "",
                PartNo: partNo,
                PartName: partName,
                Spec: spec,
                Unit: unit,
                Quantity: effectiveQty,
                SourceUnitCost: avgCost,
                DebitAmount: null,
                CreditAmount: null,
                SourceAmount: Math.Round(sourceAmt, 2, MidpointRounding.AwayFromZero),
                NeedsStandardCost: true,
                IsManualSubLedgerLine: false,
                SubLedgerTag: $"库存交易单:{txCode}",
                SourceFile: fileName,
                SourceRow: rowNum));
        }

        return new ParsedExpenseFileResult(fileName, "易飞库存交易表", totalRead, result.Count, skipped, 0, result, warnings);
    }

    static ParsedExpenseFileResult ParsePurchaseAux(
        List<(int RowNum, List<string> Cells)> rows,
        int startIndex,
        Dictionary<string, int> map,
        string fileName,
        string defaultMonthEnd)
    {
        var result = new List<ParsedExpenseRawRow>();
        var warnings = new List<string>();
        var totalRead = 0;
        var skipped = 0;

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (rowNum, cells) = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            totalRead++;

            var supplierCode = Cell(cells, map, "供应商编号");
            var partNo = Cell(cells, map, "品号");
            if (string.IsNullOrEmpty(supplierCode) && string.IsNullOrEmpty(partNo))
            {
                skipped++;
                continue;
            }

            var supplierName = Cell(cells, map, "供应商简称");
            var bizDate = NormalizeDateText(Cell(cells, map, "验收/退货日"), defaultMonthEnd, fileName, rowNum);
            var docNo = Cell(cells, map, "验收/退货单号");
            var partName = Cell(cells, map, "品名");
            var spec = Cell(cells, map, "规格");
            var unit = Cell(cells, map, "单位");
            var moveType = Cell(cells, map, "异动别");
            var warehouse = Cell(cells, map, "交货仓库");
            var remark = Cell(cells, map, "备注");
            var qty = ParseDecimal(Cell(cells, map, "计价/退货数量"), fileName, rowNum, "计价/退货数量") ?? ParseDecimal(Cell(cells, map, "验收数量"), fileName, rowNum, "验收数量") ?? 0m;
            var unitPrice = ParseDecimal(Cell(cells, map, "单价"), fileName, rowNum, "单价");
            var preTaxAmt = ParseDecimal(Cell(cells, map, "本币税前金额"), fileName, rowNum, "本币税前金额")
                ?? throw new InvalidDataException($"「{fileName}」第 {rowNum} 行缺少本币税前金额。");

            var summary = string.IsNullOrWhiteSpace(remark)
                ? $"{moveType} · {supplierName}"
                : $"{moveType} · {supplierName} · {remark}";

            result.Add(new ParsedExpenseRawRow(
                DataSource: "生产辅材验收",
                MappingSourceType: "采购辅材",
                SourceCode: "PURCHASE_AUX",
                SourceName: "生产辅材采购验收",
                BusinessDate: bizDate,
                DocNo: docNo,
                Summary: summary.Trim(' ', '·'),
                Counterparty: string.IsNullOrEmpty(warehouse) ? supplierName : $"{supplierName} / {warehouse}",
                PartNo: partNo,
                PartName: partName,
                Spec: spec,
                Unit: unit,
                Quantity: qty,
                SourceUnitCost: unitPrice,
                DebitAmount: null,
                CreditAmount: null,
                SourceAmount: Math.Round(preTaxAmt, 2, MidpointRounding.AwayFromZero),
                NeedsStandardCost: false,
                IsManualSubLedgerLine: false,
                SubLedgerTag: "生产辅材验收",
                SourceFile: fileName,
                SourceRow: rowNum));
        }

        return new ParsedExpenseFileResult(fileName, "生产辅材采购验收明细", totalRead, result.Count, skipped, 0, result, warnings);
    }

    static ParsedExpenseFileResult ParseScrapDetail(
        List<(int RowNum, List<string> Cells)> rows,
        int startIndex,
        Dictionary<string, int> map,
        string fileName,
        string defaultMonthEnd)
    {
        var result = new List<ParsedExpenseRawRow>();
        var warnings = new List<string>();
        var totalRead = 0;
        var skipped = 0;

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (rowNum, cells) = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            totalRead++;

            var docNo = Cell(cells, map, "报废单号");
            var partNo = Cell(cells, map, "品号");
            if (string.IsNullOrEmpty(docNo) || string.IsNullOrEmpty(partNo))
            {
                skipped++;
                continue;
            }

            var approval = Cell(cells, map, "审核码");
            if (!string.IsNullOrEmpty(approval) && approval is not ("已审核" or "Y" or "y"))
            {
                skipped++;
                continue;
            }

            var rawDate = Cell(cells, map, "报废日期");
            if (string.IsNullOrEmpty(rawDate)) rawDate = Cell(cells, map, "单据日期");
            var bizDate = NormalizeDateText(rawDate, defaultMonthEnd, fileName, rowNum);
            var reason = Cell(cells, map, "报废原因");
            var fromWh = Cell(cells, map, "报废品转出库");
            var partName = Cell(cells, map, "品名");
            var spec = Cell(cells, map, "规格");
            var unit = Cell(cells, map, "单位");
            var qty = ParseDecimal(Cell(cells, map, "报废数量"), fileName, rowNum, "报废数量") ?? 0m;
            var unitCost = ParseDecimal(Cell(cells, map, "单位成本"), fileName, rowNum, "单位成本");
            var amount = ParseDecimal(Cell(cells, map, "金额"), fileName, rowNum, "金额") ?? (unitCost.HasValue ? qty * unitCost.Value : 0m);

            result.Add(new ParsedExpenseRawRow(
                DataSource: "报废单",
                MappingSourceType: "报废单",
                SourceCode: "SCRAP_1801",
                SourceName: "库存报废单明细",
                BusinessDate: bizDate,
                DocNo: docNo,
                Summary: string.IsNullOrEmpty(reason) ? "库存报废" : reason,
                Counterparty: fromWh,
                PartNo: partNo,
                PartName: partName,
                Spec: spec,
                Unit: unit,
                Quantity: qty,
                SourceUnitCost: unitCost,
                DebitAmount: null,
                CreditAmount: null,
                SourceAmount: Math.Round(amount, 2, MidpointRounding.AwayFromZero),
                NeedsStandardCost: true,
                IsManualSubLedgerLine: false,
                SubLedgerTag: "报废单",
                SourceFile: fileName,
                SourceRow: rowNum));
        }

        return new ParsedExpenseFileResult(fileName, "易飞报废单明细", totalRead, result.Count, skipped, 0, result, warnings);
    }

    static ParsedExpenseFileResult ParseProcessTransfer(
        List<(int RowNum, List<string> Cells)> rows,
        int startIndex,
        Dictionary<string, int> map,
        string fileName,
        string defaultMonthEnd)
    {
        var result = new List<ParsedExpenseRawRow>();
        var warnings = new List<string>();
        var totalRead = 0;
        var skipped = 0;
        var skippedOutsourcingScrap = 0;

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (rowNum, cells) = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            totalRead++;

            var docNo = Cell(cells, map, "转移单号");
            var partNo = Cell(cells, map, "产品品号");
            if (string.IsNullOrEmpty(docNo) || string.IsNullOrEmpty(partNo))
            {
                skipped++;
                continue;
            }

            var scrapQty = ParseDecimal(Cell(cells, map, "报废数量"), fileName, rowNum, "报废数量") ?? 0m;
            if (scrapQty <= 0m)
            {
                skipped++;
                continue;
            }

            var outType = Cell(cells, map, "移出类别");
            if (!string.Equals(outType, "工作中心", StringComparison.Ordinal))
            {
                skippedOutsourcingScrap++;
                skipped++;
                continue;
            }

            var approval = Cell(cells, map, "审核状态");
            if (!string.IsNullOrEmpty(approval) && approval is not ("已审核" or "Y" or "y"))
            {
                skipped++;
                continue;
            }

            var rawDate = Cell(cells, map, "转移日期");
            if (string.IsNullOrEmpty(rawDate)) rawDate = Cell(cells, map, "单据日期");
            var bizDate = NormalizeDateText(rawDate, defaultMonthEnd, fileName, rowNum);
            var outName = Cell(cells, map, "移出名称");
            var inName = Cell(cells, map, "移入名称");
            var outProcess = Cell(cells, map, "移出工艺名称");
            var partName = Cell(cells, map, "产品品名");
            var spec = Cell(cells, map, "产品规格");
            var unit = Cell(cells, map, "单位");
            var unitCost = ParseDecimal(Cell(cells, map, "单位成本"), fileName, rowNum, "单位成本");
            var scrapAmt = ParseDecimal(Cell(cells, map, "报废金额"), fileName, rowNum, "报废金额") ?? (unitCost.HasValue ? scrapQty * unitCost.Value : 0m);

            var routeDesc = string.IsNullOrEmpty(outProcess)
                ? $"厂内工序报废（{outName} → {inName}）"
                : $"厂内工序报废：{outProcess}（{outName} → {inName}）";

            result.Add(new ParsedExpenseRawRow(
                DataSource: "工艺转移损耗",
                MappingSourceType: "工艺转移损耗",
                SourceCode: "TRANSFER_SCRAP",
                SourceName: "工艺转移厂内工序报废",
                BusinessDate: bizDate,
                DocNo: docNo,
                Summary: routeDesc,
                Counterparty: string.IsNullOrEmpty(outName) ? outType : $"{outName} → {inName}",
                PartNo: partNo,
                PartName: partName,
                Spec: spec,
                Unit: unit,
                Quantity: scrapQty,
                SourceUnitCost: unitCost,
                DebitAmount: null,
                CreditAmount: null,
                SourceAmount: Math.Round(scrapAmt, 2, MidpointRounding.AwayFromZero),
                NeedsStandardCost: true,
                IsManualSubLedgerLine: false,
                SubLedgerTag: "工艺转移损耗",
                SourceFile: fileName,
                SourceRow: rowNum));
        }

        if (skippedOutsourcingScrap > 0)
            warnings.Add($"已自动跳过 {skippedOutsourcingScrap} 行委外供应环节报废（委外报废走供应商应扣款口径，不计入厂内生产损耗）。");

        return new ParsedExpenseFileResult(fileName, "易飞工艺转移明细（厂内报废提取）", totalRead, result.Count, skipped, skippedOutsourcingScrap, result, warnings);
    }

    static Dictionary<string, int> BuildHeaderMap(List<string> cells)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < cells.Count; i++)
        {
            var h = CleanHeader(cells[i]);
            if (h != "" && !map.ContainsKey(h))
                map[h] = i;
        }
        return map;
    }

    static string Cell(List<string> cells, Dictionary<string, int> map, string key)
        => map.TryGetValue(key, out var idx) && idx < cells.Count ? cells[idx].Trim() : "";

    static decimal? ParseDecimal(string? raw, string file, int row, string column)
    {
        var text = (raw ?? "").Trim();
        if (text is "" or "-" or "--") return null;
        if ((!text.Contains(',') || Regex.IsMatch(text, @"^[+-]?\d{1,3}(,\d{3})+(\.\d+)?$"))
            && decimal.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var val))
            return val;
        throw new InvalidDataException($"「{file}」第 {row} 行「{column}」数值无效：{text}");
    }

    static string NormalizeDateText(string? raw, string fallback, string file, int row)
    {
        var text = (raw ?? "").Trim();
        if (text == "") return fallback;
        DateOnly date;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial >= 30000 && serial <= 80000)
        {
            date = DateOnly.FromDateTime(DateTime.FromOADate(serial));
        }
        else if (!DateOnly.TryParseExact(text.Split(' ', 'T')[0],
            ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyyMMdd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            throw new InvalidDataException($"「{file}」第 {row} 行业务日期无效：{text}");
        var normalized = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (normalized[..7] != fallback[..7])
            throw new InvalidDataException($"「{file}」第 {row} 行日期 {normalized} 与归属月份 {fallback[..7]} 不符。");
        return normalized;
    }

    static List<(string, List<(int RowNum, List<string> Cells)>)> ReadExcelSheets(byte[] bytes, string fileName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sheets = new List<(string, List<(int RowNum, List<string> Cells)>)>();
        using var stream = new MemoryStream(bytes);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        do
        {
            var rows = new List<(int RowNum, List<string> Cells)>();
            var line = 0;
            while (reader.Read())
            {
                line++;
                if (reader.FieldCount > 120 || line > 200000)
                    throw new InvalidDataException("工作表超过 120 列或 20 万行限制。");
                var cells = new List<string>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.GetValue(i);
                    string text;
                    if (value == null) text = "";
                    else if (value is DateTime dt) text = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    else if (value is double d && d == Math.Truncate(d))
                    {
                        var fmt = reader.GetNumberFormatString(i);
                        if (fmt != null && Regex.IsMatch(fmt, "^0{2,20}$"))
                            text = d.ToString(fmt, CultureInfo.InvariantCulture);
                        else
                            text = d.ToString("0", CultureInfo.InvariantCulture);
                    }
                    else text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                    cells.Add(text.Trim());
                }
                rows.Add((line, cells));
            }
            sheets.Add(($"{fileName} [{reader.Name}]", rows));
        } while (reader.NextResult());
        return sheets;
    }

    static List<(int RowNum, List<string> Cells)> ReadCsvRows(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch
        {
            text = Encoding.GetEncoding("GB18030").GetString(bytes);
        }

        var rows = new List<(int RowNum, List<string> Cells)>();
        var current = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var rowNum = 1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
            }
            else
            {
                if (ch == '"') inQuotes = true;
                else if (ch == ',') { current.Add(field.ToString().Trim()); field.Clear(); }
                else if (ch == '\r' || ch == '\n')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    current.Add(field.ToString().Trim());
                    field.Clear();
                    rows.Add((rowNum++, current));
                    current = [];
                }
                else field.Append(ch);
            }
        }
        if (inQuotes) throw new InvalidDataException($"CSV 第 {rowNum} 行引号未闭合。");
        if (field.Length > 0 || current.Count > 0)
        {
            current.Add(field.ToString().Trim());
            rows.Add((rowNum, current));
        }
        return rows;
    }
}
