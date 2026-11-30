<script setup>
import { computed, ref, watch } from 'vue'
import { exportBasicData, exportFactData, importBasicData, fmtNum } from '../api'

const props = defineProps({ tables: { type: Array, default: () => [] }, tableType: { type: String, default: 'all' }, canImport: Boolean })
const emit = defineEmits(['imported'])
const basicTables = computed(() => props.tables.filter(table => table.name.startsWith('dim_')))
const factTables = computed(() => props.tables.filter(table => table.name.startsWith('fact_')))
const importLabel = computed(() => props.tableType === 'fact' ? '事实表' : '基础资料表')
const uploadLimit = 50
const files = ref([])
const input = ref(null)
const mode = ref('replace')
const busy = ref('')
const result = ref(null)
const error = ref('')
const selectedNames = computed(() => files.value.map(file => file.name).join('、'))

function resetResult() { result.value = null; error.value = '' }
watch(mode, resetResult)
function chooseFiles(event) {
  resetResult()
  files.value = Array.from(event.target.files || [])
  if (files.value.some(file => !/\.(zip|csv)$/i.test(file.name)) || files.value.reduce((sum, file) => sum + file.size, 0) > uploadLimit * 1024 * 1024) {
    error.value = `请选择 ZIP 或 CSV 文件，上传总大小不能超过 ${uploadLimit} MB。`
    files.value = []
    event.target.value = ''
  }
}
async function showError(e) {
  let data = e?.response?.data
  if (data instanceof Blob) {
    try { data = JSON.parse(await data.text()) } catch { data = null }
  }
  error.value = data?.message || data?.detail || e.message || '操作失败，请重试'
}
async function exportAll() {
  if (busy.value || !basicTables.value.length) return
  busy.value = 'export'
  error.value = ''
  try {
    const response = await exportBasicData()
    const url = URL.createObjectURL(response.data)
    const link = document.createElement('a')
    link.href = url
    link.download = `基础资料_${new Date().toISOString().slice(0, 10)}.zip`
    document.body.appendChild(link)
    link.click()
    link.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) { await showError(e) }
  finally { busy.value = '' }
}
async function importAll() {
  if (busy.value || !files.value.length) return
  const confirmed = result.value?.requiresConfirmation === true
  if (confirmed) {
    const count = result.value.tables.length
    const action = mode.value === 'replace' ? '覆盖' : '追加'
    const duplicate = result.value.tables.some(table => table.duplicateFile) ? '\n其中有文件曾经导入过，请避免重复追加。' : ''
    if (!window.confirm(`确认${action}导入这 ${count} 张${importLabel.value}？仅处理文件中包含的表，原表会自动备份，任一表失败整批回滚。${duplicate}`)) return
  }
  busy.value = confirmed ? 'import' : 'validate'
  error.value = ''
  try {
    result.value = await importBasicData(files.value, mode.value, confirmed, props.tableType === 'fact' ? 'fact' : 'dim')
    if (!result.value.requiresConfirmation) {
      files.value = []
      if (input.value) input.value.value = ''
      emit('imported')
    }
  } catch (e) {
    result.value = null
    await showError(e)
  } finally { busy.value = '' }
}
async function exportFacts() {
  if (busy.value || !factTables.value.length) return
  busy.value = 'facts'
  error.value = ''
  try {
    const response = await exportFactData()
    const url = URL.createObjectURL(response.data)
    const link = document.createElement('a')
    link.href = url
    link.download = `事实数据_${new Date().toISOString().slice(0, 10)}.zip`
    document.body.appendChild(link)
    link.click()
    link.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) { await showError(e) }
  finally { busy.value = '' }
}
</script>

<template>
  <section class="batch-panel card" :aria-label="tableType === 'fact' ? '事实表批量导入导出' : '基础资料批量导入导出'">
    <div class="batch-heading">
      <div><b>{{ tableType === 'fact' ? '事实表批量导入 / 导出' : '基础资料批量导入 / 导出' }}</b><p>一次打包全部 {{ tableType === 'fact' ? factTables.length : basicTables.length }} 张{{ tableType === 'fact' ? '事实表' : '基础资料表' }}，每张表一个 CSV；包含全部期间的数据。</p></div>
      <div class="batch-export-buttons"><button v-if="tableType !== 'dim'" class="btn o sm" :disabled="!!busy || !factTables.length" @click="exportFacts">{{ busy === 'facts' ? '打包导出中…' : `导出全部事实表 ZIP（${factTables.length} 张）` }}</button><button v-if="tableType !== 'fact'" class="btn p sm" :disabled="!!busy || !basicTables.length" @click="exportAll">{{ busy === 'export' ? '打包导出中…' : '导出全部基础资料 ZIP' }}</button></div>
    </div>
    <details v-if="tableType !== 'fact'"><summary>查看包含的基础资料（{{ basicTables.length }} 张）</summary><div class="batch-tables"><span v-for="table in basicTables" :key="table.name">{{ table.cnName || table.name }} <small>{{ table.name }}</small></span></div></details>
    <details v-if="tableType === 'fact'"><summary>查看包含的事实表（{{ factTables.length }} 张）</summary><div class="batch-tables"><span v-for="table in factTables" :key="table.name">{{ table.cnName || table.name }} <small>{{ table.name }}</small></span></div></details>
    <template v-if="canImport">
      <p class="batch-help">导入完整 ZIP，或解压后多选 CSV。可编辑数据，请保留英文文件名和全部表头。仅处理上传文件中的表，整批校验通过后再确认；任一表失败整批回滚。</p>
      <div class="batch-actions">
        <label>导入方式 <select v-model="mode" class="sel" :disabled="!!busy"><option value="replace">覆盖所选表</option><option value="append">追加到所选表</option></select></label>
        <button class="btn o sm" :disabled="!!busy" @click="input?.click()">选择 ZIP / 多个 CSV</button>
        <input ref="input" type="file" hidden multiple accept=".zip,.csv,application/zip,text/csv" :disabled="!!busy" @change="chooseFiles" />
        <span class="batch-files" :title="selectedNames">{{ selectedNames || `未选择文件 · 上传总大小 ≤ ${uploadLimit} MB` }}</span>
        <button class="btn p sm" :disabled="!!busy || !files.length" @click="importAll">{{ busy === 'validate' ? '整批预检中…' : busy === 'import' ? '整批导入中…' : result?.requiresConfirmation ? '确认整批导入' : '整批校验并预览' }}</button>
      </div>
    </template>
    <div v-if="error" class="err" role="alert">{{ error }}</div>
    <div v-if="result" class="batch-result" aria-live="polite">
      <b>{{ result.message }}</b>
      <p v-if="result.requiresConfirmation && mode === 'replace'">覆盖后各表按文件更新；品号信息会保留历史库龄仍在使用的旧品号，其余表若文件只有表头将被清空。请核对以下行数。</p>
      <p v-for="table in (result.tables || []).filter(t => t.preservedRows)" :key="table.table">{{ table.cnName }}：保留历史库龄仍在使用的 {{ fmtNum(table.preservedRows) }} 条旧品号。</p>
      <div class="batch-result-table"><table><thead><tr><th>数据表</th><th>原有行数</th><th>文件行数</th><th>导入后行数</th><th>状态 / 原表备份</th></tr></thead><tbody><tr v-for="table in result.tables" :key="table.table"><td>{{ table.cnName || table.table }}<small>{{ table.table }}</small></td><td>{{ fmtNum(table.existingRows) }}</td><td>{{ fmtNum(table.importedRows) }}</td><td>{{ fmtNum(table.finalRows) }}</td><td>{{ table.backup?.relativePath || (table.duplicateFile ? '校验通过 · 曾导入相同文件' : '校验通过 · 待确认') }}</td></tr></tbody></table></div>
    </div>
  </section>
</template>

<style scoped>
.batch-export-buttons{display:flex;gap:8px;flex-wrap:wrap}
.batch-panel{padding:16px;margin-bottom:16px}.batch-heading,.batch-actions{display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap}.batch-heading b{font-size:14px}.batch-panel p,.batch-panel details,.batch-files{font-size:12px;color:var(--text-muted);line-height:1.6}.batch-panel p{margin:6px 0}.batch-panel summary{cursor:pointer}.batch-tables{display:flex;flex-wrap:wrap;gap:8px 20px;padding:10px 0}.batch-tables span{display:flex;flex-direction:column}.batch-help{border-top:1px solid var(--border-subtle);padding-top:10px!important;margin-top:10px!important}.batch-actions{justify-content:flex-start;margin-top:10px}.batch-actions label{display:flex;align-items:center;gap:8px;font-size:12px}.batch-actions input{max-width:200px;font-size:11px}.batch-files{max-width:360px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.batch-result{margin-top:12px;font-size:12px}.batch-result-table{overflow:auto;max-height:380px;margin-top:8px}.batch-result table{width:100%;border-collapse:collapse;text-align:left}.batch-result th,.batch-result td{padding:8px;border-bottom:1px solid var(--border-subtle);white-space:nowrap}.batch-result small{display:block;color:var(--text-muted)}.batch-panel .err{margin-top:12px}
</style>
