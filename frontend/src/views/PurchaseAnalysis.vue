<script setup>
import { computed, nextTick, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import {
  exportPurchasePriceChanges,
  fmtMoney,
  fmtNum,
  fmtPct,
  getPurchaseAnalysis,
  importDetailTable,
  moneyScale,
  moneyUnit
} from '../api'
import { escapeHtml } from '../html'
import { themeColors } from '../themeColors'

const props = defineProps({
  period: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' },
  user: { type: Object, default: () => ({}) }
})
const emit = defineEmits(['data-changed'])

const data = ref(null)
const loading = ref(false)
const error = ref('')
const search = ref('')
const priceView = ref('item')
const priceItemSearch = ref('')
const priceSupplierSearch = ref('')
const priceDirection = ref('all')
const priceMinChange = ref('0')
const priceSort = ref('changeDesc')
const supplierPage = ref(1)
const pricePage = ref(1)
const pageSize = 15
const trendEl = ref(null)
const supplierEl = ref(null)
const exporting = ref(false)
const importInput = ref(null)
const importFile = ref(null)
const importMode = ref('replace')
const importBusy = ref(false)
const importValidation = ref(null)
const importResult = ref(null)
const importError = ref('')
let trendChart
let supplierChart
let requestId = 0

const summary = computed(() => data.value?.summary || {})
const suppliers = computed(() => data.value?.suppliers || [])
const priceRows = computed(() => priceView.value === 'supplier'
  ? data.value?.supplierItemPriceChanges || []
  : data.value?.itemPriceChanges || [])
const filteredSuppliers = computed(() => {
  const keyword = search.value.trim().toLowerCase()
  return !keyword ? suppliers.value : suppliers.value.filter(row =>
    `${row.supplierCode || ''} ${row.supplierName || ''}`.toLowerCase().includes(keyword))
})
const filteredPriceRows = computed(() => {
  const globalKeyword = search.value.trim().toLowerCase()
  const itemKeyword = priceItemSearch.value.trim().toLowerCase()
  const supplierKeyword = priceSupplierSearch.value.trim().toLowerCase()
  const minimumChange = Number(priceMinChange.value || 0)
  const filtered = priceRows.value.filter(row => {
    const itemText = `${row.itemCode || ''} ${row.itemName || ''} ${row.specification || ''}`.toLowerCase()
    const supplierText = `${row.supplierCode || ''} ${row.supplierName || ''}`.toLowerCase()
    const allText = `${itemText} ${supplierText}`
    const change = Number(row.changeRate || 0)
    if (globalKeyword && !allText.includes(globalKeyword)) return false
    if (itemKeyword && !itemText.includes(itemKeyword)) return false
    if (priceView.value === 'supplier' && supplierKeyword && !supplierText.includes(supplierKeyword)) return false
    if (minimumChange > 0 && Math.abs(change) < minimumChange) return false
    if (priceDirection.value === 'up' && change <= 0.000001) return false
    if (priceDirection.value === 'down' && change >= -0.000001) return false
    if (priceDirection.value === 'flat' && Math.abs(change) > 0.000001) return false
    return true
  })
  const sorters = {
    changeDesc: (a, b) => Number(b.changeRate || 0) - Number(a.changeRate || 0),
    changeAsc: (a, b) => Number(a.changeRate || 0) - Number(b.changeRate || 0),
    changeAbsDesc: (a, b) => Math.abs(Number(b.changeRate || 0)) - Math.abs(Number(a.changeRate || 0)),
    impactAbsDesc: (a, b) => Math.abs(Number(b.priceImpact || 0)) - Math.abs(Number(a.priceImpact || 0)),
    currentPriceDesc: (a, b) => Number(b.currentPrice || 0) - Number(a.currentPrice || 0)
  }
  return [...filtered].sort(sorters[priceSort.value] || sorters.changeDesc)
})
const hasPriceFilters = computed(() => priceItemSearch.value || (priceView.value === 'supplier' && priceSupplierSearch.value)
  || priceDirection.value !== 'all' || priceMinChange.value !== '0' || priceSort.value !== 'changeDesc')
const supplierPages = computed(() => Math.max(1, Math.ceil(filteredSuppliers.value.length / pageSize)))
const pricePages = computed(() => Math.max(1, Math.ceil(filteredPriceRows.value.length / pageSize)))
const pagedSuppliers = computed(() => filteredSuppliers.value.slice((supplierPage.value - 1) * pageSize, supplierPage.value * pageSize))
const pagedPrices = computed(() => filteredPriceRows.value.slice((pricePage.value - 1) * pageSize, pricePage.value * pageSize))
const modules = computed(() => String(props.user?.modules || '').split(',').map(item => item.trim()))
const isAllScope = computed(() => String(props.user?.data_scope || '').includes('全部厂区'))
const canImport = computed(() => (props.user?.role === 'admin' || modules.value.includes('ALL') || modules.value.includes('dataio')) && isAllScope.value)

function money(value, digits = props.unit === 'yuan' ? 0 : 1) {
  return fmtMoney(value, props.unit, digits)
}
function amountUnit() { return moneyUnit(props.unit) }
function chartMoney(value) { return Number(value || 0) / moneyScale(props.unit) }
function signedPct(value) {
  if (value == null || !Number.isFinite(Number(value))) return '--'
  const number = Number(value)
  return `${number > 0 ? '+' : ''}${fmtPct(number)}`
}
function trendClass(value) {
  if (value == null) return 'muted'
  return Number(value) > 0.000001 ? 'up' : Number(value) < -0.000001 ? 'down' : 'muted'
}
function safePart(value) {
  return String(value && value !== 'all' ? value : '全部期间').replace(/[\\/:*?"<>|]+/g, '_')
}
function resetPriceFilters() {
  priceItemSearch.value = ''
  priceSupplierSearch.value = ''
  priceDirection.value = 'all'
  priceMinChange.value = '0'
  priceSort.value = 'changeDesc'
}
function ensureChart(instance, el) {
  if (instance?.isDisposed?.()) instance = null
  if (instance && instance.getDom() !== el) { instance.dispose(); instance = null }
  return instance || echarts.getInstanceByDom(el) || echarts.init(el)
}
function renderCharts() {
  if (!data.value || !trendEl.value || !supplierEl.value) return
  const t = themeColors()
  const monthly = data.value.monthly || []
  trendChart = ensureChart(trendChart, trendEl.value)
  trendChart.setOption({
    animationDuration: 450,
    tooltip: { trigger: 'axis' },
    legend: { bottom: 0, textStyle: { color: t.textMuted } },
    grid: { left: 62, right: 60, top: 28, bottom: 48 },
    xAxis: { type: 'category', data: monthly.map(row => row.ym), axisLabel: { color: t.textFaint }, axisLine: { lineStyle: { color: t.border } } },
    yAxis: [
      { type: 'value', name: amountUnit(), axisLabel: { color: t.textFaint }, splitLine: { lineStyle: { color: t.border } } },
      { type: 'value', name: '环比', axisLabel: { color: t.textFaint, formatter: value => `${value}%` }, splitLine: { show: false } }
    ],
    series: [
      { name: '采购净额', type: 'bar', barMaxWidth: 26, data: monthly.map(row => chartMoney(row.netAmount)), itemStyle: { color: t.finance, borderRadius: [5, 5, 0, 0] } },
      { name: '退货额', type: 'bar', barMaxWidth: 18, data: monthly.map(row => chartMoney(row.returnAmount)), itemStyle: { color: t.negative, borderRadius: [5, 5, 0, 0] } },
      { name: '净额环比', type: 'line', yAxisIndex: 1, smooth: true, symbolSize: 7, data: monthly.map(row => row.momRate == null ? null : +(Number(row.momRate) * 100).toFixed(2)), lineStyle: { width: 2, color: t.positive }, itemStyle: { color: t.positive } }
    ]
  }, true)

  const top = [...suppliers.value].sort((a, b) => Number(b.amount || 0) - Number(a.amount || 0)).slice(0, 10).reverse()
  supplierChart = ensureChart(supplierChart, supplierEl.value)
  supplierChart.setOption({
    animationDuration: 450,
    tooltip: { trigger: 'item', formatter: p => `${escapeHtml(p.name)}<br>采购净额：${money(p.value)} ${amountUnit()}<br>占比：${fmtPct(p.data.share)}` },
    grid: { left: 110, right: 34, top: 16, bottom: 28 },
    xAxis: { type: 'value', axisLabel: { color: t.textFaint }, splitLine: { lineStyle: { color: t.border } } },
    yAxis: { type: 'category', data: top.map(row => row.supplierName || row.supplierCode), axisLabel: { color: t.textMuted, width: 100, overflow: 'truncate' }, axisLine: { lineStyle: { color: t.border } } },
    series: [{ type: 'bar', barMaxWidth: 18, data: top.map(row => ({ value: chartMoney(row.amount), share: row.share, itemStyle: { color: t.finance, borderRadius: [0, 5, 5, 0] } })) }]
  }, true)
}
function resizeCharts() { trendChart?.resize(); supplierChart?.resize() }
function disposeCharts() { trendChart?.dispose(); supplierChart?.dispose(); trendChart = null; supplierChart = null }

async function load() {
  const id = ++requestId
  loading.value = true
  error.value = ''
  try {
    const result = await getPurchaseAnalysis(props.period)
    if (id !== requestId) return
    data.value = result
    supplierPage.value = 1
    pricePage.value = 1
    await nextTick()
    renderCharts()
  } catch (e) {
    if (id === requestId) error.value = e?.response?.data?.detail || e?.response?.data?.message || e.message || '采购分析加载失败'
  } finally {
    if (id === requestId) loading.value = false
  }
}

async function exportPrices() {
  if (exporting.value) return
  exporting.value = true
  error.value = ''
  try {
    const response = await exportPurchasePriceChanges(props.period)
    const url = URL.createObjectURL(response.data)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `采购同供应商价格变动_${safePart(props.period)}.csv`
    anchor.click()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) {
    error.value = `导出失败：${e?.response?.data?.message || e.message}`
  } finally { exporting.value = false }
}

function exportCurrentPrices() {
  if (loading.value || !filteredPriceRows.value.length) return
  const supplier = priceView.value === 'supplier'
  const headers = ['品号', '品名', '规格', '单位', ...(supplier ? ['供应商编号', '供应商名称'] : []),
    '最近月', '最近月数量', '最近月未税价(元)', '上期月份', '上期数量', '上期未税价(元)', '价格环比',
    `价格影响额(${amountUnit()})`, ...(!supplier ? ['上期供应商数', '最近月供应商数'] : [])]
  const rows = filteredPriceRows.value.map(row => [
    row.itemCode, row.itemName, row.specification, row.unit, ...(supplier ? [row.supplierCode, row.supplierName] : []),
    row.currentMonth, row.currentQuantity, row.currentPrice, row.previousMonth, row.previousQuantity,
    row.previousPrice, row.changeRate == null ? '' : `${Number((Number(row.changeRate) * 100).toFixed(4))}%`,
    row.priceImpact == null ? '' : Number((Number(row.priceImpact) / moneyScale(props.unit)).toFixed(2)),
    ...(!supplier ? [row.previousSupplierCount, row.currentSupplierCount] : [])
  ])
  const csv = [headers, ...rows].map(row => row.map((value, index) => {
    const text = String(value ?? '')
    const safe = index < (supplier ? 6 : 4) && /^[=+\-@\t\r]/.test(text) ? `'${text}` : text
    return `"${safe.replace(/"/g, '""')}"`
  }).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const link = document.createElement('a')
  link.href = url
  link.download = `跨月采购价格明细_${supplier ? '同供应商' : '品号整体'}_${safePart(data.value?.period || props.period)}.csv`
  document.body.appendChild(link)
  link.click()
  link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 0)
}

function chooseFile(event) {
  importFile.value = event.target.files?.[0] || null
  importValidation.value = null
  importResult.value = null
  importError.value = ''
}
async function runImport() {
  if (!importFile.value || importBusy.value) return
  const confirming = Boolean(importValidation.value)
  if (confirming) {
    const action = importMode.value === 'replace' ? '覆盖' : '追加'
    if (!window.confirm(`确认${action}导入 ${fmtNum(importValidation.value.importedRows)} 条采购明细？系统会先备份原表。`)) return
  }
  importBusy.value = true
  importError.value = ''
  importResult.value = null
  try {
    const result = await importDetailTable('fact_purchase_detail', importFile.value, importMode.value, confirming)
    if (result.requiresConfirmation) importValidation.value = result
    else {
      importResult.value = result
      importValidation.value = null
      importFile.value = null
      if (importInput.value) importInput.value.value = ''
      await load()
      emit('data-changed', { table: 'fact_purchase_detail', action: 'import' })
    }
  } catch (e) {
    importError.value = e?.response?.data?.detail || e?.response?.data?.message || e.message || '导入失败'
  } finally { importBusy.value = false }
}

watch(() => props.period, load)
watch(() => props.unit, () => nextTick(renderCharts))
watch([priceView, priceItemSearch, priceSupplierSearch, priceDirection, priceMinChange, priceSort], () => { pricePage.value = 1 })
watch(search, () => { supplierPage.value = 1; pricePage.value = 1 })
watch(importMode, () => { importValidation.value = null; importResult.value = null; importError.value = '' })
function onThemeChange() { nextTick(renderCharts) }
onMounted(() => { load(); window.addEventListener('resize', resizeCharts); window.addEventListener('theme-change', onThemeChange) })
onActivated(() => {
  if (!data.value || error.value) load()
  else nextTick(() => { renderCharts(); resizeCharts() })
})
onDeactivated(disposeCharts)
onBeforeUnmount(() => { disposeCharts(); window.removeEventListener('resize', resizeCharts); window.removeEventListener('theme-change', onThemeChange) })
</script>

<template>
  <div class="purchase-page">
    <header class="page-head">
      <div>
        <div class="eyebrow">PURCHASE INTELLIGENCE · {{ data?.scope || '数据范围校验中' }}</div>
        <h2>采购分析</h2>
        <p>跟踪采购规模、供应商集中度与同品号跨月未税价格，退货按原始负数冲减。</p>
      </div>
      <div class="head-actions">
        <input v-model="search" class="search" placeholder="搜索供应商、品号或品名" />
        <button class="btn o" :disabled="exporting || !data" @click="exportPrices">{{ exporting ? '导出中...' : '导出价格变动' }}</button>
      </div>
    </header>

    <div v-if="error" class="alert error">{{ error }}</div>
    <div v-if="loading && !data" class="loading-card">正在汇总采购数据...</div>

    <template v-if="data">
      <section class="kpis">
        <article><span>采购净额</span><strong>{{ money(summary.netAmount) }}</strong><small>{{ amountUnit() }} · 含退货冲减</small></article>
        <article><span>正向验收额</span><strong>{{ money(summary.receiptAmount) }}</strong><small>{{ amountUnit() }} · 本币未税</small></article>
        <article><span>退货额 / 退货率</span><strong class="negative">{{ money(summary.returnAmount) }}</strong><small>{{ fmtPct(summary.returnRate) }}</small></article>
        <article><span>供应商 / CR5</span><strong>{{ fmtNum(summary.supplierCount) }}</strong><small>前五集中度 {{ fmtPct(summary.topFiveConcentration) }}</small></article>
        <article><span>开票覆盖率</span><strong>{{ fmtPct(summary.invoiceCoverage) }}</strong><small>已开票 {{ money(summary.invoicedAmount) }} {{ amountUnit() }}</small></article>
        <article><span>可比品号</span><strong>{{ fmtNum(summary.comparableItemCount) }}</strong><small>共 {{ fmtNum(summary.itemCount) }} 个采购品号</small></article>
      </section>

      <section class="charts">
        <article class="panel"><div class="panel-title"><div><b>月度采购趋势</b><span>净额、退货与环比</span></div></div><div ref="trendEl" class="chart"></div></article>
        <article class="panel"><div class="panel-title"><div><b>Top 供应商</b><span>按采购净额排序</span></div></div><div ref="supplierEl" class="chart"></div></article>
      </section>

      <section class="panel table-panel">
        <div class="panel-title"><div><b>供应商采购趋势</b><span>金额、集中度、最近两个活跃月及履约信号</span></div><em>{{ fmtNum(filteredSuppliers.length) }} 家</em></div>
        <div class="table-wrap"><table class="supplier-table"><thead><tr><th>供应商</th><th>采购净额</th><th>占比</th><th>最近月</th><th>上一活跃月</th><th>趋势</th><th>品号数</th><th>开票覆盖</th><th>退货率</th></tr></thead>
          <tbody><tr v-for="row in pagedSuppliers" :key="row.supplierCode"><td><b>{{ row.supplierName || '未命名供应商' }}</b><small>{{ row.supplierCode }}</small></td><td>{{ money(row.amount) }} {{ amountUnit() }}</td><td>{{ fmtPct(row.share) }}</td><td>{{ row.currentMonth || '--' }}<small>{{ money(row.currentAmount) }} {{ amountUnit() }}</small></td><td>{{ row.previousMonth || '--' }}<small>{{ money(row.previousAmount) }} {{ amountUnit() }}</small></td><td :class="trendClass(row.trendRate)">{{ signedPct(row.trendRate) }}</td><td>{{ fmtNum(row.itemCount) }}</td><td>{{ fmtPct(row.invoiceCoverage) }}</td><td :class="row.returnRate > 0.03 ? 'down' : ''">{{ fmtPct(row.returnRate) }}</td></tr>
          <tr v-if="!pagedSuppliers.length"><td colspan="9" class="empty">没有匹配的供应商</td></tr></tbody></table></div>
        <div class="pager"><span>第 {{ supplierPage }} / {{ supplierPages }} 页</span><button :disabled="supplierPage <= 1" @click="supplierPage--">上一页</button><button :disabled="supplierPage >= supplierPages" @click="supplierPage++">下一页</button></div>
      </section>

      <section class="panel table-panel">
        <div class="panel-title price-head"><div><b>跨月采购价格变化</b><span>最近两个有正向验收的月份；价格影响额 = 价差 × 最近月数量</span></div><div class="seg"><button :disabled="loading || !filteredPriceRows.length" title="按当前视图、筛选和排序导出全部明细（含所有分页）" @click="exportCurrentPrices">导出当前明细</button><button :class="{ active: priceView === 'item' }" @click="priceView = 'item'">品号整体</button><button :class="{ active: priceView === 'supplier' }" @click="priceView = 'supplier'">同供应商</button></div></div>
        <div class="price-filters">
          <label class="filter-search"><span>物料</span><input v-model="priceItemSearch" placeholder="品号、品名或规格" /></label>
          <label v-if="priceView === 'supplier'" class="filter-search"><span>供应商</span><input v-model="priceSupplierSearch" placeholder="名称或编号" /></label>
          <label><span>涨跌方向</span><select v-model="priceDirection"><option value="all">全部</option><option value="up">仅上涨</option><option value="down">仅下降</option><option value="flat">仅持平</option></select></label>
          <label><span>最小波动</span><select v-model="priceMinChange"><option value="0">不限</option><option value="0.05">≥ 5%</option><option value="0.1">≥ 10%</option><option value="0.2">≥ 20%</option></select></label>
          <label class="sort-filter"><span>排序</span><select v-model="priceSort"><option value="changeDesc">价格环比：降序</option><option value="changeAsc">价格环比：升序</option><option value="changeAbsDesc">波动幅度：大到小</option><option value="impactAbsDesc">价格影响额：大到小</option><option value="currentPriceDesc">最近月未税价：高到低</option></select></label>
          <button v-if="hasPriceFilters" class="filter-reset" @click="resetPriceFilters">重置</button>
          <em>筛选后 {{ fmtNum(filteredPriceRows.length) }} / {{ fmtNum(priceRows.length) }} 条</em>
        </div>
        <div class="table-wrap"><table class="price-table" :class="priceView === 'supplier' ? 'with-supplier' : 'item-only'"><thead><tr><th>品号 / 品名</th><th v-if="priceView === 'supplier'">供应商</th><th>规格 / 单位</th><th>最近月未税价</th><th>上期未税价</th><th>价格环比</th><th>价格影响额</th><th v-if="priceView === 'item'">供应商数变化</th></tr></thead>
          <tbody><tr v-for="row in pagedPrices" :key="`${row.itemCode}-${row.unit}-${row.supplierCode}`"><td><b>{{ row.itemCode }}</b><small>{{ row.itemName || '--' }}</small></td><td v-if="priceView === 'supplier'"><b>{{ row.supplierName || row.supplierCode }}</b><small>{{ row.supplierCode }}</small></td><td>{{ row.specification || '--' }}<small>{{ row.unit }}</small></td><td>{{ fmtNum(row.currentPrice, 4) }}<small>{{ row.currentMonth }} · {{ fmtNum(row.currentQuantity, 2) }}</small></td><td>{{ fmtNum(row.previousPrice, 4) }}<small>{{ row.previousMonth }} · {{ fmtNum(row.previousQuantity, 2) }}</small></td><td :class="trendClass(row.changeRate)">{{ signedPct(row.changeRate) }}</td><td :class="trendClass(row.priceImpact)">{{ money(row.priceImpact, 2) }} {{ amountUnit() }}</td><td v-if="priceView === 'item'">{{ row.previousSupplierCount }} → {{ row.currentSupplierCount }}</td></tr>
          <tr v-if="!pagedPrices.length"><td :colspan="priceView === 'supplier' ? 7 : 8" class="empty">没有符合条件的跨月可比价格</td></tr></tbody></table></div>
        <div class="pager"><span>第 {{ pricePage }} / {{ pricePages }} 页 · {{ fmtNum(filteredPriceRows.length) }} 条</span><button :disabled="pricePage <= 1" @click="pricePage--">上一页</button><button :disabled="pricePage >= pricePages" @click="pricePage++">下一页</button></div>
      </section>

      <section v-if="canImport" class="panel import-panel">
        <div class="panel-title"><div><b>采购明细安全导入</b><span>先在事务中模拟校验，确认后自动备份原表并正式导入</span></div><a class="btn o" href="/api/detail/import-template?table=fact_purchase_detail">下载导入模板</a></div>
        <div class="import-actions"><select v-model="importMode"><option value="replace">覆盖导入</option><option value="append">追加导入</option></select><label class="btn o file">选择 CSV<input ref="importInput" type="file" accept=".csv,text/csv" @change="chooseFile" /></label><span>{{ importFile?.name || '未选择文件' }}</span><button class="btn p" :disabled="!importFile || importBusy" @click="runImport">{{ importBusy ? '处理中...' : importValidation ? '确认正式导入' : '校验并预览' }}</button></div>
        <div v-if="importValidation" class="import-status warning"><b>模拟校验通过</b>：现有 {{ fmtNum(importValidation.existingRows) }} 条，本次 {{ fmtNum(importValidation.importedRows) }} 条，导入后预计 {{ fmtNum(importValidation.finalRows) }} 条。请核对后再次确认。</div>
        <div v-if="importResult" class="import-status ok">导入成功：写入 {{ fmtNum(importResult.importedRows) }} 条，当前共 {{ fmtNum(importResult.rows) }} 条；原表快照 {{ importResult.backup?.relativePath }}。</div>
        <div v-if="importError" class="import-status error">{{ importError }}</div>
      </section>

      <p class="method">口径：{{ data.calculation }}</p>
    </template>
  </div>
</template>

<style scoped>
.purchase-page{display:flex;flex-direction:column;gap:14px;min-width:0}.page-head{display:flex;align-items:flex-end;justify-content:space-between;gap:20px}.page-head h2{margin:4px 0;font-size:26px}.page-head p,.panel-title span,.method{margin:0;color:var(--mut);font-size:11px;line-height:1.6}.eyebrow{font-size:9px;letter-spacing:.16em;color:var(--accent)}.head-actions{display:flex;gap:8px;align-items:center}.search{width:240px;min-height:36px;border:1px solid var(--line);border-radius:8px;padding:0 11px;background:var(--surface-panel);color:var(--text)}.kpis{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:9px}.kpis article,.panel,.loading-card{border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-panel);box-shadow:var(--shadow-card)}.kpis article{padding:13px 14px;min-width:0}.kpis span,.kpis small{display:block;color:var(--mut);font-size:10px}.kpis strong{display:block;margin:6px 0 3px;font-size:20px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.negative,.down{color:var(--state-negative)!important}.up{color:var(--state-positive)!important}.muted{color:var(--mut)!important}.charts{display:grid;grid-template-columns:minmax(0,1.35fr) minmax(0,1fr);gap:12px}.panel{padding:15px;min-width:0}.panel-title{display:flex;align-items:flex-start;justify-content:space-between;gap:12px}.panel-title>div:first-child{display:flex;flex-direction:column;gap:3px}.panel-title b{font-size:13px}.panel-title em{font-style:normal;color:var(--mut);font-size:11px}.chart{height:280px;margin-top:5px}.table-panel{padding-bottom:10px}.table-wrap{overflow:auto;margin-top:12px;border:1px solid var(--border-subtle);border-radius:9px}table{width:100%;border-collapse:collapse;min-width:920px;font-size:11px}th{padding:9px 10px;text-align:left;color:var(--mut);font-size:9px;letter-spacing:.05em;background:var(--surface-raised);white-space:nowrap}td{padding:9px 10px;border-top:1px solid var(--border-subtle);white-space:nowrap}td b,td small{display:block}td small{margin-top:2px;color:var(--mut);font-size:9px}.supplier-table,.price-table{table-layout:fixed}.supplier-table th,.supplier-table td{text-align:right}.supplier-table th:first-child,.supplier-table td:first-child{text-align:left}.supplier-table th:nth-child(1){width:20%}.supplier-table th:nth-child(2){width:15%}.supplier-table th:nth-child(3){width:9%}.supplier-table th:nth-child(4),.supplier-table th:nth-child(5){width:12%}.supplier-table th:nth-child(6){width:10%}.supplier-table th:nth-child(7){width:7%}.supplier-table th:nth-child(8){width:9%}.supplier-table th:nth-child(9){width:6%}.price-table th,.price-table td{text-align:right}.price-table th:first-child,.price-table td:first-child{text-align:left}.price-table.with-supplier th:nth-child(2),.price-table.with-supplier td:nth-child(2),.price-table.with-supplier th:nth-child(3),.price-table.with-supplier td:nth-child(3),.price-table.item-only th:nth-child(2),.price-table.item-only td:nth-child(2){text-align:left}.price-table.with-supplier th:nth-child(1){width:15%}.price-table.with-supplier th:nth-child(2){width:14%}.price-table.with-supplier th:nth-child(3){width:25%}.price-table.with-supplier th:nth-child(4),.price-table.with-supplier th:nth-child(5){width:13%}.price-table.with-supplier th:nth-child(6){width:9%}.price-table.with-supplier th:nth-child(7){width:11%}.price-table.item-only th:nth-child(1){width:20%}.price-table.item-only th:nth-child(2){width:25%}.price-table.item-only th:nth-child(3),.price-table.item-only th:nth-child(4){width:14%}.price-table.item-only th:nth-child(5){width:10%}.price-table.item-only th:nth-child(6){width:11%}.price-table.item-only th:nth-child(7){width:6%}.supplier-table td,.price-table td{overflow:hidden;text-overflow:ellipsis}.empty{text-align:center!important;color:var(--mut);padding:28px}.pager{display:flex;justify-content:flex-end;align-items:center;gap:7px;margin-top:9px;color:var(--mut);font-size:10px}.pager button,.seg button{border:1px solid var(--line);background:var(--surface-raised);color:var(--text-muted);border-radius:6px;padding:5px 9px}.pager button:disabled{opacity:.4}.seg{display:flex;gap:4px}.seg button.active{background:var(--accent);border-color:var(--accent);color:#fff}.price-filters{display:flex;align-items:flex-end;gap:8px;flex-wrap:wrap;margin-top:12px;padding:10px;border:1px solid var(--border-subtle);border-radius:9px;background:var(--surface-raised)}.price-filters label{display:flex;flex-direction:column;gap:4px}.price-filters label>span{color:var(--mut);font-size:9px}.price-filters input,.price-filters select{height:32px;border:1px solid var(--line);border-radius:7px;background:var(--surface-panel);color:var(--text);padding:0 9px;font-size:11px}.price-filters input{width:170px}.price-filters .sort-filter select{min-width:168px}.price-filters em{margin-left:auto;align-self:center;color:var(--mut);font-size:10px;font-style:normal;white-space:nowrap}.filter-reset{height:32px;border:1px solid var(--line);border-radius:7px;background:transparent;color:var(--text-muted);padding:0 11px}.filter-reset:hover{border-color:var(--accent);color:var(--accent)}.import-panel{display:flex;flex-direction:column;gap:12px}.import-actions{display:flex;align-items:center;gap:8px;flex-wrap:wrap}.import-actions select{min-height:34px;border:1px solid var(--line);border-radius:7px;background:var(--surface-raised);color:var(--text);padding:0 8px}.import-actions span{color:var(--mut);font-size:10px;max-width:280px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.file input{display:none}.import-status,.alert{padding:10px 12px;border-radius:8px;font-size:11px}.warning{background:var(--state-attention-soft);color:var(--state-attention);border:1px solid var(--state-attention)}.ok{background:var(--state-positive-soft);color:var(--state-positive);border:1px solid var(--state-positive)}.error{background:var(--state-negative-soft);color:var(--state-negative);border:1px solid var(--state-negative)}.loading-card{padding:40px;text-align:center;color:var(--mut)}.method{padding:0 3px 10px}.btn{min-height:34px}.price-head{align-items:center}
@container page-content (max-width:1100px){.kpis{grid-template-columns:repeat(3,minmax(0,1fr))}.charts{grid-template-columns:1fr}.page-head{align-items:flex-start;flex-direction:column}.head-actions{width:100%}.search{flex:1}}
@container page-content (max-width:650px){.kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.head-actions{align-items:stretch;flex-direction:column}.search{width:100%}.price-head{align-items:flex-start;flex-direction:column}.price-filters{align-items:stretch}.price-filters label,.price-filters input,.price-filters select{width:100%!important}.price-filters em{margin-left:0}}
</style>
