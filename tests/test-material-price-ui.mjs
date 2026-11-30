import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
const component=fs.readFileSync('frontend/src/views/DetailQuery.vue','utf8');
const source=component.match(/<script setup>([\s\S]*?)<\/script>/)[1].replace(/^import .*$/gm,'');
const ctx=vm.createContext({ref:value=>({value}),computed:fn=>({get value(){return fn()}}),watch:()=>{},onMounted:()=>{},defineProps:()=>({period:'all',company:'all',user:{role:'admin'}}),defineEmits:()=>()=>{}});
vm.runInContext(source,ctx);
const run=code=>vm.runInContext(code,ctx);
run(`tables.value=[{name:'dim_material_price',cnName:'材料核价单'}];selectTable('dim_material_price')`);
assert.equal(run('isMaterialPrice.value'),true);
assert.equal(run('supportsXlsxImport.value'),true);
assert.equal(run('quickPicks.value[0].name'),'dim_material_price');
for(const extension of ['xls','xlsx','csv']){run(`onImportFileChange({target:{files:[{name:'dim_material_price.${extension}'}]}})`);assert.equal(run('selectedTable.value'),'dim_material_price');assert.equal(run('importFile.value.name'),`dim_material_price.${extension}`);}
assert.ok(component.includes("isMaterialPrice ? '.xls,.xlsx,.csv'"));
assert.ok(component.includes('v-if="isInventoryCostMapping || isMaterialPrice"'));
console.log('PASS: material-price shortcut, XLS/XLSX/CSV selection, template links and computed state');
