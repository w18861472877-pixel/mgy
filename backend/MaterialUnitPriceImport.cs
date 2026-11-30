using System.Globalization;
using System.Text;
using ExcelDataReader;
using Microsoft.VisualBasic.FileIO;

public sealed record MaterialUnitPrice(string PartNo, string Name, string Specification, string Unit, decimal CostPrice, DateTime EffectiveFrom, DateTime? EffectiveTo, int SourceRow);
public static class MaterialUnitPriceImport
{
    public static readonly string[] Headers = ["元件品号", "品名", "规格", "单位", "单价", "生效日期", "失效日期"];
    public static List<MaterialUnitPrice> Read(byte[] bytes, string filename, bool append = false)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var rows = new List<(int Line, string[] Cells)>();
        if (Path.GetExtension(filename).Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding("GB18030").GetString(bytes); }
            using var csv = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF')));
            csv.SetDelimiters(",");
            while (!csv.EndOfData) { var line = (int)csv.LineNumber; rows.Add((line, csv.ReadFields()!)); if (rows.Count > 200001) throw new InvalidDataException("最多支持20万行。"); }
        }
        else
        {
            using var stream = new MemoryStream(bytes);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            var matched = 0;
            do {
                var line = 0; var found = false;
                while (reader.Read()) {
                    line++;
                    if (line > 200030 || reader.FieldCount > 100) throw new InvalidDataException("最多支持20万行、100列。");
                    var cells = Enumerable.Range(0, reader.FieldCount).Select(i => {
                        var value=reader.GetValue(i);
                        if(value is DateTime d) return d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
                        var format=reader.GetNumberFormatString(i);
                        if(value is double n && n==Math.Truncate(n) && format!=null && System.Text.RegularExpressions.Regex.IsMatch(format,"^0{2,20}$")) return n.ToString(format,CultureInfo.InvariantCulture);
                        return Convert.ToString(value,CultureInfo.InvariantCulture) ?? "";
                    }).ToList();
                    while(cells.Count > 7 && cells[^1].Trim() == "") cells.RemoveAt(cells.Count-1);
                    if (!found) {
                        if (!cells.Select(x=>x.Trim().TrimStart('\uFEFF')).SequenceEqual(Headers)) { if(line >= 30) break; continue; }
                        if (++matched > 1) throw new InvalidDataException("每个文件只保留一张材料单价表。");
                        found = true;
                        if(rows.Count == 0) rows.Add((line, cells.ToArray()));
                    } else rows.Add((line,cells.ToArray()));
                }
            } while(reader.NextResult());
        }
        if(rows.Count == 0 || !rows[0].Cells.Select(x=>x.Trim().TrimStart('\uFEFF')).SequenceEqual(Headers)) throw new InvalidDataException("请使用材料单价模板："+string.Join("、",Headers));
        var result = new List<MaterialUnitPrice>();
        foreach(var (line,cells) in rows.Skip(1)) {
            if(cells.All(string.IsNullOrWhiteSpace)) continue;
            var c=cells.Select(x=>x.Trim()).ToArray();
            if(c.Length != 7 || c.Any(x=>x.Length>500) || c[0]=="" || c[1]=="" || c[3]=="") throw new InvalidDataException($"第 {line} 行列数、品号、品名或单位无效。");
            if(!decimal.TryParse(c[4],NumberStyles.Number,CultureInfo.InvariantCulture,out var price) || price < 0 || price >= 1000000000000m) throw new InvalidDataException($"第 {line} 行单价必须是非负数，系统保留6位小数。");
            DateTime Date(string value) {
                if(!DateOnly.TryParseExact(value,["yyyy-MM-dd","yyyy-M-d","yyyy/M/d","yyyyMMdd"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var date) || date.Year<1900) throw new InvalidDataException($"第 {line} 行日期无效。");
                return date.ToDateTime(TimeOnly.MinValue);
            }
            var start=Date(c[5]); DateTime? end=c[6]==""?null:Date(c[6]);
            if(end<=start) throw new InvalidDataException($"第 {line} 行失效日期必须晚于生效日期。");
            result.Add(new(c[0],c[1],c[2],c[3].ToUpperInvariant(),decimal.Round(price,6,MidpointRounding.AwayFromZero),start,end,line));
        }
        if(result.Count==0) throw new InvalidDataException("文件没有材料单价数据。");
        result = result.DistinctBy(x=>x with { SourceRow=0 }).ToList();
        foreach(var group in result.GroupBy(x=>(x.PartNo,x.Unit))) {
            MaterialUnitPrice? previous=null;
            foreach(var row in group.OrderBy(x=>x.EffectiveFrom)) {
                if(previous!=null && (row.EffectiveFrom==previous.EffectiveFrom || (!append && previous.EffectiveTo==null) || row.EffectiveFrom<previous.EffectiveTo)) throw new InvalidDataException($"第 {row.SourceRow} 行与第 {previous.SourceRow} 行价格有效期重叠。");
                previous=row;
            }
        }
        return result;
    }
    public static List<MaterialUnitPrice> Append(IReadOnlyList<MaterialUnitPrice> existing, IReadOnlyList<MaterialUnitPrice> incoming)
    {
        var merged=existing.ToDictionary(x=>(x.PartNo,x.Unit,x.EffectiveFrom));
        foreach(var row in incoming) {
            var key=(row.PartNo,row.Unit,row.EffectiveFrom);
            if(merged.TryGetValue(key,out var old)) {
                if(old.Name!=row.Name || old.Specification!=row.Specification || old.CostPrice!=row.CostPrice || (row.EffectiveTo!=null && row.EffectiveTo!=old.EffectiveTo))
                    throw new InvalidDataException($"第 {row.SourceRow} 行：{row.PartNo} 在 {row.EffectiveFrom:yyyy-MM-dd} 已有不同内容；追加不会覆盖，请核对或选择覆盖模式。");
            } else merged.Add(key,row);
        }
        var result=new List<MaterialUnitPrice>();
        foreach(var group in merged.Values.GroupBy(x=>(x.PartNo,x.Unit))) {
            var versions=group.OrderBy(x=>x.EffectiveFrom).ToList();
            for(var i=0;i<versions.Count;i++) {
                var row=versions[i];
                if(i+1<versions.Count) {
                    var next=versions[i+1];
                    if(row.EffectiveTo==null) row=row with {EffectiveTo=next.EffectiveFrom};
                    else if(row.EffectiveTo>next.EffectiveFrom) throw new InvalidDataException($"{row.PartNo} 的有效期与现有价格重叠，请核对失效日期。");
                }
                result.Add(row);
            }
        }
        return result;
    }
}
