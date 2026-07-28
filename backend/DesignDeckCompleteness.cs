using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record DesignSourceUnit(string Id, string Heading, string Body);

internal sealed record DesignBatch(
    int Index,
    IReadOnlyList<DesignSourceUnit> Units,
    int SourceCharacters);

internal sealed record DesignValidation(
    bool IsValid,
    int SectionCount,
    IReadOnlyList<string> MissingUnitIds,
    IReadOnlyList<string> MissingNumbers,
    IReadOnlyList<string> UnexpectedNumbers,
    string FinishReason,
    string Message);

internal static class DesignDeckCompleteness
{
    private static readonly Regex HeadingRegex = new(
        @"(?m)^(#{2,4})[ \t]+(.+?)[ \t]*$",
        RegexOptions.Compiled);

    private static readonly Regex SectionRegex = new(
        @"<section\b[\s\S]*?</section>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionOpenRegex = new(
        @"<section\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SectionCloseRegex = new(
        @"</section>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NumberRegex = new(
        @"(?<![A-Za-z0-9])[-−–]?\d[\d,]*(?:\.\d+)?\s*%?",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private const string EconomyCoreStart = "<!-- ECONOMY_CORE_START -->";
    private const string EconomyCoreEnd = "<!-- ECONOMY_CORE_END -->";
    private const string LegacyFixedFallbackMarker =
        "固定 SAP 模板 · 极省模式 · 数据完整呈现";

    public static IReadOnlyList<DesignSourceUnit> BuildUnits(string? analysis, int maxUnitCharacters = 520)
    {
        var source = NormalizeNewlines(analysis ?? "").Trim();
        if (source.Length == 0)
            return new[] { new DesignSourceUnit("U01", "分析结论", "未提供分析正文。") };

        var logicalSegments = new List<(string heading, string body)>();
        var headings = HeadingRegex.Matches(source);
        if (headings.Count > 0)
        {
            var preamble = source[..headings[0].Index].Trim();
            if (preamble.Length > 0)
                logicalSegments.Add(("分析背景", preamble));

            for (var i = 0; i < headings.Count; i++)
            {
                var start = headings[i].Index;
                var end = i + 1 < headings.Count ? headings[i + 1].Index : source.Length;
                var heading = headings[i].Groups[2].Value.Trim();
                logicalSegments.Add((heading, source[start..end].Trim()));
            }
        }
        else
        {
            logicalSegments.Add(("分析结论", source));
        }

        var pieces = new List<(string heading, string body)>();
        foreach (var segment in logicalSegments)
            pieces.AddRange(SplitSegment(segment.heading, segment.body, maxUnitCharacters));

        var units = new List<DesignSourceUnit>();
        for (var i = 0; i < pieces.Count; i++)
            units.Add(new DesignSourceUnit($"U{i + 1:00}", pieces[i].heading, pieces[i].body));
        return units;
    }

    public static IReadOnlyList<DesignBatch> BuildBatches(
        IReadOnlyList<DesignSourceUnit> units,
        int targetSourceCharacters = 1200,
        int maxUnitsPerBatch = 4)
    {
        var batches = new List<DesignBatch>();
        var current = new List<DesignSourceUnit>();
        var currentCharacters = 0;

        foreach (var unit in units)
        {
            var wouldOverflow = current.Count > 0
                && (currentCharacters + unit.Body.Length > targetSourceCharacters
                    || current.Count >= maxUnitsPerBatch);
            if (wouldOverflow)
            {
                batches.Add(new DesignBatch(batches.Count + 1, current.ToArray(), currentCharacters));
                current = new List<DesignSourceUnit>();
                currentCharacters = 0;
            }
            current.Add(unit);
            currentCharacters += unit.Body.Length;
        }

        if (current.Count > 0)
            batches.Add(new DesignBatch(batches.Count + 1, current.ToArray(), currentCharacters));
        return batches;
    }

    public static string BuildBatchPrompt(
        string? question,
        IReadOnlyList<DesignSourceUnit> allUnits,
        DesignBatch batch,
        int batchCount,
        string? retryFeedback = null,
        bool economyMode = false)
    {
        var outline = string.Join(
            "\n",
            allUnits.Select(unit => $"- [{unit.Id}] {unit.Heading}"));
        var source = string.Join(
            "\n\n",
            batch.Units.Select(unit => $"[{unit.Id}] {unit.Heading}\n{unit.Body}"));
        var requiredIds = string.Join(",", batch.Units.Select(unit => unit.Id));
        var first = batch.Index == 1;
        var last = batch.Index == batchCount;

        var prompt = new StringBuilder();
        prompt.AppendLine(economyMode
            ? "【任务模式】完整研报分批设计（节省 Token / 断点续传）"
            : "【任务模式】完整研报分批设计");
        prompt.AppendLine($"【当前批次】{batch.Index}/{batchCount}");
        prompt.AppendLine($"【本批必须覆盖的来源编号】{requiredIds}");
        prompt.AppendLine($"【是否首批】{(first ? "是：只在本批生成封面" : "否：不得重复封面")}");
        prompt.AppendLine($"【是否末批】{(last ? "是：本批内容完成后生成行动/结论收束页" : "否：不得提前生成结尾页")}");
        prompt.AppendLine();
        prompt.AppendLine("【完整性硬约束】");
        prompt.AppendLine("1. 只设计本批来源，不遗漏其中任何事实、表格行、归因、建议和重要数字。内容放不下一页就拆成多页，禁止删减。");
        prompt.AppendLine("2. 每个输出 section 必须添加 data-source-ids=\"Uxx,Uyy\"；本批全部来源编号必须至少在一个 section 的该属性中出现。");
        prompt.AppendLine("3. 表格正文超过 7 行必须拆成连续页；禁止用一个超长表格消耗整批输出额度。");
        prompt.AppendLine("4. 只输出一个或多个完整的 <section class=\"slide\" ...>...</section>，禁止 Markdown 代码围栏、解释文字和半截标签。");
        prompt.AppendLine("5. 页码按整套报告连续语义组织；不要在页面里声称这是独立报告或重复报告总标题。");
        prompt.AppendLine("6. HTML 保持紧凑：能由父元素继承的字体和颜色不要在每个单元格重复；只写实现版式所需的元素和内联样式，禁止用冗长代码消耗输出额度。");
        prompt.AppendLine("7. A 原文里的数字必须原样保留。只有同一张原始表内可复核的合计、均值、差额或占比可以新增，且必须标注“测算/合计”并保持足够精度；禁止引入外部假设或不可复核的新数字。");
        if (!string.IsNullOrWhiteSpace(retryFeedback))
        {
            prompt.AppendLine();
            prompt.AppendLine("【上次生成未通过系统校验，必须完整重做本批】");
            prompt.AppendLine(retryFeedback.Trim());
        }
        prompt.AppendLine();
        if (!economyMode)
        {
            prompt.AppendLine("【整套报告来源纲要，仅用于保持结构连续】");
            prompt.AppendLine(outline);
            prompt.AppendLine();
        }
        else
        {
            prompt.AppendLine("【续传说明】此前通过的批次由系统直接拼接；不要复述、重画或补写其它批次，只输出本批来源对应页面。");
            prompt.AppendLine();
        }
        prompt.AppendLine("【原始分析问题】");
        prompt.AppendLine((question ?? "").Trim());
        prompt.AppendLine();
        prompt.AppendLine("【本批 A 的分析原文——必须完整覆盖】");
        prompt.AppendLine(source);
        return prompt.ToString();
    }

    public static string SelectSystemPrompt(string fullSkill, bool economyMode)
    {
        var start = fullSkill.IndexOf(EconomyCoreStart, StringComparison.Ordinal);
        var end = fullSkill.IndexOf(EconomyCoreEnd, StringComparison.Ordinal);
        if (start < 0 || end <= start)
            return fullSkill;

        var coreStart = start + EconomyCoreStart.Length;
        if (economyMode)
            return fullSkill[coreStart..end].Trim();

        return (fullSkill[..start] + fullSkill[(end + EconomyCoreEnd.Length)..]).Trim();
    }

    public static int CountCompleteSlides(string? html) =>
        SectionRegex.Matches(html ?? "").Count;

    public static int FindCompletedBatchCount(
        string? html,
        IReadOnlyList<DesignBatch> batches,
        IReadOnlyList<DesignSourceUnit> allUnits)
    {
        var completeHtml = ExtractCompleteSlides(html);
        if (completeHtml.Length == 0) return 0;

        var completed = 0;
        foreach (var batch in batches)
        {
            if (batch.Units.All(unit =>
                Regex.IsMatch(
                    completeHtml,
                    $@"\b{Regex.Escape(unit.Id)}\b",
                    RegexOptions.IgnoreCase)))
            {
                completed++;
                continue;
            }
            break;
        }
        if (completed == 0) return 0;

        var completedUnits = batches
            .Take(completed)
            .SelectMany(batch => batch.Units)
            .ToArray();
        var validation = ValidateBatch(completeHtml, completedUnits, "stop", allUnits);
        return validation.IsValid ? completed : 0;
    }

    public static string ExtractCompleteSlides(string? raw)
    {
        var cleaned = Regex.Replace(raw ?? "", @"```(?:html)?|```", "", RegexOptions.IgnoreCase);
        var sections = SectionRegex.Matches(cleaned);
        return string.Join("\n", sections.Select(match => match.Value.Trim()));
    }

    public static IReadOnlyList<int> FindOutdatedFixedFallbackBatchIndexes(
        string? html,
        IReadOnlyList<DesignBatch> batches,
        string currentRendererVersion)
    {
        var fallbackSections = SectionRegex
            .Matches(html ?? "")
            .Select(match => match.Value)
            .Where(section =>
                IsFixedFallbackSection(section)
                && !section.Contains(
                    $"data-renderer=\"{currentRendererVersion}-fallback\"",
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (fallbackSections.Length == 0) return Array.Empty<int>();

        return batches
            .Where(batch => fallbackSections.Any(section =>
                batch.Units.Any(unit => ContainsSourceId(section, unit.Id))))
            .Select(batch => batch.Index)
            .ToArray();
    }

    public static string KeepBatchesBefore(
        string? html,
        IReadOnlyList<DesignBatch> batches,
        int firstBatchIndexToRemove)
    {
        var removedUnitIds = batches
            .Where(batch => batch.Index >= firstBatchIndexToRemove)
            .SelectMany(batch => batch.Units)
            .Select(unit => unit.Id)
            .ToArray();
        if (removedUnitIds.Length == 0) return ExtractCompleteSlides(html);

        var sections = SectionRegex
            .Matches(html ?? "")
            .Select(match => match.Value.Trim())
            .Where(section => !removedUnitIds.Any(unitId =>
                ContainsSourceId(section, unitId)));
        return string.Join("\n", sections);
    }

    public static DesignValidation ValidateBatch(
        string html,
        IReadOnlyList<DesignSourceUnit> units,
        string? finishReason,
        IReadOnlyList<DesignSourceUnit>? allowedUnits = null)
    {
        var normalizedFinish = (finishReason ?? "unknown").Trim().ToLowerInvariant();
        var sections = SectionRegex.Matches(html);
        var openCount = SectionOpenRegex.Matches(html).Count;
        var closeCount = SectionCloseRegex.Matches(html).Count;
        var missingIds = units
            .Where(unit => !Regex.IsMatch(html, $@"\b{Regex.Escape(unit.Id)}\b", RegexOptions.IgnoreCase))
            .Select(unit => unit.Id)
            .ToArray();

        var visibleText = WebUtility.HtmlDecode(HtmlTagRegex.Replace(html, " "));
        var outputNumbers = ExtractImportantNumbers(visibleText).ToHashSet(StringComparer.Ordinal);
        var expectedNumbers = units
            .SelectMany(unit => ExtractImportantNumbers(unit.Body))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var missingNumbers = expectedNumbers
            .Where(number => !outputNumbers.Contains(number)
                && !IsCoveredByRoundedEquivalent(number, outputNumbers))
            .ToArray();
        var validationUnits = allowedUnits ?? units;
        var allowedNumbers = validationUnits
            .SelectMany(unit => ExtractImportantNumbers(unit.Body))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var derivedNumbers = ExtractDerivedNumbers(
                string.Join("\n", validationUnits.Select(unit => unit.Body)))
            .ToHashSet(StringComparer.Ordinal);
        allowedNumbers.UnionWith(derivedNumbers);
        var unexpectedNumbers = outputNumbers
            .Where(number => !allowedNumbers.Contains(number)
                && !IsCoveredByRoundedEquivalent(number, allowedNumbers)
                && !IsPermittedPercentApproximation(number, derivedNumbers))
            .ToArray();

        var truncated = normalizedFinish.Contains("length", StringComparison.Ordinal)
            || normalizedFinish.Contains("max_token", StringComparison.Ordinal);
        var structural = sections.Count > 0 && openCount == closeCount && sections.Count == openCount;
        var valid = structural
            && !truncated
            && missingIds.Length == 0
            && missingNumbers.Length == 0;

        var problems = new List<string>();
        if (!structural) problems.Add("HTML 页结构不完整");
        if (truncated) problems.Add($"模型输出达到长度限制（{normalizedFinish}）");
        if (missingIds.Length > 0) problems.Add("缺少来源编号：" + string.Join(",", missingIds));
        if (missingNumbers.Length > 0) problems.Add("缺少重要数字：" + string.Join(",", missingNumbers.Take(20)));
        if (unexpectedNumbers.Length > 0)
            problems.Add("需人工复核的派生数字：" + string.Join(",", unexpectedNumbers.Take(20)));

        return new DesignValidation(
            valid,
            sections.Count,
            missingIds,
            missingNumbers,
            unexpectedNumbers,
            normalizedFinish,
            problems.Count == 0 ? "ok" : string.Join("；", problems));
    }

    private static bool IsFixedFallbackSection(string section) =>
        section.Contains(LegacyFixedFallbackMarker, StringComparison.Ordinal)
        || (section.Contains(
                "height:.75cqw;background:#0A3F38;",
                StringComparison.OrdinalIgnoreCase)
            && section.Contains(
                "border-top:1px solid #DCD8CC;",
                StringComparison.OrdinalIgnoreCase))
        || Regex.IsMatch(
            section,
            @"\bdata-renderer\s*=\s*[""'][^""']*sap-fixed[^""']*fallback[^""']*[""']",
            RegexOptions.IgnoreCase);

    private static bool ContainsSourceId(string section, string unitId) =>
        Regex.IsMatch(
            section,
            $@"\b{Regex.Escape(unitId)}\b",
            RegexOptions.IgnoreCase);

    public static DesignValidation ValidateRefinement(string html, string? finishReason)
    {
        var normalizedFinish = (finishReason ?? "unknown").Trim().ToLowerInvariant();
        var sections = SectionRegex.Matches(html);
        var openCount = SectionOpenRegex.Matches(html).Count;
        var closeCount = SectionCloseRegex.Matches(html).Count;
        var truncated = normalizedFinish.Contains("length", StringComparison.Ordinal)
            || normalizedFinish.Contains("max_token", StringComparison.Ordinal);
        var structural = sections.Count > 0 && openCount == closeCount && sections.Count == openCount;
        var valid = structural && !truncated;
        var message = !structural
            ? "HTML 页结构不完整"
            : truncated
                ? $"模型输出达到长度限制（{normalizedFinish}）"
                : "ok";
        return new DesignValidation(
            valid,
            sections.Count,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            normalizedFinish,
            message);
    }

    private static IEnumerable<(string heading, string body)> SplitSegment(
        string heading,
        string body,
        int maxCharacters)
    {
        if (body.Length <= maxCharacters)
        {
            yield return (heading, body);
            yield break;
        }

        var paragraphs = Regex.Split(body, @"\n{2,}")
            .Select(paragraph => paragraph.Trim())
            .Where(paragraph => paragraph.Length > 0)
            .ToArray();
        var buffer = new StringBuilder();
        var part = 1;

        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Length > maxCharacters)
            {
                if (buffer.Length > 0)
                {
                    yield return ($"{heading}（续{part++}）", buffer.ToString().Trim());
                    buffer.Clear();
                }
                foreach (var chunk in SplitLongParagraph(paragraph, maxCharacters))
                    yield return ($"{heading}（续{part++}）", chunk);
                continue;
            }

            if (buffer.Length > 0 && buffer.Length + 2 + paragraph.Length > maxCharacters)
            {
                yield return ($"{heading}（续{part++}）", buffer.ToString().Trim());
                buffer.Clear();
            }
            if (buffer.Length > 0) buffer.AppendLine().AppendLine();
            buffer.Append(paragraph);
        }

        if (buffer.Length > 0)
            yield return ($"{heading}（续{part}）", buffer.ToString().Trim());
    }

    private static IEnumerable<string> SplitLongParagraph(string paragraph, int maxCharacters)
    {
        var lines = paragraph.Split('\n');
        var buffer = new StringBuilder();
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (line.Length > maxCharacters)
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString().Trim();
                    buffer.Clear();
                }
                for (var offset = 0; offset < line.Length; offset += maxCharacters)
                    yield return line.Substring(offset, Math.Min(maxCharacters, line.Length - offset));
                continue;
            }
            if (buffer.Length > 0 && buffer.Length + 1 + line.Length > maxCharacters)
            {
                yield return buffer.ToString().Trim();
                buffer.Clear();
            }
            if (buffer.Length > 0) buffer.AppendLine();
            buffer.Append(line);
        }
        if (buffer.Length > 0)
            yield return buffer.ToString().Trim();
    }

    private static IEnumerable<string> ExtractImportantNumbers(string text)
    {
        foreach (Match match in NumberRegex.Matches(text))
        {
            var normalized = NormalizeBusinessNumber(match.Value);
            if (normalized.Length == 0) continue;
            var numericPart = normalized.TrimEnd('%');
            if (!decimal.TryParse(numericPart, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                continue;
            var suffixStart = match.Index + match.Length;
            var suffixLength = Math.Min(6, Math.Max(0, text.Length - suffixStart));
            var suffix = suffixLength == 0 ? "" : text.Substring(suffixStart, suffixLength);
            var hasBusinessSuffix = Regex.IsMatch(suffix, @"^\s*(?:万|元|倍|天|小时|h)", RegexOptions.IgnoreCase);
            var hasRangeSuffix = Regex.IsMatch(suffix, @"^\s*~");
            var important = normalized.EndsWith('%')
                || match.Value.Contains('.', StringComparison.Ordinal)
                || Math.Abs(value) >= 100
                || hasBusinessSuffix
                || hasRangeSuffix;
            if (important) yield return normalized;
        }
    }

    private static IEnumerable<string> ExtractDerivedNumbers(string source)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);
        var table = new List<string[]>();

        void FlushTable()
        {
            if (table.Count == 0) return;
            var rows = table
                .Where(cells => !cells.All(cell =>
                    Regex.IsMatch(cell.Trim(), @"^:?-{3,}:?$")))
                .ToArray();
            if (rows.Length < 2)
            {
                table.Clear();
                return;
            }

            var aggregates = new List<(decimal Value, bool Percent)>();
            var columnCount = rows.Max(row => row.Length);
            for (var column = 0; column < columnCount; column++)
            {
                var values = new List<(decimal Value, bool Percent)>();
                foreach (var row in rows)
                {
                    if (column >= row.Length) continue;
                    var candidate = ExtractImportantNumbers(row[column]).FirstOrDefault();
                    if (candidate == null || !TryParseBusinessNumber(candidate, out var parsed))
                        continue;
                    values.Add(parsed);
                }
                if (values.Count < 2 || values.Any(value => value.Percent != values[0].Percent))
                    continue;

                var sum = values.Sum(value => value.Value);
                var average = sum / values.Count;
                AddRoundedVariants(results, sum, values[0].Percent);
                AddRoundedVariants(results, average, values[0].Percent);
                aggregates.Add((sum, values[0].Percent));
            }

            for (var left = 0; left < aggregates.Count; left++)
            {
                for (var right = left + 1; right < aggregates.Count; right++)
                {
                    var a = aggregates[left];
                    var b = aggregates[right];
                    if (a.Percent != b.Percent) continue;
                    AddRoundedVariants(results, a.Value - b.Value, a.Percent);
                    AddRoundedVariants(results, b.Value - a.Value, a.Percent);
                    if (!a.Percent && b.Value != 0)
                    {
                        AddRoundedVariants(results, a.Value / b.Value * 100m, true);
                        AddRoundedVariants(results, (a.Value - b.Value) / b.Value * 100m, true);
                    }
                    if (!a.Percent && a.Value != 0)
                    {
                        AddRoundedVariants(results, b.Value / a.Value * 100m, true);
                        AddRoundedVariants(results, (b.Value - a.Value) / a.Value * 100m, true);
                    }
                }
            }
            table.Clear();
        }

        foreach (var rawLine in NormalizeNewlines(source).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('|') && line.EndsWith('|'))
            {
                table.Add(line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray());
            }
            else
            {
                FlushTable();
            }
        }
        FlushTable();
        return results;
    }

    private static bool IsPermittedPercentApproximation(
        string candidate,
        IReadOnlySet<string> derivedNumbers)
    {
        if (!TryParseBusinessNumber(candidate, out var parsed) || !parsed.Percent)
            return false;
        foreach (var allowed in derivedNumbers)
        {
            if (!TryParseBusinessNumber(allowed, out var reference) || !reference.Percent)
                continue;
            var tolerance = Math.Min(5m, Math.Max(1m, Math.Abs(reference.Value) * 0.08m));
            if (Math.Abs(parsed.Value - reference.Value) <= tolerance)
                return true;
        }
        return false;
    }

    private static bool IsCoveredByRoundedEquivalent(
        string target,
        IReadOnlySet<string> candidates)
    {
        if (target.Contains('.', StringComparison.Ordinal)
            || !TryParseBusinessNumber(target, out var parsedTarget))
            return false;
        foreach (var candidate in candidates)
        {
            if (!TryParseBusinessNumber(candidate, out var parsedCandidate)
                || parsedCandidate.Percent != parsedTarget.Percent)
                continue;
            if (Math.Round(parsedCandidate.Value, 0, MidpointRounding.AwayFromZero)
                == parsedTarget.Value)
                return true;
        }
        return false;
    }

    private static void AddRoundedVariants(
        ISet<string> target,
        decimal value,
        bool percent)
    {
        foreach (var digits in new[] { 0, 1, 2 })
        {
            var rounded = Math.Round(value, digits, MidpointRounding.AwayFromZero);
            target.Add(
                rounded.ToString("0.############################", CultureInfo.InvariantCulture)
                + (percent ? "%" : ""));
        }
    }

    private static bool TryParseBusinessNumber(
        string normalized,
        out (decimal Value, bool Percent) parsed)
    {
        var percent = normalized.EndsWith('%');
        var numericPart = percent ? normalized[..^1] : normalized;
        if (decimal.TryParse(
            numericPart,
            NumberStyles.Number,
            CultureInfo.InvariantCulture,
            out var value))
        {
            parsed = (value, percent);
            return true;
        }
        parsed = default;
        return false;
    }

    private static string NormalizeBusinessNumber(string value)
    {
        var compact = value
            .Replace("−", "-", StringComparison.Ordinal)
            .Replace("–", "-", StringComparison.Ordinal)
            .Replace(",", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);
        var percent = compact.EndsWith('%');
        var numeric = percent ? compact[..^1] : compact;
        if (!decimal.TryParse(numeric, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return "";
        return parsed.ToString("0.############################", CultureInfo.InvariantCulture)
            + (percent ? "%" : "");
    }

    private static string NormalizeNewlines(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
}
