using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record UltraDeckResult(
    string Html,
    int PageCount,
    IReadOnlyList<DesignSourceUnit> Units);

internal static class UltraEconomyDeckRenderer
{
    public const string Version = "sap-fixed-16x9-v4";

    private const string Accent = "#0E5A50";
    private const string AccentDark = "#0A3F38";
    private const string AccentSoft = "#E6F0EC";
    private const string Warm = "#C46A1B";
    private const string WarmSoft = "#F6E9D8";
    private const string Ink = "#202723";
    private const string Muted = "#5E6B64";
    private const string Line = "#DCD8CC";
    private const string Surface = "#FBFAF6";

    private sealed record ContentBlock(
        bool IsTable,
        IReadOnlyList<string> Lines);

    private sealed record SlideSpec(
        string Kind,
        string SourceIds,
        string Kicker,
        string Title,
        string BodyHtml);

    private sealed record TableData(
        IReadOnlyList<string> Headers,
        IReadOnlyList<IReadOnlyList<string>> Rows);

    public static UltraDeckResult Render(string? question, string? analysis)
    {
        // Source units follow the analyst's semantic headings. Page splitting is handled
        // below so tables and long narratives remain intact instead of being cut mid-row.
        var units = DesignDeckCompleteness.BuildUnits(analysis, 100_000);
        return RenderUnits(
            question,
            units,
            includeCover: true,
            includeClosing: true,
            fallbackMode: false);
    }

    public static UltraDeckResult RenderBatchFallback(
        string? question,
        IReadOnlyList<DesignSourceUnit> units,
        bool includeCover,
        bool includeClosing) =>
        RenderUnits(question, units, includeCover, includeClosing, fallbackMode: true);

    private static UltraDeckResult RenderUnits(
        string? question,
        IReadOnlyList<DesignSourceUnit> units,
        bool includeCover,
        bool includeClosing,
        bool fallbackMode)
    {
        var title = FirstNonEmpty(question, units.FirstOrDefault()?.Heading, "经营分析研报");
        var slides = new List<SlideSpec>();
        if (includeCover)
        {
            slides.Add(new(
                "cover",
                units.FirstOrDefault()?.Id ?? "U01",
                "FINANCIAL BUSINESS REVIEW",
                title,
                RenderCoverBody(units)));
        }

        foreach (var unit in units)
        {
            var blocks = BuildBlocks(unit.Body);
            var unitHadContent = false;
            foreach (var block in blocks)
            {
                if (block.IsTable)
                {
                    var table = ParseTable(block.Lines);
                    var chart = TryRenderChart(table);
                    if (chart != null)
                    {
                        slides.Add(new(
                            "chart",
                            unit.Id,
                            "TREND & VARIANCE",
                            unit.Heading,
                            chart));
                        unitHadContent = true;
                    }

                    var rowsPerPage = table.Headers.Count <= 4
                        ? 7
                        : table.Headers.Count <= 7
                            ? 6
                            : 5;
                    var rowPages = table.Rows.Count == 0
                        ? new[] { Array.Empty<IReadOnlyList<string>>() }
                        : table.Rows.Chunk(rowsPerPage).Select(chunk => chunk.ToArray()).ToArray();
                    for (var tablePage = 0; tablePage < rowPages.Length; tablePage++)
                    {
                        var continued = rowPages.Length > 1
                            ? $"（表格 {tablePage + 1}/{rowPages.Length}）"
                            : "";
                        slides.Add(new(
                            "table",
                            unit.Id,
                            "FULL DATA TABLE",
                            unit.Heading + continued,
                            RenderTableBody(table.Headers, rowPages[tablePage])));
                        unitHadContent = true;
                    }
                    continue;
                }

                foreach (var page in BuildNarrativePages(block.Lines))
                {
                    slides.Add(new(
                        "narrative",
                        unit.Id,
                        "KEY FINDINGS",
                        unit.Heading,
                        RenderNarrativeBody(page)));
                    unitHadContent = true;
                }
            }

            if (!unitHadContent)
            {
                slides.Add(new(
                    "narrative",
                    unit.Id,
                    "KEY FINDINGS",
                    unit.Heading,
                    RenderNarrativeBody(new[] { "本章节未提供可展示的正文。" })));
            }
        }

        if (includeClosing)
        {
            slides.Add(new(
                "closing",
                units.LastOrDefault()?.Id ?? "U01",
                "CONCLUSION & NEXT STEP",
                "完整数据已呈现",
                RenderClosingBody(title)));
        }

        var html = string.Join(
            "\n",
            slides.Select((slide, index) =>
                RenderSlide(slide, index + 1, slides.Count, fallbackMode)));
        return new UltraDeckResult(html, slides.Count, units);
    }

    private static IReadOnlyList<ContentBlock> BuildBlocks(string body)
    {
        var lines = NormalizeNewlines(body).Split('\n');
        var blocks = new List<ContentBlock>();
        var narrative = new List<string>();

        void FlushNarrative()
        {
            if (narrative.Any(line => !string.IsNullOrWhiteSpace(line)))
                blocks.Add(new ContentBlock(false, narrative.ToArray()));
            narrative.Clear();
        }

        for (var index = 0; index < lines.Length;)
        {
            var line = lines[index];
            if (IsMarkdownHeading(line))
            {
                var headingText = CleanMarkdown(line);
                if (headingText.Length > 0)
                    narrative.Add(headingText);
                index++;
                continue;
            }

            if (IsMarkdownDivider(line)
                || line.Trim().StartsWith("```", StringComparison.Ordinal))
            {
                index++;
                continue;
            }

            if (IsTableRow(line))
            {
                if (index + 1 < lines.Length && IsTableSeparator(lines[index + 1]))
                {
                    FlushNarrative();
                    var table = new List<string> { line, lines[index + 1] };
                    index += 2;
                    while (index < lines.Length && IsTableRow(lines[index]))
                    {
                        table.Add(lines[index]);
                        index++;
                    }
                    blocks.Add(new ContentBlock(true, table));
                    continue;
                }

                var inlineTable = new List<string>();
                while (index < lines.Length
                       && IsTableRow(lines[index])
                       && !IsTableSeparator(lines[index]))
                {
                    inlineTable.Add(lines[index]);
                    index++;
                }
                if (inlineTable.Count >= 2)
                {
                    FlushNarrative();
                    blocks.Add(new ContentBlock(true, inlineTable));
                    continue;
                }
                narrative.AddRange(inlineTable);
                continue;
            }

            narrative.Add(line);
            index++;
        }
        FlushNarrative();
        return blocks;
    }

    private static IEnumerable<IReadOnlyList<string>> BuildNarrativePages(
        IReadOnlyList<string> lines)
    {
        var fragments = new List<string>();
        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            var cleaned = CleanMarkdown(paragraph.ToString());
            if (cleaned.Length > 0)
                fragments.AddRange(SplitReadable(cleaned, 220));
            paragraph.Clear();
        }

        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                FlushParagraph();
                continue;
            }

            var isBullet = Regex.IsMatch(raw, @"^\s*(?:[-*+]|\d+[.)、])\s+");
            if (isBullet)
            {
                FlushParagraph();
                var bullet = CleanMarkdown(raw);
                if (bullet.Length > 0)
                    fragments.AddRange(SplitReadable(bullet, 220));
                continue;
            }

            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(raw.Trim());
        }
        FlushParagraph();

        if (fragments.Count == 0) yield break;
        var page = new List<string>();
        var characters = 0;
        foreach (var fragment in fragments)
        {
            if (page.Count > 0
                && (page.Count >= 4 || characters + fragment.Length > 650))
            {
                yield return page.ToArray();
                page.Clear();
                characters = 0;
            }
            page.Add(fragment);
            characters += fragment.Length;
        }
        if (page.Count > 0) yield return page.ToArray();
    }

    private static IEnumerable<string> SplitReadable(string text, int limit)
    {
        var remaining = text.Trim();
        while (remaining.Length > limit)
        {
            var cut = FindReadableCut(remaining, limit);
            yield return remaining[..cut].Trim();
            remaining = remaining[cut..].Trim();
        }
        if (remaining.Length > 0) yield return remaining;
    }

    private static int FindReadableCut(string text, int limit)
    {
        var lowerBound = Math.Max(1, limit / 2);
        for (var index = Math.Min(limit, text.Length - 1); index >= lowerBound; index--)
        {
            if ("。！？；;".Contains(text[index - 1], StringComparison.Ordinal))
                return index;
        }

        var cut = Math.Min(limit, text.Length);
        while (cut < text.Length
               && cut > 0
               && IsNumericTokenCharacter(text[cut - 1])
               && IsNumericTokenCharacter(text[cut]))
            cut++;
        return Math.Min(cut, text.Length);
    }

    private static string RenderNarrativeBody(IReadOnlyList<string> fragments)
    {
        var oneColumn = fragments.Count <= 2;
        var fontSize = fragments.Sum(item => item.Length) > 500 ? "1.18cqw" : "1.34cqw";
        var rows = oneColumn
            ? $"repeat({Math.Max(1, fragments.Count)},minmax(0,1fr))"
            : "repeat(2,minmax(0,1fr))";
        var builder = new StringBuilder();
        builder.Append(
            $"<div style=\"height:100%;display:grid;grid-template-columns:{(oneColumn ? "1fr" : "1fr 1fr")};" +
            $"grid-template-rows:{rows};gap:1.15cqw;align-content:stretch;padding:.35cqw 0 .55cqw;\">");
        foreach (var fragment in fragments)
        {
            var hasRisk = Regex.IsMatch(fragment, @"(?:下降|亏损|异常|超支|风险|不利|减少|下滑)");
            var border = hasRisk ? Warm : Accent;
            var background = hasRisk ? WarmSoft : AccentSoft;
            builder.Append(
                $"<article style=\"min-width:0;min-height:0;display:flex;align-items:center;" +
                $"padding:1.3cqw 1.5cqw;border-left:.36cqw solid {border};" +
                $"border-radius:.7cqw;background:{background};color:{Ink};font-size:{fontSize};" +
                "line-height:1.62;overflow-wrap:anywhere;\">");
            builder.Append(WebUtility.HtmlEncode(fragment));
            builder.Append("</article>");
        }
        builder.Append("</div>");
        return builder.ToString();
    }

    private static TableData ParseTable(IReadOnlyList<string> lines)
    {
        var parsed = lines
            .Where(line => !IsTableSeparator(line))
            .Select(SplitTableCells)
            .Where(cells => cells.Count > 0)
            .ToArray();
        if (parsed.Length == 0)
            return new TableData(new[] { "数据" }, Array.Empty<IReadOnlyList<string>>());

        var columnCount = parsed.Max(row => row.Count);
        var header = PadCells(parsed[0], columnCount);
        var rows = parsed
            .Skip(1)
            .Select(row => (IReadOnlyList<string>)PadCells(row, columnCount))
            .ToArray();
        return new TableData(header, rows);
    }

    private static string RenderTableBody(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var font = headers.Count <= 4
            ? "1.12cqw"
            : headers.Count <= 7
                ? ".93cqw"
                : ".76cqw";
        var builder = new StringBuilder();
        builder.Append(
            $"<div style=\"height:100%;display:flex;align-items:flex-start;\"><table style=\"width:100%;" +
            $"border-collapse:collapse;table-layout:fixed;font-size:{font};line-height:1.3;color:{Ink};\">");
        builder.Append("<thead><tr>");
        foreach (var header in headers)
        {
            builder.Append(
                $"<th style=\"padding:.72cqw .62cqw;background:{AccentDark};color:#fff;" +
                $"border:1px solid {AccentDark};font-weight:700;overflow-wrap:anywhere;\">");
            builder.Append(WebUtility.HtmlEncode(CleanMarkdown(header)));
            builder.Append("</th>");
        }
        builder.Append("</tr></thead><tbody>");
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var background = rowIndex % 2 == 0 ? "#FFFFFF" : AccentSoft;
            builder.Append("<tr>");
            foreach (var cell in rows[rowIndex])
            {
                builder.Append(
                    $"<td style=\"padding:.64cqw .62cqw;background:{background};border:1px solid {Line};" +
                    "vertical-align:middle;overflow-wrap:anywhere;\">");
                builder.Append(WebUtility.HtmlEncode(CleanMarkdown(cell)));
                builder.Append("</td>");
            }
            builder.Append("</tr>");
        }
        builder.Append("</tbody></table></div>");
        return builder.ToString();
    }

    private static string? TryRenderChart(TableData table)
    {
        if (table.Rows.Count is < 2 or > 8 || table.Headers.Count < 2) return null;
        var labels = table.Rows.Select(row => row[0]).ToArray();
        var periodHeader = table.Headers[0];
        var periodLabels = labels.Count(label =>
            Regex.IsMatch(label, @"(?:\d{1,2}\s*月|第?[一二三四1234]\s*季度|Q[1-4]|20\d{2})", RegexOptions.IgnoreCase));
        if (!Regex.IsMatch(periodHeader, @"(?:月|季度|期间|周期|日期|年度|年份)")
            && periodLabels < Math.Ceiling(labels.Length * 0.6))
            return null;

        var selectedColumn = -1;
        var selectedValues = Array.Empty<double>();
        for (var column = table.Headers.Count - 1; column >= 1; column--)
        {
            var values = table.Rows
                .Select(row => TryParseChartValue(row[column], out var value) ? value : double.NaN)
                .ToArray();
            if (values.Count(double.IsFinite) < Math.Ceiling(values.Length * 0.8)) continue;
            selectedColumn = column;
            selectedValues = values;
            break;
        }
        if (selectedColumn < 0) return null;

        var maximum = selectedValues.Where(double.IsFinite).Select(Math.Abs).DefaultIfEmpty(0).Max();
        if (maximum <= 0) return null;

        var builder = new StringBuilder();
        builder.Append(
            $"<div style=\"height:100%;display:flex;flex-direction:column;\"><div style=\"color:{Muted};" +
            "font-size:1.02cqw;margin-bottom:.8cqw;\">指标：");
        builder.Append(WebUtility.HtmlEncode(CleanMarkdown(table.Headers[selectedColumn])));
        builder.Append(
            "</div><div data-chart-region style=\"flex:1;min-height:0;display:flex;align-items:flex-end;" +
            $"gap:1.2cqw;padding:.8cqw 1cqw 0;border-bottom:1px solid {Line};\">");
        for (var index = 0; index < table.Rows.Count; index++)
        {
            var rawValue = CleanMarkdown(table.Rows[index][selectedColumn]);
            var rawLabel = CleanMarkdown(table.Rows[index][0]);
            var value = selectedValues[index];
            var height = double.IsFinite(value)
                ? Math.Max(0.45, Math.Abs(value) / maximum * 14.5)
                : 0.45;
            var color = value < 0 ? Warm : Accent;
            builder.Append("<div style=\"flex:1;min-width:0;display:flex;flex-direction:column;justify-content:flex-end;align-items:center;\">");
            builder.Append(
                $"<div style=\"font-size:.92cqw;font-weight:700;color:{color};white-space:nowrap;\">{WebUtility.HtmlEncode(rawValue)}</div>");
            builder.Append(
                $"<div data-chart-bar style=\"width:58%;height:{height.ToString("0.##", CultureInfo.InvariantCulture)}cqw;" +
                $"min-height:.35cqw;background:{color};border-radius:.28cqw .28cqw 0 0;\"></div>");
            builder.Append(
                $"<div style=\"height:2.4cqw;padding-top:.55cqw;font-size:.88cqw;color:{Muted};" +
                $"text-align:center;white-space:nowrap;\">{WebUtility.HtmlEncode(rawLabel)}</div></div>");
        }
        builder.Append("</div></div>");
        return builder.ToString();
    }

    private static string RenderCoverBody(IReadOnlyList<DesignSourceUnit> units)
    {
        var headings = units
            .Select(unit => CleanMarkdown(unit.Heading))
            .Where(value => value.Length > 0)
            .Take(4)
            .ToArray();
        if (headings.Length == 0) headings = new[] { "经营分析", "趋势归因", "风险建议" };
        var builder = new StringBuilder(
            $"<div style=\"display:flex;flex-wrap:wrap;gap:.8cqw;margin-top:2.2cqw;\">");
        foreach (var heading in headings)
        {
            builder.Append(
                $"<span style=\"padding:.6cqw 1cqw;border-radius:2cqw;background:{AccentSoft};" +
                $"color:{AccentDark};font-size:1cqw;font-weight:700;\">{WebUtility.HtmlEncode(heading)}</span>");
        }
        builder.Append("</div>");
        return builder.ToString();
    }

    private static string RenderClosingBody(string title) =>
        $"<div style=\"max-width:70%;font-size:1.45cqw;line-height:1.7;color:#D8E9E4;\">" +
        $"{WebUtility.HtmlEncode(title)}<br>全部来源数据、表格行与关键数字已按固定模板完成分页，可继续保存并导出可编辑 PPT。</div>";

    private static string RenderSlide(
        SlideSpec slide,
        int pageNumber,
        int totalPages,
        bool fallbackMode)
    {
        var rendererAttribute = fallbackMode
            ? $" data-renderer=\"{Version}-fallback\""
            : "";
        if (slide.Kind == "cover")
        {
            var titleSize = slide.Title.Length > 70 ? "2.8cqw" : slide.Title.Length > 40 ? "3.35cqw" : "4cqw";
            return
                $"<section class=\"slide cover\" data-source-ids=\"{WebUtility.HtmlEncode(slide.SourceIds)}\"{rendererAttribute} " +
                $"style=\"position:absolute;inset:0;box-sizing:border-box;display:flex;flex-direction:column;" +
                $"justify-content:center;padding:5cqw 7cqw;overflow:hidden;background:{Surface};color:{Ink};" +
                "font-family:'Microsoft YaHei','微软雅黑',sans-serif;\">" +
                $"<div style=\"position:absolute;left:0;top:0;width:100%;height:1.2cqw;background:{AccentDark};\"></div>" +
                $"<div style=\"position:absolute;right:-7cqw;bottom:-11cqw;width:30cqw;height:30cqw;border-radius:50%;" +
                $"background:{AccentSoft};\"></div>" +
                $"<div style=\"position:relative;z-index:1;color:{Accent};font-size:1.05cqw;font-weight:800;letter-spacing:.18em;\">" +
                $"{WebUtility.HtmlEncode(slide.Kicker)}</div>" +
                $"<h1 style=\"position:relative;z-index:1;max-width:82%;margin:1.4cqw 0 0;font-size:{titleSize};" +
                $"line-height:1.22;letter-spacing:-.04em;color:{Ink};overflow-wrap:anywhere;\">{WebUtility.HtmlEncode(slide.Title)}</h1>" +
                $"<div style=\"position:relative;z-index:1;width:9cqw;height:.55cqw;margin-top:1.6cqw;background:{Warm};\"></div>" +
                $"<div style=\"position:relative;z-index:1;\">{slide.BodyHtml}</div>" +
                $"<div style=\"position:absolute;left:7cqw;bottom:3.5cqw;color:{Muted};font-size:.9cqw;\">" +
                "SAP FICO · 管理经营分析</div></section>";
        }

        if (slide.Kind == "closing")
        {
            return
                $"<section class=\"slide closing\" data-source-ids=\"{WebUtility.HtmlEncode(slide.SourceIds)}\"{rendererAttribute} " +
                $"style=\"position:absolute;inset:0;box-sizing:border-box;display:flex;flex-direction:column;" +
                $"justify-content:center;padding:5cqw 7cqw;overflow:hidden;background:{AccentDark};color:#fff;" +
                "font-family:'Microsoft YaHei','微软雅黑',sans-serif;\">" +
                $"<div style=\"color:#B9D8D0;font-size:1.05cqw;font-weight:800;letter-spacing:.18em;\">" +
                $"{WebUtility.HtmlEncode(slide.Kicker)}</div>" +
                $"<h2 style=\"margin:1.4cqw 0 1.2cqw;font-size:4cqw;line-height:1.2;color:#fff;\">" +
                $"{WebUtility.HtmlEncode(slide.Title)}</h2>" +
                $"<div style=\"width:9cqw;height:.55cqw;margin-bottom:1.7cqw;background:{Warm};\"></div>" +
                $"<div style=\"color:#D8E9E4;\">{slide.BodyHtml}</div>" +
                (fallbackMode
                    ? ""
                    : $"<div style=\"position:absolute;right:6cqw;bottom:3.5cqw;color:#B9D8D0;font-size:.9cqw;\">" +
                      $"{pageNumber:00} / {totalPages:00}</div>") +
                "</section>";
        }

        return
            $"<section class=\"slide\" data-source-ids=\"{WebUtility.HtmlEncode(slide.SourceIds)}\"{rendererAttribute} " +
            $"style=\"position:absolute;inset:0;box-sizing:border-box;display:flex;flex-direction:column;" +
            $"justify-content:flex-start;padding:3.2cqw 5.2cqw 2.8cqw;overflow:hidden;background:{Surface};color:{Ink};" +
            "font-family:'Microsoft YaHei','微软雅黑',sans-serif;\">" +
            $"<div style=\"position:absolute;left:0;top:0;width:100%;height:.75cqw;background:{AccentDark};\"></div>" +
            "<header data-slide-region=\"header\" style=\"flex:0 0 auto;position:relative;z-index:2;padding-bottom:1.2cqw;\">" +
            $"<div style=\"color:{Accent};font-size:.82cqw;font-weight:800;letter-spacing:.16em;\">" +
            $"{WebUtility.HtmlEncode(slide.Kicker)}</div>" +
            $"<h2 style=\"margin:.55cqw 0 .7cqw;font-size:2.35cqw;line-height:1.18;color:{Ink};" +
            $"letter-spacing:-.03em;overflow-wrap:anywhere;\">{WebUtility.HtmlEncode(slide.Title)}</h2>" +
            $"<div style=\"height:1px;background:{Line};\"></div></header>" +
            "<main data-slide-region=\"body\" style=\"flex:1 1 auto;min-height:0;overflow:hidden;padding-top:.3cqw;\">" +
            $"{slide.BodyHtml}</main>" +
            $"<footer style=\"flex:0 0 auto;display:flex;justify-content:space-between;align-items:center;" +
            $"padding-top:.7cqw;color:{Muted};font-size:.72cqw;border-top:1px solid {Line};\">" +
            "<span>SAP FICO · 经营分析 · 数据口径完整</span>" +
            (fallbackMode ? "<span></span>" : $"<span>{pageNumber:00} / {totalPages:00}</span>") +
            "</footer></section>";
    }

    private static IReadOnlyList<string> SplitTableCells(string line)
    {
        var value = line.Trim();
        if (value.StartsWith('|')) value = value[1..];
        if (value.EndsWith('|')) value = value[..^1];
        return value.Split('|').Select(cell => cell.Trim()).ToArray();
    }

    private static IReadOnlyList<string> PadCells(
        IReadOnlyList<string> cells,
        int columnCount)
    {
        var padded = cells.ToList();
        while (padded.Count < columnCount) padded.Add("");
        return padded;
    }

    private static bool IsTableRow(string line) =>
        !string.IsNullOrWhiteSpace(line) && line.Count(character => character == '|') >= 1;

    private static bool IsTableSeparator(string line)
    {
        if (!IsTableRow(line)) return false;
        var cells = SplitTableCells(line);
        return cells.Count >= 2
            && cells.All(cell => Regex.IsMatch(cell, @"^:?-{3,}:?$"));
    }

    private static bool IsMarkdownHeading(string line) =>
        Regex.IsMatch(line, @"^\s*#{1,6}\s+");

    private static bool IsMarkdownDivider(string line) =>
        Regex.IsMatch(line, @"^\s*(?:-{3,}|\*{3,}|_{3,})\s*$");

    private static string CleanMarkdown(string value)
    {
        var cleaned = value.Trim();
        cleaned = Regex.Replace(cleaned, @"^\s*#{1,6}\s+", "");
        cleaned = Regex.Replace(cleaned, @"^\s*>\s?", "");
        cleaned = Regex.Replace(cleaned, @"^\s*[-*+]\s+", "");
        cleaned = Regex.Replace(cleaned, @"!\[([^\]]*)\]\([^)]+\)", "$1");
        cleaned = Regex.Replace(cleaned, @"\[([^\]]+)\]\([^)]+\)", "$1");
        cleaned = cleaned
            .Replace("**", "", StringComparison.Ordinal)
            .Replace("__", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal);
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    private static bool TryParseChartValue(string source, out double value)
    {
        var match = Regex.Match(
            source.Replace("−", "-", StringComparison.Ordinal).Replace("–", "-", StringComparison.Ordinal),
            @"[-+]?\d[\d,]*(?:\.\d+)?");
        return double.TryParse(
            match.Value.Replace(",", "", StringComparison.Ordinal),
            NumberStyles.Number | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static bool IsNumericTokenCharacter(char value) =>
        char.IsDigit(value) || value is '.' or ',' or '%' or '+' or '-' or '−' or '–';

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

    private static string NormalizeNewlines(string value) =>
        (value ?? "")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
}
