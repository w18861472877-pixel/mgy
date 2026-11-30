import assert from 'node:assert/strict';
import fs from 'node:fs';
import {execFileSync} from 'node:child_process';
const psql='D:/pg/pgsql/bin/psql.exe';
function sql(query){return execFileSync(psql,['-h','127.0.0.1','-p','55439','-U','postgres','-d','postgres','-w','-At','-v','ON_ERROR_STOP=1','-f','-'],{encoding:'utf8',input:query,env:{...process.env,PGCLIENTENCODING:'UTF8'}}).trim()}
assert.equal(sql("select current_setting('port')"),'55439');
const csv=fs.readFileSync('D:/mgy/.build/material-price-test/actual.csv','utf8');
sql('TRUNCATE dim_material_price;');
async function post(content,confirm=false){const form=new FormData();form.set('mode','replace');form.set('confirm',String(confirm));form.append('files',new Blob([content]),'dim_material_price.csv');const r=await fetch('http://127.0.0.1:55440/api/detail/batch-import',{method:'POST',headers:{'X-Test-Admin':'yes'},body:form});return {status:r.status,data:await r.json()};}
let r=await post(csv);assert.equal(r.status,200,JSON.stringify(r));assert.equal(r.data.requiresConfirmation,true);assert.equal(sql('SELECT count(*) FROM dim_material_price'),'0');
r=await post(csv,true);assert.equal(r.status,200,JSON.stringify(r));assert.equal(sql('SELECT count(*) FROM dim_material_price'),'148');assert.equal(sql('SELECT min("序号") FROM dim_material_price'),'0001');
assert.equal(sql('SELECT count(*) FROM dim_material_price WHERE "单头含税"=\'Y\' AND "明细含税" IS NULL'),'148');
const bad=csv.replace('"23"','"-23"');
r=await post(bad,true);assert.equal(r.status,400,JSON.stringify(r));assert.equal(sql('SELECT count(*) FROM dim_material_price'),'148','Invalid price rolls back replacement');
const response=await fetch('http://127.0.0.1:55440/api/detail/batch-export');assert.equal(response.status,200);
console.log('PASS: material price batch preview rollback, 148-row commit, tax/null/sequence preservation, invalid-price atomic rollback, export');
