import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { execFileSync, spawn } from 'node:child_process'

// Use a dedicated PostgreSQL cluster; never connect to the business database.
const root = path.resolve(import.meta.dirname, '..')
const work = path.resolve(root, '../.build/detail-clear-test')
const runtime = path.resolve(root, '../.build/detail-clear-check')
const dotnet = 'D:/mgy/.dotnet/dotnet.exe'
const pg = 'D:/pg/pgsql/bin/'
fs.mkdirSync(work, { recursive: true })
const run = (file, args, options = {}) => execFileSync(file, args, { cwd: work, windowsHide: true, encoding: 'utf8', ...options })
const sql = query => run(pg + 'psql.exe', ['-h', '127.0.0.1', '-p', '55449', '-U', 'postgres', '-d', 'postgres', '-w', '-At', '-v', 'ON_ERROR_STOP=1', '-f', '-'], { input: query, env: { ...process.env, PGCLIENTENCODING: 'UTF8' } }).trim()
const source = fs.readFileSync(root + '/backend/Program.cs', 'utf8')
const endpoint = source.slice(source.indexOf('app.MapPost("/api/detail/clear"'), source.indexOf('app.MapPost("/api/detail/import"'))
const definitions = source.split(/(?=^static )/m)
const helpers = ['QuoteIdent', 'IsDetailDataTable', 'CreateImportBackupAsync'].map(name => {
  const block = definitions.find(block => new RegExp('^static [^\n]*\\b' + name + '\\(').test(block))
  assert.ok(block, name)
  return block.split(/\n(?=app\.|\/\/ =)/)[0].trim()
}).join('\n')
const record = source.match(/record ImportBackupInfo\([\s\S]*?\);/)[0]
fs.writeFileSync(work + '/ClearTest.csproj', `<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>${['Dapper', 'Npgsql', 'FinanceApi'].map(name => `<Reference Include="${name}"><HintPath>${runtime.replaceAll('\\', '/')}/${name}.dll</HintPath></Reference>`).join('')}</ItemGroup></Project>`)
fs.writeFileSync(work + '/Program.cs', `using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Security.Claims;
using Dapper;
using Npgsql;
var builder=WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:55450");
var app=builder.Build();
var module=typeof(SecurityGuard).GetMethod("RequiredModule",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
var request=new DefaultHttpContext().Request; request.Path="/api/detail/clear"; request.Method="POST";
if((string?)module.Invoke(null,[request])!="dataio") throw new Exception("clear must require dataio");
app.Use(async(ctx,next)=>{var role=Uri.UnescapeDataString(ctx.Request.Headers["X-Test-Role"].ToString());ctx.User=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim(ClaimTypes.Name,"clear-test"),new Claim(ClaimTypes.Role,role)},"test"));await next();});
NpgsqlConnection Db()=>new("Host=127.0.0.1;Port=55449;Database=postgres;Username=postgres");
${endpoint}
app.Run();
${helpers}
${record}`)
if (!fs.existsSync(work + '/pgdata/PG_VERSION')) run(pg + 'initdb.exe', ['-D', work + '/pgdata', '-U', 'postgres', '-A', 'trust', '--encoding=UTF8', '--no-locale'])
let server
let databaseStarted = false
const log = fs.openSync(work + '/api.log', 'w')
try {
  run(pg + 'pg_ctl.exe', ['-D', work + '/pgdata', '-l', work + '/postgres.log', '-o', '-p 55449 -h 127.0.0.1', '-w', 'start'], { stdio: 'ignore' })
  databaseStarted = true
  assert.equal(sql("select current_setting('port')"), '55449')
  sql(`DROP TABLE IF EXISTS fact_clear_ref,dim_clear_parent,dim_clear_a,dim_clear_b,app_data_import_log;
    CREATE TABLE dim_clear_a(id text PRIMARY KEY,name text);
    CREATE TABLE dim_clear_b(id text);
    CREATE TABLE dim_clear_parent(id text PRIMARY KEY);
    CREATE TABLE fact_clear_ref(id text REFERENCES dim_clear_parent(id) ON DELETE CASCADE);
    CREATE TABLE app_data_import_log(table_name text,file_name text,file_sha256 text,import_mode text,previous_rows bigint,imported_rows bigint,final_rows bigint,imported_by text,backup_file text);
    INSERT INTO dim_clear_a VALUES('001','原始数据'); INSERT INTO dim_clear_b VALUES('KEEP');
    INSERT INTO dim_clear_parent VALUES('P'); INSERT INTO fact_clear_ref VALUES('P');`)
  fs.writeFileSync(work + '/NuGet.Config', '<configuration><packageSources><clear /></packageSources></configuration>')
  run(dotnet, ['build', work + '/ClearTest.csproj', '-o', work + '/bin', '--configfile', work + '/NuGet.Config'], { stdio: 'pipe' })
  server = spawn(dotnet, [work + '/bin/ClearTest.dll'], { cwd: work, windowsHide: true, stdio: ['ignore', log, log] })
  let ready = false
  for (let i = 0; i < 100; i++) {
    try { await fetch('http://127.0.0.1:55450/'); ready = true; break } catch { await new Promise(resolve => setTimeout(resolve, 200)) }
  }
  assert.ok(ready, 'API starts; see api.log')
  async function clear(table, role = 'admin', confirmation = table) {
    const form = new FormData(); form.set('table', table); form.set('confirm', confirmation)
    const response = await fetch('http://127.0.0.1:55450/api/detail/clear', { method: 'POST', headers: { 'X-Test-Role': encodeURIComponent(role) }, body: form })
    return { status: response.status, data: await response.json() }
  }
  assert.equal((await clear('dim_clear_a', '销售')).status, 403)
  assert.equal((await clear('app_data_import_log')).status, 400)
  assert.equal((await clear('dim_clear_a', 'admin', 'dim_clear_b')).status, 400)
  assert.equal((await clear('dim_missing')).status, 404)
  assert.equal(sql('SELECT count(*) FROM dim_clear_a'), '1')
  const cleared = await clear('dim_clear_a')
  assert.equal(cleared.status, 200, JSON.stringify(cleared.data))
  assert.equal(cleared.data.clearedRows, 1)
  assert.equal(sql('SELECT count(*) FROM dim_clear_a'), '0')
  assert.equal(sql('SELECT id FROM dim_clear_b'), 'KEEP')
  assert.ok(fs.readFileSync(path.join(work, cleared.data.backup.relativePath), 'utf8').includes('001,原始数据'))
  assert.equal(sql("SELECT import_mode||':'||previous_rows||':'||final_rows FROM app_data_import_log"), 'clear:1:0')
  const conflict = await clear('dim_clear_parent')
  assert.equal(conflict.status, 409)
  assert.equal(sql('SELECT count(*) FROM dim_clear_parent'), '1')
  assert.equal(sql('SELECT count(*) FROM fact_clear_ref'), '1', 'No cascading data loss')
  assert.equal(sql('SELECT count(*) FROM app_data_import_log'), '1', 'Failed operation rolls back log')
  fs.renameSync(work + '/import-backups', work + '/saved-backups')
  fs.writeFileSync(work + '/import-backups', 'simulate unavailable backup directory')
  try {
    assert.equal((await clear('dim_clear_b')).status, 500)
    assert.equal(sql('SELECT id FROM dim_clear_b'), 'KEEP', 'Backup failure preserves data')
  } finally {
    fs.unlinkSync(work + '/import-backups'); fs.renameSync(work + '/saved-backups', work + '/import-backups')
  }
  assert.equal((await clear('dim_clear_b', '成本会计')).status, 200)
  assert.equal((await clear('dim_clear_b', '财务总监')).status, 200, 'Empty tables can be cleared')
  console.log('PASS clear: permission, confirmation, table validation, backup, audit, current table only, foreign-key rollback, backup failure, empty table')
} finally {
  if (server && server.exitCode === null) {
    const exited = new Promise(resolve => server.once('exit', resolve))
    server.kill(); await exited
  }
  fs.closeSync(log)
  if (databaseStarted) run(pg + 'pg_ctl.exe', ['-D', work + '/pgdata', '-m', 'fast', '-w', 'stop'])
}
