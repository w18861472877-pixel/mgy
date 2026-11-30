<script setup>
import { computed, nextTick, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import {
  exportSalesPriceVarianceDetails,
  fmtMoney,
  fmtNum,
  fmtPct,
  getSalesAnalysis,
  moneyScale,
  moneyUnit
} from '../api'
import { escapeHtml } from '../html'
import { themeColors } from '../themeColors'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const loading = ref(false)
const exporting = ref(false)
const error = ref('')
const search = ref('')
const statusFilter = ref('all')
const sortBy = ref('varianceAbs')
const page = ref(1)
const pageSize = ref(20)
const categoryTrendEl = ref(null)
const categorySearch = ref('')
const categoryMode = ref('multi')
const categoryMetric = ref('revenue')
const categoryMetricLabel = computed(() => ({ qty: '数量', revenue: '金额', profit: '利润' })[categoryMetric.value])
const categoryRankMonth = ref('')
const categoryRevenueRankEl = ref(null)
const categoryQuantityRankEl = ref(null)
let categoryRevenueRankChart
let categoryQuantityRankChart
const selectedCategories = ref([])
let categoryChart
let categorySelectionInitialized = false
let requestId = 0

const summary = computed(() => data.value?.summary || {})
const rows = computed(() => data.value?.rows || [])
const revenueSources = computed(() => data.value?.revenueSources || [])
const priceEstimateAbsoluteRevenue = computed(() => revenueSources.value
  .filter((item) => String(item.source || '').includes('价格表'))
  .reduce((sum, item) => sum + Number(item.absoluteRevenue || 0), 0))
const sourceAbsoluteRevenue = computed(() => revenueSources.value
  .reduce((sum, item) => sum + Number(item.absoluteRevenue || 0), 0))
const priceEstimateRate = computed(() => sourceAbsoluteRevenue.value
  ? priceEstimateAbsoluteRevenue.value / sourceAbsoluteRevenue.value
  : 0)

const categoryTrend = computed(() => data.value?.categoryTrend || [])
const categoryOptions = computed(() => {
  const totals = new Map()
  for (const row of categoryTrend.value) {
    const total = totals.get(row.category) || { name: row.category, revenue: 0, absoluteRevenue: 0, qty: 0, profit: null }
    if (row.profit != null) total.profit = (total.profit ?? 0) + Number(row.profit)
    total.qty += Number(row.qty || 0)
    total.revenue += Number(row.revenue || 0)
    total.absoluteRevenue += Number(row.absoluteRevenue || 0)
    totals.set(row.category, total)
  }
  return [...totals.values()].sort((a, b) => (categoryMetric.value === 'revenue' ? b.absoluteRevenue - a.absoluteRevenue : (b[categoryMetric.value] ?? -Infinity) - (a[categoryMetric.value] ?? -Infinity)) || a.name.localeCompare(b.name))
})
const filteredCategories = computed(() => categoryOptions.value.filter(item =>
  item.name.toLowerCase().includes(categorySearch.value.trim().toLowerCase())))
const categoryMonths = computed(() => [...new Set(categoryTrend.value.map(row => row.ym))].sort())
const categoryUnpricedRows = computed(() => categoryTrend.value.reduce((sum, row) => sum + Number(row.unpricedRows || 0), 0))
const categoryIncompleteProfitRows = computed(() => categoryTrend.value.reduce((sum, row) => sum + Number(row.incompleteProfitRows || 0), 0))
function toggleCategory(name) {
  categoryMode.value = 'multi'
  selectedCategories.value = selectedCategories.value.includes(name) ? selectedCategories.value.filter(item => item !== name)
    : [...selectedCategories.value, name]
}
function selectTopCategories() {
  categoryMode.value = 'multi'
  selectedCategories.value = categoryOptions.value.slice(0, 5).map(item => item.name)
}
function selectAllCategories() {
  categoryMode.value = 'all'
  selectedCategories.value = categoryOptions.value.map(item => item.name)
}
function clearCategories() {
  categoryMode.value = 'multi'
  selectedCategories.value = []
}
function syncCategorySelection() {
  const available = new Set(categoryOptions.value.map(item => item.name))
  selectedCategories.value = categoryMode.value === 'all' ? [...available]
    : selectedCategories.value.filter(name => available.has(name))
  if (!categoryMonths.value.includes(categoryRankMonth.value)) categoryRankMonth.value = categoryMonths.value.at(-1) || ''
  if (!categorySelectionInitialized && available.size) {
    selectTopCategories()
    categorySelectionInitialized = true
  }
}

const categoryRankRows = computed(() => {
  const monthly = new Map(categoryTrend.value.filter(row => row.ym === categoryRankMonth.value).map(row => [row.category, row]))
  return categoryOptions.value.map(item => monthly.get(item.name) || { category: item.name, ym: categoryRankMonth.value, revenue: 0, qty: 0 })
})
function sortedCategoryRanks(metric) {
  return [...categoryRankRows.value].sort((a, b) => {
    if (a[metric] == null && b[metric] != null) return 1
    if (b[metric] == null && a[metric] != null) return -1
    return Number(b[metric] || 0) - Number(a[metric] || 0) || a.category.localeCompare(b.category)
  })
}
function categoryValueTooltip(row) {
  return `销售金额：${row.revenue == null ? '未定价' : money(row.revenue, props.unit === 'yuan' ? 0 : 2) + ' ' + unitLabel()}<br>销售数量：${fmtNum(row.qty || 0, 0)}<br>直接利润：${row.profit == null ? '数据不完整' : money(row.profit, props.unit === 'yuan' ? 0 : 2) + ' ' + unitLabel()}`
}
function categoryTrendTooltip(params) {
  const month = params[0]?.axisValue || ''
  const monthly = new Map(categoryTrend.value.filter(row => row.ym === month).map(row => [row.category, row]))
  return `<b>${escapeHtml(month)}</b><br>` + params.map(item => {
    const row = monthly.get(item.seriesName) || { revenue: 0, qty: 0 }
    return `${item.marker}<b>${escapeHtml(item.seriesName)}</b><br>${categoryValueTooltip(row)}`
  }).join('<br><br>')
}

function rowStatus(row) {
  if (!Number(row.matchedRows || 0)) return 'unmatched'
  if (Number(row.varianceAmount || 0) > 0.000001) return 'premium'
  if (Number(row.varianceAmount || 0) < -0.000001) return 'discount'
  return 'same'
}

const filteredRows = computed(() => {
  const keyword = search.value.trim().toLowerCase()
  const result = rows.value.filter((row) => {
    const matchesKeyword = !keyword || `${row.sku} ${row.name} ${row.category} ${row.finishedCategory || '未分类'}`.toLowerCase().includes(keyword)
    const matchesStatus = statusFilter.value === 'all' || rowStatus(row) === statusFilter.value
    return matchesKeyword && matchesStatus
  })
  const sorters = {
    varianceAbs: (a, b) => Math.abs(Number(b.varianceAmount || 0)) - Math.abs(Number(a.varianceAmount || 0)),
    revenueDesc: (a, b) => Number(b.revenue || 0) - Number(a.revenue || 0),
    premiumDesc: (a, b) => Number(b.varianceAmount || 0) - Number(a.varianceAmount || 0),
    discountDesc: (a, b) => Number(a.varianceAmount || 0) - Number(b.varianceAmount || 0),
    coverageAsc: (a, b) => Number(a.baselineCoverage || 0) - Number(b.baselineCoverage || 0)
  }
  return [...result].sort(sorters[sortBy.value] || sorters.varianceAbs)
})
const totalPages = computed(() => Math.max(1, Math.ceil(filteredRows.value.length / pageSize.value)))
const pagedRows = computed(() => filteredRows.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))
const pageStart = computed(() => filteredRows.value.length ? (page.value - 1) * pageSize.value + 1 : 0)
const pageEnd = computed(() => Math.min(page.value * pageSize.value, filteredRows.value.length))

function money(value, digits = props.unit === 'yuan' ? 0 : 1) {
  return fmtMoney(value, props.unit, digits)
}
function unitLabel() {
  return moneyUnit(props.unit)
}
function chartMoney(value) {
  return +(Number(value || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
}
function signedMoney(value) {
  const amount = Number(value || 0)
  return `${amount > 0 ? '+' : ''}${money(amount)}`
}
function varianceClass(value) {
  const amount = Number(value || 0)
  return amount > 0.000001 ? 'premium-text' : amount < -0.000001 ? 'discount-text' : 'muted'
}
function safeFilePart(value, fallback) {
  const text = !value || value === 'all' ? fallback : String(value)
  return text.replace(/[\\/:*?"<>|]+/g, '_')
}
function resetPage() {
  page.value = 1
}

async function exportVarianceDetails() {
  if (exporting.value || !data.value) return
  exporting.value = true
  error.value = ''
  try {
    const response = await exportSalesPriceVarianceDetails(props.period, props.company)
    const url = URL.createObjectURL(response.data)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `销售标准售价差额明细_${safeFilePart(props.period, '全部期间')}_${safeFilePart(props.company, '全部公司')}.csv`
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
    error.value = `差额明细导出失败：${message}`
  } finally {
    exporting.value = false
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
  for (const chart of [categoryChart, categoryRevenueRankChart, categoryQuantityRankChart]) {
    if (chart && !chart.isDisposed()) chart.dispose()
  }
  categoryChart = null
  categoryRevenueRankChart = null
  categoryQuantityRankChart = null
}
function renderCharts() {
  renderCategoryChart()
  renderCategoryRanks()
}
function renderCategoryChart() {
  if (!categoryTrendEl.value || !data.value) return
  const t = themeColors()
  const palette = [t.finance, t.info, t.positive, t.negative, '#a991c9', '#82b9ba', '#bf9a7a', '#879acc']
  const values = new Map(categoryTrend.value.map(row => [JSON.stringify([row.category, row.ym]), row[categoryMetric.value]]))
  categoryChart = ensureChart(categoryChart, categoryTrendEl.value)
  categoryChart.setOption({
    color: palette,
    tooltip: { trigger: 'axis', confine: true, enterable: true, extraCssText: 'max-height:360px;overflow-y:auto', formatter: categoryTrendTooltip },
    legend: { type: 'scroll', bottom: 0, textStyle: { color: t.textMuted, fontSize: 11 } },
    grid: { left: 64, right: 24, top: 30, bottom: 52 },
    xAxis: { type: 'category', boundaryGap: false, data: categoryMonths.value, axisLabel: { color: t.textFaint }, axisLine: { lineStyle: { color: t.border } } },
    yAxis: { type: 'value', name: categoryMetric.value === 'qty' ? '数量' : unitLabel(), nameTextStyle: { color: t.textMuted }, axisLabel: { color: t.textFaint }, splitLine: { lineStyle: { color: t.border } } },
    series: selectedCategories.value.map(name => {
      const color = palette[categoryOptions.value.findIndex(item => item.name === name) % palette.length]
      return {
        name, type: 'line', symbolSize: 6, lineStyle: { width: 2, color }, itemStyle: { color },
        data: categoryMonths.value.map(ym => {
          const key = JSON.stringify([name, ym])
          return values.has(key) ? values.get(key) == null ? null : categoryMetric.value === 'qty' ? Number(values.get(key)) : chartMoney(values.get(key)) : 0
        })
      }
    })
  }, true)
}
function renderCategoryRanks() {
  if (!data.value || !categoryRevenueRankEl.value || !categoryQuantityRankEl.value) return
  const t = themeColors()
  function rankOption(metric, color) {
    const ranks = sortedCategoryRanks(metric)
    return {
      tooltip: { trigger: 'item', confine: true, formatter: ({ data: item, dataIndex }) =>
        `<b>${escapeHtml(categoryRankMonth.value)} · 第 ${dataIndex + 1} 名</b><br>${escapeHtml(item.row.category)}<br>${categoryValueTooltip(item.row)}` },
      grid: { left: 154, right: 72, top: 30, bottom: 28 },
      xAxis: { type: 'value', name: metric === 'revenue' ? unitLabel() : '数量', nameTextStyle: { color: t.textMuted }, axisLabel: { color: t.textFaint }, splitLine: { lineStyle: { color: t.border } } },
      yAxis: { type: 'category', inverse: true, data: ranks.map((row, index) => `${index + 1}. ${row.category}`), axisLabel: { color: t.textMuted, width: 140, overflow: 'truncate' }, axisLine: { lineStyle: { color: t.border } }, axisTick: { show: false } },
      dataZoom: ranks.length > 15 ? [{ type: 'slider', orient: 'vertical', yAxisIndex: 0, right: 0, width: 16, startValue: 0, endValue: 14, showDetail: false, zoomLock: true }] : [],
      series: [{ type: 'bar', barMaxWidth: 20, itemStyle: { color, borderRadius: 3 }, label: { show: true, position: 'right', color: t.textMuted, fontSize: 11, formatter: item => item.value == null ? '未定价' : fmtNum(item.value, metric === 'revenue' && props.unit !== 'yuan' ? 1 : 0) },
        data: ranks.map(row => ({ value: metric === 'revenue' ? row.revenue == null ? null : chartMoney(row.revenue) : Number(row.qty || 0), row })) }]
    }
  }
  categoryRevenueRankChart = ensureChart(categoryRevenueRankChart, categoryRevenueRankEl.value)
  categoryQuantityRankChart = ensureChart(categoryQuantityRankChart, categoryQuantityRankEl.value)
  categoryRevenueRankChart.setOption(rankOption('revenue', t.finance), true)
  categoryQuantityRankChart.setOption(rankOption('qty', t.info), true)
}
function onResize() {
  categoryChart?.resize()
  categoryRevenueRankChart?.resize()
  categoryQuantityRankChart?.resize()
}
async function load() {
  const currentRequest = ++requestId
  loading.value = true
  error.value = ''
  try {
    const result = await getSalesAnalysis(props.period, props.company)
    if (currentRequest !== requestId) return
    data.value = result
    syncCategorySelection()
    page.value = 1
    await nextTick()
    renderCharts()
  } catch (e) {
    if (currentRequest !== requestId) return
    error.value = `销售分析数据加载失败：${e?.response?.data?.detail || e?.response?.data?.message || e.message}`
  } finally {
    if (currentRequest === requestId) loading.value = false
  }
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  window.addEventListener('theme-change', onThemeChange)
  load()
})
onActivated(() => {
  window.addEventListener('resize', onResize)
  nextTick(() => {
    renderCharts()
    onResize()
  })
})
onDeactivated(() => window.removeEventListener('resize', onResize))
onBeforeUnmount(() => {
  requestId++
  window.removeEventListener('resize', onResize)
  window.removeEventListener('theme-change', onThemeChange)
  disposeCharts()
})
function onThemeChange() {
  nextTick(renderCharts)
}
watch(() => [props.period, props.company], load)
watch(() => props.unit, () => nextTick(renderCharts))
watch(categoryMetric, () => nextTick(renderCategoryChart))
watch(selectedCategories, () => nextTick(renderCategoryChart))
watch(categoryRankMonth, () => nextTick(renderCategoryRanks))
watch([search, statusFilter, sortBy, pageSize], resetPage)
watch(totalPages, (value) => { if (page.value > value) page.value = value })
</script>

<template>
  <div class="sales-page">
    <div class="sales-title">
      <div>
        <span class="eyebrow">SALES PERFORMANCE</span>
        <h2>销售分析</h2>
        <p>追踪收入走势，并识别销售明细金额相对标准售价的溢价与折让</p>
      </div>
      <button
        class="btn p export-btn"
        :disabled="loading || exporting || !data"
        @click="exportVarianceDetails"
      >
        <span>⇩</span>
        {{ exporting ? '正在导出…' : `导出差额明细（${fmtNum(summary.varianceRows || 0)}）` }}
      </button>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-if="loading && !data" class="loading">正在汇总销售收入与标准售价匹配结果…</div>

    <template v-if="data">
      <div class="method-note">
        <b>差额口径</b>
        <span>可比销售金额－标准售价金额</span>
        <i></i>
        <span>正数为溢价，负数为折让</span>
        <i></i>
        <span>未匹配标准价的销售行不计入差额</span>
      </div>

      <div v-if="Number(summary.unmatchedRows || 0)" class="quality-note">
        <div class="quality-icon">!</div>
        <div>
          <b>有 {{ fmtNum(summary.unmatchedRows) }} 行未匹配标准售价</b>
          <p>涉及销售明细金额 {{ money(summary.unmatchedRevenue) }} {{ unitLabel() }}；已从差额计算中剔除，避免把缺失价格误判为折让。</p>
        </div>
      </div>

      <div class="kpis sales-kpis">
        <div class="kpi hero-kpi">
          <div class="lab">销售收入</div>
          <div class="val">{{ money(summary.revenue) }} <small>{{ unitLabel() }}</small></div>
          <div class="sub">{{ fmtNum(summary.rowCount) }} 行 · {{ fmtNum(summary.skuCount) }} 个 SKU</div>
        </div>
        <div class="kpi">
          <div class="lab">可比销售金额</div>
          <div class="val">{{ money(summary.comparableRevenue) }} <small>{{ unitLabel() }}</small></div>
          <div class="sub">仅统计已匹配标准售价的销售行</div>
        </div>
        <div class="kpi">
          <div class="lab">标准售价金额</div>
          <div class="val">{{ money(summary.standardAmount) }} <small>{{ unitLabel() }}</small></div>
          <div class="sub">匹配标准单价 × 销量</div>
        </div>
        <div class="kpi variance-kpi">
          <div class="lab">标准售价差额</div>
          <div class="val" :class="varianceClass(summary.varianceAmount)">
            {{ signedMoney(summary.varianceAmount) }} <small>{{ unitLabel() }}</small>
          </div>
          <div class="variance-split">
            <span class="premium-text">溢价 +{{ money(summary.premiumAmount) }}</span>
            <span class="discount-text">折让 -{{ money(summary.discountAmount) }}</span>
          </div>
        </div>
        <div class="kpi">
          <div class="lab">标准价覆盖率</div>
          <div class="val">{{ fmtPct(summary.baselineCoverage) }}</div>
          <div class="coverage-bar"><i :style="{ width: `${Math.min(100, Number(summary.baselineCoverage || 0) * 100)}%` }"></i></div>
          <div class="sub">{{ fmtNum(summary.matchedRows) }} / {{ fmtNum(summary.rowCount) }} 行已匹配</div>
        </div>
      </div>

      <div class="source-strip">
        <div class="source-intro">
          <b>收入来源</b>
          <span v-if="priceEstimateAbsoluteRevenue">价格表估算口径占 {{ fmtPct(priceEstimateRate) }}</span>
          <span v-else>本期未发现价格表估算收入</span>
        </div>
        <div class="source-pills">
          <span v-for="source in revenueSources" :key="source.source" class="source-pill">
            {{ source.source }} <b>{{ money(source.revenue) }} {{ unitLabel() }}</b>
          </span>
        </div>
      </div>

      <section class="card category-trend-card">
        <div class="panel-head">
          <div>
            <h3>成品品类销售趋势</h3>
            <p>月度销售{{ categoryMetricLabel }} · 跟随顶部期间与公司筛选 · 每个品类一条趋势线</p>
          </div>
          <div class="category-trend-tools">
            <div class="category-mode" role="group" aria-label="销售趋势维度">
              <button type="button" :class="{ active: categoryMetric === 'qty' }" :aria-pressed="categoryMetric === 'qty'" @click="categoryMetric = 'qty'">数量</button>
              <button type="button" :class="{ active: categoryMetric === 'revenue' }" :aria-pressed="categoryMetric === 'revenue'" @click="categoryMetric = 'revenue'">金额</button>
              <button type="button" :class="{ active: categoryMetric === 'profit' }" :aria-pressed="categoryMetric === 'profit'" @click="categoryMetric = 'profit'">利润</button>
            </div>
            <span class="panel-tag">已选 {{ selectedCategories.length }} / {{ categoryOptions.length }} 个品类</span>
          </div>
        </div>
        <div class="category-layout">
          <aside class="category-slicer" aria-label="成品品类切片器">
            <div class="category-mode" role="group" aria-label="品类选择方式">
              <button type="button" :class="{ active: categoryMode === 'all' }" :aria-pressed="categoryMode === 'all'" @click="selectAllCategories">全选</button>
              <button type="button" :class="{ active: categoryMode === 'multi' }" :aria-pressed="categoryMode === 'multi'" @click="categoryMode = 'multi'">多选</button>
            </div>
            <input v-model="categorySearch" class="search-input" placeholder="搜索品类" aria-label="搜索成品品类">
            <div class="category-actions">
              <button type="button" @click="selectTopCategories">销售{{ categoryMetricLabel }}前 5</button>
              <button type="button" :disabled="!selectedCategories.length" @click="clearCategories">清空</button>
            </div>
            <div class="category-list">
              <label v-for="item in filteredCategories" :key="item.name" :class="{ selected: selectedCategories.includes(item.name) }">
                <input type="checkbox" name="sales-category" :checked="selectedCategories.includes(item.name)" @change="toggleCategory(item.name)">
                <span :title="item.name">{{ item.name }}</span>
                <small>{{ categoryMetric === 'qty' ? fmtNum(item.qty) : categoryMetric === 'profit' ? item.profit == null ? '数据不完整' : money(item.profit) : money(item.revenue) }}</small>
              </label>
              <p v-if="!filteredCategories.length" class="muted">{{ categoryOptions.length ? '没有匹配的品类' : '当前期间没有销售数据' }}</p>
            </div>
            <small class="muted">{{ categoryMetric === 'qty' ? '销售数量 · 按销售数量排序' : categoryMetric === 'profit' ? `直接利润（${unitLabel()}）· 按利润降序` : `销售收入（${unitLabel()}）· 按绝对销售额排序` }}</small>
          </aside>
          <div class="category-chart-wrap">
            <div ref="categoryTrendEl" class="sales-chart category-chart" :class="{ 'chart-hidden': !selectedCategories.length || !categoryMonths.length }"></div>
            <div v-if="!selectedCategories.length || !categoryMonths.length" class="category-empty">{{ categoryMonths.length ? '请从左侧选择品类查看趋势' : '当前期间没有销售数据' }}</div>
          </div>
        </div>
        <p v-if="categoryUnpricedRows && categoryMetric === 'revenue'" class="muted category-quality">有 {{ fmtNum(categoryUnpricedRows) }} 行销售尚未定价，趋势仅汇总已定价收入。</p>
        <p v-if="categoryMetric === 'profit'" class="muted category-quality">直接利润＝销售收入－材料－委外－机加人工－包装人工；保留亏损及退货负数。<span v-if="categoryIncompleteProfitRows">有 {{ fmtNum(categoryIncompleteProfitRows) }} 行收入或成本不完整，未计入利润汇总。</span></p>
        <p v-if="categoryMonths.length === 1" class="muted category-quality">当前仅选了一个月；在顶部选择全年或多个月可查看连续趋势。</p>
      </section>

      <section class="card category-rank-card">
        <div class="panel-head">
          <div>
            <h3>成品品类月度销售排行</h3>
            <p>全部品类分别按当月销售金额、销售数量降序排列 · 拖动右侧滚动条查看完整排名</p>
          </div>
          <label class="category-month-picker">月份
            <select v-model="categoryRankMonth" class="filter-select" aria-label="品类排行月份" :disabled="!categoryMonths.length">
              <option v-for="month in categoryMonths" :key="month" :value="month">{{ month }}</option>
            </select>
          </label>
        </div>
        <div v-if="categoryMonths.length" class="category-rank-grid">
          <div><h4>销售金额排名（{{ unitLabel() }}）</h4><div ref="categoryRevenueRankEl" class="category-rank-chart"></div></div>
          <div><h4>销售数量排名</h4><div ref="categoryQuantityRankEl" class="category-rank-chart"></div></div>
        </div>
        <p v-else class="muted">当前期间没有销售数据</p>
        <p class="muted category-quality">金额与数量均保留退货的负数；未定价金额不参与有效排名，排列在末尾。</p>
      </section>

      <section class="card detail-card">
        <div class="detail-head">
          <div>
            <h3>销售金额与标准售价差额</h3>
            <p>销售明细按 SKU 汇总；导出文件为逐笔非零差额明细</p>
          </div>
          <div class="detail-tools">
            <input v-model="search" class="search-input" placeholder="搜索 SKU、品名、类别或品类" aria-label="搜索 SKU、品名、类别或品类">
            <select v-model="statusFilter" class="filter-select">
              <option value="all">全部状态</option>
              <option value="premium">溢价</option>
              <option value="discount">折让</option>
              <option value="same">与标准价一致</option>
              <option value="unmatched">未匹配标准价</option>
            </select>
            <select v-model="sortBy" class="filter-select">
              <option value="varianceAbs">差额影响最大</option>
              <option value="revenueDesc">销售金额最高</option>
              <option value="premiumDesc">溢价最高</option>
              <option value="discountDesc">折让最高</option>
              <option value="coverageAsc">覆盖率最低</option>
            </select>
          </div>
        </div>

        <div class="wide-table sales-table">
          <table>
            <thead>
              <tr>
                <th>SKU</th>
                <th>品名 / 类别</th>
                <th>品类</th>
                <th>销量</th>
                <th>销售明细金额</th>
                <th>可比销售金额</th>
                <th>标准售价金额</th>
                <th>标准售价差额</th>
                <th>差额率</th>
                <th>实际单价</th>
                <th>标准单价</th>
                <th>标准价覆盖率</th>
                <th>状态</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in pagedRows" :key="row.sku">
                <td><b class="sku-code">{{ row.sku }}</b></td>
                <td class="product-cell">
                  <b>{{ row.name }}</b>
                  <small>{{ row.category }}</small>
                </td>
                <td class="category-cell">{{ row.finishedCategory || '未分类' }}</td>
                <td>{{ fmtNum(row.qty, 1) }}</td>
                <td>{{ money(row.revenue) }}</td>
                <td>{{ money(row.comparableRevenue) }}</td>
                <td>{{ Number(row.matchedRows || 0) ? money(row.standardAmount) : '—' }}</td>
                <td :class="varianceClass(row.varianceAmount)">
                  {{ Number(row.matchedRows || 0) ? signedMoney(row.varianceAmount) : '—' }}
                </td>
                <td :class="varianceClass(row.varianceAmount)">
                  {{ row.varianceRate == null ? '—' : fmtPct(row.varianceRate) }}
                </td>
                <td>{{ row.actualUnitPrice == null ? '—' : fmtNum(row.actualUnitPrice, 2) }}</td>
                <td>{{ row.standardUnitPrice == null ? '—' : fmtNum(row.standardUnitPrice, 2) }}</td>
                <td>{{ fmtPct(row.baselineCoverage) }}</td>
                <td>
                  <span v-if="rowStatus(row) === 'premium'" class="status-tag premium">溢价</span>
                  <span v-else-if="rowStatus(row) === 'discount'" class="status-tag discount">折让</span>
                  <span v-else-if="rowStatus(row) === 'same'" class="status-tag same">一致</span>
                  <span v-else class="status-tag unmatched">未匹配</span>
                </td>
              </tr>
              <tr v-if="!pagedRows.length">
                <td colspan="13" class="empty-row">当前筛选条件下没有销售记录</td>
              </tr>
            </tbody>
          </table>
        </div>

        <div class="pagination">
          <span>显示 {{ fmtNum(pageStart) }}–{{ fmtNum(pageEnd) }}，共 {{ fmtNum(filteredRows.length) }} 个 SKU</span>
          <div>
            <select v-model.number="pageSize" class="page-size">
              <option :value="20">20 条/页</option>
              <option :value="50">50 条/页</option>
              <option :value="100">100 条/页</option>
            </select>
            <button class="page-btn" :disabled="page <= 1" @click="page--">上一页</button>
            <b>{{ page }} / {{ totalPages }}</b>
            <button class="page-btn" :disabled="page >= totalPages" @click="page++">下一页</button>
          </div>
        </div>
      </section>

      <details class="calculation-details">
        <summary>查看计算口径与数据来源</summary>
        <p>{{ data.calculation }}</p>
        <div><span v-for="source in data.dataSources" :key="source">{{ source }}</span></div>
      </details>
    </template>
  </div>
</template>

<style scoped>
.sales-page{display:flex;flex-direction:column;gap:16px}
.sales-title{display:flex;align-items:flex-end;justify-content:space-between;gap:18px;padding:2px 2px 0}
.sales-title h2{font-size:26px;letter-spacing:-.02em;color:var(--text-strong);margin:2px 0 5px}
.sales-title p{color:var(--text-muted);font-size:13px}
.eyebrow{font-size:10px;font-weight:800;letter-spacing:.18em;color:var(--accent-finance)}
.export-btn{display:inline-flex;align-items:center;gap:7px;padding:10px 16px;border-radius:12px;box-shadow:var(--shadow-panel)}
.method-note{display:flex;align-items:center;gap:12px;flex-wrap:wrap;padding:11px 15px;border:1px solid var(--border-subtle);border-radius:14px;background:var(--surface-raised);color:var(--text-muted);font-size:12px}
.method-note b{color:var(--text)}
.method-note i{width:3px;height:3px;border-radius:50%;background:var(--text-faint)}
.quality-note{display:flex;align-items:center;gap:12px;padding:13px 15px;border:1px solid var(--state-attention);border-radius:14px;background:var(--state-attention-soft);color:var(--state-attention)}
.quality-icon{width:27px;height:27px;display:grid;place-items:center;flex:0 0 auto;border-radius:9px;background:var(--state-attention);color:var(--surface-app);font-weight:900}
.quality-note b{font-size:13px}.quality-note p{font-size:12px;margin-top:2px;color:var(--text-muted)}
.sales-kpis{grid-template-columns:1.15fr repeat(4,minmax(160px,1fr));margin-bottom:0}
.sales-kpis .kpi{position:relative;overflow:hidden;padding:17px 17px 15px;border-radius:17px}
.sales-kpis .val{font-size:25px;margin:8px 0 5px}
.hero-kpi{background:linear-gradient(145deg,var(--accent-finance),var(--state-info));border-color:transparent;color:var(--surface-app)}
.hero-kpi .val{color:var(--text-strong)}
.hero-kpi .lab,.hero-kpi .sub,.hero-kpi .val small{color:var(--text-muted)}
.hero-kpi:after{content:'';position:absolute;width:90px;height:90px;border-radius:50%;right:-35px;top:-35px;background:rgb(255 255 255 / .08)}
.premium-text{color:var(--state-positive)!important;font-weight:800}.discount-text{color:var(--state-negative)!important;font-weight:800}
.variance-split{display:flex;gap:10px;flex-wrap:wrap;font-size:11px}
.coverage-bar{height:5px;border-radius:9px;background:var(--surface-raised);overflow:hidden;margin:11px 0 7px}
.coverage-bar i{display:block;height:100%;border-radius:inherit;background:linear-gradient(90deg,var(--accent-finance),var(--state-info))}
.source-strip{display:flex;align-items:center;justify-content:space-between;gap:16px;padding:13px 16px;background:var(--surface-raised);border:1px solid var(--border-subtle);border-radius:15px}
.source-intro{display:flex;align-items:center;gap:10px;white-space:nowrap}
.source-intro b{color:var(--text)}.source-intro span{font-size:12px;color:var(--text-muted)}
.source-pills{display:flex;justify-content:flex-end;gap:7px;flex-wrap:wrap}
.source-pill{padding:5px 9px;border:1px solid var(--border-subtle);border-radius:999px;background:var(--surface-panel);color:var(--text-muted);font-size:11px}
.source-pill b{color:var(--text);margin-left:3px}
.panel-head,.detail-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.panel-head h3,.detail-head h3{font-size:16px;margin:0 0 4px;color:var(--text-strong)}
.panel-head p,.detail-head p{font-size:12px;color:var(--text-muted)}
.panel-tag{padding:5px 9px;border-radius:9px;background:var(--accent-finance-soft);color:var(--accent-finance);font-size:11px;font-weight:800}
.sales-chart{height:310px;width:100%}
.detail-card{padding:18px 19px 12px;border-radius:19px}
.detail-head{align-items:center;margin-bottom:14px}
.detail-tools{display:flex;justify-content:flex-end;gap:8px;flex-wrap:wrap}
.search-input,.filter-select,.page-size{border:1px solid var(--border-subtle);border-radius:10px;background:var(--surface-panel);color:var(--text);font:inherit;font-size:12px;outline:none}
.search-input{width:250px;padding:9px 11px}.filter-select{padding:9px 10px}
.search-input:focus,.filter-select:focus{border-color:var(--accent-finance);box-shadow:0 0 0 3px var(--accent-finance-soft)}
.sales-table{border:1px solid var(--border-subtle);border-radius:13px;max-height:630px}
.sales-table table{min-width:1480px}
.sales-table th{position:sticky;top:0;z-index:2;padding:11px 10px;background:var(--surface-panel);color:var(--text-muted);font-size:11px;text-transform:none}
.sales-table td{padding:10px;font-size:12px}
.category-cell{min-width:100px;text-align:left!important}
.sku-code{color:var(--text)}.product-cell{text-align:left!important;max-width:220px}.product-cell b{display:block;max-width:205px;overflow:hidden;text-overflow:ellipsis}.product-cell small{display:block;color:var(--text-faint);margin-top:3px}
.status-tag{display:inline-flex;padding:3px 8px;border-radius:999px;font-size:10px;font-weight:800}
.status-tag.premium{background:var(--state-positive-soft);color:var(--state-positive)}.status-tag.discount{background:var(--state-negative-soft);color:var(--state-negative)}.status-tag.same{background:var(--surface-hover);color:var(--text-muted)}.status-tag.unmatched{background:var(--state-attention-soft);color:var(--state-attention)}
.empty-row{text-align:center!important;color:var(--text-faint);padding:34px!important}
.pagination{display:flex;align-items:center;justify-content:space-between;gap:14px;padding-top:13px;color:var(--text-muted);font-size:12px}
.pagination>div{display:flex;align-items:center;gap:9px}.page-size{padding:6px 8px}.page-btn{padding:6px 10px;border:1px solid var(--border-subtle);border-radius:8px;background:var(--surface-panel);color:var(--text-muted);cursor:pointer}.page-btn:disabled{opacity:.4;cursor:not-allowed}
.calculation-details{border:1px dashed var(--border-subtle);border-radius:13px;background:var(--surface-raised);padding:11px 14px;color:var(--text-muted);font-size:12px}
.calculation-details summary{cursor:pointer;color:var(--text-strong);font-weight:700}.calculation-details p{line-height:1.7;margin:10px 0}.calculation-details div{display:flex;gap:6px;flex-wrap:wrap}.calculation-details span{background:var(--surface-panel);border:1px solid var(--border-subtle);border-radius:7px;padding:4px 7px;color:var(--text-body)}

@media (max-width:1350px){
  .sales-kpis{grid-template-columns:repeat(3,minmax(180px,1fr))}
}
@media (max-width:850px){
  .sales-title,.detail-head,.source-strip{align-items:stretch;flex-direction:column}
  .export-btn{justify-content:center}
  .sales-kpis{grid-template-columns:1fr 1fr}
  .source-intro{white-space:normal}
  .source-pills,.detail-tools{justify-content:flex-start}
  .search-input{width:100%}
}
@media (max-width:560px){
  .sales-kpis{grid-template-columns:1fr}
  .method-note i{display:none}
  .pagination{align-items:flex-start;flex-direction:column}
}

.category-trend-card{padding:20px;margin-bottom:16px}
.category-trend-tools{display:flex;align-items:center;gap:12px;flex-wrap:wrap}
.category-layout{display:grid;grid-template-columns:260px minmax(0,1fr);gap:22px;margin-top:16px}
.category-slicer{display:flex;flex-direction:column;gap:10px;min-width:0;padding-right:18px;border-right:1px solid var(--border-subtle)}
.category-slicer .search-input{width:100%;box-sizing:border-box}
.category-mode{display:flex;gap:4px;padding:4px;background:var(--surface-raised);border-radius:9px}
.category-mode button,.category-actions button{border:0;background:transparent;color:var(--text-muted);cursor:pointer;padding:7px 10px;border-radius:6px}
.category-mode button{flex:1}.category-mode button.active{background:var(--accent-finance-soft);color:var(--accent-finance);font-weight:700}
.category-actions{display:flex;justify-content:space-between}.category-actions button{padding:2px 0}.category-actions button:disabled{opacity:.4;cursor:default}
.category-list{height:252px;overflow:auto;display:flex;flex-direction:column;gap:4px}
.category-list label{display:flex;align-items:center;gap:8px;padding:8px;border-radius:7px;cursor:pointer;color:var(--text-body);font-size:12px}
.category-list label:hover{background:var(--surface-raised)}.category-list label.selected{background:var(--accent-finance-soft)}
.category-list input{accent-color:var(--accent-finance);flex-shrink:0}.category-list span{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.category-list small{color:var(--text-muted);font-variant-numeric:tabular-nums;white-space:nowrap}
.category-chart-wrap{min-width:0;position:relative}.category-chart{height:390px}.chart-hidden{visibility:hidden}.category-empty{position:absolute;inset:0;display:grid;place-items:center;color:var(--text-muted);font-size:13px}
.category-quality{font-size:12px;margin:12px 0 0}
@media(max-width:850px){.category-layout{grid-template-columns:1fr}.category-slicer{border-right:0;border-bottom:1px solid var(--border-subtle);padding-right:0;padding-bottom:14px}.category-list{height:160px}.category-chart{height:320px}.category-trend-card .panel-head{flex-wrap:wrap;gap:10px}}
.category-rank-card{padding:20px;margin-bottom:16px}.category-rank-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:24px;margin-top:16px}.category-rank-grid>div{min-width:0}.category-rank-grid h4{font-size:13px;color:var(--text-strong);margin:0 0 10px}.category-rank-chart{height:450px}.category-month-picker{display:flex;align-items:center;gap:10px;font-size:12px;color:var(--text-muted)}
@media(max-width:1050px){.category-rank-grid{grid-template-columns:1fr}.category-rank-card .panel-head{flex-wrap:wrap;gap:12px}}
</style>
