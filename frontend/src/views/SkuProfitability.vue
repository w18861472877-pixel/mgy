<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { fmtMoney, fmtNum, fmtPct, getSkuProfitability, moneyScale, moneyUnit } from '../api'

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
const trendEl = ref(null)
const rankEl = ref(null)
const scatterEl = ref(null)
let trendChart
let rankChart
let scatterChart

const rows = computed(() => data.value?.rows || [])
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
  const headers = ['SKU', '名称', '产品类别', '销量', `收入(${unitLabel()})`, `直接成本(${unitLabel()})`, `直接贡献(${unitLabel()})`, '直接贡献率', `分摊制造费用(${unitLabel()})`, `分摊营业利润前费用(${unitLabel()})`, `经营利润(${unitLabel()})`, '经营利润率', '单位售价(元)', '单位直接成本(元)', '标准单位成本(元)', '标准成本偏差率', '状态']
  const body = filteredRows.value.map((row) => [
    row.sku, row.name, row.category, fmtNum(row.qty, 1), money(row.revenue), money(row.directCost), money(row.directContribution), fmtPct(row.directMargin), money(row.allocatedManufacturing), money(row.allocatedPeriodExpense), money(row.operatingProfit), fmtPct(row.operatingMargin), fmtNum(row.unitRevenue, 2), fmtNum(row.unitDirectCost, 2), row.standardUnitCost == null ? '' : fmtNum(row.standardUnitCost, 2), row.standardVarianceRate == null ? '' : fmtPct(row.standardVarianceRate), row.status
  ])
  const csv = [headers, ...body].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = `SKU盈利分析_${props.period}_${props.company}_${unitLabel()}.csv`
  anchor.click()
  URL.revokeObjectURL(url)
}

function renderCharts() {
  if (!data.value || !trendEl.value || !rankEl.value || !scatterEl.value) return
  const trend = data.value.trend || []
  trendChart = trendChart || echarts.init(trendEl.value)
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
  rankChart = rankChart || echarts.init(rankEl.value)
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

  scatterChart = scatterChart || echarts.init(scatterEl.value)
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
}

function onResize() {
  trendChart?.resize()
  rankChart?.resize()
  scatterChart?.resize()
}
async function load() {
  loading.value = true
  error.value = ''
  try {
    data.value = await getSkuProfitability(props.period, props.company)
    selectedSku.value = data.value.rows?.[0]?.sku || ''
    page.value = 1
    applyDrill()
    await nextTick()
    renderCharts()
  } catch (e) {
    error.value = 'SKU 盈利数据加载失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
  } finally {
    loading.value = false
  }
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  load()
})
onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  trendChart?.dispose()
  rankChart?.dispose()
  scatterChart?.dispose()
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
      <button class="btn o" :disabled="!filteredRows.length" @click="exportCsv">导出当前结果</button>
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
          <div class="lab">分摊后经营利润</div>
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
        当前期间没有销售数据，请在顶部切换到有销售记录的月份或选择“全部”。
      </div>

      <template v-else>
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
                <option value="profitDesc">利润从高到低</option><option value="profitAsc">亏损优先</option><option value="marginDesc">利润率从高到低</option><option value="marginAsc">低利润率优先</option><option value="revenueDesc">收入从高到低</option><option value="varianceDesc">成本超标优先</option>
              </select>
            </div>
          </div>
          <div class="sku-table-wrap">
            <table>
              <thead><tr><th>SKU / 名称</th><th>类别</th><th>销量</th><th>收入({{ unitLabel() }})</th><th>直接成本({{ unitLabel() }})</th><th>直接贡献率</th><th>经营利润({{ unitLabel() }})</th><th>经营利润率</th><th>单位成本</th><th>标准偏差</th><th>状态</th></tr></thead>
              <tbody>
                <tr v-for="row in pagedRows" :key="row.sku" :class="{ selected: selectedSku === row.sku }" @click="selectRow(row)">
                  <td><b>{{ row.sku }}</b><div class="muted">{{ row.name }}</div></td>
                  <td>{{ row.category }}</td>
                  <td>{{ fmtNum(row.qty, 1) }}</td>
                  <td>{{ money(row.revenue) }}</td>
                  <td>{{ money(row.directCost) }}</td>
                  <td :class="row.directMargin >= 0 ? 'pos' : 'neg'">{{ fmtPct(row.directMargin) }}</td>
                  <td :class="row.operatingProfit >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.operatingProfit) }}</td>
                  <td :class="row.operatingMargin >= 0 ? 'pos' : 'neg'">{{ fmtPct(row.operatingMargin) }}</td>
                  <td>{{ fmtNum(row.unitDirectCost, 2) }}</td>
                  <td :class="Number(row.standardVarianceRate || 0) > 0 ? 'neg' : 'pos'">{{ row.standardVarianceRate == null ? '--' : fmtPct(row.standardVarianceRate) }}</td>
                  <td><span class="tag" :class="row.status === '亏损' ? 'r' : row.status === '低利润' ? 'o' : 'g'">{{ row.status }}</span></td>
                </tr>
                <tr v-if="!pagedRows.length"><td colspan="11" class="sku-empty-row">没有符合筛选条件的 SKU</td></tr>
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
.allocation-note{display:flex;align-items:center;gap:8px;flex-wrap:wrap;background:#eef5ff;border:1px solid #d9e8ff;border-radius:10px;padding:10px 13px;color:#496582;font-size:12px}
.allocation-note b{color:#17457d}.allocation-note span{padding-left:9px;border-left:1px solid #c6daf7}
.sku-profit-kpis{grid-template-columns:repeat(6,minmax(0,1fr))}
.sku-profit-kpis .val{font-size:22px}.sku-profit-kpis .sub{white-space:normal}
.sku-empty{text-align:center;color:var(--mut);padding:38px}
.sku-selected{display:flex;flex-direction:column;gap:14px}
.sku-selected-head{display:flex;align-items:flex-start;justify-content:space-between;gap:12px}
.sku-selected-head h3{margin:7px 0 3px}.sku-selected-profit{text-align:right;font-size:18px;font-weight:800}
.sku-selected-profit small{display:block;margin-top:5px;color:var(--mut);font-size:11px;font-weight:500}
.sku-unit-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px}
.sku-unit-grid div{background:#f7f9fc;border-radius:8px;padding:9px 11px}.sku-unit-grid span{display:block;color:var(--mut);font-size:11px;margin-bottom:3px}.sku-unit-grid b{font-size:13px}
.sku-cost-list{display:flex;flex-direction:column;gap:8px}.sku-cost-row{display:grid;grid-template-columns:118px minmax(80px,1fr) 78px;align-items:center;gap:9px;font-size:11px}.sku-cost-row>span{color:#586b84}.sku-cost-row>b{text-align:right}.sku-cost-row>div{height:7px;border-radius:6px;background:#edf1f7;overflow:hidden}.sku-cost-row i{display:block;height:100%;border-radius:6px;background:#7daaf7}.sku-cost-row i.outsourcing{background:#8f7bea}.sku-cost-row i.machining{background:#45b4a2}.sku-cost-row i.packaging{background:#e2a347}.sku-cost-row i.manufacturing{background:#6e83a3}.sku-cost-row i.period{background:#ef7a8b}
.sku-table-card{padding-bottom:12px}.sku-table-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;margin-bottom:12px}.sku-filters{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.sku-filters input{min-width:210px}.sku-filters .sel{min-width:128px}
.sku-table-wrap{overflow:auto;max-height:560px}.sku-table-wrap table{min-width:1320px}.sku-table-wrap th{position:sticky;top:0;z-index:1}.sku-table-wrap tbody tr{cursor:pointer}.sku-table-wrap tbody tr:hover,.sku-table-wrap tbody tr.selected{background:#f1f6ff}.sku-empty-row{text-align:center!important;padding:28px!important;color:var(--mut)}
.sku-pager{display:flex;align-items:center;justify-content:space-between;gap:12px;padding-top:13px;color:var(--mut);font-size:12px}.sku-pager>div,.sku-pager label{display:flex;align-items:center;gap:8px}.sku-pager select{border:1px solid var(--line);border-radius:7px;padding:5px;background:#fff}
@media(max-width:1300px){.sku-profit-kpis{grid-template-columns:repeat(3,minmax(0,1fr))}}
@media(max-width:900px){.sku-profit-kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.sku-table-head,.sku-profit-title,.sku-pager{flex-direction:column}.sku-filters{justify-content:flex-start}.sku-selected-head{flex-direction:column}.sku-selected-profit{text-align:left}}
</style>
