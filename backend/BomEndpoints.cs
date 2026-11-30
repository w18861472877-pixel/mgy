using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

public static class BomEndpoints
{
    public static void MapBomEndpoints(this WebApplication app, string connectionString)
    {
        var group = app.MapGroup("/api/bom");
        group.AddEndpointFilter(async (context, next) =>
        {
            if (DataScopeGuard.Current(context.HttpContext).Kind != DataScopeKind.All)
                return Results.Json(new { message = "BOM 基础数据暂未区分厂区，请使用拥有全部数据范围的账号。" }, statusCode: 403);
            var http = context.HttpContext;
            if (!HttpMethods.IsGet(http.Request.Method) && !http.User.IsInRole("admin") && !http.User.IsInRole("成本会计"))
                return Results.Json(new { message = "无权维护 BOM 数据" }, statusCode: 403);
            try { return await next(context); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (Microsoft.VisualBasic.FileIO.MalformedLineException) { return Results.BadRequest(new { message = "CSV 引号或列格式错误，请重新导出后导入。" }); }
            catch (ExcelDataReader.Exceptions.HeaderException) { return Results.BadRequest(new { message = "无法读取 Excel 文件，请检查文件格式。" }); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            { return Results.Json(new { message = "BOM 数据表尚未安装，请先由数据库管理员执行 BOM 数据库迁移。" }, statusCode: 503); }
        });
        group.MapBomCost(connectionString);
        group.MapMaterialPurchases(connectionString);
        group.MapGet("/template", () => Results.File(Encoding.UTF8.GetBytes("\uFEFF" + string.Join(',', BomImport.Headers) + "\r\n"), "text/csv; charset=utf-8", "BOM导入模板.csv"));
        group.MapGet("/versions", async (HttpContext ctx, string? search, int? page) =>
        {
            using var db = new NpgsqlConnection(connectionString);
            var filter = (search ?? "").Trim();
            var currentPage = Math.Clamp(page ?? 1, 1, 1000000);
            const string where = "WHERE (@search='' OR strpos(lower(part_no),lower(@search))>0 OR strpos(lower(product_name),lower(@search))>0)";
            var args = new { search = filter, offset = (currentPage - 1) * 50 };
            var total = await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT count(*) FROM app_bom_version " + where, args, cancellationToken: ctx.RequestAborted));
            var rows = await db.QueryAsync(new CommandDefinition("""
                SELECT id,part_no AS "partNo",product_name AS name,version,status,
                    jsonb_array_length(lines) AS "lineCount",source_file AS "sourceFile",created_by AS "createdBy",
                    to_char(created_at AT TIME ZONE 'Asia/Shanghai','YYYY-MM-DD HH24:MI:SS') AS "createdAt"
                FROM app_bom_version
                """ + " " + where + " ORDER BY created_at DESC,id DESC LIMIT 50 OFFSET @offset", args, cancellationToken: ctx.RequestAborted));
            return Results.Ok(new { rows, total, page = currentPage, pageSize = 50 });
        });
        group.MapGet("/versions/{id:long}", async (HttpContext ctx, long id) =>
        {
            using var db = new NpgsqlConnection(connectionString);
            var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT lines::text FROM app_bom_version WHERE id=@id", new { id }, cancellationToken: ctx.RequestAborted));
            return json == null ? Results.NotFound(new { message = "BOM 版本不存在" }) : Results.Ok(JsonSerializer.Deserialize<List<BomLine>>(json));
        });
        group.MapGet("/versions/{id:long}/export", async (HttpContext ctx, long id) =>
        {
            using var db = new NpgsqlConnection(connectionString);
            var json = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT lines::text FROM app_bom_version WHERE id=@id", new { id }, cancellationToken: ctx.RequestAborted));
            if (json == null) return Results.NotFound(new { message = "BOM 版本不存在" });
            return Results.File(Encoding.UTF8.GetBytes(BomImport.Export(JsonSerializer.Deserialize<List<BomLine>>(json)!)), "text/csv; charset=utf-8", $"BOM版本-{id}.csv");
        });
        group.MapPost("/versions/{id:long}/status", async (HttpContext ctx, long id, BomStatusRequest input) =>
        {
            if (input.Status is not ("草稿" or "已归档")) return Results.BadRequest(new { message = "状态只能为草稿或已归档" });
            using var db = new NpgsqlConnection(connectionString);
            var changed = await db.ExecuteAsync(new CommandDefinition("UPDATE app_bom_version SET status=@Status,updated_at=now(),updated_by=@user WHERE id=@id",
                new { input.Status, id, user = ctx.User.Identity?.Name ?? "" }, cancellationToken: ctx.RequestAborted));
            return changed == 0 ? Results.NotFound(new { message = "BOM 版本不存在" }) : Results.Ok(new { ok = true });
        });
        group.MapPost("/import", async (HttpContext ctx) =>
        {
            var ct = ctx.RequestAborted;
            if (!ctx.Request.HasFormContentType) return Results.BadRequest(new { message = "请选择 BOM 文件" });
            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0 || file.Length > 20 * 1024 * 1024)
                return Results.BadRequest(new { message = "请选择不超过 20 MB 的 BOM 文件" });
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var result = BomImport.Read(buffer.ToArray(), file.FileName);
            if (result.Errors.Count > 0)
                return Results.Ok(new { ok = false, errors = result.Errors, inputRows = result.InputRows, message = "整批未导入。请按源文件行号修正后重试（最多显示 200 条错误）。" });
            var confirmed = form["confirm"].ToString() == "true";
            using var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(ct);
            // Serialize version allocation and duplicate checks, including concurrent uploads.
            if (confirmed) await db.ExecuteAsync(new CommandDefinition("LOCK TABLE app_bom_version IN SHARE ROW EXCLUSIVE MODE", transaction: tx, cancellationToken: ct));
            var existing = (await db.QueryAsync<(string PartNo, string Hash)>(new CommandDefinition(
                "SELECT part_no,content_hash FROM app_bom_version WHERE part_no=ANY(@parts)", new { parts = result.Documents.Select(x => x.PartNo).ToArray() }, tx, cancellationToken: ct)))
                .ToHashSet();
            var pending = result.Documents.Where(x => !existing.Contains((x.PartNo, x.Hash))).ToList();
            if (confirmed)
            {
                foreach (var doc in pending)
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO app_bom_version(part_no,product_name,version,lines,content_hash,source_file,created_by)
                        SELECT @PartNo,@Name,COALESCE(MAX(version),0)+1,CAST(@lines AS jsonb),@Hash,@file,@user
                        FROM app_bom_version WHERE part_no=@PartNo
                        """, new { doc.PartNo, doc.Name, doc.Hash, lines = JsonSerializer.Serialize(doc.Lines), file = Path.GetFileName(file.FileName), user = ctx.User.Identity?.Name ?? "" }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
            }
            else await tx.RollbackAsync(ct);
            var skipped = result.DuplicateDocuments + result.Documents.Count - pending.Count;
            return Results.Ok(new { ok = true, requiresConfirmation = !confirmed, inputRows = result.InputRows,
                imported = confirmed ? pending.Count : 0, pending = pending.Count, skipped,
                documents = pending.Take(100).Select(x => new { x.PartNo, x.Name, lineCount = x.Lines.Count }),
                message = confirmed ? $"已新增 {pending.Count} 个 BOM 草稿版本，相同内容跳过 {skipped} 个。" : $"校验通过，将新增 {pending.Count} 个草稿版本，相同内容跳过 {skipped} 个。数据库尚未修改。" });
        });
    }
}
public sealed record BomStatusRequest(string Status);
