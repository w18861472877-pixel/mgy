using System.Text;
using Dapper;
using Npgsql;
public static class MaterialUnitPriceEndpoints
{
    public static void MapMaterialUnitPrices(this RouteGroupBuilder group, string connectionString)
    {
        group.MapGet("/material-prices/template",()=>Results.File(Encoding.UTF8.GetBytes("\uFEFF"+string.Join(',',MaterialUnitPriceImport.Headers)+"\r\n"),"text/csv; charset=utf-8","材料单价模板.csv"));
        group.MapGet("/material-prices/export",async(HttpContext ctx,string? search,bool? history)=> {
            using var db=new NpgsqlConnection(connectionString);
            var rows=await db.QueryAsync<MaterialPriceVersion>(new CommandDefinition(MaterialPurchaseEndpoints.PriceSelect+"""
                 WHERE (@history OR (effective_from<=CURRENT_DATE AND (effective_to IS NULL OR effective_to>CURRENT_DATE)))
                 AND (@search='' OR strpos(lower(part_no),lower(@search))>0 OR strpos(lower(name),lower(@search))>0)
                 ORDER BY part_no,unit,effective_from
                """,new {search=(search??"").Trim(),history=history??false},cancellationToken:ctx.RequestAborted));
            string Cell(string value) => BomImport.Cell(System.Text.RegularExpressions.Regex.IsMatch(value,@"^\s*[=+@-]|^[\t\r\n]") ? "'"+value : value);
            var csv=new StringBuilder("\uFEFF"+string.Join(',',MaterialUnitPriceImport.Headers)+"\r\n");
            foreach(var row in rows) csv.Append(string.Join(',',new[] {row.PartNo,row.Name,row.Specification,row.Unit,row.CostPrice.ToString(System.Globalization.CultureInfo.InvariantCulture),row.EffectiveFrom,row.EffectiveTo??""}.Select(Cell))).Append("\r\n");
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()),"text/csv; charset=utf-8","材料单价查询结果.csv");
        });
        group.MapPost("/material-purchases/import",async(HttpContext ctx)=> {
            var ct=ctx.RequestAborted;
            if(!ctx.Request.HasFormContentType) return Results.BadRequest(new {message="请选择材料单价文件。"});
            var form=await ctx.Request.ReadFormAsync(ct); var file=form.Files.GetFile("file");
            if(file==null || file.Length==0) return Results.BadRequest(new {message="请选择非空的材料单价文件。"});
            if(file.Length>50*1024*1024) return Results.BadRequest(new {message=$"文件大小为 {file.Length / 1024m / 1024m:F2} MB，超过50 MB限制。"});
            if(Path.GetExtension(file.FileName).ToLowerInvariant() is not (".csv" or ".xls" or ".xlsx")) return Results.BadRequest(new {message="文件格式不支持，请选择 CSV / XLS / XLSX 材料单价文件。"});
            using var buffer=new MemoryStream(); await file.CopyToAsync(buffer,ct);
            var mode=form["mode"].ToString();
            if(mode=="") mode="append";
            if(mode is not ("append" or "replace")) return Results.BadRequest(new {message="导入方式必须为追加或覆盖。"});
            var rows=MaterialUnitPriceImport.Read(buffer.ToArray(),file.FileName,mode=="append");
            var confirmed=form["confirm"]=="true";
            using var db=new NpgsqlConnection(connectionString); await db.OpenAsync(ct);
            await using var tx=await db.BeginTransactionAsync(ct);
            await db.ExecuteAsync(new CommandDefinition("SELECT pg_advisory_xact_lock(1610202601)",transaction:tx,cancellationToken:ct));
            var existing=(await db.QueryAsync<MaterialUnitPrice>(new CommandDefinition("""
                SELECT part_no AS PartNo,name,specification,unit,cost_price AS CostPrice,effective_from AS EffectiveFrom,effective_to AS EffectiveTo,source_row AS SourceRow
                FROM app_material_unit_price WHERE part_no=ANY(@parts)
                """,new {parts=rows.Select(x=>x.PartNo).Distinct().ToArray()},tx,cancellationToken:ct))).ToList();
            var pending=rows;
            var duplicates=0;
            if(mode=="append") {
                var plan=MaterialUnitPriceImport.Append(existing,rows);
                var byKey=existing.ToDictionary(x=>(x.PartNo,x.Unit,x.EffectiveFrom));
                var keys=byKey.Keys.ToHashSet();
                pending=plan.Where(x=>!keys.Contains((x.PartNo,x.Unit,x.EffectiveFrom))).ToList();
                duplicates=rows.Count-pending.Count;
                var updates=plan.Where(x=>keys.Contains((x.PartNo,x.Unit,x.EffectiveFrom)) && byKey[(x.PartNo,x.Unit,x.EffectiveFrom)].EffectiveTo!=x.EffectiveTo).ToList();
                if(updates.Count>0) await db.ExecuteAsync(new CommandDefinition("UPDATE app_material_unit_price SET effective_to=@EffectiveTo WHERE part_no=@PartNo AND unit=@Unit AND effective_from=@EffectiveFrom",updates,tx,cancellationToken:ct));
            }
            if(mode=="replace") foreach(var key in rows.Select(x=>new {x.PartNo,x.Unit}).Distinct())
                await db.ExecuteAsync(new CommandDefinition("DELETE FROM app_material_unit_price WHERE part_no=@PartNo AND unit=@Unit",key,tx,cancellationToken:ct));
            if(pending.Count>0) await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO app_material_unit_price(part_no,name,specification,unit,cost_price,effective_from,effective_to,source_file,source_row)
                VALUES(@PartNo,@Name,@Specification,@Unit,@CostPrice,@EffectiveFrom,@EffectiveTo,@SourceFile,@SourceRow)
                """,pending.Select(x=>new {x.PartNo,x.Name,x.Specification,x.Unit,x.CostPrice,x.EffectiveFrom,x.EffectiveTo,x.SourceRow,SourceFile=Path.GetFileName(file.FileName)}),tx,cancellationToken:ct));
            if(confirmed) await tx.CommitAsync(ct); else await tx.RollbackAsync(ct);
            return Results.Ok(new {ok=true,requiresConfirmation=!confirmed,inputRows=rows.Count,mode,newRows=pending.Count,duplicateRows=duplicates,parts=rows.Select(x=>x.PartNo).Distinct().Count(),changes=rows.Take(100).Select(x=>new {x.PartNo,x.Unit,x.CostPrice,invoiceType="模板单价",effectiveFrom=x.EffectiveFrom.ToString("yyyy-MM-dd")}),message=confirmed?$"已{(mode=="append"?"追加":"覆盖")}导入 {pending.Count} 条材料单价，跳过 {duplicates} 条重复记录。":$"预检通过：{(mode=="append"?"追加新价格并保留历史":"替换文件内品号及单位的全部模板版本")}，新增或导入 {pending.Count} 条，重复跳过 {duplicates} 条。确认后生效。"});
        });
    }
}
