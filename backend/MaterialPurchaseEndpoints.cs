using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

public sealed record MaterialPriceVersion(string PartNo, string Name, string Unit, decimal CostPrice, decimal GrossPrice,
    string InvoiceType, string EffectiveFrom, string? EffectiveTo, string Supplier, string ReceiptNo, string SourceFile, int SourceRow, string Specification);

public static class MaterialPurchaseEndpoints
{
    public const string ReceiptSelect = """
        SELECT receipt_no AS ReceiptNo,part_no AS PartNo,name,specification,unit,purchase_date AS PurchaseDate,
            receipt_date AS ReceiptDate,supplier,currency,exchange_rate AS ExchangeRate,quantity,gross_price AS GrossPrice,
            net_amount AS NetAmount,tax_amount AS TaxAmount,gross_amount AS GrossAmount,invoice_type AS InvoiceType,
            cost_price AS CostPrice,source_row AS SourceRow FROM app_material_purchase_receipt
        """;
    public const string PriceSelect = """
        SELECT part_no AS PartNo,name,unit,cost_price AS CostPrice,gross_price AS GrossPrice,invoice_type AS InvoiceType,
            effective_from::text AS EffectiveFrom,effective_to::text AS EffectiveTo,supplier,receipt_no AS ReceiptNo,
            source_file AS SourceFile,source_row AS SourceRow,
            COALESCE((SELECT specification FROM app_material_unit_price u WHERE u.part_no=p.part_no AND u.unit=p.unit AND u.effective_from=p.effective_from),
                (SELECT specification FROM app_material_purchase_receipt r WHERE r.receipt_no=p.receipt_no),'') AS Specification
            FROM app_material_cost_price p
        """;
    static string VersionKey(MaterialPriceVersion v) => System.Text.Json.JsonSerializer.Serialize(new { v.PartNo,v.Unit,v.CostPrice,v.InvoiceType,v.EffectiveFrom });

    public static void MapMaterialPurchases(this RouteGroupBuilder group, string connectionString)
    {
        group.MapMaterialUnitPrices(connectionString);
        group.MapGet("/material-prices", async (HttpContext ctx, string? search, int? page, bool? history) =>
        {
            using var db = new NpgsqlConnection(connectionString);
            var current = Math.Clamp(page ?? 1,1,1000000);
            var args = new { search=(search ?? "").Trim(), history=history ?? false, offset=(current-1)*50 };
            const string where = " WHERE (@history OR (effective_from<=CURRENT_DATE AND (effective_to IS NULL OR effective_to>CURRENT_DATE))) AND (@search='' OR strpos(lower(part_no),lower(@search))>0 OR strpos(lower(name),lower(@search))>0)";
            var total = await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT count(*) FROM app_material_cost_price"+where,args,cancellationToken:ctx.RequestAborted));
            var rows = await db.QueryAsync<MaterialPriceVersion>(new CommandDefinition(PriceSelect+where+" ORDER BY part_no,unit,effective_from DESC LIMIT 50 OFFSET @offset",args,cancellationToken:ctx.RequestAborted));
            return Results.Ok(new { rows,total,page=current,pageSize=50 });
        });
        group.MapPost("/material-purchases/legacy-import", async (HttpContext ctx) =>
        {
            var ct=ctx.RequestAborted;
            if (!ctx.Request.HasFormContentType) return Results.BadRequest(new { message="请选择进货明细工作簿。" });
            var form=await ctx.Request.ReadFormAsync(ct);
            var file=form.Files.GetFile("file");
            if (file==null || file.Length==0 || file.Length>50*1024*1024 || Path.GetExtension(file.FileName).ToLowerInvariant() is not (".xls" or ".xlsx"))
                return Results.BadRequest(new { message="请选择不超过 50 MB 的 XLS / XLSX 材料进货明细。" });
            using var stream=new MemoryStream(); await file.CopyToAsync(stream,ct);
            MaterialPurchaseInput parsed;
            try { parsed=MaterialPurchaseImport.Read(stream.ToArray()); }
            catch (Exception ex) when (ex is ExcelDataReader.Exceptions.ExcelReaderException or System.Xml.XmlException or NotSupportedException or FormatException)
            { return Results.BadRequest(new { message="无法读取工作簿，请使用未加密的真实 XLS / XLSX 文件。" }); }
            if (parsed.Errors.Count>0) return Results.Ok(new { ok=false,errors=parsed.Errors.Take(200),errorCount=parsed.Errors.Count,message="整批未导入，请按原行号核对后重试。" });
            var confirmed=form["confirm"]=="true";
            using var db=new NpgsqlConnection(connectionString); await db.OpenAsync(ct);
            await using var tx=await db.BeginTransactionAsync(ct);
            // All writes use this lock; preview follows the same transaction and rolls back.
            await db.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(1610202601)",transaction:tx,cancellationToken:ct));
            var existing=(await db.QueryAsync<MaterialReceipt>(new CommandDefinition(ReceiptSelect+" WHERE receipt_no=ANY(@keys)",new {keys=parsed.Rows.Select(x=>x.ReceiptNo).ToArray()},tx,cancellationToken:ct))).ToDictionary(x=>x.ReceiptNo);
            var conflicts=parsed.Rows.Where(x=>existing.TryGetValue(x.ReceiptNo,out var old)&&!MaterialPurchaseImport.Same(x,old)).ToList();
            if (conflicts.Count>0)
                return Results.Ok(new {ok=false,errorCount=conflicts.Count,errors=conflicts.Take(200).Select(x=>new MaterialPurchaseIssue(x.SourceRow,$"进货单行 {x.ReceiptNo} 已存在但内容不同；请核对，系统未覆盖历史。")),message="整批未导入，发现已导入单据内容冲突。"});
            var pending=parsed.Rows.Where(x=>!existing.ContainsKey(x.ReceiptNo)).ToList();
            var parts=parsed.Rows.Select(x=>x.PartNo).Distinct().ToArray();
            var before=(await db.QueryAsync<MaterialPriceVersion>(new CommandDefinition(PriceSelect+" WHERE part_no=ANY(@parts)",new {parts},tx,cancellationToken:ct))).ToList();
            var sha=Convert.ToHexString(SHA256.HashData(stream.ToArray()));
            if(pending.Count>0)
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO app_material_purchase_receipt
                    (receipt_no,part_no,name,specification,unit,purchase_date,receipt_date,supplier,currency,exchange_rate,
                    quantity,gross_price,net_amount,tax_amount,gross_amount,invoice_type,cost_price,source_file,source_row,file_sha256,imported_by)
                    VALUES(@ReceiptNo,@PartNo,@Name,@Specification,@Unit,@PurchaseDate,@ReceiptDate,@Supplier,@Currency,@ExchangeRate,
                    @Quantity,@GrossPrice,@NetAmount,@TaxAmount,@GrossAmount,@InvoiceType,@CostPrice,@SourceFile,@SourceRow,@FileHash,@UserName)
                    """,pending.Select(x=>new {x.ReceiptNo,x.PartNo,x.Name,x.Specification,x.Unit,x.PurchaseDate,x.ReceiptDate,x.Supplier,x.Currency,x.ExchangeRate,x.Quantity,x.GrossPrice,x.NetAmount,x.TaxAmount,x.GrossAmount,x.InvoiceType,x.CostPrice,x.SourceRow,SourceFile=Path.GetFileName(file.FileName),FileHash=sha,UserName=ctx.User.Identity?.Name ?? ""}),tx,commandTimeout:180,cancellationToken:ct));
            var after=(await db.QueryAsync<MaterialPriceVersion>(new CommandDefinition(PriceSelect+" WHERE part_no=ANY(@parts)",new {parts},tx,cancellationToken:ct))).ToList();
            var oldKeys=before.Select(VersionKey).ToHashSet(); var newKeys=after.Select(VersionKey).ToHashSet();
            var changes=after.Where(x=>!oldKeys.Contains(VersionKey(x))).ToList();
            var retired=before.Count(x=>!newKeys.Contains(VersionKey(x)));
            if(confirmed) await tx.CommitAsync(ct); else await tx.RollbackAsync(ct);
            return Results.Ok(new {ok=true,requiresConfirmation=!confirmed,inputRows=parsed.InputRows,newReceipts=pending.Count,
                skippedRows=parsed.SkippedRows,duplicateRows=existing.Count+parsed.DuplicateRows,priceChanges=changes.Count,retiredVersions=retired,
                specialInvoices=parsed.Rows.Count(x=>x.InvoiceType=="专票"),ordinaryInvoices=parsed.Rows.Count(x=>x.InvoiceType=="普票"),
                parts=parts.Length,changes=changes.Take(100),message=confirmed
                    ? $"已导入 {pending.Count} 条新进货记录，新增或调整 {changes.Count} 个价格版本；同价延续，重复单据跳过。"
                    : $"预检通过：新增 {pending.Count} 条进货记录，新增或调整 {changes.Count} 个价格版本。确认后生效。"});
        });
    }
}
