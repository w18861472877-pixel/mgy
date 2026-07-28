<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { exportSkuPriceImpactDetails, exportSkuUnmatchedProductDetails, fmtMoney, fmtNum, fmtPct, getSkuProfitability, moneyScale, moneyUnit } from '../api'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' },
  drill: { type: Object, default: null }
})

const data = ref(null)
const loading = ref(false)
const error = ref('')
const search = ref('')
const statusFilter = ref('all')
const categoryFilter = ref('all')
const sortBy = ref('profitDesc')
const page = ref(1)
const pageSize = ref(20)
const selectedSku = ref('')
const unmatchedExporting = ref(false)
const priceImpactExporting = ref(false)
const priceImpactExportType = ref('')
const trendEl = ref(null)
const rankEl = ref(null)
const scatterEl = ref(null)
const priceImpactEl = ref(null)
let trendChart
let rankChart
let scatterChart
let priceImpactChart
let loadRequestId = 0

const rows = computed(() => data.value?.rows || [])
const priceImpactSummary = computed(() => data.value?.priceImpact?.summary || {})
const priceImpactDetails = computed(() => [...rows.value]
  .filter((row) => Number(row.priceMatchedQty || 0) > 0)
  .sort((a, b) => Math.abs(Number(b.netPriceImpact || 0)) - Math.abs(Number(a.netPriceImpact || 0))))
const unmatchedProductRows = computed(() => Number(data.value?.productMatch?.unmatchedRowCount || 0))
const unmatchedProductSkus = computed(() => Number(data.value?.productMatch?.unmatchedSkuCount || 0))
const categories = computed(() => [...new Set(rows.value.map((row) => row.category).filter(Boolean))].sort())
const filteredRows = computed(() => {
  const keyword = search.value.trim().toLowerCase()
  const result = rows.value.filter((row) => {
    const keywordMatched = !keyword || `${row.sku} ${row.name} ${row.category}`.toLowerCase().includes(keyword)
    const statusMatched = statusFilter.value === 'all' || row.status === statusFilter.value
    const categoryMatched = categoryFilter.value === 'all' || row.category === categoryFilter.value
    return keywordMatched && statusMatched && categoryMatched
  })
  const sorters = {
    profitDesc: (a, b) => Number(b.operatingProfit) - Number(a.operatingProfit),
    profitAsc: (a, b) => Number(a.operatingProfit) - Number(b.operatingProfit),
    marginDesc: (a, b) => Number(b.operatingMargin) - Number(a.operatingMargin),
    marginAsc: (a, b) => Number(a.operatingMargin) - Number(b.operatingMargin),
    revenueDesc: (a, b) => Number(b.revenue) - Number(a.revenue),
    priceImpactDesc: (a, b) => Math.abs(Number(b.netPriceImpact || 0)) - Math.abs(Number(a.netPriceImpact || 0)),
    varianceDesc: (a, b) => Number(b.standardVarianceRate ?? -Infinity) - Number(a.standardVarianceRate ?? -Infinity)
  }
  return [...result].sort(sorters[sortBy.value] || sorters.profitDesc)
})
const totalPages = computed(() => Math.max(1, Math.ceil(filteredRows.value.length / pageSize.value)))
const pagedRows = computed(() => filteredRows.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))
const pageStart = computed(() => filteredRows.value.length ? (page.value - 1) * pageSize.value + 1 : 0)
const pageEnd = computed(() => Math.min(page.value * pageSize.value, filteredRows.value.length))
const selected = computed(() => rows.value.find((row) => row.sku === selectedSku.value) || rows.value[0] || null)
const maxSelectedCost = computed(() => {
  if (!selected.value) return 1
  return Math.max(1, selected.value.material, selected.value.outsourcing, selected.value.machining, selected.value.packaging, selected.value.allocatedManufacturing, selected.value.allocatedPeriodExpense)
})

function money(value, digits = props.unit === 'yuan' ? 0 : 1) {
  return fmtMoney(value, props.unit, digits)
}
function unitLabel() {
  return moneyUnit(props.unit)
}
function signedMoney(value) {
  const n = Number(value || 0)
  return `${n > 0 ? '+' : ''}${money(n)}`
}
function chartMoney(value) {
  return +(Number(value || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
}
function resetPage() {
  page.value = 1
}
function selectRow(row) {
  selectedSku.value = row.sku
}
function applyDrill() {
  if (props.drill?.module !== 'sku-profitability' || !props.drill?.sku) return
  search.value = props.drill.sku
  statusFilter.value = 'all'
  categoryFilter.value = 'all'
  selectedSku.value = props.drill.sku
  page.value = 1
}
function costWidth(value) {
  return `${Math.max(2, Number(value || 0) / maxSelectedCost.value * 100)}%`
}
function csvCell(value) {
  const text = String(value ?? '')
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
}
function exportCsv() {
  const headers = ['SKU', '名称', '产品类别', '销量', `收入(${unitLabel()})`, '上一版基准价(元)', '本期基准价(元)', `价格匹配范围销售明细收入(${unitLabel()})`, `上一版基准收入(${unitLabel()})`, `本期基准收入(${unitLabel()})`, `调价影响(${unitLabel()})`, `折扣/溢价影响(${unitLabel()})`, `净价格影响(${unitLabel()})`, '价格历史匹配行', '原单价兜底行', '价格基准覆盖率', `直接成本(${unitLabel()})`, `直接贡献(${unitLabel()})`, '直接贡献率', `分摊制造费用(${unitLabel()})`, `分摊营业利润前费用(${unitLabel()})`, `经营利润(${unitLabel()})`, '经营利润率', '单位售价(元)', '单位直接成本(元)', '标准单位成本(元)', '标准成本偏差率', '状态']
  const body = filteredRows.value.map((row) => [
    row.sku, row.name, row.category, fmtNum(row.qty, 1), money(row.revenue), row.previousReferencePrice == null ? '' : fmtNum(row.previousReferencePrice, 2), row.currentReferencePrice == null ? '' : fmtNum(row.currentReferencePrice, 2), money(row.salesDetailRevenue), money(row.previousBaselineRevenue), money(row.currentBaselineRevenue), money(row.priceChangeImpact), money(row.discountRevenueImpact), money(row.netPriceImpact), row.priceHistoryBaselineRows, row.originalPriceFallbackRows, fmtPct(row.priceBaselineCoverage), money(row.directCost), money(row.directContribution), fmtPct(row.directMargin), money(row.allocatedManufacturing), money(row.allocatedPeriodExpense), money(row.operatingProfit), fmtPct(row.operatingMargin), fmtNum(row.unitRevenue, 2), fmtNum(row.unitDirectCost, 2), row.standardUnitCost == null ? '' : fmtNum(row.standardUnitCost, 2), row.standardVarianceRate == null ? '' : fmtPct(row.standardVarianceRate), row.status
  ])
  const csv = [headers, ...body].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = `SKU盈利分析_${props.period}_${props.company}_${unitLabel()}.csv`
  anchor.click()
  URL.revokeObjectURL(url)
}

function safeFilePart(value, fallback) {
  const text = !value || value === 'all' ? fallback : String(value)
  return text.replace(/[\\/:*?"<>|]+/g, '_')
}
async function exportUnmatchedProductDetails() {
  if (!unmatchedProductRows.value || unmatchedExporting.value) return
  unmatchedExporting.value = true
  error.value = ''
  try {
    const response = await exportSkuUnmatchedProductDetails(props.period, props.company)
    const url = URL.createObjectURL(response.data)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `销售SKU2未匹配成品维度明细_${safeFilePart(props.period, '全部期间')}_${safeFilePart(props.company, '全部公司')}.csv`
    document.body.appendChild(anchor)
    anchor.click()
    anchor.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) {
    let message = e?.message || '未知错误'
    if (e?.response?.data instanceof Blob) {
      try {
        const payload = JSON.parse(await e.response.data.text())
        message = payload.detail || payload.message || message
      } catch { /* 保留请求错误信息 */ }
    } else {
      message = e?.response?.data?.detail || e?.response?.data?.message || message
    }
    error.value = '未匹配成品维度明细导出失败：' + message
  } finally {
    unmatchedExporting.value = false
  }
}

async function exportPriceImpactDetails(type = 'all', title = '销售价格影响逐笔明细') {
  if (priceImpactExporting.value) return
  const exportType = typeof type === 'string' ? type : 'all'
  priceImpactExporting.value = true
  priceImpactExportType.value = exportType
  error.value = ''
  try {
    const response = await exportSkuPriceImpactDetails(props.period, props.company, exportType)
    const url = URL.createObjectURL(response.data)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `${title}_${safeFilePart(props.period, '全部期间')}_${safeFilePart(props.company, '全部公司')}.csv`
    document.body.appendChild(anchor)
    anchor.click()
    anchor.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) {
    let message = e?.message || '未知错误'
    if (e?.response?.data instanceof Blob) {
      try {
        const payload = JSON.parse(await e.response.data.text())
        message = payload.detail || payload.message || message
      } catch { /* 保留请求错误信息 */ }
    } else {
      message = e?.response?.data?.detail || e?.response?.data?.message || message
    }
    error.value = '销售价格影响明细导出失败：' + message
  } finally {
    priceImpactExporting.value = false
    priceImpactExportType.value = ''
  }
}

function ensureChart(instance, element) {
  if (instance?.isDisposed?.()) instance = null
  if (instance && instance.getDom() !== element) {
    instance.dispose()
    instance = null
  }
  return instance || echarts.getInstanceByDom(element) || echarts.init(element)
}
function disposeCharts() {
  for (const chart of [trendChart, rankChart, scatterChart, priceImpactChart]) {
    if (chart && !chart.isDisposed()) chart.dispose()
  }
  trendChart = null
  rankChart = null
  scatterChart = null
  priceImpactChart = null
}
function renderCharts() {
  if (!data.value) return
  if (!rows.value.length) {
    disposeCharts()
    return
  }
  if (!trendEl.value || !rankEl.value || !scatterEl.value) return
  const trend = data.value.trend || []
  trendChart = ensureChart(trendChart, trendEl.value)
  trendChart.setOption({
    tooltip: { trigger: 'axis' },
    legend: { bottom: 0, textStyle: { fontSize: 11 } },
    grid: { left: 62, right: 28, top: 28, bottom: 48 },
    xAxis: { type: 'category', data: trend.map((item) => item.ym) },
    yAxis: [
      { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: '#edf1f7' } } },
      { type: 'value', name: '利润率', axisLabel: { formatter: '{value}%' }, splitLine: { show: false } }
    ],
    series: [
      { name: '收入', type: 'bar', barMaxWidth: 28, data: trend.map((item) => chartMoney(item.revenue)), itemStyle: { color: '#8ab8ff', borderRadius: [5, 5, 0, 0] } },
      { name: '经营利润', type: 'line', smooth: true, symbolSize: 7, data: trend.map((item) => chartMoney(item.operatingProfit)), lineStyle: { width: 3, color: '#2f6fed' }, itemStyle: { color: '#2f6fed' } },
      { name: '经营利润率', type: 'line', yAxisIndex: 1, smooth: true, data: trend.map((item) => +(Number(item.operatingMargin || 0) * 100).toFixed(1)), lineStyle: { width: 2, color: '#f2a900' }, itemStyle: { color: '#f2a900' } }
    ]
  }, true)

  const profits = [...rows.value].sort((a, b) => b.operatingProfit - a.operatingProfit).slice(0, 6)
  const losses = [...rows.value].filter((row) => row.operatingProfit < 0).sort((a, b) => a.operatingProfit - b.operatingProfit).slice(0, 6).reverse()
  const portfolio = [...profits, ...losses.filter((row) => !profits.some((item) => item.sku === row.sku))]
  rankChart = ensureChart(rankChart, rankEl.value)
  rankChart.setOption({
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, valueFormatter: (value) => `${fmtNum(value, 1)} ${unitLabel()}` },
    grid: { left: 86, right: 28, top: 18, bottom: 24 },
    xAxis: { type: 'value', splitLine: { lineStyle: { color: '#edf1f7' } } },
    yAxis: { type: 'category', data: portfolio.map((row) => row.sku), axisLabel: { width: 76, overflow: 'truncate' } },
    series: [{
      type: 'bar',
      barMaxWidth: 18,
      data: portfolio.map((row) => ({ value: chartMoney(row.operatingProfit), itemStyle: { color: row.operatingProfit >= 0 ? '#2f6fed' : '#ef4d63', borderRadius: row.operatingProfit >= 0 ? [0, 5, 5, 0] : [5, 0, 0, 5] } }))
    }]
  }, true)

  scatterChart = ensureChart(scatterChart, scatterEl.value)
  scatterChart.setOption({
    tooltip: {
      formatter: (params) => {
        const row = params.data.row
        return `<b>${row.sku}</b><br>${row.name}<br>收入：${money(row.revenue)} ${unitLabel()}<br>经营利润率：${fmtPct(row.operatingMargin)}<br>销量：${fmtNum(row.qty, 1)}`
      }
    },
    grid: { left: 62, right: 30, top: 28, bottom: 42 },
    xAxis: { type: 'value', name: `收入(${unitLabel()})`, splitLine: { lineStyle: { color: '#edf1f7' } } },
    yAxis: { type: 'value', name: '经营利润率', axisLabel: { formatter: '{value}%' }, splitLine: { lineStyle: { color: '#edf1f7' } } },
    series: [{
      type: 'scatter',
      data: rows.value.map((row) => ({
        value: [chartMoney(row.revenue), +(row.operatingMargin * 100).toFixed(1), row.qty],
        row,
        itemStyle: { color: row.operatingProfit >= 0 ? '#2f6fed' : '#ef4d63', opacity: 0.72 },
        symbolSize: Math.max(8, Math.min(30, 7 + Math.sqrt(Math.abs(Number(row.qty || 0))) / 3))
      }))
    }]
  }, true)

  const priceTrend = data.value.priceImpact?.trend || []
  if (priceImpactEl.value) {
    priceImpactChart = ensureChart(priceImpactChart, priceImpactEl.value)
    priceImpactChart.setOption({
      tooltip: { trigger: 'axis', valueFormatter: (value) => `${fmtNum(value, 2)} ${unitLabel()}` },
      legend: { bottom: 0, textStyle: { fontSize: 11 } },
      grid: { left: 68, right: 28, top: 28, bottom: 48 },
      xAxis: { type: 'category', data: priceTrend.map((item) => item.ym) },
      yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: '#edf1f7' } } },
      series: [
        { name: '调价影响', type: 'bar', barMaxWidth: 24, data: priceTrend.map((item) => chartMoney(item.priceChangeImpact)), itemStyle: { color: '#6d8ff0', borderRadius: [4, 4, 0, 0] } },
        { name: '折扣/溢价影响', type: 'bar', barMaxWidth: 24, data: priceTrend.map((item) => chartMoney(item.discountRevenueImpact)), itemStyle: { color: '#e6a548', borderRadius: [4, 4, 0, 0] } },
        { name: '净价格影响', type: 'line', smooth: true, symbolSize: 7, data: priceTrend.map((item) => chartMoney(item.netPriceImpact)), lineStyle: { width: 3, color: '#2ca58d' }, itemStyle: { color: '#2ca58d' } }
      ]
    }, true)
  }
}

function onResize() {
  trendChart?.resize()
  rankChart?.resize()
  scatterChart?.resize()
  priceImpactChart?.resize()
}
async function load() {
  const requestId = ++loadRequestId
  loading.value = true
  error.value = ''
  try {
    const result = await getSkuProfitability(props.period, props.company)
    if (requestId !== loadRequestId) return
    data.value = result
    selectedSku.value = data.value.rows?.[0]?.sku || ''
    page.value = 1
    applyDrill()
    await nextTick()
    renderCharts()
  } catch (e) {
    if (requestId !== loadRequestId) return
    error.value = 'SKU 盈利数据加载失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
  } finally {
    if (requestId === loadRequestId) loading.value = false
  }
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  load()
})
onBeforeUnmount(() => {
  loadRequestId++
  window.removeEventListener('resize', onResize)
  disposeCharts()
})
watch(() => [props.period, props.company], load)
watch(() => props.unit, () => nextTick(renderCharts))
watch([search, statusFilter, categoryFilter, sortBy, pageSize], resetPage)
watch(() => props.drill?.nonce, applyDrill)
watch(totalPages, (value) => { if (page.value > value) page.value = value })
</script>

<template>
  <div class="sku-profit-page">
    <div class="sku-profit-title">
      <div>
        <h2>SKU 盈利分析</h2>
        <p>在集团统一定价背景下，识别利润贡献、成本压力与亏损 SKU</p>
      </div>
      <div class="sku-title-actions">
        <span v-if="unmatchedProductRows" class="sku-unmatched-summary">销售 SKU2 未匹配：{{ fmtNum(unmatchedProductRows) }} 行 / {{ fmtNum(unmatchedProductSkus) }} 个 SKU</span>
        <button class="btn o" :disabled="loading || !unmatchedProductRows || unmatchedExporting" @click="exportUnmatchedProductDetails">
          {{ unmatchedExporting ? '导出中...' : `导出未匹配明细（${fmtNum(unmatchedProductRows)}）` }}
        </button>
        <button class="btn o" :disabled="!filteredRows.length" @click="exportCsv">导出当前结果</button>
      </div>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-if="loading && !data" class="loading">正在计算 SKU 盈利能力…</div>

    <template v-if="data">
      <div class="allocation-note">
        <b>管理口径</b>
        <span>{{ data.allocation.manufacturing }}</span>
        <span>{{ data.allocation.periodExpense }}</span>
        <span>直接贡献用于观察产品本身，经营利润用于观察分摊后结果</span>
      </div>
      <div v-if="Number(data.salesQuality?.revenueInvalidRows || 0) || Number(data.salesQuality?.zeroRevenueRows || 0) || Number(data.salesQuality?.costInvalidRows || 0) || Number(data.salesQuality?.standardCostUnmatchedRows || 0)" class="sales-quality-warning">
        <b>销售盈利口径待核对</b>
        <span v-if="data.salesQuality.revenueInvalidRows">未定价 {{ fmtNum(data.salesQuality.revenueInvalidRows) }} 行</span>
        <span v-if="data.salesQuality.zeroRevenueRows">非零销量零收入 {{ fmtNum(data.salesQuality.zeroRevenueRows) }} 行</span>
        <span v-if="data.salesQuality.costInvalidRows">成本快照缺失 {{ fmtNum(data.salesQuality.costInvalidRows) }} 行</span>
        <span v-if="data.salesQuality.standardCostUnmatchedRows">标准成本版本未匹配 {{ fmtNum(data.salesQuality.standardCostUnmatchedRows) }} 行</span>
      </div>
      <div v-if="Math.abs(Number(data.summary.unallocatedManufacturing || 0)) > 0.01 || Math.abs(Number(data.summary.unallocatedPeriodExpense || 0)) > 0.01" class="sales-quality-warning allocation-warning">
        <b>存在未分摊费用</b>
        <span>制造费用 {{ money(data.summary.unallocatedManufacturing) }} {{ unitLabel() }}</span>
        <span>营业利润前费用 {{ money(data.summary.unallocatedPeriodExpense) }} {{ unitLabel() }}</span>
        <span>以上费用已计入汇总经营利润，不会因没有销售而遗漏。</span>
      </div>

      <div class="kpis sku-profit-kpis">
        <div class="kpi">
          <div class="lab">SKU 数量</div>
          <div class="val">{{ fmtNum(data.summary.skuCount) }}<small>个</small></div>
          <div class="sub">盈利 {{ data.summary.profitableSkuCount }} · 亏损 {{ data.summary.lossSkuCount }}</div>
        </div>
        <div class="kpi">
          <div class="lab">销售收入</div>
          <div class="val">{{ money(data.summary.revenue) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">销量 {{ fmtNum(data.summary.qty, 1) }}</div>
        </div>
        <div class="kpi">
          <div class="lab">直接贡献</div>
          <div class="val" :class="data.summary.directContribution >= 0 ? 'pos' : 'neg'">{{ signedMoney(data.summary.directContribution) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">贡献率 {{ fmtPct(data.summary.directMargin) }}</div>
        </div>
        <div class="kpi">
          <div class="lab">经营利润（含未分摊费用）</div>
          <div class="val" :class="data.summary.operatingProfit >= 0 ? 'pos' : 'neg'">{{ signedMoney(data.summary.operatingProfit) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">利润率 {{ fmtPct(data.summary.operatingMargin) }}</div>
        </div>
        <div class="kpi">
          <div class="lab">亏损 SKU 金额</div>
          <div class="val neg">{{ money(data.summary.lossAmount) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">{{ data.summary.lossSkuCount }} 个 SKU 需关注</div>
        </div>
        <div class="kpi">
          <div class="lab">Top10 利润集中度</div>
          <div class="val">{{ fmtPct(data.summary.top10ProfitConcentration) }}</div>
          <div class="sub">衡量利润对头部 SKU 的依赖</div>
        </div>
      </div>

      <div v-if="!rows.length" class="card sku-empty">
        当前期间没有销售数据；期间费用仍已计入上方经营利润，并列为未分摊费用。可切换到有销售记录的月份查看 SKU 明细。
      </div>

      <template v-else>
        <div class="card sku-price-impact-card">
          <div class="sku-price-impact-head">
            <div>
              <h3>销售单价变化对收入的影响</h3>
              <div class="hint">{{ data.priceImpact.calculation }}</div>
            </div>
            <div class="sku-price-head-actions">
              <span class="sku-price-source">价格基准覆盖 {{ fmtPct(priceImpactSummary.baselineCoverage) }} · {{ fmtNum(priceImpactSummary.matchedRows) }}/{{ fmtNum(priceImpactSummary.rowCount) }} 行</span>
              <button class="btn o sm" :disabled="priceImpactExporting" @click="exportPriceImpactDetails('all', '销售价格影响逐笔明细')">{{ priceImpactExporting ? '导出中...' : '导出逐笔计算明细' }}</button>
            </div>
          </div>
          <div class="sku-price-impact-body">
            <div class="sku-price-impact-kpis">
              <div>
                <span>基准价调价影响</span>
                <b :class="Number(priceImpactSummary.priceChangeImpact || 0) >= 0 ? 'pos' : 'neg'">{{ signedMoney(priceImpactSummary.priceChangeImpact) }} <small>{{ unitLabel() }}</small></b>
                <em>本期基准价相对上一版</em>
                <button class="sku-impact-export" :disabled="priceImpactExporting" @click="exportPriceImpactDetails('price-change', '基准价调价影响明细')">{{ priceImpactExportType === 'price-change' ? '导出中...' : '导出调价明细' }}</button>
              </div>
              <div>
                <span>折扣 / 溢价影响</span>
                <b :class="Number(priceImpactSummary.discountRevenueImpact || 0) >= 0 ? 'pos' : 'neg'">{{ signedMoney(priceImpactSummary.discountRevenueImpact) }} <small>{{ unitLabel() }}</small></b>
                <em>销售明细收入相对本期基准收入</em>
                <button class="sku-impact-export" :disabled="priceImpactExporting" @click="exportPriceImpactDetails('discount', '折扣溢价影响明细')">{{ priceImpactExportType === 'discount' ? '导出中...' : '导出折扣/溢价明细' }}</button>
              </div>
              <div>
                <span>净价格影响</span>
                <b :class="Number(priceImpactSummary.netPriceImpact || 0) >= 0 ? 'pos' : 'neg'">{{ signedMoney(priceImpactSummary.netPriceImpact) }} <small>{{ unitLabel() }}</small></b>
                <em>调价与折扣 / 溢价的合计</em>
                <button class="sku-impact-export" :disabled="priceImpactExporting" @click="exportPriceImpactDetails('net', '净价格影响明细')">{{ priceImpactExportType === 'net' ? '导出中...' : '导出净影响明细' }}</button>
              </div>
              <div>
                <span>价格基准覆盖率</span>
                <b>{{ fmtPct(priceImpactSummary.baselineCoverage) }}</b>
                <em>未覆盖记录不计入价格影响</em>
                <button class="sku-impact-export" :disabled="priceImpactExporting" @click="exportPriceImpactDetails('unmatched', '价格基准未匹配明细')">{{ priceImpactExportType === 'unmatched' ? '导出中...' : '导出未匹配明细' }}</button>
              </div>
            </div>
            <div ref="priceImpactEl" class="chart sku-price-impact-chart"></div>
          </div>
          <div class="sku-price-revenue-bridge">
            <div>
              <span>参与计算的销售明细收入</span>
              <b>{{ money(priceImpactSummary.salesDetailRevenue) }} {{ unitLabel() }}</b>
              <em>取 fact_sales.销售价格，仅含已匹配基准的记录</em>
            </div>
            <div>
              <span>本期基准收入</span>
              <b>{{ money(priceImpactSummary.currentBaselineRevenue) }} {{ unitLabel() }}</b>
              <em>销售日期有效的本期基准价 × 销量</em>
            </div>
            <div>
              <span>上一版基准收入</span>
              <b>{{ money(priceImpactSummary.previousBaselineRevenue) }} {{ unitLabel() }}</b>
              <em>上一版基准价 × 销量；没有上一版时等于本期</em>
            </div>
            <div>
              <span>未参与计算的销售明细收入</span>
              <b>{{ money(priceImpactSummary.unmatchedSalesDetailRevenue) }} {{ unitLabel() }}</b>
              <em>没有价格历史且没有可用原单价的记录</em>
            </div>
          </div>
          <div class="sku-price-source-breakdown">
            <span v-for="item in data.priceImpact.revenueSources" :key="item.source">
              收入来源：<b>{{ item.source }}</b> · {{ fmtNum(item.rowCount) }} 行 · {{ money(item.revenue) }} {{ unitLabel() }}
            </span>
            <span>基准来源：<b>价格历史</b> {{ fmtNum(priceImpactSummary.priceHistoryBaselineRows) }} 行</span>
            <span v-if="priceImpactSummary.originalPriceFallbackRows"><b>销售明细原单价兜底</b> {{ fmtNum(priceImpactSummary.originalPriceFallbackRows) }} 行</span>
            <span v-if="priceImpactSummary.rowCount > priceImpactSummary.matchedRows"><b>未匹配</b> {{ fmtNum(priceImpactSummary.rowCount - priceImpactSummary.matchedRows) }} 行</span>
          </div>
          <div class="sku-price-detail-head">
            <div>
              <h4>价格影响计算明细（按 SKU 汇总）</h4>
              <span>按净价格影响绝对值排序；逐笔订单、价格版本和生效日期请使用上方导出。</span>
            </div>
            <b>恒等式：销售明细收入－本期基准收入＝折扣/溢价影响</b>
          </div>
          <div class="sku-price-detail-table">
            <table>
              <thead><tr><th>SKU</th><th>匹配销量</th><th>销售明细收入</th><th>上一版基准收入</th><th>本期基准收入</th><th>调价影响</th><th>折扣/溢价</th><th>净价格影响</th><th>基准来源</th></tr></thead>
              <tbody>
                <tr v-for="row in priceImpactDetails" :key="row.sku" @click="selectRow(row)">
                  <td><b>{{ row.sku }}</b><span>{{ row.name }}</span></td>
                  <td>{{ fmtNum(row.priceMatchedQty, 1) }}</td>
                  <td>{{ money(row.salesDetailRevenue) }}</td>
                  <td>{{ money(row.previousBaselineRevenue) }}</td>
                  <td>{{ money(row.currentBaselineRevenue) }}</td>
                  <td :class="row.priceChangeImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.priceChangeImpact) }}</td>
                  <td :class="row.discountRevenueImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.discountRevenueImpact) }}</td>
                  <td :class="row.netPriceImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.netPriceImpact) }}</td>
                  <td>{{ row.priceHistoryBaselineRows ? `价格历史 ${row.priceHistoryBaselineRows} 行` : '' }}<template v-if="row.originalPriceFallbackRows">{{ row.priceHistoryBaselineRows ? '；' : '' }}原单价兜底 {{ row.originalPriceFallbackRows }} 行</template></td>
                </tr>
              </tbody>
            </table>
          </div>
        </div>

        <div class="row c2">
          <div class="card">
            <h3>月度收入与经营利润</h3>
            <div class="hint">观察销售规模、利润额和利润率是否同步改善</div>
            <div ref="trendEl" class="chart lg"></div>
          </div>
          <div class="card">
            <h3>利润贡献与亏损 SKU</h3>
            <div class="hint">蓝色为利润贡献，红色为分摊后亏损</div>
            <div ref="rankEl" class="chart lg"></div>
          </div>
        </div>

        <div class="row c2">
          <div class="card">
            <h3>SKU 收入—利润率矩阵</h3>
            <div class="hint">横轴为收入，纵轴为经营利润率，气泡大小代表销量</div>
            <div ref="scatterEl" class="chart lg"></div>
          </div>
          <div class="card sku-selected" v-if="selected">
            <div class="sku-selected-head">
              <div>
                <span class="tag" :class="selected.status === '亏损' ? 'r' : selected.status === '低利润' ? 'o' : 'g'">{{ selected.status }}</span>
                <h3>{{ selected.sku }}</h3>
                <div class="hint">{{ selected.name }} · {{ selected.category }}</div>
              </div>
              <div class="sku-selected-profit" :class="selected.operatingProfit >= 0 ? 'pos' : 'neg'">
                {{ signedMoney(selected.operatingProfit) }} {{ unitLabel() }}
                <small>经营利润率 {{ fmtPct(selected.operatingMargin) }}</small>
              </div>
            </div>
            <div class="sku-unit-grid">
              <div><span>单位售价</span><b>{{ fmtNum(selected.unitRevenue, 2) }} 元</b></div>
              <div><span>单位直接成本</span><b>{{ fmtNum(selected.unitDirectCost, 2) }} 元</b></div>
              <div><span>标准单位成本</span><b>{{ selected.standardUnitCost == null ? '--' : fmtNum(selected.standardUnitCost, 2) + ' 元' }}</b></div>
              <div><span>标准成本偏差</span><b :class="Number(selected.standardVarianceRate || 0) > 0 ? 'neg' : 'pos'">{{ selected.standardVarianceRate == null ? '--' : fmtPct(selected.standardVarianceRate) }}</b></div>
              <div><span>上一版销售基准价</span><b>{{ selected.previousReferencePrice == null ? '--' : fmtNum(selected.previousReferencePrice, 2) + ' 元' }}</b></div>
              <div><span>本期销售基准价</span><b>{{ selected.currentReferencePrice == null ? '--' : fmtNum(selected.currentReferencePrice, 2) + ' 元' }}</b></div>
            </div>
            <div class="sku-selected-price-impact">
              <div><span>调价影响</span><b :class="selected.priceChangeImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(selected.priceChangeImpact) }}</b></div>
              <div><span>折扣 / 溢价</span><b :class="selected.discountRevenueImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(selected.discountRevenueImpact) }}</b></div>
              <div><span>净价格影响</span><b :class="selected.netPriceImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(selected.netPriceImpact) }}</b></div>
            </div>
            <div class="sku-cost-list">
              <div v-for="item in [
                ['直接材料', selected.material, 'material'],
                ['委外加工', selected.outsourcing, 'outsourcing'],
                ['机加人工', selected.machining, 'machining'],
                ['包装人工', selected.packaging, 'packaging'],
                ['分摊制造费用', selected.allocatedManufacturing, 'manufacturing'],
                ['分摊营业利润前费用', selected.allocatedPeriodExpense, 'period']
              ]" :key="item[0]" class="sku-cost-row">
                <span>{{ item[0] }}</span>
                <div><i :class="item[2]" :style="{ width: costWidth(item[1]) }"></i></div>
                <b>{{ money(item[1]) }}</b>
              </div>
            </div>
          </div>
        </div>

        <div class="card sku-table-card">
          <div class="sku-table-head">
            <div>
              <h3>SKU 盈利明细</h3>
              <div class="hint">点击任意行可查看成本结构；支持筛选、排序和导出</div>
            </div>
            <div class="sku-filters">
              <input v-model="search" placeholder="搜索 SKU、名称或类别" />
              <select v-model="statusFilter" class="sel">
                <option value="all">全部状态</option><option>盈利</option><option>低利润</option><option>亏损</option>
              </select>
              <select v-model="categoryFilter" class="sel">
                <option value="all">全部类别</option><option v-for="category in categories" :key="category">{{ category }}</option>
              </select>
              <select v-model="sortBy" class="sel">
                <option value="profitDesc">利润从高到低</option><option value="profitAsc">亏损优先</option><option value="marginDesc">利润率从高到低</option><option value="marginAsc">低利润率优先</option><option value="revenueDesc">收入从高到低</option><option value="priceImpactDesc">净价格影响绝对值</option><option value="varianceDesc">成本超标优先</option>
              </select>
            </div>
          </div>
          <div class="sku-table-wrap">
            <table>
              <thead><tr><th>SKU / 名称</th><th>类别</th><th>销量</th><th>收入({{ unitLabel() }})</th><th>调价影响({{ unitLabel() }})</th><th>折扣/溢价({{ unitLabel() }})</th><th>净价格影响({{ unitLabel() }})</th><th>直接成本({{ unitLabel() }})</th><th>直接贡献率</th><th>经营利润({{ unitLabel() }})</th><th>经营利润率</th><th>单位成本</th><th>标准偏差</th><th>状态</th></tr></thead>
              <tbody>
                <tr v-for="row in pagedRows" :key="row.sku" :class="{ selected: selectedSku === row.sku }" @click="selectRow(row)">
                  <td><b>{{ row.sku }}</b><div class="muted">{{ row.name }}</div></td>
                  <td>{{ row.category }}</td>
                  <td>{{ fmtNum(row.qty, 1) }}</td>
                  <td>{{ money(row.revenue) }}</td>
                  <td :class="row.priceChangeImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.priceChangeImpact) }}</td>
                  <td :class="row.discountRevenueImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.discountRevenueImpact) }}</td>
                  <td :class="row.netPriceImpact >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.netPriceImpact) }}</td>
                  <td>{{ money(row.directCost) }}</td>
                  <td :class="row.directMargin >= 0 ? 'pos' : 'neg'">{{ fmtPct(row.directMargin) }}</td>
                  <td :class="row.operatingProfit >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.operatingProfit) }}</td>
                  <td :class="row.operatingMargin >= 0 ? 'pos' : 'neg'">{{ fmtPct(row.operatingMargin) }}</td>
                  <td>{{ fmtNum(row.unitDirectCost, 2) }}</td>
                  <td :class="Number(row.standardVarianceRate || 0) > 0 ? 'neg' : 'pos'">{{ row.standardVarianceRate == null ? '--' : fmtPct(row.standardVarianceRate) }}</td>
                  <td><span class="tag" :class="row.status === '亏损' ? 'r' : row.status === '低利润' ? 'o' : 'g'">{{ row.status }}</span></td>
                </tr>
                <tr v-if="!pagedRows.length"><td colspan="14" class="sku-empty-row">没有符合筛选条件的 SKU</td></tr>
              </tbody>
            </table>
          </div>
          <div class="sku-pager">
            <span>显示 {{ pageStart }}-{{ pageEnd }}，共 {{ filteredRows.length }} 个 SKU</span>
            <div>
              <label>每页 <select v-model.number="pageSize"><option :value="20">20</option><option :value="50">50</option><option :value="100">100</option></select></label>
              <button class="btn o sm" :disabled="page <= 1" @click="page--">上一页</button>
              <span>第 {{ page }} / {{ totalPages }} 页</span>
              <button class="btn o sm" :disabled="page >= totalPages" @click="page++">下一页</button>
            </div>
          </div>
        </div>
      </template>
    </template>
  </div>
</template>

<style scoped>
.sku-profit-page{display:flex;flex-direction:column;gap:16px}
.sku-profit-title{display:flex;align-items:flex-start;justify-content:space-between;gap:18px}
.sku-profit-title h2{margin:0 0 5px}.sku-profit-title p{margin:0;color:var(--mut);font-size:13px}
.sku-title-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.sku-unmatched-summary{color:#c47718;font-size:11px;font-weight:700}
.allocation-note{display:flex;align-items:center;gap:8px;flex-wrap:wrap;background:#eef5ff;border:1px solid #d9e8ff;border-radius:10px;padding:10px 13px;color:#496582;font-size:12px}
.allocation-note b{color:#17457d}.allocation-note span{padding-left:9px;border-left:1px solid #c6daf7}
.sales-quality-warning{display:flex;align-items:center;gap:9px;flex-wrap:wrap;padding:10px 13px;border:1px solid #ffd9a5;border-radius:10px;background:#fff8ed;color:#8a5a16;font-size:12px}.sales-quality-warning b{color:#a05f00}.sales-quality-warning span{padding-left:9px;border-left:1px solid #efc98f}.sales-quality-warning.allocation-warning{border-color:#ffd1d8;background:#fff4f6;color:#8c4551}.sales-quality-warning.allocation-warning b{color:#b02d43}.sales-quality-warning.allocation-warning span{border-left-color:#efbac3}
.sku-profit-kpis{grid-template-columns:repeat(6,minmax(0,1fr))}
.sku-profit-kpis .val{font-size:22px}.sku-profit-kpis .sub{white-space:normal}
.sku-empty{text-align:center;color:var(--mut);padding:38px}
.sku-price-impact-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}.sku-price-impact-head h3{margin-bottom:5px}.sku-price-source{flex:none;border-radius:999px;background:#edf5ff;color:#41658f;padding:7px 10px;font-size:11px;font-weight:700}.sku-price-impact-body{display:grid;grid-template-columns:minmax(270px,.75fr) minmax(420px,1.25fr);align-items:stretch;gap:18px;margin-top:14px}.sku-price-impact-kpis{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:9px}.sku-price-impact-kpis>div{display:flex;flex-direction:column;justify-content:flex-start;min-height:118px;padding:12px 14px;border:1px solid #e5edf8;border-radius:10px;background:#f8faff}.sku-price-impact-kpis span{color:var(--mut);font-size:11px}.sku-price-impact-kpis b{margin-top:5px;font-size:19px}.sku-price-impact-kpis b small{font-size:10px;color:var(--mut)}.sku-price-impact-kpis em{margin-top:5px;color:#8190a5;font-size:10px;font-style:normal}.sku-impact-export{align-self:flex-start;margin-top:auto;padding:4px 0 0;border:0;background:transparent;color:#2f6fed;font-size:10px;font-weight:700;cursor:pointer}.sku-impact-export:hover{text-decoration:underline}.sku-impact-export:disabled{color:#9cadc1;cursor:not-allowed;text-decoration:none}.sku-price-impact-chart{height:286px}
.sku-price-head-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.sku-price-revenue-bridge{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:9px;margin-top:14px}.sku-price-revenue-bridge>div{padding:11px 13px;border:1px solid #e5edf8;border-radius:10px;background:#fff}.sku-price-revenue-bridge span,.sku-price-revenue-bridge em{display:block;color:var(--mut);font-size:10px}.sku-price-revenue-bridge b{display:block;margin:5px 0;color:#203652;font-size:15px}.sku-price-revenue-bridge em{font-style:normal;line-height:1.45}.sku-price-source-breakdown{display:flex;gap:7px;flex-wrap:wrap;margin-top:9px}.sku-price-source-breakdown>span{padding:6px 9px;border-radius:8px;background:#f3f6fa;color:#60728c;font-size:10px}.sku-price-detail-head{display:flex;align-items:flex-end;justify-content:space-between;gap:14px;margin-top:16px}.sku-price-detail-head h4{margin:0 0 4px;color:#1f3550;font-size:13px}.sku-price-detail-head span{color:var(--mut);font-size:10px}.sku-price-detail-head>b{color:#527092;font-size:10px}.sku-price-detail-table{overflow:auto;max-height:360px;margin-top:9px;border:1px solid #e5ebf3;border-radius:9px}.sku-price-detail-table table{min-width:1260px}.sku-price-detail-table th{position:sticky;top:0;z-index:1}.sku-price-detail-table tbody tr{cursor:pointer}.sku-price-detail-table tbody tr:hover{background:#f3f7fd}.sku-price-detail-table td:first-child b,.sku-price-detail-table td:first-child span{display:block}.sku-price-detail-table td:first-child span{max-width:220px;margin-top:2px;overflow:hidden;color:var(--mut);font-size:10px;text-overflow:ellipsis;white-space:nowrap}
.sku-selected{display:flex;flex-direction:column;gap:14px}
.sku-selected-head{display:flex;align-items:flex-start;justify-content:space-between;gap:12px}
.sku-selected-head h3{margin:7px 0 3px}.sku-selected-profit{text-align:right;font-size:18px;font-weight:800}
.sku-selected-profit small{display:block;margin-top:5px;color:var(--mut);font-size:11px;font-weight:500}
.sku-unit-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px}
.sku-unit-grid div{background:#f7f9fc;border-radius:8px;padding:9px 11px}.sku-unit-grid span{display:block;color:var(--mut);font-size:11px;margin-bottom:3px}.sku-unit-grid b{font-size:13px}
.sku-selected-price-impact{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:8px}.sku-selected-price-impact div{padding:8px 10px;border:1px solid #e8edf5;border-radius:8px}.sku-selected-price-impact span{display:block;color:var(--mut);font-size:10px;margin-bottom:3px}.sku-selected-price-impact b{font-size:12px}
.sku-cost-list{display:flex;flex-direction:column;gap:8px}.sku-cost-row{display:grid;grid-template-columns:118px minmax(80px,1fr) 78px;align-items:center;gap:9px;font-size:11px}.sku-cost-row>span{color:#586b84}.sku-cost-row>b{text-align:right}.sku-cost-row>div{height:7px;border-radius:6px;background:#edf1f7;overflow:hidden}.sku-cost-row i{display:block;height:100%;border-radius:6px;background:#7daaf7}.sku-cost-row i.outsourcing{background:#8f7bea}.sku-cost-row i.machining{background:#45b4a2}.sku-cost-row i.packaging{background:#e2a347}.sku-cost-row i.manufacturing{background:#6e83a3}.sku-cost-row i.period{background:#ef7a8b}
.sku-table-card{padding-bottom:12px}.sku-table-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;margin-bottom:12px}.sku-filters{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.sku-filters input{min-width:210px}.sku-filters .sel{min-width:128px}
.sku-table-wrap{overflow:auto;max-height:560px}.sku-table-wrap table{min-width:1680px}.sku-table-wrap th{position:sticky;top:0;z-index:1}.sku-table-wrap tbody tr{cursor:pointer}.sku-table-wrap tbody tr:hover,.sku-table-wrap tbody tr.selected{background:#f1f6ff}.sku-empty-row{text-align:center!important;padding:28px!important;color:var(--mut)}
.sku-pager{display:flex;align-items:center;justify-content:space-between;gap:12px;padding-top:13px;color:var(--mut);font-size:12px}.sku-pager>div,.sku-pager label{display:flex;align-items:center;gap:8px}.sku-pager select{border:1px solid var(--line);border-radius:7px;padding:5px;background:#fff}
@container page-content (max-width:1300px){.sku-profit-kpis{grid-template-columns:repeat(3,minmax(0,1fr))}}
@container page-content (max-width:900px){.sku-profit-kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.sku-price-impact-head,.sku-table-head,.sku-profit-title,.sku-pager,.sku-price-detail-head{flex-direction:column;align-items:flex-start}.sku-price-impact-body{grid-template-columns:1fr}.sku-price-revenue-bridge{grid-template-columns:repeat(2,minmax(0,1fr))}.sku-title-actions,.sku-filters,.sku-price-head-actions{justify-content:flex-start}.sku-selected-head{flex-direction:column}.sku-selected-profit{text-align:left}}
</style>
