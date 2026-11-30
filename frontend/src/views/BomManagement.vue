<script setup>
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import BomCostResults from '../components/BomCostResults.vue'
import { getBomCost, getBomLines, getBomVersions, importBom, setBomStatus } from '../api'
const props = defineProps({ user: { type: Object, default: () => ({}) } })
const emit = defineEmits(['navigate', 'data-changed'])
const bases = [
  ['dim_material_unit_price', '材料进货单价', '查询、追加新材料或价格版本，导入导出材料单价。'],
  ['dim_standard_hours', '半成品单位工时', '按元件品号与工序编号匹配路线；工时为小时，导入四舍五入保留4位小数。'],
  ['dim_outsourcing_weight', '委外子件重量', '按重量计价时使用，导入前核对相同品名的重量。'],
  ['dim_outsourcing_price', '委外工艺单价', '支持按件、按重量；供应商和生效日期补齐后再导入。'],
  ['dim_item_master', '品号信息', '沿用系统品号资料，旧数据缺少的品号类别需补全。'],
  ['dim_labor_rate', '工序人工费率', '元/小时，分机加人工与包装人工；生效日期可先留空待补全。'],
  ['dim_item_route', '品号工艺路线', '按品号维护厂内、委外工艺。完全重复行自动合并，内容冲突会提示。']
]
const canWrite = computed(() => ['admin', '财务总监'].includes(props.user.role) || (props.user.role === '成本会计' && (props.user.modules === 'ALL' || (props.user.modules || '').split(',').map(x => x.trim()).includes('dataio'))))
const search = ref('')
const searched = ref('')
const page = ref(1)
const list = ref({ rows: [], total: 0 })
const selected = ref(null)
const lines = ref([])
const busy = ref(false)
const loading = ref(false)
const detailLoading = ref(false)
const error = ref('')
const file = ref(null)
const result = ref(null)
const collapsed = ref(new Set())
let listRequest = 0
let detailRequest = 0
const today = new Date()
const costDate = ref(`${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`)
const cost = ref(null)
const costLoading = ref(false)
const costError = ref('')
let costRequest = 0
function resetCost() {
  costRequest++
  cost.value = null; costError.value = ''; costLoading.value = false
}
watch([() => selected.value?.id, costDate], resetCost, { flush: 'sync' })
onBeforeUnmount(() => { costRequest++ })
async function calculateCost() {
  if (!selected.value || !costDate.value || costLoading.value) return
  const request = ++costRequest
  cost.value = null; costError.value = ''; costLoading.value = true
  try {
    const data = await getBomCost(selected.value.id, costDate.value)
    if (request === costRequest) cost.value = data
  } catch (e) { if (request === costRequest) costError.value = explain(e) }
  finally { if (request === costRequest) costLoading.value = false }
}
function csvCell(value) {
  let text = String(value ?? '')
  // Excel may execute formulas even when a CSV field is quoted.
  if (/^\s*[=+\-@]/u.test(text) || /^[\t\r\n]/u.test(text)) text = `'${text}`
  return `"${text.replaceAll('"', '""')}"`
}
function exportCostIssues() {
  if (!cost.value?.issues?.length) return
  const data = cost.value
  const rows = [['BOM 主件', 'BOM 版本', '核价日期', '材料税口径', '源文件行号', '品号', '成本类别', '问题代码', '待补全事项'],
    ...data.issues.map(item => [data.partNo, `V${data.version}`, data.date, '按核价日期匹配材料单价', item.row, item.partNo, item.category, item.code, item.message])]
  const url = URL.createObjectURL(new Blob(['\uFEFF' + rows.map(row => row.map(csvCell).join(',')).join('\r\n')], { type: 'text/csv;charset=utf-8;' }))
  const link = document.createElement('a')
  link.href = url
  link.download = `BOM试算待补全_${data.partNo}_${data.date}.csv`.replace(/[<>:"/\\|?*\x00-\x1F]/g, '_')
  document.body.appendChild(link); link.click(); link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
const visibleLines = computed(() => {
  const hidden = new Set()
  return lines.value.map((line, index) => {
    if (line.parent != null && (hidden.has(line.parent) || collapsed.value.has(line.parent))) hidden.add(index)
    return { ...line, index, hidden: hidden.has(index), hasChildren: lines.value[index + 1]?.parent === index }
  }).filter(x => !x.hidden)
})
const pages = computed(() => Math.max(1, Math.ceil(list.value.total / 50)))
function explain(e) { return e?.response?.data?.message || e.message || '操作失败，请重试' }
async function load() {
  const request = ++listRequest
  if (!searched.value) { list.value = { rows: [], total: 0 }; loading.value = false; return }
  loading.value = true; error.value = ''
  try { const data = await getBomVersions(searched.value, page.value); if (request === listRequest) list.value = data }
  catch (e) { if (request === listRequest) error.value = explain(e) }
  finally { if (request === listRequest) loading.value = false }
}
function query() {
  searched.value = search.value.trim(); page.value = 1
  list.value = { rows: [], total: 0 }
  load()
}
watch(search, value => { if (!value.trim()) { searched.value = ''; load() } })
async function select(row) {
  const request = ++detailRequest
  selected.value = row; lines.value = []; collapsed.value = new Set(); detailLoading.value = true; error.value = ''
  try { const data = await getBomLines(row.id); if (request === detailRequest) lines.value = data }
  catch (e) { if (request === detailRequest) error.value = explain(e) }
  finally { if (request === detailRequest) detailLoading.value = false }
}
function toggle(index) {
  const next = new Set(collapsed.value)
  if (next.has(index)) next.delete(index); else next.add(index)
  collapsed.value = next
}
function choose(e) { file.value = e.target.files[0] || null; result.value = null; error.value = '' }
async function upload(confirm = false) {
  if (!file.value || busy.value) return
  busy.value = true; error.value = ''
  try {
    result.value = await importBom(file.value, confirm)
    if (confirm && result.value.ok) { page.value = 1; await load(); emit('data-changed') }
  } catch (e) { result.value = null; error.value = explain(e) }
  finally { busy.value = false }
}
async function changeStatus() {
  if (!selected.value || busy.value) return
  busy.value = true; error.value = ''
  const row = selected.value
  const status = row.status === '草稿' ? '已归档' : '草稿'
  try { await setBomStatus(row.id, status); row.status = status; await load(); emit('data-changed') }
  catch (e) { error.value = explain(e) }
  finally { busy.value = false }
}
</script>

<template>
  <div class="bom-page">
    <header>
      <h2>BOM 核价基础</h2>
      <p>维护核价基础数据与 BOM 版本，按材料、人工、委外三项核对成本；人工保留机加与包装明细。</p>
      <div class="notice">试算结果用于核对成本与补全基础数据，不写入标准成本，也不改写历史销售成本。</div>
    </header>
    <section aria-labelledby="base-title">
      <h3 id="base-title">基础数据维护</h3>
      <div class="base-grid">
        <button v-for="base in bases" :key="base[0]" class="base-card" @click="emit('navigate', { module: 'detail-dim', params: { table: base[0] } })">
          <strong>{{ base[1] }} <span>→</span></strong><small>{{ base[2] }}</small>
        </button>
      </div>
      <p class="hint">沿用明细查询的预检、导入和备份。人工费率与工时先用系统现有数据，缺项后续补齐；委外供应商缺失时保留待核对。</p>
    </section>
    <section aria-labelledby="bom-import-title" v-if="canWrite">
      <h3 id="bom-import-title">导入 BOM</h3>
      <p class="hint">支持 ERP 批量 XLS / XLSX 和 CSV（20 MB 以内）。阶次为 0 的行是主件，.1、..2 等表示子件层级。BOM 子件行保留原样，不做去重。</p>
      <div class="actions">
        <label class="file-label">选择文件 <input aria-label="BOM 文件" type="file" accept=".xls,.xlsx,.csv" :disabled="busy" @change="choose"></label>
        <button class="btn" :disabled="!file || busy" @click="upload(false)">{{ busy ? '处理中…' : '先校验文件' }}</button>
        <a class="btn o" href="/api/bom/template">下载 CSV 模板</a>
      </div>
      <div v-if="result" class="result" :class="{ invalid: !result.ok }" role="status">
        <p>{{ result.message }}</p>
        <button v-if="result.ok && result.requiresConfirmation && result.pending > 0" class="btn" :disabled="busy" @click="upload(true)">确认新增 {{ result.pending }} 个草稿版本</button>
        <div v-if="result.errors?.length" class="table-scroll errors">
          <table><thead><tr><th>源文件行号</th><th>主件品号</th><th>需要修正</th></tr></thead>
            <tbody><tr v-for="(item, i) in result.errors" :key="i"><td>{{ item.row }}</td><td>{{ item.product }}</td><td>{{ item.message }}</td></tr></tbody>
          </table>
        </div>
        <details v-if="result.documents?.length"><summary>查看本批主件（最多显示 100 个）</summary><div class="table-scroll errors"><table><thead><tr><th>品号</th><th>品名</th><th>BOM 行数</th></tr></thead><tbody><tr v-for="d in result.documents" :key="d.partNo"><td>{{ d.partNo }}</td><td>{{ d.name }}</td><td>{{ d.lineCount }}</td></tr></tbody></table></div></details>
      </div>
    </section>
    <div v-if="error" class="error" role="alert">{{ error }}</div>
    <section aria-labelledby="versions-title">
      <div class="actions spread"><h3 id="versions-title">BOM 版本库 <small v-if="searched">匹配 {{ list.total }} 个版本</small></h3>
        <form class="actions" @submit.prevent="query"><input aria-label="搜索 BOM" v-model="search" placeholder="主件品号或品名"><button class="btn o" :disabled="loading || !search.trim()">查询</button></form>
      </div>
      <div v-if="searched" class="table-scroll">
        <table><thead><tr><th>主件品号</th><th>品名</th><th>版本</th><th>状态</th><th>行数</th><th>导入时间</th><th>来源文件</th><th>操作</th></tr></thead>
          <tbody><tr v-for="row in list.rows" :key="row.id" :class="{ selected: row.id === selected?.id }"><td>{{ row.partNo }}</td><td>{{ row.name }}</td><td>V{{ row.version }}</td><td>{{ row.status }}</td><td>{{ row.lineCount }}</td><td>{{ row.createdAt }}</td><td>{{ row.sourceFile }}</td><td><button class="btn o sm" @click="select(row)">查看 / 试算</button></td></tr>
            <tr v-if="!list.rows.length"><td colspan="8" class="empty">{{ loading ? '正在查询…' : '未找到匹配的 BOM，请更换主件品号或品名。' }}</td></tr></tbody>
        </table>
      </div>
      <div v-if="searched && pages > 1" class="actions pager"><button class="btn o sm" :disabled="page <= 1 || loading" @click="page--; load()">上一页</button><span>{{ page }} / {{ pages }}</span><button class="btn o sm" :disabled="page >= pages || loading" @click="page++; load()">下一页</button></div>
    </section>
    <section v-if="selected" aria-labelledby="tree-title">
      <div class="actions spread"><h3 id="tree-title">{{ selected.partNo }} · {{ selected.name }} · V{{ selected.version }} <small>{{ selected.status }}</small></h3>
        <div class="actions"><button class="btn o sm" @click="collapsed = new Set()">展开全部</button><a class="btn o sm" :href="`/api/bom/versions/${selected.id}/export`">导出本版本</a><button v-if="canWrite" class="btn o sm" :disabled="busy" @click="changeStatus">{{ selected.status === '草稿' ? '归档版本' : '恢复草稿' }}</button></div>
      </div>
      <div class="cost-panel" aria-labelledby="cost-title">
        <h3 id="cost-title">单位成本试算</h3>
        <form class="actions cost-form" @submit.prevent="calculateCost">
          <label>核价日期<input aria-label="核价日期" type="date" v-model="costDate" required min="1900-01-01" max="9999-12-31"></label>
          <button class="btn" :disabled="!costDate || costLoading">{{ costLoading ? '正在试算…' : '开始试算' }}</button>
        </form>
        <p class="hint">材料按核价日期匹配模板单价，未维护模板的材料沿用采购成本价；委外沿用现有单价；不写入标准成本。缺失或存在歧义的数据标为待补全，不按零成本处理。</p>
        <div v-if="costLoading" class="notice" role="status">正在匹配价格、工时与工艺路线…</div>
        <div v-if="costError" class="error" role="alert">试算失败：{{ costError }}</div>
        <BomCostResults v-if="cost" :cost="cost" :bom-lines="lines" @export-issues="exportCostIssues" />
      </div>
      <p class="hint">修改结构：导出本版本，编辑后重新导入，系统会新增版本并保留旧版。完全相同的 BOM 不重复保存；归档后可恢复。</p>
      <div class="table-scroll tree"><table><thead><tr><th>层级 / 品号</th><th>品名</th><th>属性</th><th>规格</th><th>单位</th><th>组成用量</th><th>底数</th><th>损耗率 %</th><th>源行号</th></tr></thead>
        <tbody><tr v-for="line in visibleLines" :key="line.index"><td :style="{ paddingLeft: `${12 + line.level * 20}px` }"><button v-if="line.hasChildren" class="tree-toggle" :aria-expanded="!collapsed.has(line.index)" :aria-label="`展开或收起 ${line.partNo}`" @click="toggle(line.index)">{{ collapsed.has(line.index) ? '▸' : '▾' }}</button><span v-else class="tree-spacer"></span>{{ line.partNo }}</td><td>{{ line.name }}</td><td>{{ line.attribute }}</td><td>{{ line.specification }}</td><td>{{ line.unit }}</td><td>{{ line.quantity ?? '—' }}</td><td>{{ line.baseQuantity ?? '—' }}</td><td>{{ line.lossPercent ?? '—' }}</td><td>{{ line.sourceRow }}</td></tr><tr v-if="detailLoading"><td colspan="9">正在加载结构…</td></tr></tbody>
      </table></div>
    </section>
  </div>
</template>

<style scoped>
.bom-page{display:flex;flex-direction:column;gap:18px;color:var(--text)}h2{font-size:22px;margin:0 0 8px}h3{font-size:15px;margin:0 0 12px}p{line-height:1.65;margin:8px 0}header>p,.hint,small{color:var(--text-muted)}.hint,small{font-size:12px}section{padding:20px;border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-panel)}.notice,.result{padding:12px 16px;border:1px solid var(--border-subtle);border-radius:8px;background:var(--surface-raised);font-size:13px}.base-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(235px,1fr));gap:10px}.base-card{padding:16px;text-align:left;border:1px solid var(--border-subtle);border-radius:9px;background:var(--surface-raised);color:var(--text);cursor:pointer}.base-card:hover{border-color:var(--primary,#6aa6ff)}.base-card strong{display:flex;justify-content:space-between;margin-bottom:8px;font-size:14px}.base-card small{display:block;line-height:1.6}.actions{display:flex;gap:10px;align-items:center;flex-wrap:wrap}.spread{justify-content:space-between}.actions h3{margin-bottom:0}.file-label{font-size:13px;display:flex;gap:8px;align-items:center;flex-wrap:wrap}input,select{background:var(--surface-raised);color:var(--text);border:1px solid var(--border-subtle);border-radius:6px;padding:8px;max-width:100%}.result{margin-top:14px}.invalid,.error{color:var(--state-danger,#d05858)}.error{padding:12px;border:1px solid currentColor;border-radius:8px}.table-scroll{overflow:auto;margin-top:14px}.errors{max-height:320px}.tree{max-height:600px}table{width:100%;border-collapse:collapse;font-size:12px;white-space:nowrap}th,td{padding:10px 12px;text-align:left;border-bottom:1px solid var(--border-subtle)}th{background:var(--surface-raised);position:sticky;top:0;z-index:1}tr.selected{background:var(--surface-raised)}.empty{text-align:center;color:var(--text-muted);padding:35px}.pager{justify-content:flex-end;margin-top:12px;font-size:12px}.tree-toggle{border:0;background:transparent;color:inherit;cursor:pointer;width:24px}.tree-spacer{display:inline-block;width:24px}summary{cursor:pointer;margin-top:12px}button:disabled{cursor:default;opacity:.5}.btn{white-space:nowrap}@media(max-width:650px){section{padding:14px}.base-grid{grid-template-columns:1fr}.file-label input{width:100%}}
.cost-panel{margin-top:18px;padding:18px;border:1px solid var(--border-subtle);border-radius:9px;min-width:0;max-width:100%}.cost-form{align-items:flex-end}.cost-form label{display:flex;flex-direction:column;gap:6px;font-size:12px}.cost-form input{min-height:36px}@media(max-width:650px){.cost-panel{padding:12px}.cost-form label{flex:1 1 145px}.cost-form .btn{width:100%}}

</style>
