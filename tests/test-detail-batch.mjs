import assert from 'node:assert/strict'
import fs from 'node:fs'
import { execFileSync } from 'node:child_process'
import { createRequire } from 'node:module'
const require = createRequire(new URL('../frontend/package.json', import.meta.url))
const JSZip = createRequire(require.resolve('pptxgenjs'))('jszip')
const base = 'http://127.0.0.1:55440/api/detail'
function sql(query) { return execFileSync('D:/pg/pgsql/bin/psql.exe', ['-h','127.0.0.1','-p','55439','-U','postgres','-d','postgres','-w','-At','-v','ON_ERROR_STOP=1','-f','-'], { encoding:'utf8', input:query, env:{...process.env, PGCLIENTENCODING:'UTF8'} }).trim() }
assert.equal(sql('select current_setting(\'port\')'), '55439', 'Only isolated test database')
sql(`CREATE TABLE dim_batch_a(id text PRIMARY KEY, name text NOT NULL, amount numeric CHECK(amount>=0));
CREATE TABLE dim_batch_b(id text, name text);
CREATE TABLE dim_labor_activity("工时去向编码" text PRIMARY KEY, "工时去向" text);
CREATE TABLE fact_batch_reference(id text REFERENCES dim_labor_activity("工时去向编码"));
CREATE TABLE app_data_import_log(id bigserial PRIMARY KEY,table_name text,file_name text,file_sha256 text,import_mode text,previous_rows bigint,imported_rows bigint,final_rows bigint,imported_by text,backup_file text);
INSERT INTO dim_batch_a VALUES ('001','原名',10);
INSERT INTO dim_batch_b VALUES ('B1','原表');
INSERT INTO dim_labor_activity VALUES ('KEEP','原去向');
INSERT INTO fact_batch_reference VALUES ('KEEP');`)
async function post(files, confirm = false, mode = 'replace', admin = true) {
  const form = new FormData(); form.set('mode',mode); form.set('confirm',String(confirm))
  for (const [name, content] of files) form.append('files',new Blob([content]),name)
  const response = await fetch(base+'/batch-import',{method:'POST',headers: admin ? {'X-Test-Admin':'yes'} : {},body:form})
  const data = await response.json()
  return { status:response.status,data }
}
const inputs = [['dim_batch_a.csv','id,name,amount\r\n001,"新名,带""引号""\n换行",12\r\n002,"",0\r\n'],['dim_batch_b.csv','id,name\r\nB2,新行\r\n'],['dim_labor_activity.csv','工时去向编码,工时去向\r\nKEEP,新去向\r\n']]
let r = await post(inputs)
assert.equal(r.status,200,JSON.stringify(r.data)); assert.equal(r.data.tables.length,3); assert.equal(r.data.requiresConfirmation,true)
assert.equal(sql('select name from dim_batch_a'), '原名', 'Preflight rolled back')
assert.equal(sql('select count(*) from app_data_import_log'),'0')
r = await post(inputs,true)
assert.equal(r.status,200,JSON.stringify(r.data)); assert.equal(r.data.requiresConfirmation,false)
assert.equal(sql('select count(*) from dim_batch_a'),'2')
assert.equal(sql('select count(*) from fact_batch_reference'),'1','Referenced fact data preserved')
assert.equal(sql('select "工时去向" from dim_labor_activity'),'新去向')
assert.equal(sql("select name='' from dim_batch_a where id='002'"),'t','Quoted empty text must not become NULL')
assert.equal(sql('select count(*) from app_data_import_log'),'3')
for(const table of r.data.tables) assert.ok(fs.existsSync('D:/mgy/.build/detail-batch-test/'+table.backup.relativePath))
const before = sql('select json_agg(t)::text from dim_batch_a t')
r = await post([['dim_batch_a.csv','id,name,amount\n001,不应提交,99'],['dim_labor_activity.csv','工时去向编码,工时去向\nOTHER,删除被引用键应失败']],true)
assert.equal(r.status,400); assert.equal(sql('select json_agg(t)::text from dim_batch_a t'),before,'Failure in later table rolls back earlier table')
assert.equal(sql('select count(*) from app_data_import_log'),'3','Failed batch has no committed log')
const response = await fetch(base+'/batch-export')
assert.equal(response.status,200)
const archive = await response.arrayBuffer()
const zip = await JSZip.loadAsync(archive)
assert.deepEqual(Object.keys(zip.files).sort(),['dim_batch_a.csv','dim_batch_b.csv','dim_labor_activity.csv'])
r=await post([['all.zip',archive]])
assert.equal(r.status,200,JSON.stringify(r.data)); assert.equal(r.data.tables.length,3,'ZIP round trip')
r=await post([['dim_batch_b.csv','id,name\n']],true)
assert.equal(r.status,200); assert.equal(sql('select count(*) from dim_batch_b'),'0','Header-only file clears selected table')
r=await post([['dim_batch_b_20260929_120000.csv','id,name\nB3,追加']],true,'append')
assert.equal(r.status,200)
r=await post([['dim_batch_a.csv','id,name,amount\n001,重复键,1']],true,'append')
assert.equal(r.status,400); assert.equal(sql('select json_agg(t)::text from dim_batch_a t'),before)
for (const files of [
 [['fact_batch_reference.csv','id\nKEEP']], [['../dim_batch_a.csv','id,name,amount\n']],
 [['dim_not_allowed.csv','id\n1']], [['dim_batch_a.csv','wrong\n1']],
 [['dim_batch_b.csv','id,name\n'],['dim_batch_b_20260929_120000.csv','id,name\n']],
 [['dim_batch_a.csv','id,name,amount\n003,负金额,-1']]
]) { r=await post(files,true); assert.equal(r.status,400,JSON.stringify(files)) }
const badZip=new JSZip(); badZip.file('../dim_batch_b.csv','id,name\n1,bad')
r=await post([['bad.zip',await badZip.generateAsync({type:'uint8array'})]],true); assert.equal(r.status,400)
r=await post(inputs,false,'replace',false); assert.equal(r.status,403)
console.log('PASS: batch preview rollback, atomic commit/rollback, reference preservation, backups/logs, ZIP round-trip, empty table, append, duplicate/header/path/table/role checks')
