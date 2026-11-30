public static class StandardHoursChecks
{
    public static void Run(Action<bool, string> check)
    {
        string Normalize(List<List<string>> rows) => BomBaseData.Normalize("dim_standard_hours", rows, out _);
        List<List<string>> source = [BomBaseData.HoursHeaders.ToList(), ["001", "00119", "激光切割", "0.12345", "零件"]];
        var csv = Normalize(source);
        check(csv.StartsWith("元件品号,工序编号,工序,单位工时,品名\r\n"), "hours template and import expose process code after part number");
        check(csv.Contains("\"001\",\"00119\"") && csv.Contains("\"0.1235\""), "hours keep identifier zeros and round midpoint away from zero to four decimals");
        source[1][3] = "0.006666667";
        check(Normalize(source).Contains("\"0.0067\""), "hours round repeating fractions to four decimals");
        source[1][3] = "0";
        check(Normalize(source).Contains("\"0.0000\""), "explicit zero hours retain four decimals");
        source[1][3] = "";
        check(Normalize(source).Contains("\"激光切割\",,"), "missing hours remain missing rather than becoming zero");
        var legacy = Normalize([["元件品号", "工序", " 单位工时（h） ", "品名"], ["001", "折弯", "0.25", "零件"]]);
        check(legacy.Contains("\"001\",,\"折弯\",\"0.2500\""), "legacy four-column WPS imports gain a blank process code");
        source[0][1] = "工艺编号"; source[1][3] = "1.2e-3";
        check(Normalize(source).Contains("\"00119\"") && Normalize(source).Contains("\"0.0012\""), "route code header alias and scientific notation supported");
        foreach (var invalid in new[] { "-0.1", "NaN", "Infinity", "不是工时" })
        {
            source[1][3] = invalid;
            try { Normalize(source); throw new Exception("Invalid hours accepted"); }
            catch (InvalidDataException ex) { check(ex.Message.Contains("第 2 行"), "invalid hours rejected with CSV row: " + invalid); }
        }
    }
}
