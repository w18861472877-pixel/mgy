import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { execFileSync } from 'node:child_process'

const root = path.resolve(import.meta.dirname, '..')
const work = path.resolve(root, '../.build/production-headcount/test')
const source = fs.readFileSync(path.join(root, 'backend/Program.cs'), 'utf8')
const query = source.match(/QueryAsync<PayrollProductionRow>\(@"([\s\S]*?)"\)\)\.ToList\(\);/)[1]
const month = source.slice(source.indexOf('        string? PayrollMonth('), source.indexOf('        var packagingByMonth ='))
const helpers = source.slice(source.indexOf('static List<string> PeriodParts('), source.indexOf('static string? ResolveAvailablePeriod('))
const record = source.match(/^record PayrollProductionRow\(.*$/m)[0]
const view = fs.readFileSync(path.join(root, 'frontend/src/views/Production.vue'), 'utf8')
assert(view.includes('allocation.headcountByMonth') && view.includes('packagingAllocation.headcountByMonth'))
fs.mkdirSync(work, { recursive: true })
fs.writeFileSync(path.join(work, 'Test.csproj'), `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit></PropertyGroup>
  <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" />
    ${['FinanceApi', 'Dapper', 'Npgsql'].map(name => `<Reference Include="${name}"><HintPath>${path.resolve(work, '../backend', name + '.dll')}</HintPath></Reference>`).join('\n')}
  </ItemGroup>
</Project>`)
fs.writeFileSync(path.join(work, 'Program.cs'), `
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Microsoft.Extensions.Configuration;
var config = new ConfigurationBuilder().AddJsonFile(args[0]).AddEnvironmentVariables().Build();
await using var db = new NpgsqlConnection(DatabaseConnectionResolver.Resolve(config.GetConnectionString("Pg"), config));
await db.OpenAsync();
await using var tx = await db.BeginTransactionAsync();
await db.ExecuteAsync("""
CREATE TEMP TABLE fact_payroll (LIKE public.fact_payroll) ON COMMIT DROP;
INSERT INTO fact_payroll ("月份","分组","归集","用工性质","人数") VALUES
 ('2026-09',' 机加组 ','生产-直接人工 ','正式员工',10),
 ('2026-09','机加组','生产-直接人工','正式员工',2),
 ('2026-09','机加组','生产-直接人工','劳务派遣',3),
 ('9月','机加组','生产-直接人工','',4),
 ('2026-09','包装组','生产-直接人工','正式员工',7),
 ('2026-09','包装组','生产-直接人工','劳务派遣',5),
 ('2026-09','机加组','制费-间接人工','正式员工',90),
 ('2026-09','包装组','制费-间接人工','正式员工',80),
 ('2026-09','其他组','生产-直接人工','正式员工',70),
 ('2026-09','包装组','生产-直接人工','正式员工',NULL),
 ('2026/8','机加组','生产-直接人工','正式员工',8),
 ('202608','包装组','生产-直接人工','正式员工',6),
 ('2025-09','机加组','生产-直接人工','正式员工',1);
""", transaction: tx);
var payrollProductionRows = (await db.QueryAsync<PayrollProductionRow>(@"${query}", transaction: tx)).ToList();
void Verify(string period, string? payrollFallbackYear, (string Ym, long Machining, long Packaging)[] expected)
{
${month}
    var actual = payrollHeadcountByMonth.Select(x => (x.ym, x.machining, x.packaging)).ToArray();
    if (!actual.SequenceEqual(expected)) throw new Exception("Monthly headcount mismatch: " + period);
}
Verify("2026-09", "2026", [("2026-09",19,12)]);
Verify("2026-08,2026-09", "2026", [("2026-08",8,6),("2026-09",19,12)]);
Verify("2026", "2026", [("2026-08",8,6),("2026-09",19,12)]);
Verify("2025-09,2026-09", null, [("2025-09",1,0),("2026-09",15,12)]);
Verify("2026-10", "2026", []);
Verify("all", null, [("2025-09",1,0),("2026-08",8,6),("2026-09",15,12)]);
await tx.RollbackAsync();
Console.WriteLine("PASS: direct labor only; all employment types; null counts; month aliases; single/multiple/year/empty periods; ambiguous years excluded; monthly counts never added across months.");
${helpers}
${record}
`)
const dotnet = path.resolve(root, '../.dotnet/dotnet.exe')
execFileSync(dotnet, ['restore', path.join(work, 'Test.csproj'), '--source', work], { stdio: 'inherit', windowsHide: true })
execFileSync(dotnet, ['run', '--no-restore', '--project', path.join(work, 'Test.csproj'), '--', path.join(root, 'backend/appsettings.json')], { stdio: 'inherit', windowsHide: true })
