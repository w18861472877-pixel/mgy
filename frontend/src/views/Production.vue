<script setup>
import { computed, ref, onActivated, onMounted, onBeforeUnmount, onDeactivated, nextTick, watch } from 'vue'
import * as echarts from 'echarts'
import { getProduction, fmtMoney, fmtPct, fmtNum, moneyScale, moneyUnit } from '../api'

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' }, unit: { type: String, default: 'wan' } })
const d = ref(null)
const error = ref('')
const valueEl = ref(null)
const costEl = ref(null)
const efficiencyEl = ref(null)
const trendEl = ref(null)
let valueChart, costChart, efficiencyChart, trendChart

function cssVar(name) {
  if (typeof window === 'undefined') return ''
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

function readThemeTokens() {
  const isLight = document.documentElement.dataset.theme === 'light'
  if (isLight) {
    return {
      lineSubtle: '#cfd6cd',
      lineFaint: '#dde2da',
      textBody: '#3a4641',
      textMuted: '#5e6a64',
      finishedBar: '#3a6f8a',
      semiBar: '#4a8a6f',
      materialBar: '#3a6f8a',
      outsourceBar: '#c47a3c',
      packagingBar: '#7a5b8c',
      attendanceBar: '#9aa9bc',
      finishedArea: 'rgba(58,111,138,.12)',
      semiArea: 'rgba(74,138,111,.10)'
    }
  }
  return {
    lineSubtle: '#2a3331',
    lineFaint: '#232b29',
    textBody: '#d8d4ca',
    textMuted: '#8b938c',
    finishedBar: '#82a7b8',
    semiBar: '#76b39d',
    materialBar: '#82a7b8',
    outsourceBar: '#d6a05b',
    packagingBar: '#b08fbf',
    attendanceBar: '#7a857d',
    finishedArea: 'rgba(130,167,184,.18)',
    semiArea: 'rgba(118,179,157,.16)'
  }
}

const money = value => fmtMoney(value, props.unit)
const unitLabel = () => moneyUnit(props.unit)
const chartValue = value => +(Number(value || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
const finished = computed(() => d.value?.finishedGoods || {})
const semi = computed(() => d.value?.semiFinished || {})
const efficiency = computed(() => d.value?.efficiency || {})
const unmatchedStandardHourSkus = computed(() => efficiency.value.unmatchedSkus || [])
const unmatchedStandardHourSkuCount = computed(() =>
  new Set(unmatchedStandardHourSkus.value.map(row => row.productCode).filter(Boolean)).size
)
const allocation = computed(() => d.value?.laborAllocation || {})
const packagingAllocation = computed(() => d.value?.packagingAllocation || {})
const allocationState = computed(() => {
  const machiningConfigured = Boolean(allocation.value.configured ?? allocation.value.applied)
  const packagingConfigured = Boolean(packagingAllocation.value.configured ?? packagingAllocation.value.applied)
  const complete = (!machiningConfigured || allocation.value.complete) && (!packagingConfigured || packagingAllocation.value.complete)
  if (complete) return { complete: true, label: '分摊完整' }
  const fallback = Number(allocation.value.fallbackMonths || 0) + Number(packagingAllocation.value.fallbackMonths || 0)
  return { complete: false, label: `待核对 · 回退 ${fallback} 个月` }
})
const efficiencyStatus = computed(() => {
  const attendance = Number(efficiency.value.productionHours ?? efficiency.value.attendanceHours ?? 0)
  const rate = efficiency.value.efficiencyRate
  if (attendance <= 0 || rate == null) return { label: '缺少机加作业工时', tone: 'missing' }
  if (Number(efficiency.value.standardMatchRate || 0) < 0.9) return { label: '标准工时匹配不足', tone: 'watch' }
  if (rate >= 1) return { label: '达到或超过标准', tone: 'good' }
  if (rate >= 0.8) return { label: '基本正常', tone: 'watch' }
  return { label: '效率偏低', tone: 'bad' }
})
const ratio = (value, total) => Number(total || 0) === 0 ? 0 : Number(value || 0) / Number(total)
const signedHours = value => `${Number(value || 0) > 0 ? '+' : ''}${fmtNum(value, 1)}`
const hoursGapHint = computed(() => {
  if (Number(efficiency.value.productionHours ?? efficiency.value.attendanceHours ?? 0) <= 0) return '待补充可归属机加工时'
  return Number(efficiency.value.hoursGap || 0) >= 0 ? '标准工时高于机加作业工时' : '机加作业工时高于标准工时'
})

function csvCell(value) {
  const text = String(value ?? '')
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
}

function exportUnmatchedStandardHours() {
  if (!unmatchedStandardHourSkus.value.length) return
  const headers = ['月份', '产品品号', '品名', '规格', '未匹配生产入库数量', '涉及工单数', '最早入库日期', '最晚入库日期', '未匹配原因']
  const lines = unmatchedStandardHourSkus.value.map(row => [
    row.ym,
    row.productCode,
    row.productName,
    row.spec,
    Number(row.unmatchedReceiptQty || 0),
    Number(row.workOrderCount || 0),
    row.minReceiptDate,
    row.maxReceiptDate,
    row.reason
  ])
  const csv = [headers, ...lines].map(line => line.map(csvCell).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const link = document.createElement('a')
  link.href = url
  link.download = `未匹配标准工时SKU_${props.period || '全部'}.csv`
  document.body.appendChild(link)
  link.click()
  link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 0)
}

function render() {
  if (!d.value || !valueEl.value || !costEl.value) return
  const themeTokens = readThemeTokens()
  const axisLine = themeTokens.lineSubtle
  const splitLine = themeTokens.lineFaint
  const labelMuted = themeTokens.textMuted
  const labelBody = themeTokens.textBody
  const legendText = themeTokens.textMuted
  const names = ['成品生产入库', '半成品生产入库']
  valueChart = valueChart || echarts.init(valueEl.value)
  valueChart.setOption({
    tooltip: { trigger: 'axis', valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
    grid: { left: 32, right: 24, top: 28, bottom: 30, containLabel: true },
    xAxis: { type: 'category', data: names, axisTick: { show: false }, axisLine: { lineStyle: { color: axisLine } }, axisLabel: { color: labelBody, fontWeight: 600 } },
    yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: splitLine } }, axisLabel: { color: labelMuted } },
    series: [{
      name: '生产入库产值', type: 'bar', barWidth: 54,
      data: [
        { value: chartValue(finished.value.outputValue), itemStyle: { color: themeTokens.finishedBar, borderRadius: [9, 9, 0, 0] } },
        { value: chartValue(semi.value.outputValue), itemStyle: { color: themeTokens.semiBar, borderRadius: [9, 9, 0, 0] } }
      ],
      label: { show: true, position: 'top', color: labelBody, fontWeight: 700, formatter: p => `${fmtNum(p.value, props.unit === 'yuan' ? 0 : 1)}${unitLabel()}` }
    }]
  }, true)

  costChart = costChart || echarts.init(costEl.value)
  const series = [
    ['标准直接材料', themeTokens.materialBar, [finished.value.directMaterial, semi.value.directMaterial]],
    ['标准委外加工', themeTokens.outsourceBar, [finished.value.outsourcing, 0]],
    ['标准人工（机加＋包装）', themeTokens.packagingBar, [finished.value.standardLabor, 0]],
    ['标准机加人工（半成品）', themeTokens.semiBar, [0, semi.value.machiningLabor]]
  ]
  costChart.setOption({
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
    legend: { bottom: 0, itemWidth: 10, itemHeight: 10, textStyle: { color: legendText } },
    grid: { left: 34, right: 24, top: 20, bottom: 50, containLabel: true },
    xAxis: { type: 'category', data: names, axisTick: { show: false }, axisLine: { lineStyle: { color: axisLine } }, axisLabel: { color: labelBody, fontWeight: 600 } },
    yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: splitLine } }, axisLabel: { color: labelMuted } },
    series: series.map(([name, color, values]) => ({
      name, type: 'bar', stack: 'cost', barWidth: 54,
      data: values.map(chartValue), itemStyle: { color }, emphasis: { focus: 'series' }
    }))
  }, true)

  if (efficiencyEl.value) {
    efficiencyChart = efficiencyChart || echarts.init(efficiencyEl.value)
    const efficiencyRows = d.value.efficiency?.trend?.length
      ? d.value.efficiency.trend
      : [{
          ym: '所选期间',
          standardHours: d.value.efficiency?.standardHours || 0,
          attendanceHours: d.value.efficiency?.attendanceHours || 0,
          productionHours: d.value.efficiency?.productionHours ?? d.value.efficiency?.attendanceHours ?? 0,
          allocationApplied: d.value.laborAllocation?.applied || false,
          efficiencyRate: d.value.efficiency?.efficiencyRate ?? null
        }]
    efficiencyChart.setOption({
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        formatter: params => {
          const row = efficiencyRows[params[0]?.dataIndex || 0]
          const rate = row?.efficiencyRate == null ? '--' : fmtPct(row.efficiencyRate)
          return `${row?.ym || '所选期间'}<br/>标准应耗工时：${fmtNum(row?.standardHours, 1)} h<br/>机加作业工时：${fmtNum(row?.productionHours ?? row?.attendanceHours, 1)} h<br/>实际出勤总工时：${fmtNum(row?.attendanceHours, 1)} h<br/>生产效率：${rate}`
        }
      },
      legend: { bottom: 0, itemWidth: 10, itemHeight: 10, textStyle: { color: legendText } },
      grid: { left: 28, right: 16, top: 16, bottom: 46, containLabel: true },
      xAxis: {
        type: 'category', data: efficiencyRows.map(row => row.ym), axisTick: { show: false },
        axisLine: { lineStyle: { color: axisLine } }, axisLabel: { color: labelBody }
      },
      yAxis: { type: 'value', name: '小时', splitLine: { lineStyle: { color: splitLine } }, axisLabel: { color: labelMuted } },
      series: [
        {
          name: '标准应耗工时', type: 'bar', barMaxWidth: 34,
          data: efficiencyRows.map(row => Number(row.standardHours || 0)),
          itemStyle: { color: themeTokens.semiBar, borderRadius: [7, 7, 0, 0] },
          label: { show: efficiencyRows.length <= 4, position: 'top', color: labelBody, formatter: p => fmtNum(p.value, 1) }
        },
        {
          name: allocation.value.applied ? '机加作业工时' : '实际出勤总工时', type: 'bar', barMaxWidth: 34,
          data: efficiencyRows.map(row => Number(row.productionHours ?? row.attendanceHours ?? 0)),
          itemStyle: { color: themeTokens.finishedBar, borderRadius: [7, 7, 0, 0] },
          label: { show: efficiencyRows.length <= 4, position: 'top', color: labelBody, formatter: p => fmtNum(p.value, 1) }
        },
        ...(allocation.value.applied ? [{
          name: '实际出勤总工时', type: 'bar', barMaxWidth: 34,
          data: efficiencyRows.map(row => Number(row.attendanceHours || 0)),
          itemStyle: { color: themeTokens.attendanceBar, borderRadius: [7, 7, 0, 0] },
          label: { show: efficiencyRows.length <= 4, position: 'top', color: labelMuted, formatter: p => fmtNum(p.value, 1) }
        }] : [])
      ]
    }, true)
  }

  if (trendEl.value && d.value.trend?.length > 1) {
    trendChart = trendChart || echarts.init(trendEl.value)
    trendChart.setOption({
      tooltip: { trigger: 'axis', valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
      legend: { bottom: 0, textStyle: { color: legendText } },
      grid: { left: 34, right: 24, top: 22, bottom: 48, containLabel: true },
      xAxis: { type: 'category', boundaryGap: false, data: d.value.trend.map(x => x.ym), axisLine: { lineStyle: { color: axisLine } } },
      yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: splitLine } } },
      series: [
        { name: '成品入库产值', type: 'line', smooth: true, symbolSize: 7, data: d.value.trend.map(x => chartValue(x.finishedOutputValue)), lineStyle: { width: 3, color: themeTokens.finishedBar }, itemStyle: { color: themeTokens.finishedBar }, areaStyle: { color: themeTokens.finishedArea } },
        { name: '半成品入库产值', type: 'line', smooth: true, symbolSize: 7, data: d.value.trend.map(x => chartValue(x.semiOutputValue)), lineStyle: { width: 3, color: themeTokens.semiBar }, itemStyle: { color: themeTokens.semiBar }, areaStyle: { color: themeTokens.semiArea } }
      ]
    }, true)
  }
}

function onResize() {
  valueChart?.resize()
  costChart?.resize()
  efficiencyChart?.resize()
  trendChart?.resize()
}

async function load() {
  error.value = ''
  try {
    d.value = await getProduction(props.period)
    await nextTick()
    render()
  } catch (e) {
    error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  }
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  window.addEventListener('theme-change', onThemeChange)
  load()
})
onActivated(() => {
  window.addEventListener('resize', onResize)
  window.addEventListener('theme-change', onThemeChange)
  nextTick(onResize)
})
onDeactivated(() => {
  window.removeEventListener('resize', onResize)
  window.removeEventListener('theme-change', onThemeChange)
})
onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  window.removeEventListener('theme-change', onThemeChange)
  valueChart?.dispose()
  costChart?.dispose()
  efficiencyChart?.dispose()
  trendChart?.dispose()
})
watch(() => props.period, load)
watch(() => props.unit, () => nextTick(render))

function onThemeChange() {
  nextTick(render)
}
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <section class="production-title">
      <h2>生产成本分析</h2>
      <p>生产入库产值、成本构成与机加效率分析</p>
    </section>

    <div class="production-grid">
      <section class="production-block finished-block">
        <div class="block-head">
          <div><span class="eyebrow">FINISHED GOODS</span><h2>成品生产入库</h2></div>
          <div class="quantity">入库数量 <strong>{{ fmtNum(finished.receiptQty) }}</strong></div>
        </div>
        <div class="output-value"><span>生产入库产值（未税销售口径）</span><strong>{{ money(finished.outputValue) }}<small>{{ unitLabel() }}</small></strong></div>
        <div class="cost-metrics three">
          <div><span><i class="dot material"></i>标准直接材料</span><b>{{ money(finished.directMaterial) }}<small>{{ unitLabel() }}</small></b><em>标准材料 × 入库数量</em></div>
          <div><span><i class="dot outsourcing"></i>标准委外加工</span><b>{{ money(finished.outsourcing) }}<small>{{ unitLabel() }}</small></b><em>标准委外 × 入库数量</em></div>
          <div><span><i class="dot packaging"></i>标准人工（机加＋包装）</span><b>{{ money(finished.standardLabor) }}<small>{{ unitLabel() }}</small></b><em>两项标准人工 × 入库数量</em></div>
        </div>
        <div class="match-note" :class="{ warn: finished.priceUnmatchedQty > 0 || finished.costUnmatchedQty > 0 }" :title="`${finished.priceScope || ''}\n${finished.costScope || ''}`">价格匹配率 {{ fmtPct(finished.priceMatchRate) }}<template v-if="finished.priceUnmatchedQty > 0"> · 价格未匹配 {{ fmtNum(finished.priceUnmatchedQty) }}</template>；标准成本匹配率 {{ fmtPct(finished.costMatchRate) }}<template v-if="finished.costUnmatchedQty > 0"> · 成本未匹配 {{ fmtNum(finished.costUnmatchedQty) }}</template></div>
      </section>

      <section class="production-block semi-block">
        <div class="block-head">
          <div><span class="eyebrow">SEMI-FINISHED GOODS</span><h2>半成品生产入库</h2></div>
          <div class="quantity">入库数量 <strong>{{ fmtNum(semi.receiptQty) }}</strong></div>
        </div>
        <div class="output-value"><span>生产入库产值（半成品标准成本 × 1.2）</span><strong>{{ money(semi.outputValue) }}<small>{{ unitLabel() }}</small></strong></div>
        <div class="cost-metrics two">
          <div><span><i class="dot material"></i>标准直接材料</span><b>{{ money(semi.directMaterial) }}<small>{{ unitLabel() }}</small></b><em>标准材料成本 × 入库数量</em></div>
          <div><span><i class="dot machining"></i>标准机加人工</span><b>{{ money(semi.machiningLabor) }}<small>{{ unitLabel() }}</small></b><em>标准人工成本 × 入库数量</em></div>
        </div>
        <div class="match-note" :class="{ warn: semi.costUnmatchedQty > 0 }" :title="semi.costScope">标准成本匹配率 {{ fmtPct(semi.costMatchRate) }}<template v-if="semi.costUnmatchedQty > 0"> · 未匹配入库数量 {{ fmtNum(semi.costUnmatchedQty) }}</template></div>
      </section>
    </div>

    <section class="card efficiency-card">
      <div class="efficiency-copy">
        <span class="eyebrow">MACHINING EFFICIENCY</span>
        <h3>{{ allocation.applied ? '分摊后机加生产效率' : '机加生产效率' }}</h3>
        <div class="efficiency-rate" :class="efficiencyStatus.tone">
          <strong>{{ efficiency.efficiencyRate == null ? '--' : fmtPct(efficiency.efficiencyRate) }}</strong>
          <span>标准工时达成率</span>
        </div>
        <div class="efficiency-status" :class="efficiencyStatus.tone">{{ efficiencyStatus.label }}</div>
        <p>{{ allocation.applied ? '生产效率＝标准应耗工时÷机加正常生产及返工作业工时' : '生产效率＝标准应耗工时÷实际出勤总工时' }}</p>
      </div>

      <div class="efficiency-facts">
        <div>
          <span>标准应耗工时</span>
          <b>{{ fmtNum(efficiency.standardHours, 1) }}<small>小时</small></b>
          <em>半成品入库量 × 各工序单位标准工时</em>
        </div>
        <div>
          <span>{{ allocation.applied ? '分摊后机加作业工时' : '实际出勤总工时' }}</span>
          <b>{{ fmtNum(efficiency.productionHours ?? efficiency.attendanceHours, 1) }}<small>小时</small></b>
          <em>{{ allocation.applied ? '机加正常生产 + 机加返工' : '机加组 · 生产-直接人工 · 总工时' }}</em>
        </div>
        <div>
          <span>工时差（标准－{{ allocation.applied ? '机加作业' : '出勤' }}）</span>
          <b :class="{ positive: Number(efficiency.hoursGap || 0) >= 0, negative: Number(efficiency.hoursGap || 0) < 0 }">{{ signedHours(efficiency.hoursGap) }}<small>小时</small></b>
          <em>{{ hoursGapHint }}</em>
        </div>
        <div class="standard-match-fact">
          <div class="standard-match-head">
            <span>标准工时匹配率</span>
            <button class="btn o sm" :disabled="!unmatchedStandardHourSkus.length" @click="exportUnmatchedStandardHours">导出未匹配 SKU</button>
          </div>
          <b>{{ fmtPct(efficiency.standardMatchRate) }}</b>
          <em>未匹配入库数量 {{ fmtNum(efficiency.unmatchedReceiptQty) }} · {{ fmtNum(unmatchedStandardHourSkuCount) }} 个品号</em>
        </div>
      </div>

      <div class="efficiency-visual">
        <div class="efficiency-chart-head">
          <b>标准与实际工时对比</b>
          <span v-if="d.payrollMonthYearAmbiguous">薪资月份缺少年份，跨年选择不计算效率</span>
        </div>
        <div class="chart efficiency-chart" ref="efficiencyEl"></div>
      </div>
    </section>

    <section v-if="(allocation.configured ?? allocation.applied) || (packagingAllocation.configured ?? packagingAllocation.applied) || allocation.headcountByMonth?.length" class="card allocation-card">
      <div class="allocation-head">
        <div>
          <span class="eyebrow">LABOR ALLOCATION</span>
          <h3>人工工时去向与勾稽</h3>
        </div>
        <span v-if="allocation.configured || allocation.applied || packagingAllocation.configured || packagingAllocation.applied" class="allocation-state" :class="allocationState.complete ? 'ok' : 'warn'">
          {{ allocationState.label }}
        </span>
      </div>
      <div v-if="allocation.applied" class="allocation-metrics">
        <div><span>实际出勤总工时</span><b>{{ fmtNum(efficiency.attendanceHours, 1) }}<small>小时</small></b></div>
        <div><span>已分摊工时</span><b>{{ fmtNum(allocation.allocatedHours, 1) }}<small>小时</small></b><em>覆盖率 {{ allocation.coverageRate == null ? '--' : fmtPct(allocation.coverageRate) }}</em></div>
        <div><span>包装支援</span><b>{{ fmtNum(allocation.packagingSupportHours, 1) }}<small>小时</small></b><em>实际人工参考 {{ money(allocation.packagingSupportCost) }}{{ unitLabel() }}</em></div>
        <div><span>打样/试制</span><b>{{ fmtNum(allocation.sampleHours, 1) }}<small>小时</small></b><em>人工 {{ money(allocation.sampleCost) }}{{ unitLabel() }}</em></div>
        <div><span>其他/间接</span><b>{{ fmtNum(allocation.otherHours, 1) }}<small>小时</small></b><em>人工 {{ money(allocation.otherCost) }}{{ unitLabel() }}</em></div>
        <div><span>勾稽差异</span><b :class="Math.abs(Number(allocation.gapHours || 0)) > 1 ? 'negative' : 'positive'">{{ signedHours(allocation.gapHours) }}<small>小时</small></b><em>已分摊－已覆盖月份出勤</em></div>
      </div>
      <div v-if="allocation.breakdown?.length || allocation.headcountByMonth?.length" class="allocation-breakdown">
        <span v-for="item in allocation.breakdown" :key="`${item.employmentType}-${item.activityCode}`">
          <b>{{ item.activityName }} · {{ item.employmentType }}</b>{{ fmtNum(item.hours, 1) }}h · {{ money(item.laborCost) }}{{ unitLabel() }}
        </span>
        <span v-for="item in allocation.headcountByMonth" :key="`headcount-${item.ym}`" class="allocation-headcount" title="薪资表中机加组、生产-直接人工的岗位人数合计，包含各用工性质">
          <b>机加组直接人工 · {{ item.ym }}</b>{{ fmtNum(item.headcount) }} 人
        </span>
      </div>
      <div v-if="packagingAllocation.applied" class="packaging-allocation-summary">
        <div><span>包装组本组正常生产</span><b>{{ fmtNum(packagingAllocation.normalProductionHours, 1) }}<small>小时</small></b></div>
        <div><span>对应包装薪资基础额</span><b>{{ money(packagingAllocation.normalProductionCost) }}<small>{{ unitLabel() }}</small></b></div>
        <div><span>包装工时覆盖率</span><b>{{ packagingAllocation.coverageRate == null ? '--' : fmtPct(packagingAllocation.coverageRate) }}</b></div>
        <div><span>包装勾稽差异</span><b :class="Math.abs(Number(packagingAllocation.gapHours || 0)) > 1 ? 'negative' : 'positive'">{{ signedHours(packagingAllocation.gapHours) }}<small>小时</small></b></div>
        <em>实际包装人工合计 {{ money(packagingAllocation.actualPackagingLabor) }}{{ unitLabel() }}，仅用于人工分摊与效率参考，不进入成品标准成本卡片。</em>
      </div>
      <div v-if="packagingAllocation.breakdown?.length || packagingAllocation.headcountByMonth?.length" class="allocation-breakdown packaging-breakdown">
        <span v-for="item in packagingAllocation.breakdown" :key="`${item.employmentType}-${item.activityCode}`">
          <b>{{ item.activityName }} · {{ item.employmentType }}</b>{{ fmtNum(item.hours, 1) }}h · {{ money(item.laborCost) }}{{ unitLabel() }}
        </span>
        <span v-for="item in packagingAllocation.headcountByMonth" :key="`headcount-${item.ym}`" class="allocation-headcount" title="薪资表中包装组、生产-直接人工的岗位人数合计，包含各用工性质">
          <b>包装组直接人工 · {{ item.ym }}</b>{{ fmtNum(item.headcount) }} 人
        </span>
      </div>
    </section>

    <div class="row c2 visual-row">
      <div class="card"><h3>生产入库产值对比</h3><div class="hint">成品与半成品 · 单位{{ unitLabel() }}</div><div class="chart production-chart" ref="valueEl"></div></div>
      <div class="card"><h3>标准成本项构成</h3><div class="hint">成品三项与半成品两项均采用入库日期有效的标准成本</div><div class="chart production-chart" ref="costEl"></div></div>
    </div>

    <div v-if="d.trend?.length > 1" class="card trend-card">
      <h3>生产入库产值趋势</h3><div class="hint">按月对比成品与半成品生产入库产值</div><div class="chart production-trend" ref="trendEl"></div>
    </div>
    <div class="calculation-note">口径：{{ d.calculation }}</div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>

<style scoped>
.production-title{margin-bottom:16px}
.production-title h2{font-size:28px;line-height:1.1;margin-bottom:6px;color:var(--text)}
.production-title p{font-size:13px;color:var(--mut)}
.production-grid{display:grid;grid-template-columns:1.12fr .88fr;gap:16px;margin-bottom:16px}
.production-block{position:relative;overflow:hidden;border:1px solid var(--border-subtle);border-radius:22px;padding:22px;background:linear-gradient(145deg,var(--surface-panel) 0%,var(--surface-raised) 100%);box-shadow:var(--shadow-panel)}
.production-block::after{content:"";position:absolute;width:180px;height:180px;border-radius:50%;right:-70px;top:-90px;background:var(--accent-finance-soft);opacity:.55}
.finished-block::after{background:var(--state-info-soft);opacity:.7}
.semi-block::after{background:var(--state-positive-soft);opacity:.6}
.block-head{position:relative;z-index:1;display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.eyebrow{font-size:10px;font-weight:800;letter-spacing:.12em;color:var(--text-faint)}
.block-head h2{font-size:21px;color:var(--text);margin:4px 0 0}
.quantity{border:1px solid var(--border-subtle);background:var(--surface-raised);border-radius:999px;padding:8px 12px;font-size:12px;color:var(--text-muted);white-space:nowrap}
.quantity strong{color:var(--text);margin-left:5px;font-size:14px}
.output-value{position:relative;z-index:1;margin:24px 0 20px;display:flex;align-items:flex-end;justify-content:space-between;gap:12px;padding-bottom:17px;border-bottom:1px solid var(--border-subtle)}
.output-value>span{font-size:13px;color:var(--text-muted);font-weight:700}
.output-value>strong{font-size:34px;line-height:1;color:var(--text);letter-spacing:-.035em}
.semi-block .output-value>strong{color:var(--state-positive)}
.output-value small,.cost-metrics small{font-size:12px;color:var(--text-muted);margin-left:4px;font-weight:600}
.cost-metrics{position:relative;z-index:1;display:grid;gap:10px}
.cost-metrics.three{grid-template-columns:repeat(3,1fr)}
.cost-metrics.two{grid-template-columns:repeat(2,1fr)}
.cost-metrics>div{min-width:0;background:var(--surface-raised);border:1px solid var(--border-subtle);border-radius:14px;padding:13px}
.cost-metrics span{display:flex;align-items:center;font-size:12px;color:var(--text-muted);font-weight:700}
.cost-metrics b{display:block;margin:9px 0 5px;font-size:19px;color:var(--text);white-space:nowrap}
.cost-metrics em{display:block;font-style:normal;font-size:11px;color:var(--text-faint)}
.match-note{position:relative;z-index:1;margin-top:10px;text-align:right;font-size:11px;color:var(--text-muted)}.match-note.warn{color:var(--state-attention)}
.dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:7px}.material{background:var(--state-info)}.outsourcing{background:var(--state-attention)}.packaging{background:var(--state-info)}.machining{background:var(--state-positive)}
.efficiency-card{display:grid;grid-template-columns:230px minmax(360px,.9fr) minmax(420px,1.15fr);gap:22px;align-items:stretch;margin-bottom:16px;padding:20px 22px;border:1px solid var(--border-subtle);background:var(--surface-panel);box-shadow:var(--shadow-panel)}
.efficiency-copy{padding:4px 18px 4px 2px;border-right:1px solid var(--border-subtle)}
.efficiency-copy h3{margin:5px 0 14px;font-size:20px;color:var(--text)}
.efficiency-rate{display:flex;align-items:flex-end;gap:8px}.efficiency-rate strong{font-size:38px;line-height:1;color:var(--state-positive);letter-spacing:-.04em}.efficiency-rate span{padding-bottom:4px;font-size:11px;color:var(--text-muted)}
.efficiency-rate.missing strong{color:var(--text-faint)}.efficiency-rate.watch strong{color:var(--state-attention)}.efficiency-rate.bad strong{color:var(--state-negative)}
.efficiency-status{display:inline-flex;margin-top:12px;padding:5px 9px;border-radius:999px;background:var(--state-positive-soft);color:var(--state-positive);font-size:11px;font-weight:800}.efficiency-status.missing{background:var(--surface-raised);color:var(--text-muted)}.efficiency-status.watch{background:var(--state-attention-soft);color:var(--state-attention)}.efficiency-status.bad{background:var(--state-negative-soft);color:var(--state-negative)}
.efficiency-copy p{margin:12px 0 0;color:var(--text-muted);font-size:11px;line-height:1.55}
.efficiency-facts{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px;align-content:center}
.efficiency-facts>div{border:1px solid var(--border-subtle);border-radius:14px;background:var(--surface-raised);padding:13px 14px}.efficiency-facts span{font-size:12px;color:var(--text-muted);font-weight:700}.efficiency-facts b{display:block;margin:7px 0 5px;color:var(--text);font-size:22px;white-space:nowrap}.efficiency-facts b.positive{color:var(--state-positive)}.efficiency-facts b.negative{color:var(--state-negative)}.efficiency-facts small{margin-left:4px;color:var(--text-muted);font-size:11px}.efficiency-facts em{display:block;color:var(--text-faint);font-size:10px;font-style:normal;line-height:1.35}
.standard-match-head{display:flex;align-items:center;justify-content:space-between;gap:8px}.standard-match-head .btn{flex:0 0 auto;padding:5px 8px;font-size:10px}
.efficiency-visual{min-width:0}.efficiency-chart-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:2px 4px 0}.efficiency-chart-head b{color:var(--text-muted);font-size:12px}.efficiency-chart-head span{color:var(--state-negative);font-size:10px}.efficiency-chart{height:225px}
.allocation-card{margin-bottom:16px;padding:20px 22px;border:1px solid var(--border-subtle);background:var(--surface-panel);box-shadow:var(--shadow-panel)}.allocation-head{display:flex;align-items:center;justify-content:space-between;gap:16px;margin-bottom:14px}.allocation-head h3{margin:4px 0 0;color:var(--text);font-size:19px}.allocation-state{padding:6px 11px;border-radius:999px;font-size:11px;font-weight:800}.allocation-state.ok{background:var(--state-positive-soft);color:var(--state-positive)}.allocation-state.warn{background:var(--state-attention-soft);color:var(--state-attention)}.allocation-metrics{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:10px}.allocation-metrics>div{border:1px solid var(--border-subtle);border-radius:13px;padding:12px 13px;background:var(--surface-raised)}.allocation-metrics span{font-size:11px;color:var(--text-muted);font-weight:700}.allocation-metrics b{display:block;margin-top:7px;color:var(--text);font-size:19px}.allocation-metrics b.positive{color:var(--state-positive)}.allocation-metrics b.negative{color:var(--state-negative)}.allocation-metrics small{margin-left:3px;color:var(--text-muted);font-size:10px}.allocation-metrics em{display:block;margin-top:4px;color:var(--text-faint);font-size:10px;font-style:normal}.allocation-breakdown{display:flex;flex-wrap:wrap;gap:7px;margin-top:12px}.allocation-breakdown span{padding:6px 9px;border-radius:9px;background:var(--surface-raised);color:var(--text-muted);font-size:10px;border:1px solid var(--border-subtle)}.allocation-breakdown b{margin-right:5px;color:var(--text-body)}
.packaging-allocation-summary{position:relative;display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px;margin-top:14px;padding:14px;border:1px solid var(--border-subtle);border-radius:14px;background:var(--surface-raised)}.packaging-allocation-summary>div{padding:4px 8px}.packaging-allocation-summary span{font-size:11px;color:var(--text-muted);font-weight:700}.packaging-allocation-summary b{display:block;margin-top:7px;color:var(--text);font-size:18px}.packaging-allocation-summary b.positive{color:var(--state-positive)}.packaging-allocation-summary b.negative{color:var(--state-negative)}.packaging-allocation-summary small{margin-left:3px;color:var(--text-muted);font-size:10px}.packaging-allocation-summary>em{grid-column:1/-1;font-style:normal;color:var(--text-faint);font-size:10px}.packaging-breakdown span{background:var(--surface-raised)}
.visual-row{align-items:stretch}.production-chart{height:310px}.trend-card{margin-top:16px}.production-trend{height:300px}
.calculation-note{margin-top:12px;padding:10px 14px;border-radius:12px;background:var(--surface-raised);color:var(--text-muted);font-size:11px;line-height:1.6;border:1px solid var(--border-subtle)}
@container page-content (max-width:1350px){.efficiency-card{grid-template-columns:210px 1fr}.efficiency-visual{grid-column:1/-1}.efficiency-chart{height:240px}}
@container page-content (max-width:1350px){.allocation-metrics{grid-template-columns:repeat(3,minmax(0,1fr))}}
@container page-content (max-width:1100px){.production-grid{grid-template-columns:1fr}.cost-metrics.three{grid-template-columns:repeat(3,1fr)}}
@container page-content (max-width:720px){.block-head,.output-value,.allocation-head{align-items:flex-start;flex-direction:column}.cost-metrics.three,.cost-metrics.two,.allocation-metrics,.packaging-allocation-summary{grid-template-columns:1fr}.output-value>strong{font-size:29px}.efficiency-card{grid-template-columns:1fr}.efficiency-copy{border-right:0;border-bottom:1px solid var(--border-subtle);padding:2px 0 16px}.efficiency-facts{grid-template-columns:1fr}.efficiency-visual{grid-column:auto}}
</style>
