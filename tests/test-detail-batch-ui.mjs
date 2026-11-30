import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
const source=fs.readFileSync(new URL('../frontend/src/components/DetailBatch.vue',import.meta.url),'utf8').match(/<script setup>([\s\S]*?)<\/script>/)[1].replace(/^import .*$/gm,'')
let calls=[], event, confirm=true, response, failed=false
const watches=[]
const ctx=vm.createContext({ ref:value=>({value}),computed:fn=>({get value(){return fn()}}),watch:(a,b)=>watches.push(b),defineProps:()=>({tables:[{name:'dim_a'},{name:'fact_b'}]}),defineEmits:()=>name=>event=name,Blob,window:{confirm:()=>confirm},importBasicData:async(...args)=>{calls.push(args);if(failed)throw {response:{data:{message:'整批未提交'}}};return response} })
vm.runInContext(source,ctx)
const run=code=>vm.runInContext(code,ctx)
assert.equal(run('basicTables.value.length'),1)
run(`chooseFiles({target:{files:[{name:'all.zip',size:50}]}})`)
response={requiresConfirmation:true,tables:[{table:'dim_a',duplicateFile:true}],message:'预检通过'}
await run('importAll()');assert.equal(calls[0][2],false)
confirm=false;await run('importAll()');assert.equal(calls.length,1,'取消确认不提交')
confirm=true;response={requiresConfirmation:false,tables:[],message:'成功'}
await run('importAll()');assert.equal(calls[1][2],true);assert.equal(event,'imported');assert.equal(run('files.value.length'),0)
run(`chooseFiles({target:{files:[{name:'bad.txt',size:1}],value:'x'}})`)
assert.equal(run('files.value.length'),0);assert.ok(run('error.value'))
run(`chooseFiles({target:{files:[{name:'all.zip',size:50*1024*1024+1}],value:'x'}})`)
assert.equal(run('files.value.length'),0)
run(`chooseFiles({target:{files:[{name:'dim_a.csv',size:10}],value:'x'}})`)
failed=true;await run('importAll()');assert.equal(run('result.value'),null);assert.equal(run('busy.value'),'');assert.equal(run('error.value'),'整批未提交')
run('result.value={requiresConfirmation:true}; mode.value="append"');watches[0]()
assert.equal(run('result.value'),null,'切换模式后须重新预检')
console.log('PASS: UI scope, preview/confirmation, cancel, upload limits, error recovery and stale-preview reset')
