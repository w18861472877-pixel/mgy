using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

public static class MaterialPriceImport
{
    public static readonly string[] SourceHeaders = [
        "单别", "单号", "核价日期", "供应商编号", "币种", "审核码", "备注", "含税", "打印", "单据日期",
        "审核者", "签核状态", "传送次数", "EBC汇出码", "EBC核价单号", "EBC核价版本", "来源码",
        "单别", "单号", "序号", "品号", "品名", "规格", "供应商品号", "分量计价", "计价单位", "单价",
        "审核码", "备注", "含税", "生效日", "失效日", "小单位", "原生效日", "原单价"
    ];
    public static readonly string[] Columns = [
        "单别", "单号", "核价日期", "供应商编号", "币种", "单头审核码", "单头备注", "单头含税", "打印", "单据日期",
        "审核者", "签核状态", "传送次数", "EBC汇出码", "EBC核价单号", "EBC核价版本", "来源码",
        "明细单别", "明细单号", "序号", "品号", "品名", "规格", "供应商品号", "分量计价", "计价单位", "单价",
        "明细审核码", "明细备注", "明细含税", "生效日", "失效日", "小单位", "原生效日", "原单价"
    ];
    static readonly int[] DateColumns = [2, 9, 30, 31, 33];

    public static string FromWorkbook(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = new MemoryStream(bytes);
        try
        {
            using var reader = ExcelReaderFactory.CreateReader(stream);
            var allRows = new List<(int RowNumber, List<string> Cells)>();
            var matchedSheets = 0;
            do
            {
                var found = false;
                var rowNumber = 0;
                while (reader.Read())
                {
                    rowNumber++;
                    if (reader.FieldCount > 100 || rowNumber > 200001)
                        throw new InvalidDataException("材料核价工作表超出范围：最多 100 列、20 万行");
                    var cells = new List<string>();
                    for (var col = 0; col < reader.FieldCount; col++)
                    {
                        var value = reader.GetValue(col);
                        var text = value is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                        // ERP 的单号、序号是标识符；尊重 Excel 中的前导零格式。
                        var format = reader.GetNumberFormatString(col);
                        if (value is double number && number == Math.Truncate(number)
                            && format != null && Regex.IsMatch(format, "^0{2,20}$"))
                            text = number.ToString(format, CultureInfo.InvariantCulture);
                        cells.Add(text);
                    }
                    if (!found)
                    {
                        if (rowNumber > 30) break;
                        if (!IsHeader(cells)) continue;
                        found = true;
                        matchedSheets++;
                        if (matchedSheets > 1) throw new InvalidDataException("多个工作表都含核价明细，请每个文件只保留一张核价数据表");
                    }
                    allRows.Add((rowNumber, cells));
                }
            } while (reader.NextResult());
            return FromRows(allRows);
        }
        catch (Exception ex) when (ex is ExcelDataReader.Exceptions.ExcelReaderException or System.Xml.XmlException or FormatException or NotSupportedException)
        {
            throw new InvalidDataException("无法读取材料核价工作簿，请使用未加密的真实 XLS 或 XLSX 文件：" + ex.Message);
        }
    }

    static List<string> TrimTrailing(List<string> cells)
    {
        var result = cells.Select(value => value.Trim().TrimStart('\uFEFF')).ToList();
        while (result.Count > Columns.Length && result[^1] == "") result.RemoveAt(result.Count - 1);
        return result;
    }
    static bool IsHeader(List<string> cells)
    {
        var names = TrimTrailing(cells);
        return names.SequenceEqual(SourceHeaders) || names.SequenceEqual(Columns);
    }

    public static string FromRows(IEnumerable<(int RowNumber, List<string> Cells)> rows)
    {
        var output = new StringBuilder(string.Join(',', Columns.Select(Cell)) + "\r\n");
        var found = false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rowNumber, source) in rows)
        {
            var values = TrimTrailing(source);
            if (values.All(string.IsNullOrEmpty)) continue;
            if (!found)
            {
                if (rowNumber > 30 || !IsHeader(values)) continue;
                found = true;
                continue;
            }
            if (values.Count != Columns.Length)
                throw new InvalidDataException($"第 {rowNumber} 行应有 35 列，实际 {values.Count} 列；请保留原模板列顺序及同名列");
            foreach (var col in new[] { 0, 1, 2, 3, 4, 17, 18, 19, 20, 25, 26, 30 })
                if (values[col] == "") throw new InvalidDataException($"第 {rowNumber} 行“{Columns[col]}”不能为空");
            if (values[0] != values[17] || values[1] != values[18])
                throw new InvalidDataException($"第 {rowNumber} 行单头与明细的单别/单号不一致");
            foreach (var col in DateColumns)
                if (values[col] != "") values[col] = NormalizeDate(values[col], rowNumber, Columns[col]);
            if (values[31] != "" && string.CompareOrdinal(values[31], values[30]) < 0)
                throw new InvalidDataException($"第 {rowNumber} 行失效日不能早于生效日");
            foreach (var col in new[] { 26, 34 })
            {
                if (values[col] == "") continue;
                if (!decimal.TryParse(values[col], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var price) || price < 0 || price >= 1000000000000m || decimal.Round(price, 6) != price)
                    throw new InvalidDataException($"第 {rowNumber} 行“{Columns[col]}”须为非负数，最多 12 位整数、6 位小数");
                values[col] = price.ToString("0.######", CultureInfo.InvariantCulture);
            }
            var key = string.Join('\u001f', values[0], values[1], values[19]);
            if (!keys.Add(key)) throw new InvalidDataException($"第 {rowNumber} 行核价单行重复：{values[0]}-{values[1]}-{values[19]}");
            // PostgreSQL COPY requires consistent record endings; AppendLine uses LF on Linux.
            output.Append(string.Join(',', values.Select(Cell))).Append("\r\n");
        }
        if (!found) throw new InvalidDataException("未找到材料核价单表头，请使用提供的 35 列采购核价模板，保留单头/明细同名列及原顺序");
        return output.ToString();
    }

    static string NormalizeDate(string text, int row, string column)
    {
        string[] formats = ["yyyyMMdd", "yyyy-MM-dd", "yyyy-M-d", "yyyy/M/d", "yyyy/MM/dd", "yyyy-MM-dd HH:mm:ss", "yyyy/M/d H:mm:ss"];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var serial)
            && serial >= 20000 && serial <= 80000)
            return DateTime.FromOADate(serial).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        throw new InvalidDataException($"第 {row} 行“{column}”不是有效日期：{text}");
    }
    static string Cell(string value) => value == "" ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";
}
