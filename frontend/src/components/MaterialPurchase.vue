<script setup>
import { computed, onMounted, ref } from 'vue'
import { getMaterialPurchasePrices, importMaterialPurchases } from '../api'
defineProps({ canWrite: Boolean })
const emit = defineEmits(['imported'])
const mode=ref('append')
const exportUrl=computed(()=>'/api/bom/material-prices/export?'+new URLSearchParams({search:search.value,history:String(history.value)}))
const file=ref(null), result=ref(null), error=ref(''), busy=ref(false)
const search=ref(''), history=ref(false), page=ref(1), listing=ref({rows:[],total:0})
let request=0
const message=e=>{
  const text=e?.response?.data?.message || e.message || '操作失败'
  if(file.value?.name.toLowerCase().endsWith('.csv') && text==='请选择不超过 50 MB 的 XLS / XLSX 材料进货明细。')
    return '当前后端仍是旧版，只接受 XLS / XLSX，尚不支持材料单价 CSV；请完成数据库迁移并重启后端。此提示不代表文件超过50 MB。'
  return text
}
const money=v=>Number(v).toLocaleString('zh-CN',{maximumFractionDigits:6})
async function load() {
  const id=++request
  try {const data=await getMaterialPurchasePrices(search.value,page.value,history.value);if(id===request)listing.value=data}
  catch(e){if(id===request)error.value=message(e)}
}
function choose(e){file.value=e.target.files[0]||null;result.value=null;error.value=''}
async function upload(confirm=false){
  if(!file.value||busy.value||(confirm&&!result.value?.requiresConfirmation))return
  busy.value=true;error.value=''
  try{result.value=await importMaterialPurchases(file.value,confirm,mode.value);if(confirm&&result.value.ok){page.value=1;await load();emit('imported')}}
  catch(e){result.value=null;error.value=message(e)}finally{busy.value=false}
}
onMounted(load)
</script>
<template>
<section id="material-purchases" aria-labelledby="purchase-title" class="purchase-panel">
  <h3 id="purchase-title">材料进货价格</h3>
  <p class="hint">导入材料单价 CSV / XLS / XLSX，列顺序：元件品号、品名、规格、单位、单价、生效日期、失效日期。</p>
  <p class="hint">直接使用表内单价，四舍五入保留6位小数；完全相同的重复行自动合并。生效日期必填，失效日期留空表示持续有效；同品号、单位有效期不可重叠。</p>
  <form v-if="canWrite" class="actions" @submit.prevent="upload(false)">
    <label>导入方式 <select aria-label="材料单价导入方式" v-model="mode" :disabled="busy" @change="result=null;error='' "><option value="append">追加（保留历史）</option><option value="replace">覆盖文件内材料的全部模板版本</option></select></label>
    <label>材料单价文件 <input aria-label="材料单价文件" type="file" accept=".csv,.xls,.xlsx" :disabled="busy" @change="choose"></label>
    <a class="btn o" href="/api/bom/material-prices/template" download>下载材料单价模板</a>
    <button class="btn" :disabled="!file||busy">{{busy?'正在处理…':'预检材料单价'}}</button>
    <button v-if="result?.ok&&result.requiresConfirmation" type="button" class="btn" :disabled="busy" @click="upload(true)">确认导入材料价格</button>
  </form>
  <p v-if="error" role="alert" class="error">{{error}}</p>
  <div v-if="result" class="import-result" aria-live="polite">
    <strong>{{result.message}}</strong>
    <p v-if="result.ok">品号 {{result.parts}} 个 · 文件单价 {{result.inputRows}} 条 · 新增或导入 {{result.newRows}} 条 · 重复跳过 {{result.duplicateRows}} 条</p>
    <p v-if="result.retiredVersions">按采购日期归位后，{{result.retiredVersions}} 个旧价格版本被替代；原进货记录仍保留。</p>
    <div v-if="result.errors?.length" class="table-scroll"><table><thead><tr><th>原行号</th><th>需核对</th></tr></thead><tbody><tr v-for="(item,i) in result.errors" :key="i"><td>{{item.row}}</td><td>{{item.message}}</td></tr></tbody></table><p v-if="result.errorCount>result.errors.length">共 {{result.errorCount}} 项，显示前 {{result.errors.length}} 项。</p></div>
    <details v-if="result.changes?.length"><summary>查看新增或调整的价格（最多 100 条）</summary><div class="table-scroll"><table><thead><tr><th>品号</th><th>单位</th><th>成本单价（元）</th><th>票种</th><th>生效日期</th></tr></thead><tbody><tr v-for="(row,i) in result.changes" :key="i"><td>{{row.partNo}}</td><td>{{row.unit}}</td><td>{{money(row.costPrice)}}</td><td>{{row.invoiceType}}</td><td>{{row.effectiveFrom}}</td></tr></tbody></table></div></details>
  </div>
  <form class="actions" @submit.prevent="page=1;error='';load()">
    <input aria-label="搜索材料价格" v-model="search" placeholder="品号或品名">
    <label><input type="checkbox" v-model="history" @change="page=1;load()"> 显示历史版本</label>
    <button class="btn o">查询材料价格</button>
    <a class="btn o" :href="exportUrl" download>导出查询结果</a>
  </form>
  <div class="table-scroll"><table><thead><tr><th>品号</th><th>品名</th><th>规格</th><th>单位</th><th>成本单价（元）</th><th>票种</th><th>生效日期</th><th>失效日期</th><th>供应商</th><th>版本起始进货单</th><th>来源</th></tr></thead>
  <tbody><tr v-for="(row,i) in listing.rows" :key="i"><td>{{row.partNo}}</td><td>{{row.name}}</td><td>{{row.specification}}</td><td>{{row.unit}}</td><td>{{money(row.costPrice)}}</td><td>{{row.invoiceType}}</td><td>{{row.effectiveFrom}}</td><td>{{row.effectiveTo||'持续有效'}}</td><td>{{row.supplier}}</td><td>{{row.receiptNo}}</td><td>{{row.sourceFile}} 第 {{row.sourceRow}} 行</td></tr><tr v-if="!listing.rows.length"><td colspan="11">暂无匹配的进货价格。</td></tr></tbody></table></div>
  <div class="actions pager"><span>共 {{listing.total}} 个价格版本</span><button class="btn o sm" :disabled="page<=1" @click="page--;load()">上一页</button><span>{{page}} / {{Math.max(1,Math.ceil(listing.total/50))}}</span><button class="btn o sm" :disabled="page*50>=listing.total" @click="page++;load()">下一页</button></div>
  <p class="hint">有效期为生效日当天起、失效日之前。追加保留历史；新生效日自动结束上一条未设失效日的模板价格。同一生效日内容不同不会覆盖。覆盖模式替换文件内品号、单位的全部模板版本。原进货历史保留供追溯。导入不改写已发布标准成本及历史销售成本。</p>
</section>
</template>
<style scoped>
.purchase-panel{padding:20px;border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-panel)}h3{font-size:15px;margin:0 0 12px}.hint{font-size:12px;color:var(--text-muted);line-height:1.7}
.actions{display:flex;gap:10px;align-items:center;flex-wrap:wrap;margin-top:14px}label{font-size:13px}input,select{background:var(--surface-raised);color:var(--text);border:1px solid var(--border-subtle);border-radius:6px;padding:8px;max-width:100%}
.import-result{padding:14px;margin-top:14px;background:var(--surface-raised);border-radius:8px;font-size:13px}.error{color:var(--state-danger,#d05858)}.table-scroll{overflow:auto;max-height:420px;margin-top:12px}table{width:100%;border-collapse:collapse;font-size:12px;white-space:nowrap}th,td{padding:10px 12px;text-align:left;border-bottom:1px solid var(--border-subtle)}th{position:sticky;top:0;background:var(--surface-raised)}.pager{justify-content:flex-end;font-size:12px}summary{cursor:pointer;margin-top:12px}@media(max-width:650px){.purchase-panel{padding:14px}label{max-width:100%}input[type=file]{width:100%}}
</style>
