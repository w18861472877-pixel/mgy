using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Npgsql;

public static class BomCostEndpoints
{
    public static void MapBomCost(this RouteGroupBuilder group, string connectionString)
    {
        group.MapGet("/versions/{id:long}/cost", async (HttpContext context, long id, string? date, string? taxBasis) =>
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var asOf) || asOf.Year < 1900)
                return Results.BadRequest(new { message = "请提供有效核价日期（YYYY-MM-DD，1900 年起）" });
            if (taxBasis != null && taxBasis != "purchase") return Results.BadRequest(new { message = "材料已改为采购进货取价，请刷新页面后重试。" });
            taxBasis = "purchase";
            var ct = context.RequestAborted;
            using var db = new NpgsqlConnection(connectionString);
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY", transaction: tx, cancellationToken: ct));
            var version = await db.QuerySingleOrDefaultAsync<BomCostVersion>(new CommandDefinition("SELECT id,part_no AS PartNo,product_name AS Name,version,lines::text AS Lines FROM app_bom_version WHERE id=@id", new { id }, tx, cancellationToken: ct));
            if (version == null) return Results.NotFound(new { message = "BOM 版本不存在" });
            var lines = JsonSerializer.Deserialize<List<BomLine>>(version.Lines) ?? [];
            BomCostData data;
            try { data = await ReadDataAsync(db, tx, lines.Select(x => x.PartNo).Distinct().ToArray(), lines.Select(x => x.Name).Distinct().ToArray(), ct); }
            catch (DataException) { return Results.BadRequest(new { message = "基础数据存在不可读取的数字，请检查价格、工时或重量的异常值和数值范围。" }); }
            BomCostResult cost;
            try { cost = BomCostCalculator.Calculate(lines, data, asOf, taxBasis); }
            catch (OverflowException) { return Results.BadRequest(new { message = "用量或金额超出可计算范围，请检查 BOM 数量和基础单价。" }); }
            return Results.Ok(new { versionId = version.Id, version.PartNo, version.Name, version.Version, date, taxBasis,
                cost.Complete, cost.Total, cost.Categories, cost.Lines, cost.Issues, cost.Notes });
        });
    }

    // One snapshot prevents mixing quotations or hours changed during the calculation.
    public static async Task<BomCostData> ReadDataAsync(NpgsqlConnection db, NpgsqlTransaction tx, string[] parts, string[] names, CancellationToken ct = default)
    {
        using var result = await db.QueryMultipleAsync(new CommandDefinition("""
            SELECT part_no AS PartNo,unit,cost_price AS Price,effective_from::text AS EffectiveFrom,
                effective_to::text AS EffectiveTo,receipt_no AS ReceiptNo,supplier,invoice_type AS InvoiceType,
                gross_price AS GrossPrice,source_file AS SourceFile,source_row AS SourceRow
            FROM app_material_cost_price WHERE part_no=ANY(@parts);
            SELECT "元件品号" AS PartNo,"工序" AS ProcessName,"单位工时" AS Hours,"工序编号" AS ProcessCode FROM dim_standard_hours WHERE "元件品号"=ANY(@parts);
            SELECT "工艺编号" AS ProcessCode,"项目名称" AS ProcessName,"人工类别" AS Category,"单位" AS Unit,"单价" AS Price,
                "生效日期"::text AS EffectiveFrom,"失效日期"::text AS EffectiveTo FROM dim_labor_rate;
            SELECT "品号" AS PartNo,"工艺编号" AS ProcessCode,"项目名称" AS ProcessName,"工艺类型" AS Type FROM dim_item_route WHERE "品号"=ANY(@parts);
            SELECT "工艺编号"::text AS ProcessCode,"项目名称" AS ProcessName,"委外供应商" AS Supplier,"品名" AS Name,"计价方式" AS Method,
                "单位" AS Unit,"单价" AS Price,"生效日期" AS EffectiveFrom,"失效日期" AS EffectiveTo,"价格版本" AS Version,"状态" AS Status FROM dim_outsourcing_price;
            SELECT "品号" AS PartNo,"品名" AS Name,"重量" AS Weight,"单位" AS Unit,"状态" AS Status FROM dim_outsourcing_weight
                WHERE "品号"=ANY(@parts) OR "品名"=ANY(@names);
            """, new { parts, names }, tx, cancellationToken: ct));
        return new BomCostData
        {
            Materials = (await result.ReadAsync<BomMaterialPrice>()).ToList(),
            Hours = (await result.ReadAsync<BomHours>()).ToList(),
            Rates = (await result.ReadAsync<BomLaborRate>()).ToList(),
            Routes = (await result.ReadAsync<BomRoute>()).ToList(),
            Outsourcing = (await result.ReadAsync<BomOutsourcePrice>()).ToList(),
            Weights = (await result.ReadAsync<BomWeight>()).ToList()
        };
    }
    public sealed record BomCostVersion(long Id, string PartNo, string Name, int Version, string Lines);
}
