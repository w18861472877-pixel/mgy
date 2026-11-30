using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

public sealed record MaterialReceipt(string ReceiptNo, string PartNo, string Name, string Specification, string Unit,
    DateTime PurchaseDate, DateTime ReceiptDate, string Supplier, string Currency, decimal ExchangeRate,
    decimal Quantity, decimal GrossPrice, decimal NetAmount, decimal TaxAmount, decimal GrossAmount,
    string InvoiceType, decimal CostPrice, int SourceRow);
public sealed record MaterialPurchaseIssue(int Row, string Message);
public sealed record MaterialPurchaseInput(List<MaterialReceipt> Rows, List<MaterialPurchaseIssue> Errors,
    int InputRows, int SkippedRows, int DuplicateRows);

public static class MaterialPurchaseImport
{
    public static readonly string[] Headers = ["品号", "品名", "规格", "异动别", "验收/退货日期", "进货/退货单号", "供应商编号", "供应商简称", "验收/退货量", "单位", "小单位", "币种", "汇率", "单价", "进货费用", "原币进/退货金额", "采购单号", "采购日期", "交货仓库", "采购人员", "工单号", "备注", "审核", "原币进/退货税额", "本币进/退货金额", "本币进/退货税额", "验收包装/退货包装量", "包装单位", "原币进/退货合计", "本币进/退货合计", "破坏数量", "报废数量", "破坏包装数量", "报废包装数量", "类型", "赠备品验收量"];
    static string Header(string text) => Regex.Replace(text, @"\s+", "").TrimStart('\uFEFF');
    public static MaterialPurchaseInput Read(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = new MemoryStream(bytes);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        var rows = new List<(int Row, List<string> Cells)>(); var matched = 0;
        do
        {
            var found = false; var line = 0;
            while (reader.Read())
            {
                line++;
                if (reader.FieldCount > 100 || line > 200001) throw new InvalidDataException("进货明细最多支持 100 列、20 万行。");
                var cells = new List<string>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.GetValue(i);
                    var text = value is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                    var format = reader.GetNumberFormatString(i);
                    if (value is double n && n == Math.Truncate(n) && format != null && Regex.IsMatch(format, "^0{2,20}$")) text = n.ToString(format, CultureInfo.InvariantCulture);
                    cells.Add(text.Trim());
                }
                while (cells.Count > Headers.Length && cells[^1] == "") cells.RemoveAt(cells.Count - 1);
                if (!found)
                {
                    if (line > 30) break;
                    if (!cells.Select(Header).SequenceEqual(Headers)) continue;
                    if (++matched > 1) throw new InvalidDataException("每个文件只保留一张材料进货明细表。");
                    found = true; continue;
                }
                rows.Add((line, cells));
            }
        } while (reader.NextResult());
        if (matched == 0) throw new InvalidDataException("没有找到材料进货明细的 36 列表头，请使用原 ERP 导出的工作簿。");
        return FromRows(rows);
    }
    public static MaterialPurchaseInput FromRows(IEnumerable<(int Row, List<string> Cells)> source)
    {
        var rows = new List<MaterialReceipt>(); var errors = new List<MaterialPurchaseIssue>();
        var seen = new Dictionary<string, MaterialReceipt>(StringComparer.Ordinal);
        var input = 0; var skipped = 0; var duplicates = 0;
        foreach (var (line, cells) in source)
        {
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            input++;
            try
            {
                if (cells.Count != Headers.Length) throw new InvalidDataException("列数不是 36 列，请保留原导出格式。");
                var c = cells.Select(x => x.Trim()).ToArray();
                if (c[3] is "退货" || c[22] != "Y") { skipped++; continue; }
                if (c[3] != "验收") throw new InvalidDataException($"异动别“{c[3]}”尚不支持取价。");
                foreach (var index in new[] { 0, 1, 5, 6, 9, 11 })
                    if (c[index] == "" || c[index].Length > 500) throw new InvalidDataException($"“{Headers[index]}”为空或过长。");
                decimal Number(int index)
                {
                    if (!decimal.TryParse(c[index], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var n) || n < 0 || n >= 1000000000000m)
                        throw new InvalidDataException($"“{Headers[index]}”必须是非负有效数值。");
                    return n;
                }
                DateTime Date(int index)
                {
                    if (!DateOnly.TryParseExact(c[index], ["yyyy-MM-dd", "yyyy-M-d", "yyyy/M/d", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || d.Year < 1900)
                        throw new InvalidDataException($"“{Headers[index]}”不是有效日期。");
                    return d.ToDateTime(TimeOnly.MinValue);
                }
                var qty = Number(8); var rate = Number(12); var quoted = Number(13);
                if (qty == 0 || rate == 0) throw new InvalidDataException("验收量和汇率必须大于零。");
                if (Number(14) != 0) throw new InvalidDataException("进货费用不为零，需先确认费用是否计入材料成本。");
                var originalNet = Number(15); var originalTax = Number(23); var originalGross = Number(28);
                var net = Number(24); var tax = Number(25); var gross = Number(29);
                if (Math.Abs(originalNet + originalTax - originalGross) > .02m || Math.Abs(net + tax - gross) > .02m)
                    throw new InvalidDataException("金额加税额与合计不一致。");
                if (Math.Abs(originalGross * rate - gross) > .02m + .005m * rate)
                    throw new InvalidDataException("原币合计、汇率与本币合计不一致。");
                if (Math.Abs(quoted * qty - originalGross) > .005m * qty + .02m)
                    throw new InvalidDataException("单价乘数量与含税合计超出两位单价的舍入范围。");
                if ((tax > 0) != (originalTax > 0)) throw new InvalidDataException("原币与本币的税额拆分口径不一致。");
                var invoice = tax > 0 ? "专票" : "普票";
                var cost = decimal.Round((tax > 0 ? net : gross) / qty, 6, MidpointRounding.AwayFromZero);
                var receipt = new MaterialReceipt(Regex.Replace(c[5], @"\s+", ""), c[0], c[1], c[2], c[9].ToUpperInvariant(), Date(17), Date(4), c[6], c[11], rate, qty, quoted, net, tax, gross, invoice, cost, line);
                if (seen.TryGetValue(receipt.ReceiptNo, out var previous))
                {
                    if (!Same(previous, receipt)) throw new InvalidDataException($"进货单行与第 {previous.SourceRow} 行相同但内容冲突。");
                    duplicates++; continue;
                }
                seen.Add(receipt.ReceiptNo, receipt); rows.Add(receipt);
            }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            { errors.Add(new(line, ex is OverflowException ? "金额或数量超出可计算范围。" : ex.Message)); }
        }
        if (input == 0) errors.Add(new(0, "文件没有进货数据。"));
        return new(rows, errors, input, skipped, duplicates);
    }
    public static bool Same(MaterialReceipt a, MaterialReceipt b) => a with { SourceRow = 0 } == b with { SourceRow = 0 };
}
