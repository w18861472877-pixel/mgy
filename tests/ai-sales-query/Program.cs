using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Microsoft.Extensions.Configuration;

if (args.Length != 2) throw new ArgumentException("Usage: test <appsettings.json> <SKILL.md>");
var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(args[0])).AddEnvironmentVariables().Build();
var connectionString = DatabaseConnectionResolver.Resolve(config.GetConnectionString("Pg"), config);
await using var db = new NpgsqlConnection(connectionString);
await db.OpenAsync();
// Use the actual runtime identity. Never run the security initializer as a superuser in this test.
if (await db.ExecuteScalarAsync<bool>("SELECT rolsuper OR rolcreaterole FROM pg_roles WHERE rolname=current_user"))
    throw new Exception("Run with the restricted runtime connection, not a database administrator.");
var tool = new AiScopedDataTools(connectionString);
void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
var all = new DataScopePolicy(DataScopeKind.All, "全部厂区 / 全部事业部");
Check((await tool.ListTablesAsync(all)).Contains("vw_sales_profit_base"), "Unified view missing from discovery");
Check(!(await tool.GetSchemaAsync("vw_sales_profit_base", all)).StartsWith("ERROR"), "Unified view schema unavailable");
foreach (var company in new[] { "机加生产部", "工装组", "时氪", "__nonexistent_company_test__" })
{
    var policy = new DataScopePolicy(DataScopeKind.Company, company, company);
    var result = await tool.RunSqlAsync("SELECT count(*) AS n FROM vw_sales_profit_base", policy);
    Check(!result.StartsWith("ERROR"), result);
    using var rows = JsonDocument.Parse(result);
    var actual = rows.RootElement.GetProperty("data")[0].GetProperty("n").GetInt64();
    var expected = await db.ExecuteScalarAsync<long>("SELECT count(*) FROM public.vw_sales_profit_base WHERE \"公司\"=@company", new { company });
    Check(actual == expected, "Company isolation mismatch");
}
foreach (var policy in new[] { new DataScopePolicy(DataScopeKind.Site, "丹阳厂区", "丹阳"), new DataScopePolicy(DataScopeKind.SummaryOnly, "仅查看汇总") })
{
    Check(!(await tool.ListTablesAsync(policy)).Contains("vw_sales_profit_base"), "Unsupported scope gained access");
    Check((await tool.RunSqlAsync("SELECT count(*) FROM vw_sales_profit_base", policy)).StartsWith("ERROR"), "Unsupported scope query succeeded");
}
Check((await tool.RunSqlAsync("DELETE FROM fact_sales", all)).StartsWith("ERROR"), "Write guard weakened");
Check((await tool.RunSqlAsync("SELECT count(*) FROM public.vw_sales_profit_base", all)).StartsWith("ERROR"), "Schema escape allowed");
var skill = File.ReadAllText(args[1]);
var sqlBlock = Regex.Matches(skill, @"```sql\s*\n([\s\S]*?)\n\s*```")
    .Select(m => m.Groups[1].Value.Trim()).First(s => s.StartsWith("CASE"));
var monthSql = sqlBlock.Replace("\"日期列\"", "v");
var resultDates = await tool.RunSqlAsync($"SELECT v, {monthSql} AS ym FROM (VALUES ('202601'),('2026-1'),('2026-1-1'),('2026-01-31'),('2026-1-1 12:00'),('2026-1-1T12:00'),('2026-1T12:00'),('2026-10-1'),('2026-13-1'),('bad'),(NULL)) t(v)", all);
Check(!resultDates.StartsWith("ERROR"), resultDates);
using var dates = JsonDocument.Parse(resultDates);
var actualDates = dates.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("ym").GetString()).ToArray();
Check(actualDates.SequenceEqual(new string?[] { "2026-01", "2026-01", "2026-01", "2026-01", "2026-01", "2026-01", "2026-01", "2026-10", null, null, null }), "Date normalization mismatch");
var sales = await tool.RunSqlAsync("SELECT count(*) AS n, SUM(\"有效销售收入\") AS revenue FROM vw_sales_profit_base", all);
Check(!sales.StartsWith("ERROR"), sales);
Console.WriteLine("PASS: view discovery/schema/query; four company scopes; site/summary denials; write/schema guards; 11 date formats");
