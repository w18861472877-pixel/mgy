using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

public static class ExpenseDetailEndpoints
{
    static readonly Regex MonthRegex = new(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

    public static void MapExpenseDetailEndpoints(
        this WebApplication app,
        string connectionString,
        string contentRootPath,
        Func<string?, string> normPeriod,
        Func<string?, string> normCompany,
        Func<string, string, string> wherePeriod,
        Func<string, string> companyAnd,
        Func<string, string> ymExpr)
    {
        var previews = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
        app.Lifetime.ApplicationStopped.Register(previews.Dispose);
        app.MapGet("/api/expense-detail/mappings", async (HttpContext ctx) =>
        {
            await using var db = new NpgsqlConnection(connectionString);
            var rows = (await db.QueryAsync<ExpenseMappingRule>(new CommandDefinition("""
                SELECT "来源类型" AS SourceType, "适用公司" AS ApplyCompany, "来源编码" AS SourceCode,
                       COALESCE("来源名称",'') AS SourceName, "匹配方式" AS MatchMode,
                       "目标公司" AS TargetCompany, "一级科目" AS Level1, "二级科目" AS Level2,
                       "金额方向" AS AmountDirection, "状态" AS Status, "备注" AS Remark
                FROM public.dim_expense_mapping
                ORDER BY "来源类型", "一级科目", "二级科目", "来源编码"
                """, cancellationToken: ctx.RequestAborted))).ToList();
            return Results.Ok(new { count = rows.Count, items = rows });
        });

        app.MapPost("/api/expense-detail/import", async (HttpContext ctx) =>
        {
            if (!ctx.User.IsInRole("admin") && !ctx.User.IsInRole("成本会计") && !ctx.User.IsInRole("财务总监"))
                return Results.Json(new { message = "无权导入费用发生明细" }, statusCode: 403);

            var ct = ctx.RequestAborted;
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "请上传易飞总账或存货单据文件。" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var periodRaw = form["period"].FirstOrDefault()?.Trim() ?? "";
            var company = form["company"].FirstOrDefault()?.Trim() ?? "机加生产部";
            var refreshMode = (form["refreshMode"].FirstOrDefault()?.Trim() ?? "subjects").ToLowerInvariant();
            if (refreshMode is not ("subjects" or "replace_month"))
                return Results.BadRequest(new { message = "刷新模式仅支持 subjects（按涉及科目刷新）或 replace_month（整月覆盖）。" });

            var confirmed = string.Equals(form["confirm"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            var allowCostFallback = string.Equals(form["allowCostFallback"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);

            var token = form["previewToken"].ToString();
            if (confirmed && (token.Length != 64 || !previews.TryGetValue(token, out _)))
                return Results.BadRequest(new { message = "预检已失效，请重新预检。" });

            string monthEnd;
            try { monthEnd = ExpenseDetailImport.NormalizeMonthEnd(periodRaw); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { message = ex.Message }); }
            var ym = monthEnd[..7];
            var monthEndDate = DateTime.ParseExact(monthEnd, "yyyy-MM-dd", CultureInfo.InvariantCulture);

            var uploadedFiles = form.Files.Where(f => f.Length > 0).ToList();
            if (uploadedFiles.Count == 0)
                return Results.BadRequest(new { message = "请至少选择一个非空的 XLS / XLSX / CSV 文件。" });
            if (uploadedFiles.Count > 20)
                return Results.BadRequest(new { message = "单次最多上传 20 个文件。" });

            var parsedFiles = new List<ParsedExpenseFileResult>();
            var combinedShaSource = new StringBuilder();
            var fileHashes = new HashSet<string>();
            foreach (var file in uploadedFiles)
            {
                if (file.Length > 50 * 1024 * 1024)
                    return Results.BadRequest(new { message = $"文件「{file.FileName}」超过 50 MB 限制。" });
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, ct);
                var bytes = ms.ToArray();
                var fileHash = Convert.ToHexString(SHA256.HashData(bytes));
                if (!fileHashes.Add(fileHash))
                    return Results.BadRequest(new { message = $"文件「{file.FileName}」内容重复，请勿重复上传。" });
                combinedShaSource.Append(file.FileName).Append(':').Append(fileHash).Append(';');
                try
                {
                    parsedFiles.AddRange(ExpenseDetailImport.ParseFile(bytes, Path.GetFileName(file.FileName), monthEnd));
                }
                catch (InvalidDataException ex)
                {
                    return Results.BadRequest(new { message = ex.Message });
                }
            }

            try
            {
                await using var db = new NpgsqlConnection(connectionString);
                await db.OpenAsync(ct);

                var validCompany = await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    @"SELECT COUNT(*)::int FROM public.dim_company WHERE btrim(""公司"")=@company",
                    new { company }, cancellationToken: ct));
                if (validCompany == 0)
                    return Results.BadRequest(new { message = $"事业部「{company}」不在公司维度表中。" });

                await using var tx = await db.BeginTransactionAsync(ct);
                await db.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(1612202601)", transaction: tx, cancellationToken: ct));

                // 与通用导入互斥，避免校验版本后到快照、替换之间又有其他写入。
                await db.ExecuteAsync(new CommandDefinition(
                    "LOCK TABLE public.fact_expense, public.fact_expense_detail IN SHARE ROW EXCLUSIVE MODE",
                    transaction: tx, cancellationToken: ct));
                var rules = (await db.QueryAsync<ExpenseMappingRule>(new CommandDefinition("""
                    SELECT "来源类型" AS SourceType, "适用公司" AS ApplyCompany, "来源编码" AS SourceCode,
                           COALESCE("来源名称",'') AS SourceName, "匹配方式" AS MatchMode,
                           "目标公司" AS TargetCompany, "一级科目" AS Level1, "二级科目" AS Level2,
                           "金额方向" AS AmountDirection, "状态" AS Status, "备注" AS Remark
                    FROM public.dim_expense_mapping
                    WHERE "状态"='启用'
                    """, transaction: tx, cancellationToken: ct))).ToList();

                var activeRawRows = parsedFiles.SelectMany(f => f.Rows).ToList();
                string TargetCompany(ExpenseMappingRule rule) =>
                    string.IsNullOrWhiteSpace(rule.TargetCompany) ? company : rule.TargetCompany.Trim();
                var tags = new HashSet<(string Company, string Tag)>();
                foreach (var raw in activeRawRows.Where(r => !r.IsManualSubLedgerLine && r.SubLedgerTag != null))
                {
                    var mapping = ExpenseDetailImport.MatchMapping(rules, raw.MappingSourceType, company, raw.SourceCode);
                    if (mapping != null) tags.Add((TargetCompany(mapping), raw.SubLedgerTag!));
                }

                var skippedDuplicates = new List<object>();
                var obsoleteManualIds = new List<long>();
                if (refreshMode == "subjects")
                {
                    var prior = (await db.QueryAsync<(long Id, string Company, string Source, string Code, string Summary)>(
                        new CommandDefinition("""
                            SELECT "明细ID", "公司", "数据来源", COALESCE("来源编码",''), COALESCE("摘要或原因",'')
                            FROM public.fact_expense_detail
                            WHERE "月份"=@monthEnd AND ("数据来源"<>'总账凭证' OR COALESCE("单据或凭证号",'')='')
                            """, new { monthEnd }, transaction: tx, cancellationToken: ct))).ToList();
                    // 先总账后子账：只清除本次新到子账所对应的无凭证手工汇总。
                    foreach (var old in prior.Where(x => x.Source == "总账凭证"))
                    {
                        var (_, tag) = ExpenseDetailImport.DetectManualSubLedgerRow(old.Code, "", old.Summary);
                        if (tag != null && tags.Contains((old.Company, tag))) obsoleteManualIds.Add(old.Id);
                    }
                    foreach (var old in prior.Where(x => x.Source != "总账凭证"))
                        tags.Add((old.Company, old.Source == "库存交易单" ? $"库存交易单:{old.Code}" : old.Source));
                }

                // 收集需要标准成本匹配的品号 & 需要 BOM 重复检查的辅材品号
                var stdPartNos = activeRawRows
                    .Where(r => r.NeedsStandardCost && !string.IsNullOrWhiteSpace(r.PartNo))
                    .Select(r => r.PartNo.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                var auxPartNos = activeRawRows
                    .Where(r => r.DataSource == "生产辅材验收" && !string.IsNullOrWhiteSpace(r.PartNo))
                    .Select(r => r.PartNo.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                var costContext = await LoadStandardCostLookupAsync(db, tx, stdPartNos, monthEndDate, ct);
                var bomAuxSet = await LoadBomPartSetAsync(db, tx, auxPartNos, ct);

                var unmappedByKey = new Dictionary<string, UnmappedCodeItem>(StringComparer.OrdinalIgnoreCase);
                var unmatchedCostItems = new List<object>();
                var bomAuxWarnings = new List<object>();
                var resolved = new List<ResolvedExpenseDetailRow>();
                var batchId = $"EXP-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
                var operatorName = ctx.User.Identity?.Name ?? "";

                foreach (var row in activeRawRows)
                {
                    var rule = ExpenseDetailImport.MatchMapping(rules, row.MappingSourceType, company, row.SourceCode);
                    if (rule == null)
                    {
                        var k = $"{row.MappingSourceType}|{row.SourceCode}";
                        if (!unmappedByKey.TryGetValue(k, out var item))
                        {
                            item = new UnmappedCodeItem(row.MappingSourceType, row.SourceCode, row.SourceName, row.SourceFile, 0, 0m);
                            unmappedByKey[k] = item;
                        }
                        unmappedByKey[k] = item with
                        {
                            RowCount = item.RowCount + 1,
                            SampleAmount = item.SampleAmount + (row.SourceAmount ?? 0m)
                        };
                        continue;
                    }

                    var targetCompany = TargetCompany(rule);
                    if (row.IsManualSubLedgerLine && row.SubLedgerTag != null && tags.Contains((targetCompany, row.SubLedgerTag)))
                    {
                        skippedDuplicates.Add(new { file = row.SourceFile, row = row.SourceRow, sourceCode = row.SourceCode,
                            summary = row.Summary, amount = row.SourceAmount ?? 0m, reason = $"已有对应明细：{row.SubLedgerTag}" });
                        continue;
                    }
                    string? invCategory = null;
                    string? stdCode = null;
                    decimal? stdUnitCost = null;
                    string costMethod;
                    decimal accountingAmount;
                    var sourceAmt = row.SourceAmount ?? 0m;

                    if (row.DataSource == "总账凭证")
                    {
                        var debit = row.DebitAmount ?? 0m;
                        var credit = row.CreditAmount ?? 0m;
                        accountingAmount = rule.AmountDirection switch
                        {
                            "贷减借" => credit - debit,
                            "收益正向" => credit != 0m ? credit - debit : debit,
                            _ => debit - credit
                        };
                        sourceAmt = accountingAmount;
                        costMethod = "总账发生额";
                    }
                    else if (row.DataSource == "生产辅材验收")
                    {
                        accountingAmount = sourceAmt;
                        costMethod = "未税采购额";
                        if (!string.IsNullOrWhiteSpace(row.PartNo) && bomAuxSet.Contains(row.PartNo.Trim()))
                        {
                            bomAuxWarnings.Add(new
                            {
                                file = row.SourceFile,
                                row = row.SourceRow,
                                partNo = row.PartNo,
                                partName = row.PartName,
                                amount = accountingAmount,
                                message = "该品号已存在于系统 BOM 中，请确认是否已在生产辅材中剔除，避免与直接材料重复记账。"
                            });
                        }
                    }
                    else
                    {
                        // 库存交易单 / 报废单 / 工艺转移损耗：按品号自动匹配系统成品/半成品标准成本
                        var qty = row.Quantity ?? 0m;
                        var match = ResolveItemStandardCost(row.PartNo.Trim(), costContext);
                        invCategory = match.Category;
                        stdCode = match.CostCode;
                        stdUnitCost = match.UnitCost;

                        if (match.Status is "原材料沿用来源成本" or "其他类别沿用来源成本")
                        {
                            accountingAmount = sourceAmt;
                            costMethod = match.Status;
                        }
                        else if (match.Status is "成品标准成本重算" or "半成品标准成本重算" && match.UnitCost.HasValue)
                        {
                            accountingAmount = Math.Round(qty * match.UnitCost.Value, 2, MidpointRounding.AwayFromZero);
                            costMethod = match.Status;
                        }
                        else
                        {
                            unmatchedCostItems.Add(new
                            {
                                file = row.SourceFile,
                                row = row.SourceRow,
                                dataSource = row.DataSource,
                                docNo = row.DocNo,
                                partNo = row.PartNo,
                                partName = row.PartName,
                                category = match.Category ?? "未入主数据",
                                standardCostCode = match.CostCode ?? "",
                                status = match.Status,
                                quantity = qty,
                                sourceAmount = sourceAmt
                            });
                            accountingAmount = sourceAmt;
                            costMethod = $"待核对({match.Status})";
                        }
                    }

                    resolved.Add(new ResolvedExpenseDetailRow(
                        Month: monthEnd,
                        Company: targetCompany,
                        Level1: rule.Level1,
                        Level2: rule.Level2,
                        DataSource: row.DataSource,
                        BusinessDate: row.BusinessDate,
                        DocNo: row.DocNo,
                        SourceCode: row.SourceCode,
                        SourceName: row.SourceName,
                        Summary: row.Summary,
                        Counterparty: row.Counterparty,
                        PartNo: row.PartNo,
                        PartName: row.PartName,
                        Spec: row.Spec,
                        Unit: row.Unit,
                        Quantity: row.Quantity,
                        SourceUnitCost: row.SourceUnitCost,
                        SourceAmount: Math.Round(sourceAmt, 2, MidpointRounding.AwayFromZero),
                        InventoryCategory: invCategory,
                        StandardCostCode: stdCode,
                        StandardUnitCost: stdUnitCost,
                        CostMethod: costMethod,
                        AccountingAmount: Math.Round(accountingAmount, 2, MidpointRounding.AwayFromZero),
                        SourceFile: row.SourceFile,
                        SourceRow: row.SourceRow,
                        BatchId: batchId,
                        Operator: operatorName));
                }

                var unmappedList = unmappedByKey.Values.OrderBy(x => x.SourceType).ThenBy(x => x.SourceCode).ToList();
                var affectedCompanies = resolved.Select(r => r.Company).Distinct(StringComparer.Ordinal).OrderBy(x => x).ToList();
                if (affectedCompanies.Count == 0) affectedCompanies.Add(company);

                // 加载当前数据库中该月已存在的 fact_expense 供预检对账
                async Task<Dictionary<(string Company, string Level1, string Level2), decimal>> ReadTotalsAsync()
                    => (await db.QueryAsync<ExistingExpenseRow>(new CommandDefinition($"""
                    SELECT btrim("公司") AS Company, btrim("一级科目") AS Level1, btrim("二级科目") AS Level2,
                           COALESCE(SUM("金额"),0)::numeric AS Amount
                    FROM public.fact_expense
                    WHERE {ymExpr("月份")}=@ym AND btrim("公司") = ANY(@companies)
                    GROUP BY btrim("公司"), btrim("一级科目"), btrim("二级科目")
                    """, new { ym, companies = affectedCompanies.ToArray() }, transaction: tx, cancellationToken: ct)))
                    .ToDictionary(x => (x.Company, x.Level1, x.Level2), x => x.Amount);

                var existingExpense = await ReadTotalsAsync();
                var canCommit = unmappedList.Count == 0
                    && resolved.Count > 0
                    && (unmatchedCostItems.Count == 0 || allowCostFallback);

                // 统计各科目新值预览（若为 subjects 模式，在事务内先模拟更新再聚合，最后根据 confirmed 决定 Commit 或 Rollback）
                var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(combinedShaSource.ToString()))).ToLowerInvariant();
                // 同一事务锁下校验预检；文件、账号、选项、核算结果和原表版本必须一致。
                var versions = await db.ExecuteScalarAsync<string>(new CommandDefinition($"""
                    SELECT md5(string_agg(version, ',' ORDER BY version)) FROM (
                        SELECT 'e' || xmin::text || ctid::text AS version FROM public.fact_expense
                        WHERE {ymExpr("月份")}=@ym AND btrim("公司")=ANY(@companies)
                        UNION ALL
                        SELECT 'd' || xmin::text || ctid::text FROM public.fact_expense_detail
                        WHERE "月份"=@monthEnd AND "公司"=ANY(@companies)
                    ) changes
                    """, new { ym, monthEnd, companies = affectedCompanies.ToArray() }, transaction: tx, cancellationToken: ct));
                var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    user = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), sha, monthEnd, company, refreshMode,
                    allowCostFallback, versions, bomAuxWarnings, rows = resolved.Select(r => r with { BatchId = "" })
                })));
                var backupFiles = new List<object>();
                if (confirmed)
                {
                    if (!canCommit)
                    {
                        await tx.RollbackAsync(ct);
                        var reason = unmappedList.Count > 0
                            ? $"存在 {unmappedList.Count} 个未配置映射的科目/单别编码，请先在映射字典中维护后再导入。"
                            : unmatchedCostItems.Count > 0
                                ? $"存在 {unmatchedCostItems.Count} 条半成品/成品缺少有效标准成本，请先维护标准成本或勾选“暂沿用来源成本”后再确认。"
                                : "未解析出任何有效费用明细行。";
                        return Results.BadRequest(new { ok = false, message = reason, unmappedCodes = unmappedList, unmatchedCostItems });
                    }

                    if (!previews.TryGetValue<string>(token, out var expected) || expected != fingerprint)
                        return Results.BadRequest(new { message = "文件、参数或数据已变化，请重新预检。" });
                    previews.Remove(token);
                    var backupDir = Path.Combine(contentRootPath, "import-backups");
                    backupFiles.Add(await SnapshotTableAsync(db, tx, "fact_expense", backupDir, string.Join("+", uploadedFiles.Select(f => f.FileName)), operatorName, ct));
                    backupFiles.Add(await SnapshotTableAsync(db, tx, "fact_expense_detail", backupDir, string.Join("+", uploadedFiles.Select(f => f.FileName)), operatorName, ct));
                }

                // 在事务内执行明细替换与汇总重算（confirm=false 时末尾回滚，确保预检与正式入库路径 100% 一致）
                var touchedSubjects = new HashSet<(string Company, string Level1, string Level2)>();
                foreach (var r in resolved) touchedSubjects.Add((r.Company, r.Level1, r.Level2));

                if (refreshMode == "replace_month")
                {
                    await db.ExecuteAsync(new CommandDefinition(
                        @"DELETE FROM public.fact_expense_detail WHERE ""月份""=@monthEnd AND ""公司"" = ANY(@companies)",
                        new { monthEnd, companies = affectedCompanies.ToArray() }, transaction: tx, cancellationToken: ct));
                }
                else
                {
                    if (obsoleteManualIds.Count > 0)
                    {
                        var removed = await db.QueryAsync<(string Company, string Level1, string Level2)>(
                            new CommandDefinition("""
                                DELETE FROM public.fact_expense_detail WHERE "明细ID" = ANY(@ids)
                                RETURNING "公司", "一级科目", "二级科目"
                                """, new { ids = obsoleteManualIds.ToArray() }, transaction: tx, cancellationToken: ct));
                        foreach (var subject in removed) touchedSubjects.Add(subject);
                    }
                    // 同一科目的其他来源及其他二级科目保持原样。
                    var scopes = resolved.Select(r => new {
                        r.Company, r.Level1, r.Level2, r.DataSource,
                        Code = r.DataSource == "库存交易单" ? r.SourceCode : ""
                    }).Distinct();
                    foreach (var scope in scopes)
                    {
                        await db.ExecuteAsync(new CommandDefinition("""
                            DELETE FROM public.fact_expense_detail
                            WHERE "月份"=@monthEnd AND "公司"=@Company AND "数据来源"=@DataSource
                              AND "一级科目"=@Level1 AND "二级科目"=@Level2
                              AND (@Code='' OR "来源编码"=@Code)
                            """, new { monthEnd, scope.Company, scope.Level1, scope.Level2, scope.DataSource, scope.Code },
                            transaction: tx, cancellationToken: ct));
                    }
                }

                if (resolved.Count > 0)
                {
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO public.fact_expense_detail (
                            "月份", "公司", "一级科目", "二级科目", "数据来源", "业务日期", "单据或凭证号",
                            "来源编码", "来源名称", "摘要或原因", "对方单位或仓库", "品号", "品名", "规格", "单位",
                            "数量", "来源单价", "来源金额", "存货分类", "标准成本编码", "标准单位成本",
                            "成本计价方式", "核算金额", "来源文件", "来源行号", "导入批次号", "导入人"
                        ) VALUES (
                            @Month, @Company, @Level1, @Level2, @DataSource, @BusinessDate, @DocNo,
                            @SourceCode, @SourceName, @Summary, @Counterparty, @PartNo, @PartName, @Spec, @Unit,
                            @Quantity, @SourceUnitCost, @SourceAmount, @InventoryCategory, @StandardCostCode, @StandardUnitCost,
                            @CostMethod, @AccountingAmount, @SourceFile, @SourceRow, @BatchId, @Operator
                        )
                        """, resolved, transaction: tx, cancellationToken: ct));
                }

                // 聚合最新 fact_expense_detail 刷新 fact_expense
                var aggregated = (await db.QueryAsync<AggregatedSubjectRow>(new CommandDefinition("""
                    SELECT "公司" AS Company, "一级科目" AS Level1, "二级科目" AS Level2,
                           COUNT(*)::int AS RowCount,
                           COALESCE(SUM("来源金额"),0)::numeric AS SourceTotal,
                           COALESCE(SUM("核算金额"),0)::numeric AS NewAmount,
                           COUNT(*) FILTER (WHERE "成本计价方式" IN ('成品标准成本重算','半成品标准成本重算'))::int AS StdRecalcRows
                    FROM public.fact_expense_detail
                    WHERE "月份"=@monthEnd AND "公司" = ANY(@companies)
                    GROUP BY "公司", "一级科目", "二级科目"
                    ORDER BY "公司", "一级科目", ABS(COALESCE(SUM("核算金额"),0)) DESC
                    """, new { monthEnd, companies = affectedCompanies.ToArray() }, transaction: tx, cancellationToken: ct))).ToList();

                var aggMap = aggregated.ToDictionary(x => (x.Company, x.Level1, x.Level2));

                if (refreshMode == "replace_month")
                {
                    await db.ExecuteAsync(new CommandDefinition(
                        $@"DELETE FROM public.fact_expense WHERE {ymExpr("月份")}=@ym AND btrim(""公司"") = ANY(@companies)",
                        new { ym, companies = affectedCompanies.ToArray() }, transaction: tx, cancellationToken: ct));
                    foreach (var row in aggregated)
                    {
                        await db.ExecuteAsync(new CommandDefinition(
                            @"INSERT INTO public.fact_expense (""公司"", ""一级科目"", ""二级科目"", ""月份"", ""金额"") VALUES (@Company, @Level1, @Level2, @MonthEnd, @Amount)",
                            new { row.Company, row.Level1, row.Level2, MonthEnd = monthEnd, Amount = row.NewAmount },
                            transaction: tx, cancellationToken: ct));
                    }
                }
                else
                {
                    foreach (var key in touchedSubjects)
                    {
                        await db.ExecuteAsync(new CommandDefinition(
                            $@"DELETE FROM public.fact_expense WHERE {ymExpr("月份")}=@ym AND btrim(""公司"")=@Company AND btrim(""一级科目"")=@Level1 AND btrim(""二级科目"")=@Level2",
                            new { ym, key.Company, key.Level1, key.Level2 }, transaction: tx, cancellationToken: ct));

                        if (aggMap.TryGetValue(key, out var row))
                        {
                            await db.ExecuteAsync(new CommandDefinition(
                                @"INSERT INTO public.fact_expense (""公司"", ""一级科目"", ""二级科目"", ""月份"", ""金额"") VALUES (@Company, @Level1, @Level2, @MonthEnd, @Amount)",
                                new { row.Company, row.Level1, row.Level2, MonthEnd = monthEnd, Amount = row.NewAmount },
                                transaction: tx, cancellationToken: ct));
                        }
                    }
                }

                // 构造科目对账预览表
                var allPreviewKeys = touchedSubjects
                    .Concat(refreshMode == "replace_month" ? existingExpense.Keys : [])
                    .Distinct()
                    .OrderBy(k => k.Company).ThenBy(k => k.Level1).ThenBy(k => k.Level2)
                    .ToList();

                var storedTotals = await ReadTotalsAsync();
                foreach (var key in allPreviewKeys)
                {
                    var hasAmount = storedTotals.TryGetValue(key, out var amount);
                    if (hasAmount != aggMap.TryGetValue(key, out var aggregate) || amount != (aggregate?.NewAmount ?? 0m))
                        return Results.BadRequest(new { message = $"{key.Company} / {key.Level1} / {key.Level2} 汇总与明细不一致，已回滚。" });
                }

                var subjectPreview = allPreviewKeys.Select(k =>
                {
                    existingExpense.TryGetValue(k, out var oldAmt);
                    aggMap.TryGetValue(k, out var agg);
                    var newAmt = agg?.NewAmount ?? 0m;
                    var srcAmt = agg?.SourceTotal ?? 0m;
                    return new
                    {
                        company = k.Company,
                        level1 = k.Level1,
                        level2 = k.Level2,
                        rowCount = agg?.RowCount ?? 0,
                        stdRecalcRows = agg?.StdRecalcRows ?? 0,
                        existingAmount = Math.Round(oldAmt, 2),
                        sourceAmount = Math.Round(srcAmt, 2),
                        newAmount = Math.Round(newAmt, 2),
                        diffFromExisting = Math.Round(newAmt - oldAmt, 2),
                        stdRecalcDiff = Math.Round(newAmt - srcAmt, 2)
                    };
                }).ToList();

                if (confirmed)
                {
                    var totalDetailRows = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT COUNT(*) FROM public.fact_expense_detail", transaction: tx, cancellationToken: ct));
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO app_data_import_log(table_name,file_name,file_sha256,import_mode,previous_rows,imported_rows,final_rows,imported_by,backup_file)
                        VALUES('fact_expense_detail',@files,@sha,@mode,0,@imported,@finalRows,@user,@backup)
                        """, new
                    {
                        files = string.Join(", ", uploadedFiles.Select(f => f.FileName)),
                        sha,
                        mode = refreshMode,
                        imported = resolved.Count,
                        finalRows = totalDetailRows,
                        user = operatorName,
                        backup = backupFiles.Count > 0 ? JsonSerializer.Serialize(backupFiles) : ""
                    }, transaction: tx, cancellationToken: ct));
                    await tx.CommitAsync(ct);
                }
                else
                {
                    await tx.RollbackAsync(ct);
                }

                if (!confirmed && canCommit)
                {
                    token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    previews.Set(token, fingerprint, new MemoryCacheEntryOptions
                        { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(20) });
                }
                var stdMatchedCount = resolved.Count(r => r.CostMethod is "成品标准成本重算" or "半成品标准成本重算");
                var stdDiffTotal = resolved
                    .Where(r => r.CostMethod is "成品标准成本重算" or "半成品标准成本重算")
                    .Sum(r => r.AccountingAmount - r.SourceAmount);

                return Results.Ok(new
                {
                    ok = true,
                    requiresConfirmation = !confirmed,
                    previewToken = !confirmed && canCommit ? token : null,
                    replacedManualRows = obsoleteManualIds.Count,
                    canCommit,
                    period = ym,
                    monthEnd,
                    defaultCompany = company,
                    affectedCompanies,
                    refreshMode,
                    allowCostFallback,
                    batchId = confirmed ? batchId : "",
                    files = parsedFiles.Select(f => new
                    {
                        f.FileName,
                        f.DetectedType,
                        f.TotalReadRows,
                        f.ExtractedRows,
                        f.SkippedRows,
                        f.SkippedOutsourcingScrapRows,
                        f.Warnings
                    }),
                    importedDetailRows = resolved.Count,
                    stdMatchedRows = stdMatchedCount,
                    stdRecalcDiffTotal = Math.Round(stdDiffTotal, 2),
                    skippedDuplicateSummaries = skippedDuplicates,
                    unmappedCodes = unmappedList,
                    unmatchedCostItems,
                    bomAuxWarnings,
                    subjectPreview,
                    backups = backupFiles,
                    message = confirmed
                        ? $"已确认导入 {resolved.Count} 条费用发生明细，并自动刷新 {subjectPreview.Count} 个科目至管理利润表（标准成本自动重算 {stdMatchedCount} 行）。"
                        : canCommit
                            ? $"预检通过：识别 {parsedFiles.Count} 张数据表共 {resolved.Count} 条有效明细，涉及 {subjectPreview.Count} 个科目（标准成本自动重算 {stdMatchedCount} 行）。核对无误后请确认入库。"
                            : "预检发现待处理项（未映射科目或缺少标准成本），请先核对下方清单。"
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogError(ex, "导入费用发生明细失败");
                return Results.Problem("导入费用发生明细失败，事务已回滚：" + ex.Message);
            }
        });

        app.MapGet("/api/overview/drilldown", async (
            HttpContext ctx,
            string? period,
            string? company,
            string? rowKey,
            string? level1,
            string? level2,
            string? search,
            string? source) =>
        {
            var ct = ctx.RequestAborted;
            var p = normPeriod(period);
            var c = normCompany(company);
            var key = (rowKey ?? "").Trim();
            var kw = (search ?? "").Trim();
            var src = (source ?? "").Trim();

            try
            {
                await using var db = new NpgsqlConnection(connectionString);
                await db.OpenAsync(ct);

                // 1. 销售收入与四项销售直接成本行 -> 下钻 vw_sales_profit_base（SKU 级）
                if (key is "revenue" or "cost.material" or "cost.outsourcing" or "cost.machining" or "cost.packaging" or "cost.directTotal")
                {
                    var metricCol = key switch
                    {
                        "revenue" => @"""有效销售收入""",
                        "cost.material" => @"""利润直接材料""",
                        "cost.outsourcing" => @"""利润委外加工""",
                        "cost.machining" => @"""利润机加人工""",
                        "cost.packaging" => @"""利润包装人工""",
                        _ => @"""利润直接成本"""
                    };
                    var metricLabel = key switch
                    {
                        "revenue" => "营业收入",
                        "cost.material" => "直接材料",
                        "cost.outsourcing" => "委外加工",
                        "cost.machining" => "机加人工",
                        "cost.packaging" => "包装人工",
                        _ => "销售直接成本"
                    };

                    var sw = wherePeriod(p, "订单时间");
                    var sc = companyAnd(c);
                    var prevPeriod = ShiftMonthPeriod(p, -1);
                    var pw = prevPeriod == null ? "FALSE" : wherePeriod(prevPeriod, "订单时间");

                    var kwClause = string.IsNullOrEmpty(kw)
                        ? ""
                        : @" AND (strpos(lower(cur.sku), lower(@kw)) > 0 OR strpos(lower(cur.sku2), lower(@kw)) > 0 OR strpos(lower(COALESCE(dp.""中文名"",'')), lower(@kw)) > 0 OR strpos(lower(COALESCE(cur.product_line,'')), lower(@kw)) > 0)";

                    var rows = (await db.QueryAsync<SalesDrillRow>(new CommandDefinition($"""
                        WITH cur AS (
                            SELECT btrim(COALESCE("SKU",'')) AS sku,
                                   btrim(COALESCE("SKU2",'')) AS sku2,
                                   STRING_AGG(DISTINCT NULLIF(btrim("公司"),''), '/') AS company,
                                   COALESCE(NULLIF(btrim("产品类别"),''),'未分类') AS product_line,
                                   COALESCE(SUM("数量") FILTER (WHERE {sw}),0)::bigint AS qty,
                                   COALESCE(SUM("有效销售收入") FILTER (WHERE {sw}),0)::float8 AS revenue,
                                   COALESCE(SUM({metricCol}) FILTER (WHERE {sw}),0)::float8 AS amount,
                                   COALESCE(SUM({metricCol}) FILTER (WHERE {pw}),0)::float8 AS prev_amount,
                                   BOOL_OR({sw}) AS in_period
                            FROM vw_sales_profit_base
                            WHERE ({sw} OR {pw}){sc}
                            GROUP BY 1,2,4
                        ),
                        dp_sku AS (
                            SELECT DISTINCT ON (btrim("SKU"))
                                   btrim("SKU") AS sku,
                                   COALESCE("中文名",'') AS "中文名",
                                   COALESCE("品类",'') AS "品类"
                            FROM dim_product
                            WHERE COALESCE(btrim("SKU"),'')<>''
                            ORDER BY btrim("SKU")
                        )
                        SELECT cur.sku AS Sku,
                               cur.sku2 AS Sku2,
                               COALESCE(dp."中文名",'') AS Name,
                               cur.product_line AS ProductLine,
                               COALESCE(dp."品类",'') AS Category,
                               COALESCE(cur.company,'') AS Company,
                               cur.qty AS Qty,
                               CASE WHEN cur.qty <> 0 THEN (cur.amount / cur.qty) ELSE 0 END AS UnitMetric,
                               cur.revenue AS Revenue,
                               cur.amount AS Amount,
                               cur.prev_amount AS PrevAmount,
                               (cur.amount - cur.prev_amount)::float8 AS DeltaAmount,
                               cur.in_period AS InPeriod
                        FROM cur
                        LEFT JOIN dp_sku dp ON dp.sku = cur.sku
                        WHERE 1=1 {kwClause}
                        ORDER BY ABS(cur.amount) DESC
                        """, new { kw }, cancellationToken: ct))).ToList();

                    var total = rows.Sum(r => r.Amount);
                    var prevTotal = rows.Sum(r => r.PrevAmount);
                    var totalQty = rows.Sum(r => r.Qty);

                    return Results.Ok(new
                    {
                        kind = "sales",
                        title = metricLabel,
                        period = p,
                        prevPeriod,
                        company = c,
                        summary = new
                        {
                            totalAmount = total,
                            prevTotalAmount = prevTotal,
                            deltaAmount = total - prevTotal,
                            skuCount = rows.Count(r => r.InPeriod),
                            totalQty
                        },
                        items = rows.Select(r => new
                        {
                            r.Sku,
                            r.Sku2,
                            r.Name,
                            r.ProductLine,
                            r.Category,
                            r.Company,
                            r.Qty,
                            r.UnitMetric,
                            r.Revenue,
                            r.Amount,
                            share = total == 0 ? 0 : r.Amount / total,
                            r.PrevAmount,
                            r.DeltaAmount
                        })
                    });
                }

                // 2. 制造费用 / 期间费用 / 营业外收支 -> 下钻 fact_expense_detail + fact_expense 勾稽
                var targetL1 = (level1 ?? "").Trim();
                var targetL2 = (level2 ?? "").Trim();
                if (string.IsNullOrEmpty(targetL1))
                {
                    if (key == "cost.manufacturing") targetL1 = "制造费用";
                    else if (key.StartsWith("expense.", StringComparison.Ordinal)) targetL1 = key["expense.".Length..];
                    else if (key.StartsWith("expenseDetail.", StringComparison.Ordinal))
                    {
                        var rest = key["expenseDetail.".Length..];
                        var dot = rest.IndexOf('.');
                        if (dot > 0) { targetL1 = rest[..dot]; targetL2 = rest[(dot + 1)..]; }
                        else targetL1 = rest;
                    }
                }
                if (string.IsNullOrEmpty(targetL1))
                    return Results.BadRequest(new { message = "未指定可下钻的利润表项目。" });

                var ew = wherePeriod(p, "月份");
                var ec = companyAnd(c);
                var l2Filter = string.IsNullOrEmpty(targetL2) ? "" : @" AND COALESCE(NULLIF(btrim(""二级科目""),''),'其他')=@l2";

                var summaryBreakdown = (await db.QueryAsync<ExpenseSummarySlice>(new CommandDefinition($"""
                    SELECT {ymExpr("月份")} AS Ym,
                           btrim("公司") AS Company,
                           btrim("一级科目") AS Level1,
                           COALESCE(NULLIF(btrim("二级科目"),''),'其他') AS Level2,
                           COALESCE(SUM("金额"),0)::float8 AS Amount
                    FROM public.fact_expense
                    WHERE {ew}{ec} AND btrim("一级科目")=@l1 {l2Filter}
                    GROUP BY 1,2,3,4
                    ORDER BY 1 DESC, ABS(COALESCE(SUM("金额"),0)) DESC
                    """, new { l1 = targetL1, l2 = targetL2 }, cancellationToken: ct))).ToList();

                var summaryTotal = summaryBreakdown.Sum(x => x.Amount);

                var srcFilter = string.IsNullOrEmpty(src) ? "" : @" AND ""数据来源""=@src";
                var detailKwFilter = string.IsNullOrEmpty(kw)
                    ? ""
                    : @" AND (strpos(lower(COALESCE(""摘要或原因"",'')), lower(@kw)) > 0
                           OR strpos(lower(COALESCE(""单据或凭证号"",'')), lower(@kw)) > 0
                           OR strpos(lower(COALESCE(""品号"",'')), lower(@kw)) > 0
                           OR strpos(lower(COALESCE(""品名"",'')), lower(@kw)) > 0
                           OR strpos(lower(COALESCE(""对方单位或仓库"",'')), lower(@kw)) > 0
                           OR strpos(lower(COALESCE(""来源编码"",'')), lower(@kw)) > 0)";

                var sourceSummary = (await db.QueryAsync<ExpenseSourceSlice>(new CommandDefinition($"""
                    SELECT "数据来源" AS DataSource,
                           COUNT(*)::int AS RowCount,
                           COALESCE(SUM("来源金额"),0)::float8 AS SourceAmount,
                           COALESCE(SUM("核算金额"),0)::float8 AS AccountingAmount
                    FROM public.fact_expense_detail
                    WHERE {ew}{ec} AND "一级科目"=@l1 {l2Filter}
                    GROUP BY "数据来源"
                    ORDER BY ABS(COALESCE(SUM("核算金额"),0)) DESC
                    """, new { l1 = targetL1, l2 = targetL2 }, cancellationToken: ct))).ToList();

                var detailTotal = sourceSummary.Sum(x => x.AccountingAmount);
                var detailCount = sourceSummary.Sum(x => x.RowCount);

                var details = (await db.QueryAsync<ExpenseDetailViewRow>(new CommandDefinition($"""
                    SELECT "明细ID" AS Id,
                           {ymExpr("月份")} AS Ym,
                           "公司" AS Company,
                           "一级科目" AS Level1,
                           "二级科目" AS Level2,
                           "数据来源" AS DataSource,
                           COALESCE("业务日期",'') AS BusinessDate,
                           COALESCE("单据或凭证号",'') AS DocNo,
                           COALESCE("来源编码",'') AS SourceCode,
                           COALESCE("来源名称",'') AS SourceName,
                           COALESCE("摘要或原因",'') AS Summary,
                           COALESCE("对方单位或仓库",'') AS Counterparty,
                           COALESCE("品号",'') AS PartNo,
                           COALESCE("品名",'') AS PartName,
                           COALESCE("规格",'') AS Spec,
                           COALESCE("单位",'') AS Unit,
                           "数量"::float8 AS Quantity,
                           "来源单价"::float8 AS SourceUnitCost,
                           "来源金额"::float8 AS SourceAmount,
                           COALESCE("存货分类",'') AS InventoryCategory,
                           COALESCE("标准成本编码",'') AS StandardCostCode,
                           "标准单位成本"::float8 AS StandardUnitCost,
                           "成本计价方式" AS CostMethod,
                           "核算金额"::float8 AS AccountingAmount,
                           "来源文件" AS SourceFile
                    FROM public.fact_expense_detail
                    WHERE {ew}{ec} AND "一级科目"=@l1 {l2Filter} {srcFilter} {detailKwFilter}
                    ORDER BY ABS("核算金额") DESC, "业务日期" DESC, "明细ID" DESC
                    LIMIT 1000
                    """, new { l1 = targetL1, l2 = targetL2, src, kw }, cancellationToken: ct))).ToList();

                // 若下钻制造费用-人工，附带当月 fact_payroll 制费-间接人工岗位构成供交叉参考
                List<object>? payrollReference = null;
                if (DataScopeGuard.Current(ctx).Kind == DataScopeKind.All
                    && targetL1 == "制造费用" && (targetL2 == "人工" || string.IsNullOrEmpty(targetL2)))
                {
                    var payRows = (await db.QueryAsync(new CommandDefinition($"""
                        SELECT {ymExpr("月份")} AS ym,
                               COALESCE("分组",'') AS group_name,
                               COALESCE("岗位",'') AS position,
                               COALESCE(NULLIF(btrim("用工性质"),''),'正式员工') AS employment_type,
                               COALESCE(SUM("人数"),0)::int AS headcount,
                               COALESCE(SUM("总工时"),0)::float8 AS total_hours,
                               COALESCE(SUM(COALESCE("应发工资",0)+COALESCE("单位社保",0)+COALESCE("单位公积金",0)),0)::float8 AS company_cost
                        FROM public.fact_payroll
                        WHERE {ew} AND btrim("归集")='制费-间接人工'
                        GROUP BY 1,2,3,4
                        ORDER BY company_cost DESC
                        """, cancellationToken: ct))).ToList();
                    if (payRows.Count > 0)
                        payrollReference = payRows.Select(r => (object)new
                        {
                            ym = (string)r.ym,
                            groupName = (string)r.group_name,
                            position = (string)r.position,
                            employmentType = (string)r.employment_type,
                            headcount = (int)r.headcount,
                            totalHours = (double)r.total_hours,
                            companyCost = (double)r.company_cost
                        }).ToList();
                }

                return Results.Ok(new
                {
                    kind = "expense",
                    title = string.IsNullOrEmpty(targetL2) ? targetL1 : $"{targetL1} · {targetL2}",
                    level1 = targetL1,
                    level2 = targetL2,
                    period = p,
                    company = c,
                    hasDetail = detailCount > 0,
                    reconciliation = new
                    {
                        summaryAmount = summaryTotal,
                        detailAmount = detailTotal,
                        diffAmount = Math.Round(summaryTotal - detailTotal, 2),
                        detailRowCount = detailCount
                    },
                    sourceSummary,
                    summaryBreakdown,
                    items = details,
                    payrollReference
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogError(ex, "经营概览穿透查询失败");
                return Results.Problem("穿透查询失败：" + ex.Message);
            }
        });
    }

    static string? ShiftMonthPeriod(string period, int offsetMonths)
    {
        if (string.IsNullOrWhiteSpace(period) || period is "all" or "none") return null;
        var parts = period.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !parts.All(x => MonthRegex.IsMatch(x))) return null;
        return string.Join(',', parts.Select(x =>
        {
            var y = int.Parse(x[..4], CultureInfo.InvariantCulture);
            var m = int.Parse(x[5..7], CultureInfo.InvariantCulture);
            var dt = new DateTime(y, m, 1).AddMonths(offsetMonths);
            return dt.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }));
    }

    static async Task<StandardCostContext> LoadStandardCostLookupAsync(
        NpgsqlConnection db,
        NpgsqlTransaction tx,
        string[] partNos,
        DateTime bizDate,
        CancellationToken ct)
    {
        if (partNos.Length == 0) return StandardCostContext.Empty;

        var itemCategories = (await db.QueryAsync<(string PartNo, string Category)>(new CommandDefinition("""
            SELECT btrim("品号"), COALESCE(btrim("存货分类"), '其他')
            FROM public.dim_item_master
            WHERE btrim("品号") = ANY(@partNos)
            """, new { partNos }, transaction: tx, cancellationToken: ct)))
            .GroupBy(x => x.PartNo, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Category, StringComparer.Ordinal);

        var invMappings = (await db.QueryAsync<(string Category, string PartNo, string CostCode)>(new CommandDefinition("""
            SELECT DISTINCT ON (btrim("库存类别"), btrim("库存品号"))
                   btrim("库存类别"), btrim("库存品号"), btrim("标准成本编码")
            FROM public.dim_inventory_cost_mapping
            WHERE btrim("库存品号") = ANY(@partNos)
              AND "状态"='启用'
              AND "生效日期"<=@bizDate
              AND ("失效日期" IS NULL OR @bizDate<"失效日期")
            ORDER BY btrim("库存类别"), btrim("库存品号"), "生效日期" DESC
            """, new { partNos, bizDate }, transaction: tx, cancellationToken: ct)))
            .ToDictionary(x => (x.Category, x.PartNo), x => x.CostCode);

        // 成品回退：dim_product 品号唯一对应 SKU2
        var productSku2 = (await db.QueryAsync<(string PartNo, string? Sku2)>(new CommandDefinition("""
            SELECT btrim("品号"),
                   CASE WHEN COUNT(DISTINCT btrim("SKU2")) = 1 THEN MAX(btrim("SKU2")) ELSE NULL END
            FROM public.dim_product
            WHERE btrim("品号") = ANY(@partNos) AND COALESCE(btrim("SKU2"),'')<>''
            GROUP BY btrim("品号")
            """, new { partNos }, transaction: tx, cancellationToken: ct)))
            .Where(x => !string.IsNullOrEmpty(x.Sku2))
            .ToDictionary(x => x.PartNo, x => x.Sku2!, StringComparer.Ordinal);

        var finishedCodes = invMappings.Where(kv => kv.Key.Category == "成品").Select(kv => kv.Value)
            .Concat(productSku2.Values)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var finishedCosts = finishedCodes.Length == 0
            ? new Dictionary<string, decimal?>(StringComparer.Ordinal)
            : (await db.QueryAsync<(string Sku2, decimal? UnitCost)>(new CommandDefinition("""
                WITH ranked AS (
                    SELECT "SKU2", "单位成本", "直接材料", "委外加工", "机加人工", "包装人工",
                           MAX("生效日期") OVER (PARTITION BY "SKU2") AS latest_date, "生效日期"
                    FROM public.fact_standard_cost
                    WHERE "SKU2" = ANY(@finishedCodes) AND "状态"='启用'
                      AND "生效日期"<=@bizDate AND ("失效日期" IS NULL OR @bizDate<"失效日期")
                )
                SELECT "SKU2", CASE WHEN COUNT(DISTINCT ("单位成本","直接材料","委外加工","机加人工","包装人工"))=1
                                    THEN MAX("单位成本")::numeric END
                FROM ranked WHERE "生效日期"=latest_date
                GROUP BY "SKU2" HAVING COUNT("单位成本")>0
                """, new { finishedCodes, bizDate }, transaction: tx, cancellationToken: ct)))
                .ToDictionary(x => x.Sku2, x => x.UnitCost, StringComparer.Ordinal);

        var semiCodes = invMappings.Where(kv => kv.Key.Category == "半成品").Select(kv => kv.Value)
            .Concat(partNos)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var semiCosts = semiCodes.Length == 0
            ? new Dictionary<string, (decimal? UnitCost, bool Ambiguous)>(StringComparer.Ordinal)
            : (await db.QueryAsync<(string Code, decimal? UnitCost, bool Ambiguous)>(new CommandDefinition("""
                WITH eligible AS (
                    SELECT btrim("元件品号") AS code,
                           "合计"::numeric AS total_cost,
                           "生效日期",
                           MAX("生效日期") OVER (PARTITION BY btrim("元件品号")) AS latest_date
                    FROM public.fact_semi_finished_cost
                    WHERE btrim("元件品号") = ANY(@semiCodes)
                      AND "生效日期"<=@bizDate
                      AND ("失效日期" IS NULL OR @bizDate<"失效日期")
                )
                SELECT code,
                       CASE WHEN COUNT(DISTINCT round(total_cost, 6)) FILTER (WHERE total_cost IS NOT NULL) <= 1
                            THEN MAX(total_cost) ELSE NULL END,
                       COUNT(DISTINCT round(total_cost, 6)) FILTER (WHERE total_cost IS NOT NULL) > 1
                FROM eligible
                WHERE "生效日期" = latest_date
                GROUP BY code
                """, new { semiCodes, bizDate }, transaction: tx, cancellationToken: ct)))
                .ToDictionary(x => x.Code, x => (x.UnitCost, x.Ambiguous), StringComparer.Ordinal);

        return new StandardCostContext(itemCategories, invMappings, productSku2, finishedCosts, semiCosts);
    }

    static StandardCostResolution ResolveItemStandardCost(string partNo, StandardCostContext ctx)
    {
        if (string.IsNullOrEmpty(partNo))
            return new(null, null, null, "缺少品号");

        if (!ctx.ItemCategories.TryGetValue(partNo, out var category))
            return new(null, null, null, "品号未入主数据");

        if (category == "原材料")
            return new(category, null, null, "原材料沿用来源成本");
        if (category == "其他")
            return new(category, null, null, "其他类别沿用来源成本");

        if (category == "半成品")
        {
            var costCode = ctx.InvMappings.TryGetValue(("半成品", partNo), out var mapped) ? mapped : partNo;
            if (!ctx.SemiCosts.TryGetValue(costCode, out var sc))
                return new(category, costCode, null, "缺少半成品标准成本");
            if (sc.Ambiguous)
                return new(category, costCode, null, "半成品标准成本歧义");
            if (!sc.UnitCost.HasValue)
                return new(category, costCode, null, "缺少半成品标准成本");
            return new(category, costCode, sc.UnitCost.Value, "半成品标准成本重算");
        }

        if (category == "成品")
        {
            string? sku2 = null;
            if (ctx.InvMappings.TryGetValue(("成品", partNo), out var mapped)) sku2 = mapped;
            else if (ctx.ProductSku2.TryGetValue(partNo, out var fallbackSku2)) sku2 = fallbackSku2;

            if (string.IsNullOrEmpty(sku2))
                return new(category, null, null, "缺少成品SKU2映射");
            if (!ctx.FinishedCosts.TryGetValue(sku2, out var fc))
                return new(category, sku2, null, "缺少成品标准成本");
            if (!fc.HasValue) return new(category, sku2, null, "成品标准成本歧义");
            return new(category, sku2, fc, "成品标准成本重算");
        }

        return new(category, null, null, "库存类别待确认");
    }

    static async Task<HashSet<string>> LoadBomPartSetAsync(
        NpgsqlConnection db,
        NpgsqlTransaction tx,
        string[] auxPartNos,
        CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (auxPartNos.Length == 0) return result;

        try
        {
            var semiHits = await db.QueryAsync<string>(new CommandDefinition(
                @"SELECT DISTINCT btrim(""元件品号"") FROM public.fact_semi_finished_cost WHERE btrim(""元件品号"") = ANY(@auxPartNos)",
                new { auxPartNos }, transaction: tx, cancellationToken: ct));
            foreach (var p in semiHits) result.Add(p);

            var hasBomTable = await db.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT to_regclass('public.app_bom_version') IS NOT NULL",
                transaction: tx, cancellationToken: ct));
            if (hasBomTable)
            {
                var bomHits = await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT DISTINCT btrim(elem->>'partNo')
                    FROM public.app_bom_version v,
                         LATERAL jsonb_array_elements(v.lines) AS elem
                    WHERE v.status='草稿'
                      AND btrim(COALESCE(elem->>'partNo','')) = ANY(@auxPartNos)
                    """, new { auxPartNos }, transaction: tx, cancellationToken: ct));
                foreach (var p in bomHits) result.Add(p);
            }
        }
        catch
        {
            // BOM 重复预警为辅助防呆，不阻断正常导入
        }
        return result;
    }

    static async Task<object> SnapshotTableAsync(
        NpgsqlConnection db,
        NpgsqlTransaction tx,
        string table,
        string backupDirectory,
        string sourceFile,
        string user,
        CancellationToken ct)
    {
        Directory.CreateDirectory(backupDirectory);
        var columns = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT column_name FROM information_schema.columns
            WHERE table_schema='public' AND table_name=@table
            ORDER BY ordinal_position
            """, new { table }, transaction: tx, cancellationToken: ct))).ToList();
        var rowCount = await db.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM public.\"{table}\"", transaction: tx, cancellationToken: ct));
        var createdAt = DateTime.Now;
        var fileName = $"{table}_{createdAt:yyyyMMdd_HHmmss_fff}.csv";
        var finalPath = Path.Combine(backupDirectory, fileName);
        var tempPath = finalPath + ".tmp";
        var quotedCols = string.Join(",", columns.Select(c => "\"" + c.Replace("\"", "\"\"") + "\""));
        try
        {
            using (var reader = await db.BeginTextExportAsync(
                $"COPY public.\"{table}\" ({quotedCols}) TO STDOUT WITH (FORMAT csv, HEADER true)", ct))
            await using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(true)))
            {
                var buf = new char[81920];
                int n;
                while ((n = await reader.ReadAsync(buf.AsMemory(), ct)) > 0)
                    await writer.WriteAsync(buf.AsMemory(0, n), ct);
            }
            File.Move(tempPath, finalPath, true);
            await using var s = File.OpenRead(finalPath);
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
            return new { table, fileName, rowCount, sha256 = sha, sourceFile, user, createdAt };
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    sealed record UnmappedCodeItem(string SourceType, string SourceCode, string SourceName, string SampleFile, int RowCount, decimal SampleAmount);
    sealed record ExistingExpenseRow(string Company, string Level1, string Level2, decimal Amount);
    sealed record AggregatedSubjectRow(string Company, string Level1, string Level2, int RowCount, decimal SourceTotal, decimal NewAmount, int StdRecalcRows);
    sealed record StandardCostResolution(string? Category, string? CostCode, decimal? UnitCost, string Status);
    sealed record StandardCostContext(
        Dictionary<string, string> ItemCategories,
        Dictionary<(string Category, string PartNo), string> InvMappings,
        Dictionary<string, string> ProductSku2,
        Dictionary<string, decimal?> FinishedCosts,
        Dictionary<string, (decimal? UnitCost, bool Ambiguous)> SemiCosts)
    {
        public static readonly StandardCostContext Empty = new([], [], [], [], []);
    }

    sealed record ResolvedExpenseDetailRow(
        string Month, string Company, string Level1, string Level2, string DataSource,
        string BusinessDate, string DocNo, string SourceCode, string SourceName,
        string Summary, string Counterparty, string PartNo, string PartName, string Spec, string Unit,
        decimal? Quantity, decimal? SourceUnitCost, decimal SourceAmount,
        string? InventoryCategory, string? StandardCostCode, decimal? StandardUnitCost,
        string CostMethod, decimal AccountingAmount,
        string SourceFile, int SourceRow, string BatchId, string Operator);

    sealed record SalesDrillRow(
        string Sku, string Sku2, string Name, string ProductLine, string Category, string Company,
        long Qty, double UnitMetric, double Revenue, double Amount, double PrevAmount, double DeltaAmount, bool InPeriod);
    sealed record ExpenseSummarySlice(string Ym, string Company, string Level1, string Level2, double Amount);
    sealed record ExpenseSourceSlice(string DataSource, int RowCount, double SourceAmount, double AccountingAmount);
    sealed record ExpenseDetailViewRow(
        long Id, string Ym, string Company, string Level1, string Level2, string DataSource,
        string BusinessDate, string DocNo, string SourceCode, string SourceName,
        string Summary, string Counterparty, string PartNo, string PartName, string Spec, string Unit,
        double? Quantity, double? SourceUnitCost, double? SourceAmount,
        string InventoryCategory, string StandardCostCode, double? StandardUnitCost,
        string CostMethod, double AccountingAmount, string SourceFile);
}
