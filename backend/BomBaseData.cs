using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;

public static class BomBaseData
{
    public static readonly string[] LaborHeaders = ["工艺编号", "项目名称", "人工类别", "单位", "单价", "生效日期", "失效日期"];
    public static readonly string[] RouteHeaders = ["品号", "品名", "工艺编号", "项目名称", "工艺类型"];
    public static readonly string[] HoursHeaders = ["元件品号", "工序编号", "工序", "单位工时", "品名"];
    public static bool Supports(string table) => table is "dim_labor_rate" or "dim_item_route" or "dim_standard_hours";
    public static string Normalize(string table, List<List<string>> rows, out int removed)
    {
        removed = 0;
        if (rows.Count == 0) throw new InvalidDataException("文件没有数据");
        if (table == "dim_standard_hours") return NormalizeHours(rows);
        var headers = rows[0].Select(x => x.Trim().TrimStart('\uFEFF')).ToList();
        var keys = table == "dim_labor_rate" ? new[] { "工艺编号", "生效日期" } : new[] { "品号", "工艺编号", "工艺类型" };
        if (keys.Any(k => !headers.Contains(k))) throw new InvalidDataException("缺少标识列，请下载本表导入模板");
        if (headers.Distinct().Count() != headers.Count) throw new InvalidDataException("表头存在重复列");
        var seen = new Dictionary<string, (int Row, string Content)>();
        var output = new StringBuilder(string.Join(',', headers.Select(BomImport.Cell)) + "\r\n");
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (row.Count != headers.Count) throw new InvalidDataException($"第 {i + 1} 行列数与表头不一致");
            var key = JsonSerializer.Serialize(keys.Select(k => row[headers.IndexOf(k)].Trim()));
            var content = JsonSerializer.Serialize(row);
            if (seen.TryGetValue(key, out var previous))
            {
                if (previous.Content != content) throw new InvalidDataException($"CSV 文件内第 {i + 1} 行与第 {previous.Row} 行标识相同但内容不同（{string.Join("、", keys.Select(k => k + "=" + row[headers.IndexOf(k)].Trim()))}）。请修改文件，保留一条正确记录后再导入；清空数据库表不能消除文件内部冲突");
                removed++; continue;
            }
            seen[key] = (i + 1, content);
            output.AppendLine(string.Join(',', row.Select(value => value.Length == 0 ? "" : BomImport.Cell(value))));
        }
        return output.ToString();
    }

    static string NormalizeHours(List<List<string>> rows)
    {
        var headers = rows[0].Select(x => Regex.Replace(x.Trim().TrimStart('\uFEFF'), @"[\s*＊]+", ""))
            .Select(x => Regex.Replace(x, @"(?:（[hH]）|\([hH]\))$", ""))
            .Select(x => x == "工艺编号" ? "工序编号" : x).ToList();
        if (headers.Distinct().Count() != headers.Count || headers.Any(x => !HoursHeaders.Contains(x))
            || HoursHeaders.Where(x => x != "工序编号").Any(x => !headers.Contains(x)))
            throw new InvalidDataException("工时表表头不一致，请下载半成品单位工时导入模板");
        var output = new StringBuilder(string.Join(',', HoursHeaders) + "\r\n");
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (row.Count != headers.Count) throw new InvalidDataException($"第 {i + 1} 行列数与表头不一致");
            var values = headers.Select((key, index) => (key, value: row[index].Trim())).ToDictionary(x => x.key, x => x.value);
            if (values["元件品号"] == "" || values["工序"] == "")
                throw new InvalidDataException($"第 {i + 1} 行元件品号和工序不能为空");
            var rawHours = values["单位工时"];
            if (rawHours != "")
            {
                if (!decimal.TryParse(rawHours, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var hours) || hours < 0)
                    throw new InvalidDataException($"第 {i + 1} 行单位工时须为非负数字（小时）");
                values["单位工时"] = decimal.Round(hours, 4, MidpointRounding.AwayFromZero).ToString("F4", CultureInfo.InvariantCulture);
            }
            output.AppendLine(string.Join(',', HoursHeaders.Select(key => values.TryGetValue(key, out var value) && value != "" ? BomImport.Cell(value) : "")));
        }
        return output.ToString();
    }
}
