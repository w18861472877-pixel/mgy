<script setup>
import { computed, nextTick, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { exportInventoryUncoveredDetails, fmtMoney, fmtNum, fmtPct, getInventory, moneyUnit } from '../api'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const error = ref('')
const els = ref({})
const charts = {}
const staleTypeFilter = ref('all')
const staleWarehouseFilter = ref('all')
const staleAgeFilter = ref('all')
const stalePage = ref(1)
const stalePageSize = ref(20)
const agingView = ref('source')
const uncoveredExporting = ref(false)
const loading = ref(false)
const tip = ref({ show: false, text: '', left: 0, top: 0 })
let loadRequestId = 0
let loadController = null
// 库龄饼图配色：暖色系单向递进，传达"时间越久越警示"的语义
//   30日内  薄荷青 153°  健康/新鲜库存
//   30-90日 暖金 37°     良好/低风险
//   90-180日 琥珀 29°     关注/中风险
//   180-360日 朱红 8°     风险
//   360+    深酒红 347°   高风险/沉淀
const AGE_COLOR = ['#7BC4A6', '#E0B566', '#D89058', '#D2604E', '#8E3852']
const AGE_TYPES = ['原材料', '半成品', '成品']
const STALE_PAGE_SIZES = [20, 50, 100]
const STALE_AGE_OPTIONS = [
  { value: 'all', label: '全部区间' },
  { value: '30', label: '30日内' },
  { value: '30-90', label: '30-90日' },
  { value: '90-180', label: '90-180日' },
  { value: '180-360', label: '180-360日' },
  { value: '360+', label: '360日以上' }
]

function calcChange(current, base) {
  const c = Number(current)
  const b = Number(base)
  if (!Number.isFinite(c) || !Number.isFinite(b) || b === 0) return null
  return (c - b) / Math.abs(b)
}

function metricTone(change, inverse = false) {
  if (change == null || change === 0) return 'm'
  const positive = change > 0
  if (inverse) return positive ? 'd' : 'u'
  return positive ? 'u' : 'd'
}

function metricText(label, change) {
  if (change == null) return `${label} --`
  const sign = change > 0 ? '+' : ''
  return `${label} ${sign}${(change * 100).toFixed(1)}%`
}

function formatTurnoverRate(value) {
  const num = Number(value)
  if (!Number.isFinite(num)) return '--'
  return `${fmtNum(num, 2)}次`
}

function formatTurnoverDays(value) {
  const num = Number(value)
  if (!Number.isFinite(num)) return '--'
  return `${fmtNum(num, 1)}天`
}

function agingForType(type) {
  const series = agingView.value === 'standard' ? data.value?.agingStandard : data.value?.aging
  return series?.find((item) => item.type === type)?.buckets || []
}

function agingTotal(buckets) {
  return buckets.reduce((sum, bucket) => sum + Number(bucket.value || 0), 0)
}

function agingRatio(bucket, buckets) {
  const total = agingTotal(buckets)
  if (!total) return '0.0%'
  return fmtPct(Number(bucket.value || 0) / total)
}

function ageColor(index) {
  return AGE_COLOR[index % AGE_COLOR.length]
}

function optionLabel(value) {
  return value === 'all' ? '全部' : value
}

function money(value) {
  return fmtMoney(value, props.unit)
}

function unitLabel() {
  return moneyUnit(props.unit)
}

const inventoryCostComparison = computed(() => data.value?.comparison?.current?.costComparison || null)
const agingCostComparison = computed(() => data.value?.agingCostComparison || null)

function coverageText(value) {
  const num = Number(value)
  if (!Number.isFinite(num)) return '--'
  return fmtPct(num)
}

function standardAmountText(value) {
  return value == null ? '--' : `${money(value)}${unitLabel()}`
}

function differenceText(value) {
  if (value == null) return '--'
  const num = Number(value)
  const sign = num > 0 ? '+' : ''
  return `${sign}${money(num)}${unitLabel()}`
}

function differenceClass(value) {
  if (value == null || Number(value) === 0) return 'm'
  return Number(value) > 0 ? 'u' : 'd'
}

function pendingText(row) {
  const items = []
  if (Number(row?.missingMappingRows || 0) > 0) items.push(`缺映射 ${row.missingMappingRows}`)
  if (Number(row?.missingCostRows || 0) > 0) items.push(`缺成本 ${row.missingCostRows}`)
  if (Number(row?.ambiguousCostRows || 0) > 0) items.push(`成本歧义 ${row.ambiguousCostRows}`)
  return items.length ? items.join(' · ') : '无'
}

function agingTypeComparison(type) {
  return agingCostComparison.value?.categories?.find((item) => item.type === type) || null
}

function hasStandardAging(type) {
  const row = agingTypeComparison(type)
  return Number(row?.matchedRows || 0) > 0 || Number(row?.totalRows || 0) === 0
}

function costStatusClass(status) {
  if (status === '已匹配' || status === '原材料沿用来源成本') return 'ok'
  if (status === '缺少映射' || status === '缺少成本' || status === '成本歧义') return 'warn'
  return 'muted'
}

function showTip(event, text) {
  const rect = event.currentTarget.getBoundingClientRect()
  const width = Math.min(520, window.innerWidth - 32)
  const left = Math.min(Math.max(rect.left + rect.width / 2 - width / 2, 16), window.innerWidth - width - 16)
  const top = Math.max(rect.top - 12, 16)
  tip.value = { show: true, text, left, top }
}

function hideTip() {
  tip.value = { ...tip.value, show: false }
}

function safeFilePart(value, fallback) {
  const text = !value || value === 'all' ? fallback : String(value)
  return text.replace(/[\\/:*?"<>|]+/g, '_')
}

async function exportUncoveredDetails() {
  if (uncoveredExporting.value || inventoryCostComparison.value?.fullCoverage) return
  uncoveredExporting.value = true
  error.value = ''
  try {
    const response = await exportInventoryUncoveredDetails(props.period, props.warehouse)
    const url = URL.createObjectURL(response.data)
    const link = document.createElement('a')
    link.href = url
    link.download = `库存标准成本未覆盖明细_${safeFilePart(data.value?.period || props.period, '最近期间')}_${safeFilePart(props.warehouse, '全部仓库')}.csv`
    document.body.appendChild(link)
    link.click()
    link.remove()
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
    error.value = '未覆盖明细导出失败：' + message
  } finally {
    uncoveredExporting.value = false
  }
}

function inventoryTurnoverTip(type) {
  if (type === 'raw') {
    return '来源表：fact_raw_material_inventory；周转率=本期领料净额÷平均库存额；周转天数=当期天数÷周转率'
  }
  if (type === 'semi') {
    return '来源表：fact_semi_finished_inventory；周转率=本期领料净额÷平均库存额；周转天数=当期天数÷周转率'
  }
  if (type === 'finished') {
    return '来源表：fact_finished_goods_inventory；周转率=本期销货净额÷平均库存额；周转天数=当期天数÷周转率'
  }
  return ''
}

const cards = computed(() => {
  if (!data.value) return []
  const current = data.value.comparison?.current || {}
  const mom = data.value.comparison?.mom || null
  const yearStart = data.value.comparison?.yearStart || null

  return [
    {
      key: 'total',
      label: '存货总额',
      value: Number(current.total || 0),
      unit: unitLabel(),
      formatter: money,
      source: '来源表：fact_raw_material_inventory + fact_semi_finished_inventory + fact_finished_goods_inventory',
      sub: `期间口径：${data.value.period || '--'} · 来源进销存月末库存`,
      inverse: true,
      mom: calcChange(current.total, mom?.total),
      yearStart: calcChange(current.total, yearStart?.total)
    },
    {
      key: 'raw',
      label: '原材料库存',
      value: Number(current.raw || 0),
      unit: unitLabel(),
      formatter: money,
      source: inventoryTurnoverTip('raw'),
      inverse: true,
      mom: calcChange(current.raw, mom?.raw),
      yearStart: calcChange(current.raw, yearStart?.raw),
      turnover: current.rawTurnover || null
    },
    {
      key: 'semi',
      label: '半成品库存',
      value: Number(current.semi || 0),
      unit: unitLabel(),
      formatter: money,
      source: inventoryTurnoverTip('semi'),
      inverse: true,
      mom: calcChange(current.semi, mom?.semi),
      yearStart: calcChange(current.semi, yearStart?.semi),
      turnover: current.semiTurnover || null
    },
    {
      key: 'finished',
      label: '成品库存',
      value: Number(current.finished || 0),
      unit: unitLabel(),
      formatter: money,
      source: inventoryTurnoverTip('finished'),
      inverse: true,
      mom: calcChange(current.finished, mom?.finished),
      yearStart: calcChange(current.finished, yearStart?.finished),
      turnover: current.finishedTurnover || null
    },
    {
      key: 'staleRatio',
      label: '呆滞占比(>180天)',
      value: Number(data.value.staleRatio || 0),
      formatter: fmtPct,
      source: '来源表：fact_inventory_aging',
      sub: data.value.staleRatio > 0.1 ? '偏高预警' : '正常',
      inverse: true,
      mom: null,
      yearStart: null
    }
  ]
})

const staleWarehouseOptions = computed(() => {
  const warehouses = new Set((data.value?.agingDetails || data.value?.staleTop || []).map((row) => row.wh).filter(Boolean))
  return ['all', ...Array.from(warehouses)]
})

const staleTypeOptions = computed(() => {
  const types = new Set((data.value?.agingDetails || data.value?.staleTop || []).map((row) => row.type).filter(Boolean))
  return ['all', ...Array.from(types)]
})

const staleRows = computed(() => {
  return (data.value?.agingDetails || data.value?.staleTop || [])
    .filter((row) => staleTypeFilter.value === 'all' || row.type === staleTypeFilter.value)
    .filter((row) => staleWarehouseFilter.value === 'all' || row.wh === staleWarehouseFilter.value)
    .map((row) => {
      const option = STALE_AGE_OPTIONS.find((item) => item.value === staleAgeFilter.value)
      const amountMap = {
        '30': Number(row.b30 || 0),
        '30-90': Number(row.b3090 || 0),
        '90-180': Number(row.b90180 || 0),
        '180-360': Number(row.b180360 || 0),
        '360+': Number(row.b360 || 0)
      }
      const qtyMap = {
        '30': Number(row.q30 || 0),
        '30-90': Number(row.q3090 || 0),
        '90-180': Number(row.q90180 || 0),
        '180-360': Number(row.q180360 || 0),
        '360+': Number(row.q360 || 0)
      }
      const amount = staleAgeFilter.value === 'all' ? Number(row.amt || 0) : amountMap[staleAgeFilter.value]
      const qty = staleAgeFilter.value === 'all' ? Number(row.qty || 0) : qtyMap[staleAgeFilter.value]
      const standardAmountMap = {
        '30': row.standardB30,
        '30-90': row.standardB3090,
        '90-180': row.standardB90180,
        '180-360': row.standardB180360,
        '360+': row.standardB360
      }
      const standardAmount = staleAgeFilter.value === 'all' ? row.standardAmt : standardAmountMap[staleAgeFilter.value]
      return {
        ...row,
        displayAge: option?.label || '全部区间',
        displayQty: qty,
        displayAmt: amount,
        displayStandardAmt: standardAmount == null ? null : Number(standardAmount),
        displayDifference: standardAmount == null ? null : Number(standardAmount) - amount
      }
    })
    .filter((row) => row.displayAmt > 0 || Number(row.displayStandardAmt || 0) > 0)
    .sort((a, b) => b.displayAmt - a.displayAmt)
})

function exportAgingDetails() {
  if (loading.value || !staleRows.value.length) return
  const headers = ['品号', '品名', '存货类型', '仓库', '库龄区间', '数量', `当前金额(${unitLabel()})`, `标准成本金额(${unitLabel()})`, `差额(${unitLabel()})`, '成本匹配状态']
  const rows = staleRows.value.map((row) => [
    row.code, row.name, row.type, row.wh, row.displayAge, row.displayQty,
    money(row.displayAmt), row.displayStandardAmt == null ? '' : money(row.displayStandardAmt),
    row.displayDifference == null ? '' : money(row.displayDifference), row.costStatus
  ])
  const csv = [headers, ...rows].map((row) => row.map((value, index) => {
    const text = String(value ?? '')
    const safe = (index < 5 || index === 9) && /^[=+\-@\t\r]/.test(text) ? `'${text}` : text
    return `"${safe.replace(/"/g, '""')}"`
  }).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const link = document.createElement('a')
  link.href = url
  link.download = `库龄明细_${safeFilePart(data.value?.period || props.period, '最近期间')}_${safeFilePart(staleTypeFilter.value, '全部类型')}_${safeFilePart(staleWarehouseFilter.value === 'all' ? props.warehouse : staleWarehouseFilter.value, '全部仓库')}_${safeFilePart(staleAgeFilter.value, '全部区间')}.csv`
  document.body.appendChild(link)
  link.click()
  link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 0)
}

const staleTotalPages = computed(() => Math.max(1, Math.ceil(staleRows.value.length / stalePageSize.value)))

const pagedStaleRows = computed(() => {
  const start = (stalePage.value - 1) * stalePageSize.value
  return staleRows.value.slice(start, start + stalePageSize.value)
})

const stalePageStart = computed(() => staleRows.value.length ? (stalePage.value - 1) * stalePageSize.value + 1 : 0)
const stalePageEnd = computed(() => Math.min(stalePage.value * stalePageSize.value, staleRows.value.length))

function prevStalePage() {
  if (stalePage.value > 1) stalePage.value -= 1
}

function nextStalePage() {
  if (stalePage.value < staleTotalPages.value) stalePage.value += 1
}

function renderAgingChart(chart, type) {
  const buckets = agingForType(type)
  // 段间缝色用主题色，浅色下是白，深色下是石墨面板色，让分段更精致
  const surfaceColor = getCssVar('--surface-raised', '#ffffff')
  chart._type = type
  chart.setOption({
    tooltip: {
      trigger: 'item',
      formatter: (params) => `${params.name}<br/>金额：${money(params.value)}${unitLabel()}<br/>占比：${params.percent}%`
    },
    legend: { bottom: 0, icon: 'circle', textStyle: { fontSize: 10, color: getCssVar('--text-muted', '#74859f') }, type: 'scroll' },
    color: AGE_COLOR,
    series: [{
      type: 'pie',
      radius: ['40%', '66%'],
      center: ['50%', '42%'],
      itemStyle: { borderRadius: 6, borderColor: surfaceColor, borderWidth: 2 },
      label: { show: false },
      data: buckets.map((bucket) => ({ name: bucket.name, value: Math.round(bucket.value) }))
    }]
  }, true)
}

function getCssVar(name, fallback) {
  if (typeof window === 'undefined') return fallback
  const v = getComputedStyle(document.documentElement).getPropertyValue(name)
  return (v && v.trim()) || fallback
}

function render() {
  if (!data.value) return
  AGE_TYPES
    .forEach((type) => {
      const el = els.value[type]
      if (!el) return
      const chart = charts[type] || echarts.init(el)
      charts[type] = chart
      renderAgingChart(chart, type)
    })
}

function onResize() {
  Object.values(charts).forEach((chart) => chart.resize())
}

async function load() {
  const requestId = ++loadRequestId
  loadController?.abort()
  loadController = new AbortController()
  loading.value = true
  error.value = ''
  try {
    const result = await getInventory(props.period, props.warehouse, loadController.signal)
    if (requestId !== loadRequestId) return
    data.value = result
    await nextTick()
    render()
  } catch (e) {
    if (requestId === loadRequestId && e?.code !== 'ERR_CANCELED' && e?.name !== 'CanceledError')
      error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  } finally {
    if (requestId === loadRequestId) loading.value = false
  }
}

watch(() => [props.period, props.warehouse], load)
watch(() => props.unit, render)
watch(agingView, async () => {
  await nextTick()
  render()
})
watch(() => [staleTypeFilter.value, staleWarehouseFilter.value, staleAgeFilter.value, stalePageSize.value, data.value], () => {
  stalePage.value = 1
})
watch(staleTotalPages, (total) => {
  if (stalePage.value > total) stalePage.value = total
})

onMounted(() => {
  window.addEventListener('resize', onResize)
  window.addEventListener('theme-change', onThemeChange)
  load()
})
onActivated(() => {
  window.addEventListener('resize', onResize)
  nextTick(onResize)
})
onDeactivated(() => window.removeEventListener('resize', onResize))

function onThemeChange() {
  // 重绘三张库龄饼图，让段间缝色随主题切换
  Object.values(charts).forEach((chart) => chart && renderAgingChart(chart, chart._type))
}

onBeforeUnmount(() => {
  loadRequestId++
  loadController?.abort()
  window.removeEventListener('resize', onResize)
  window.removeEventListener('theme-change', onThemeChange)
  window.removeEventListener('resize', onResize)
  Object.values(charts).forEach((chart) => chart.dispose())
})
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <div v-if="loading && data" class="inventory-refreshing">正在切换库存期间…</div>

  <template v-if="data">
    <section class="inventory-title">
      <h2>库存分析</h2>
      <p>库存规模、周转效率与库龄风险分析</p>
    </section>

    <div class="kpis">
      <div v-for="card in cards" :key="card.key" class="kpi">
        <div class="lab lab-with-tip">
          <span>{{ card.label }}</span>
          <span class="source-tip source-tip-managed" @mouseenter="showTip($event, card.source)" @mouseleave="hideTip" @focus="showTip($event, card.source)" @blur="hideTip">i</span>
        </div>
        <div class="val">
          {{ card.formatter(card.value) }}<small v-if="card.unit">{{ card.unit }}</small>
        </div>
        <div v-if="card.sub" class="sub">{{ card.sub }}</div>
        <div class="kpi-metrics">
          <span class="kpi-metric" :class="metricTone(card.mom, card.inverse)">
            {{ metricText('环比', card.mom) }}
          </span>
          <span class="kpi-metric" :class="metricTone(card.yearStart, card.inverse)">
            {{ metricText('较年初', card.yearStart) }}
          </span>
        </div>
        <div v-if="card.turnover" class="turnover-lines">
          <span class="turnover-item">
            <label>周转率</label>
            <strong>{{ formatTurnoverRate(card.turnover.rate) }}</strong>
          </span>
          <span class="turnover-item">
            <label>周转天数</label>
            <strong>{{ formatTurnoverDays(card.turnover.days) }}</strong>
          </span>
        </div>
        <span v-if="card.key === 'staleRatio'" class="chip" :class="data.staleRatio > 0.1 ? 'd' : 'u'">
          {{ data.staleRatio > 0.1 ? '偏高预警' : '正常' }}
        </span>
      </div>
    </div>

    <div v-if="inventoryCostComparison" class="card cost-compare-card">
      <div class="cost-compare-head">
        <div>
          <div class="card-head">
            <h3>进销存成本口径对比</h3>
            <span
              class="source-tip source-tip-managed"
              tabindex="0"
              @mouseenter="showTip($event, inventoryCostComparison.basis)"
              @mouseleave="hideTip"
              @focus="showTip($event, inventoryCostComparison.basis)"
              @blur="hideTip"
            >i</span>
          </div>
          <div class="hint">只重算金额，不覆盖进销存原始数据 · 期间：{{ data.period || '--' }}</div>
        </div>
        <span class="coverage-chip" :class="inventoryCostComparison.fullCoverage ? 'ok' : 'warn'">
          成品/半成品覆盖率 {{ coverageText(inventoryCostComparison.producedCoverage) }}
        </span>
      </div>

      <div class="cost-summary-grid">
        <div class="cost-summary-item">
          <span>当前来源总额</span>
          <strong>{{ money(inventoryCostComparison.sourceTotal) }}<small>{{ unitLabel() }}</small></strong>
        </div>
        <div class="cost-summary-item">
          <span>{{ inventoryCostComparison.fullCoverage ? '标准成本总额' : '标准成本金额（已覆盖）' }}</span>
          <strong>{{ money(inventoryCostComparison.standardCoveredAmount) }}<small>{{ unitLabel() }}</small></strong>
        </div>
        <div class="cost-summary-item">
          <span>可比来源金额</span>
          <strong>{{ money(inventoryCostComparison.comparableSourceAmount) }}<small>{{ unitLabel() }}</small></strong>
        </div>
        <div class="cost-summary-item">
          <span>可比差额</span>
          <strong :class="differenceClass(inventoryCostComparison.difference)">
            {{ differenceText(inventoryCostComparison.difference) }}
          </strong>
        </div>
      </div>

      <div v-if="!inventoryCostComparison.fullCoverage" class="cost-warning">
        <div class="cost-warning-copy">
          未覆盖的来源金额为 {{ money(inventoryCostComparison.unpricedSourceAmount) }}{{ unitLabel() }}；
          缺映射 {{ inventoryCostComparison.missingMappingRows }} 行，缺成本 {{ inventoryCostComparison.missingCostRows }} 行
          <template v-if="inventoryCostComparison.ambiguousCostRows">，成本歧义 {{ inventoryCostComparison.ambiguousCostRows }} 行</template>。
          未覆盖记录不会按 0 成本计入标准成本总额。
        </div>
        <button class="btn o sm cost-export-btn" type="button" :disabled="uncoveredExporting" @click="exportUncoveredDetails">
          {{ uncoveredExporting ? '正在导出...' : '导出未覆盖明细' }}
        </button>
      </div>

      <div class="cost-table-wrap">
        <table class="cost-compare-table">
          <thead>
            <tr>
              <th>存货类型</th>
              <th>当前来源金额({{ unitLabel() }})</th>
              <th>可比来源金额({{ unitLabel() }})</th>
              <th>标准成本金额({{ unitLabel() }})</th>
              <th>可比差额({{ unitLabel() }})</th>
              <th>覆盖率</th>
              <th>待维护</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in inventoryCostComparison.categories" :key="row.type">
              <td><strong>{{ row.type }}</strong></td>
              <td>{{ money(row.sourceAmount) }}</td>
              <td>{{ money(row.comparableSourceAmount) }}</td>
              <td>{{ row.standardAmount == null ? '--' : money(row.standardAmount) }}</td>
              <td :class="differenceClass(row.difference)">{{ row.difference == null ? '--' : differenceText(row.difference).replace(unitLabel(), '') }}</td>
              <td>
                <span class="coverage-chip mini" :class="row.fullCoverage ? 'ok' : 'warn'">{{ coverageText(row.coverage) }}</span>
              </td>
              <td>{{ pendingText(row) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>

    <div class="aging-toolbar">
      <div>
        <h3>库龄成本对比</h3>
        <div class="hint">
          当前来源 {{ money(agingCostComparison?.sourceTotal || 0) }}{{ unitLabel() }} ·
          标准成本已覆盖 {{ money(agingCostComparison?.standardCoveredAmount || 0) }}{{ unitLabel() }} ·
          成品/半成品覆盖率 {{ coverageText(agingCostComparison?.producedCoverage) }}
        </div>
      </div>
      <div class="cost-view-switch" role="group" aria-label="库龄图金额口径">
        <button type="button" :class="{ active: agingView === 'source' }" @click="agingView = 'source'">当前金额</button>
        <button type="button" :class="{ active: agingView === 'standard' }" @click="agingView = 'standard'">标准成本（已覆盖）</button>
      </div>
    </div>

    <div class="row c3">
      <div v-for="type in AGE_TYPES" :key="type" class="card">
        <div class="card-head">
          <h3>{{ type }}库龄</h3>
          <span class="source-tip source-tip-managed" @mouseenter="showTip($event, '来源表：fact_inventory_aging')" @mouseleave="hideTip" @focus="showTip($event, '来源表：fact_inventory_aging')" @blur="hideTip">i</span>
        </div>
        <div class="hint">
          按账龄分段金额 · {{ agingView === 'standard' ? '标准成本（已覆盖）' : '当前来源金额' }} ·
          期间：{{ data.agingLegacy ? '历史未标日期' : (data.agingPeriod || '无匹配快照') }}
        </div>
        <div class="aging-coverage-line">
          <span>
            覆盖 {{ agingTypeComparison(type)?.matchedRows || 0 }}/{{ agingTypeComparison(type)?.totalRows || 0 }} 行
            <template v-if="agingTypeComparison(type)?.unpricedSourceAmount">
              · 未覆盖 {{ money(agingTypeComparison(type).unpricedSourceAmount) }}{{ unitLabel() }}
            </template>
          </span>
          <strong class="aging-total-cost">
            总库龄成本 {{ money(agingTotal(agingForType(type))) }}{{ unitLabel() }}
          </strong>
        </div>
        <div class="chart-shell">
          <div class="chart sm" :ref="(el) => (els[type] = el)"></div>
          <div v-if="agingView === 'standard' && !hasStandardAging(type)" class="chart-empty">
            暂无可用标准成本，请先补充映射或成本
          </div>
        </div>
        <div class="age-breakdown">
          <div v-for="(bucket, index) in agingForType(type)" :key="bucket.name" class="age-breakdown-row">
            <span class="age-breakdown-name">
              <i :style="{ background: ageColor(index) }"></i>
              {{ bucket.name }}
            </span>
            <span class="age-breakdown-value">{{ money(bucket.value) }}{{ unitLabel() }}</span>
            <span class="age-breakdown-ratio">{{ agingRatio(bucket, agingForType(type)) }}</span>
          </div>
        </div>
      </div>
    </div>

    <div class="card">
      <div class="stale-table-head">
        <div class="card-head">
          <h3>库龄明细</h3>
          <span class="source-tip source-tip-managed" @mouseenter="showTip($event, '来源表：fact_inventory_aging')" @mouseleave="hideTip" @focus="showTip($event, '来源表：fact_inventory_aging')" @blur="hideTip">i</span>
        </div>
        <div class="stale-filters">
          <button class="btn o" :disabled="loading || !staleRows.length" title="导出当前筛选条件下的全部库龄明细" @click="exportAgingDetails">导出明细</button>
          <label>
            <span>存货类型</span>
            <select v-model="staleTypeFilter" class="sel stale-sel">
              <option v-for="item in staleTypeOptions" :key="item" :value="item">{{ optionLabel(item) }}</option>
            </select>
          </label>
          <label>
            <span>仓库</span>
            <select v-model="staleWarehouseFilter" class="sel stale-sel">
              <option v-for="item in staleWarehouseOptions" :key="item" :value="item">{{ optionLabel(item) }}</option>
            </select>
          </label>
          <label>
            <span>呆滞区间</span>
            <select v-model="staleAgeFilter" class="sel stale-sel">
              <option v-for="item in STALE_AGE_OPTIONS" :key="item.value" :value="item.value">{{ item.label }}</option>
            </select>
          </label>
        </div>
      </div>
      <table>
        <thead>
          <tr>
            <th>品号</th>
            <th>品名</th>
            <th>存货类型</th>
            <th>仓库</th>
            <th>库龄区间</th>
            <th>数量</th>
            <th>当前金额({{ unitLabel() }})</th>
            <th>标准成本金额({{ unitLabel() }})</th>
            <th>差额({{ unitLabel() }})</th>
            <th>成本匹配状态</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="(row, index) in pagedStaleRows" :key="`${row.code}-${row.wh}-${row.displayAge}-${index}`">
            <td>{{ row.code }}</td>
            <td>{{ row.name }}</td>
            <td>{{ row.type }}</td>
            <td>{{ row.wh }}</td>
            <td>{{ row.displayAge }}</td>
            <td>{{ fmtNum(row.displayQty, 2) }}</td>
            <td class="age-amount">{{ money(row.displayAmt) }}</td>
            <td class="age-amount">{{ row.displayStandardAmt == null ? '--' : money(row.displayStandardAmt) }}</td>
            <td :class="differenceClass(row.displayDifference)">{{ row.displayDifference == null ? '--' : money(row.displayDifference) }}</td>
            <td>
              <span class="cost-status" :class="costStatusClass(row.costStatus)">{{ row.costStatus || '--' }}</span>
            </td>
          </tr>
          <tr v-if="!staleRows.length">
            <td colspan="10" class="muted" style="text-align: center">当前筛选下暂无库龄明细</td>
          </tr>
        </tbody>
      </table>
      <div class="stale-pager">
        <div class="stale-page-info">
          显示 {{ stalePageStart }}-{{ stalePageEnd }} / 共 {{ staleRows.length }} 条
        </div>
        <div class="stale-page-controls">
          <label>
            <span>每页</span>
            <select v-model.number="stalePageSize" class="sel stale-page-size">
              <option v-for="size in STALE_PAGE_SIZES" :key="size" :value="size">{{ size }} 行</option>
            </select>
          </label>
          <button class="btn o sm" :disabled="stalePage <= 1" @click="prevStalePage">上一页</button>
          <span class="stale-page-index">第 {{ stalePage }} / {{ staleTotalPages }} 页</span>
          <button class="btn o sm" :disabled="stalePage >= staleTotalPages" @click="nextStalePage">下一页</button>
        </div>
      </div>
    </div>
    <Teleport to="body">
      <div
        v-if="tip.show"
        class="source-tip-float"
        :style="{ left: tip.left + 'px', top: tip.top + 'px' }"
      >
        {{ tip.text }}
      </div>
    </Teleport>
  </template>

  <div v-else class="loading">正在加载库存数据...</div>
</template>

<style scoped>
.inventory-title h2{font-size:28px;line-height:1.1;margin-bottom:6px;color:var(--text)}
.inventory-title p{font-size:13px;color:var(--mut)}
.inventory-refreshing{position:sticky;top:8px;z-index:8;width:max-content;margin:0 auto -31px;padding:7px 13px;border:1px solid var(--border-strong);border-radius:999px;background:var(--surface-raised);box-shadow:var(--shadow-panel);color:var(--accent-finance);font-size:12px;font-weight:800}
.cost-compare-card{margin-bottom:16px;overflow:hidden}
.cost-compare-head,.aging-toolbar{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.cost-summary-grid{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:12px;margin:16px 0}
.cost-summary-item{display:flex;flex-direction:column;gap:7px;padding:13px 14px;border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-raised)}
.cost-summary-item span{font-size:12px;color:var(--text-muted);font-weight:700}
.cost-summary-item strong{font-size:19px;color:var(--text);line-height:1.2}
.cost-summary-item strong small{margin-left:3px;font-size:11px;color:var(--text-muted)}
.cost-summary-item strong.u,.cost-compare-table .u{color:var(--state-positive)}
.cost-summary-item strong.d,.cost-compare-table .d{color:var(--state-negative)}
.coverage-chip{display:inline-flex;align-items:center;justify-content:center;min-height:28px;padding:4px 10px;border-radius:999px;font-size:12px;font-weight:800;white-space:nowrap}
.coverage-chip.ok{background:var(--state-positive-soft);color:var(--state-positive)}
.coverage-chip.warn{background:var(--state-attention-soft);color:var(--state-attention)}
.coverage-chip.mini{min-height:24px;padding:2px 8px}
.cost-warning{display:flex;align-items:center;justify-content:space-between;gap:14px;margin-bottom:14px;padding:10px 12px;border:1px solid var(--state-attention);border-radius:10px;background:var(--state-attention-soft);color:var(--state-attention);font-size:12px;line-height:1.65}
.cost-warning-copy{min-width:0;flex:1}
.cost-export-btn{flex-shrink:0;border-color:var(--state-attention);color:var(--state-attention);background:var(--surface-raised)}
.cost-table-wrap{overflow-x:auto}
.cost-compare-table{min-width:880px}
.aging-toolbar{margin:8px 0 12px;padding:14px 16px;border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-raised)}
.aging-toolbar h3{margin:0 0 5px;color:var(--text);font-size:15px}
.cost-view-switch{display:inline-flex;padding:3px;border:1px solid var(--border-subtle);border-radius:10px;background:var(--surface-panel)}
.cost-view-switch button{border:0;border-radius:7px;background:transparent;color:var(--text-muted);padding:8px 12px;font-size:12px;font-weight:800;cursor:pointer;white-space:nowrap}
.cost-view-switch button.active{background:var(--accent-finance);color:var(--surface-app);box-shadow:0 3px 9px rgb(0 0 0 / .22)}
.aging-coverage-line{display:flex;align-items:center;justify-content:space-between;gap:12px;min-height:18px;margin-top:7px;color:var(--text-muted);font-size:11px}
.aging-total-cost{color:var(--accent-finance);font-size:12px;font-weight:800;white-space:nowrap}
.chart-shell{position:relative}
.chart-empty{position:absolute;inset:18px 10px 34px;display:flex;align-items:center;justify-content:center;padding:16px;border-radius:10px;background:var(--surface-raised);color:var(--text-muted);font-size:12px;text-align:center;z-index:2}
.cost-status{display:inline-flex;padding:3px 8px;border-radius:999px;font-size:11px;font-weight:800;white-space:nowrap}
.cost-status.ok{background:var(--state-positive-soft);color:var(--state-positive)}
.cost-status.warn{background:var(--state-attention-soft);color:var(--state-attention)}
.cost-status.muted{background:var(--surface-hover);color:var(--text-muted)}
.age-breakdown{display:flex;flex-direction:column;gap:8px;margin-top:12px;padding-top:12px;border-top:1px dashed var(--border-subtle)}
.age-breakdown-row{display:grid;grid-template-columns:minmax(92px,1fr) auto 52px;align-items:center;gap:10px;font-size:12px;color:var(--text-muted)}
.age-breakdown-name{display:flex;align-items:center;gap:7px;min-width:0;white-space:nowrap}
.age-breakdown-name i{width:9px;height:9px;border-radius:50%;flex-shrink:0}
.age-breakdown-value{font-weight:700;color:var(--text);text-align:right;white-space:nowrap}
.age-breakdown-ratio{font-weight:700;color:var(--text-muted);text-align:right;white-space:nowrap}
.age-amount{font-weight:700;color:var(--text)}
.stale-table-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;margin-bottom:8px}
.stale-filters{display:flex;align-items:flex-end;justify-content:flex-end;gap:10px;flex-wrap:wrap}
.stale-filters label{display:flex;flex-direction:column;gap:5px;font-size:12px;color:var(--text-muted);font-weight:700}
.stale-sel{min-width:132px;padding:8px 11px;font-size:13px}
.stale-pager{display:flex;align-items:center;justify-content:space-between;gap:14px;padding-top:14px;color:var(--text-muted);font-size:12px}
.stale-page-controls{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}
.stale-page-controls label{display:flex;align-items:center;gap:6px;font-weight:700}
.stale-page-size{min-width:92px;padding:7px 10px;font-size:12px}
.stale-page-index{font-weight:700;color:var(--text);white-space:nowrap}
.source-tip-managed::before,.source-tip-managed::after{display:none}
.source-tip-float{position:fixed;z-index:9999;max-width:min(520px,calc(100vw - 32px));transform:translateY(-100%);padding:10px 12px;border-radius:9px;background:var(--text-strong);color:var(--surface-app);font-size:12px;line-height:1.6;white-space:normal;word-break:break-word;box-shadow:0 12px 28px rgb(0 0 0 / .32);pointer-events:none}
@container page-content (max-width: 900px){
  .cost-compare-head,.aging-toolbar{flex-direction:column}
  .cost-summary-grid{grid-template-columns:repeat(2,minmax(0,1fr))}
  .cost-view-switch{width:100%}
  .cost-view-switch button{flex:1}
  .stale-table-head{flex-direction:column}
  .stale-filters{width:100%;justify-content:flex-start}
  .stale-filters label{width:100%}
  .stale-sel{width:100%}
  .stale-pager{align-items:flex-start;flex-direction:column}
  .stale-page-controls{justify-content:flex-start}
  .cost-warning{align-items:flex-start;flex-direction:column}
  .aging-coverage-line{align-items:flex-start;flex-direction:column;gap:5px}
}
@container page-content (max-width: 560px){
  .cost-summary-grid{grid-template-columns:1fr}
}
</style>
