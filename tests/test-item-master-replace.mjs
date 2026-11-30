import fs from 'node:fs'
import path from 'node:path'
import { execFileSync } from 'node:child_process'

const root = path.resolve(import.meta.dirname, '..')
const work = path.resolve(root, '../.build/item-master-replace-test')
const runtime = process.env.FINANCE_TEST_RUNTIME || path.resolve(root, 'backend/bin/Release/net10.0')
fs.mkdirSync(work, { recursive: true })
fs.writeFileSync(work + '/Test.csproj', `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" />${['FinanceApi','Dapper','Npgsql'].map(n=>`<Reference Include="${n}"><HintPath>${runtime.replaceAll('\\','/')}/${n}.dll</HintPath></Reference>`).join('')}</ItemGroup></Project>`)
fs.writeFileSync(work + '/Program.cs', String.raw`
using Dapper;
using Npgsql;
using Microsoft.Extensions.Configuration;
var config = new ConfigurationBuilder().AddJsonFile(args[0]).Build();
await using var db = new NpgsqlConnection(DatabaseConnectionResolver.Resolve(config.GetConnectionString("Pg"), config));
await db.OpenAsync();
await using var tx = await db.BeginTransactionAsync();
await db.ExecuteAsync("""
 CREATE TEMP TABLE dim_item_master (LIKE public.dim_item_master INCLUDING ALL) ON COMMIT DROP;
 CREATE TEMP TABLE fact_inventory_aging ("品号" text,"仓库" text,"仓库名称" text) ON COMMIT DROP;
 INSERT INTO dim_item_master ("品号","品名","品号类别编码","品号类别名称","存货分类") VALUES
 ('KEEP','历史保留','30','成品','成品'),('UPDATE','旧名称','30','成品','成品'),
 ('DROP','未引用','30','成品','成品'),('WAREHOUSE','带仓库','30','成品','成品');
 INSERT INTO fact_inventory_aging VALUES (' KEEP ',NULL,NULL),('KEEP','',''),('UPDATE',' ',' '),('WAREHOUSE','A','成品库');
 SAVEPOINT fixtures;
 """,transaction:tx);
void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
string[] headers=["品号","品名","品号类别编码","品号类别名称","存货分类"];
var csv=string.Join(',',headers)+"\r\nUPDATE,新名称,30,成品,成品\r\nNEW,新增,10,原材料,原材料\r\n";
var kept=await ItemMasterImport.ReplaceAsync(db,tx,headers,csv,default);
Check(kept==1,"one referenced missing item retained even with repeated aging snapshots");
Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM dim_item_master",transaction:tx)==3,"new + updated + retained, unreferenced and warehouse-only items removed");
Check(await db.ExecuteScalarAsync<string>("SELECT \"品名\" FROM dim_item_master WHERE \"品号\"='UPDATE'",transaction:tx)=="新名称","uploaded item replaces old attributes");
Check(await db.ExecuteScalarAsync<string>("SELECT \"品名\" FROM dim_item_master WHERE \"品号\"='KEEP'",transaction:tx)=="历史保留","retained item preserves old attributes");
await db.ExecuteAsync("ROLLBACK TO SAVEPOINT fixtures",transaction:tx);
Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM dim_item_master",transaction:tx)==4,"rollback restores all original rows");
await db.ExecuteAsync("CREATE TEMP TABLE batch_item_test (LIKE dim_item_master INCLUDING ALL) ON COMMIT DROP; INSERT INTO batch_item_test SELECT * FROM dim_item_master WHERE \"品号\"='UPDATE'",transaction:tx);
kept=await ItemMasterImport.PreserveReferencedAsync(db,tx,"batch_item_test",default);
Check(kept==1 && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM batch_item_test",transaction:tx)==2,"batch import retains the same missing referenced item");
Check(await ItemMasterImport.PreserveReferencedAsync(db,tx,"batch_item_test",default)==0,"preservation is idempotent");
await db.ExecuteAsync("ROLLBACK TO SAVEPOINT fixtures",transaction:tx);
kept=await ItemMasterImport.ReplaceAsync(db,tx,headers,string.Join(',',headers)+"\r\n",default);
Check(kept==2 && await db.ExecuteScalarAsync<int>("SELECT count(*) FROM dim_item_master",transaction:tx)==2,"header-only replace preserves all referenced items");
await tx.RollbackAsync();
Console.WriteLine("All tests used temporary tables and rolled back; business tables unchanged");
`)
execFileSync('D:/mgy/.dotnet/dotnet.exe', ['run','--project',work+'/Test.csproj','--',root+'/backend/appsettings.json'], {stdio:'inherit',windowsHide:true})
