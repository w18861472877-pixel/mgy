using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExcelDataReader;
using Microsoft.VisualBasic.FileIO;

public sealed record BomLine(int SourceRow, int Level, int? Parent, string PartNo, string Name,
    string Attribute, string Specification, string Unit, decimal? Quantity, decimal? BaseQuantity, decimal? LossPercent);
public sealed record BomDocument(string PartNo, string Name, List<BomLine> Lines, string Hash);
public sealed record BomIssue(int Row, string Product, string Message);
public sealed record BomImportResult(List<BomDocument> Documents, List<BomIssue> Errors, int DuplicateDocuments, int InputRows);

public static class BomImport
{
    public static readonly string[] Headers = ["阶次", "主件品号", "元件品号", "品名", "属性", "规格", "单位", "组成用量", "底数", "损耗率%"];
    public static string Cell(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    public static string Export(IEnumerable<BomLine> lines)
    {
        var result = new StringBuilder("\uFEFF" + string.Join(',', Headers) + "\r\n");
        var root = lines.First().PartNo;
        foreach (var x in lines)
            result.AppendLine(string.Join(',', new[] { x.Level == 0 ? "0" : new string('.', x.Level) + x.Level,
                root, x.Level == 0 ? "" : x.PartNo, x.Name, x.Attribute, x.Specification, x.Unit,
                x.Quantity?.ToString(CultureInfo.InvariantCulture) ?? "", x.BaseQuantity?.ToString(CultureInfo.InvariantCulture) ?? "",
                x.LossPercent?.ToString(CultureInfo.InvariantCulture) ?? "" }.Select(Cell)));
        return result.ToString();
    }
    public static BomImportResult Read(byte[] bytes, string fileName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var rows = new List<(int Number, List<string> Cells)>();
        if (extension == ".csv")
        {
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding("GB18030").GetString(bytes); }
            using var csv = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF')));
            csv.SetDelimiters(",");
            csv.HasFieldsEnclosedInQuotes = true;
            while (!csv.EndOfData)
            {
                var row = (int)csv.LineNumber;
                rows.Add((row, csv.ReadFields()!.ToList()));
                if (rows.Count > 100001) throw new InvalidDataException("BOM 最多支持 10 万行");
            }
        }
        else if (extension is ".xlsx" or ".xls")
        {
            using var stream = new MemoryStream(bytes);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            var sheets = 0;
            do
            {
                var found = false;
                var row = 0;
                while (reader.Read())
                {
                    row++;
                    if (reader.FieldCount > 100 || row > 100030) throw new InvalidDataException("BOM 最多支持 100 列、10 万行");
                    var cells = new List<string>();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var value = reader.GetValue(i);
                        var cell = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                        var format = reader.GetNumberFormatString(i);
                        if (value is double number && number == Math.Truncate(number) && format != null && Regex.IsMatch(format, "^0{2,20}$"))
                            cell = number.ToString(format, CultureInfo.InvariantCulture);
                        cells.Add(cell);
                    }
                    if (!found)
                    {
                        if (cells.Select(Normalize).Contains("阶次") && cells.Select(Normalize).Contains("元件品号"))
                        {
                            found = true;
                            if (++sheets > 1) throw new InvalidDataException("有多张 BOM 工作表，请每个文件只保留一张 BOM 表");
                        }
                        else { if (row >= 30) break; continue; }
                    }
                    rows.Add((row, cells));
                    if (rows.Count > 100001) throw new InvalidDataException("BOM 最多支持 10 万行");
                }
            } while (reader.NextResult());
        }
        else throw new InvalidDataException("BOM 支持 CSV、XLS、XLSX 文件");
        return Parse(rows);
    }
    static string Normalize(string value) => Regex.Replace(value.TrimStart('\uFEFF'), @"\s+", "");
    public static int Level(string value)
    {
        if (value == "0") return 0;
        if (value == "0.1") return 1;
        if (!Regex.IsMatch(value, @"^\.{1,30}\d+$")) throw new InvalidDataException("阶次应为 0、.1、..2 等格式");
        var level = value.TakeWhile(c => c == '.').Count();
        if (!int.TryParse(value[level..], out var suffix) || suffix != level) throw new InvalidDataException("阶次的点数与级数不一致");
        return level;
    }
    public static BomImportResult Parse(List<(int Number, List<string> Cells)> rows)
    {
        if (rows.Count < 2) throw new InvalidDataException("文件没有 BOM 数据");
        var headers = rows[0].Cells.Select(Normalize).ToList();
        foreach (var required in new[] { "阶次", "元件品号", "品名", "属性", "单位", "组成用量", "底数", "损耗率%" })
            if (headers.Count(x => x == required) != 1) throw new InvalidDataException($"必须有且只有一列：{required}");
        foreach (var optional in new[] { "主件品号", "规格" })
            if (headers.Count(x => x == optional) > 1) throw new InvalidDataException($"重复列：{optional}");
        var errors = new List<BomIssue>();
        var documents = new List<BomDocument>();
        var current = new List<BomLine>();
        var stack = new List<int>();
        var product = "";
        var duplicate = 0;
        var seen = new Dictionary<string, string>();
        void Finish()
        {
            if (current.Count == 0) return;
            // Source row is provenance, not BOM content. Repeated component lines remain distinct.
            var semantic = current.Select(x => x with { SourceRow = 0 }).ToList();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(semantic))));
            if (seen.TryGetValue(product, out var previous))
            {
                if (previous == hash) duplicate++;
                else errors.Add(new(current[0].SourceRow, product, "同一文件中该主件有不同 BOM，请分文件导入不同版本"));
            }
            else { seen[product] = hash; documents.Add(new(product, current[0].Name, current.ToList(), hash)); }
            current.Clear(); stack.Clear();
        }
        foreach (var (row, cells) in rows.Skip(1))
        {
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            string Get(string column) { var index = headers.IndexOf(column); return index >= 0 && index < cells.Count ? cells[index].Trim() : ""; }
            decimal? Number(string column, bool required)
            {
                var text = Get(column);
                if (text == "" && !required) return null;
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
                    throw new InvalidDataException($"{column}必须是非负数，不能留空或使用文本");
                return value;
            }
            try
            {
                var level = Level(Get("阶次"));
                if (level == 0) { Finish(); product = Get("主件品号"); if (product == "") product = Get("元件品号"); }
                var part = level == 0 ? product : Get("元件品号");
                if (part == "" || part.Length > 200) throw new InvalidDataException("品号不能为空且不能超过 200 字");
                if (level > stack.Count) throw new InvalidDataException("缺少上一级，阶次不能跳级");
                if (level > 0 && (current.Count == 0 || stack.Count == 0)) throw new InvalidDataException("缺少阶次为 0 的主件行");
                if (level > 0 && Get("主件品号") is { Length: > 0 } root && root != product)
                    throw new InvalidDataException("主件品号与当前 BOM 根行不一致");
                if (stack.Take(level).Any(i => current[i].PartNo == part)) throw new InvalidDataException("品号在祖先层级重复，存在循环用料");
                var quantity = Number("组成用量", level > 0);
                var baseQuantity = Number("底数", level > 0);
                var loss = Number("损耗率%", level > 0);
                if (level > 0 && baseQuantity <= 0) throw new InvalidDataException("子件底数必须大于 0");
                if (Get("单位") == "") throw new InvalidDataException("单位不能为空");
                var parent = level > 0 ? (int?)stack[level - 1] : null;
                current.Add(new(row, level, parent, part, Get("品名"), Get("属性"), Get("规格"), Get("单位"), quantity, baseQuantity, loss));
                if (stack.Count > level) stack.RemoveRange(level, stack.Count - level);
                stack.Add(current.Count - 1);
            }
            catch (InvalidDataException ex) { errors.Add(new(row, product, ex.Message)); }
            if (errors.Count >= 200) break;
        }
        Finish();
        if (documents.Count == 0 && errors.Count == 0) throw new InvalidDataException("文件没有有效 BOM");
        return new(documents, errors, duplicate, rows.Count - 1);
    }
}
