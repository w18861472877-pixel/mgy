using Dapper;
using Npgsql;

public static class ItemMasterImport
{
    public static Task<int> PreserveReferencedAsync(NpgsqlConnection db, NpgsqlTransaction tx, string staged,
        CancellationToken ct) => db.ExecuteAsync(new CommandDefinition($"""
        INSERT INTO {staged}
        SELECT m.* FROM dim_item_master m
        WHERE m."品号" IN (
            SELECT btrim(a."品号") FROM fact_inventory_aging a
            WHERE COALESCE(btrim(a."仓库"),'')='' AND COALESCE(btrim(a."仓库名称"),'')='')
          AND NOT EXISTS (SELECT 1 FROM {staged} s WHERE s."品号"=m."品号")
        """, transaction: tx, cancellationToken: ct));

    public static async Task<int> ReplaceAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        IReadOnlyList<string> columns, string csv, CancellationToken ct)
    {
        // Keep the old classifications needed by historical warehouse-free aging snapshots.
        await db.ExecuteAsync(new CommandDefinition("""
            LOCK TABLE dim_item_master IN ACCESS EXCLUSIVE MODE;
            CREATE TEMP TABLE item_master_import (LIKE dim_item_master INCLUDING ALL) ON COMMIT DROP
            """, transaction: tx, cancellationToken: ct));
        var fields = string.Join(',', columns.Select(column => "\"" + column.Replace("\"", "\"\"") + "\""));
        await using (var writer = await db.BeginTextImportAsync(
            $"COPY item_master_import ({fields}) FROM STDIN WITH (FORMAT csv, HEADER true, NULL '')", ct))
            await writer.WriteAsync(csv.AsMemory(), ct);
        var preserved = await PreserveReferencedAsync(db, tx, "item_master_import", ct);
        await db.ExecuteAsync(new CommandDefinition("""
            TRUNCATE TABLE dim_item_master;
            INSERT INTO dim_item_master SELECT * FROM item_master_import
            """, transaction: tx, cancellationToken: ct));
        return preserved;
    }
}
