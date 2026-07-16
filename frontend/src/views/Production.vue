<script setup>
import { computed, ref, onMounted, onBeforeUnmount, nextTick, watch } from 'vue'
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

const money = value => fmtMoney(value, props.unit)
const unitLabel = () => moneyUnit(props.unit)
const chartValue = value => +(Number(value || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
const finished = computed(() => d.value?.finishedGoods || {})
const semi = computed(() => d.value?.semiFinished || {})
const efficiency = computed(() => d.value?.efficiency || {})
const efficiencyStatus = computed(() => {
  const attendance = Number(efficiency.value.attendanceHours || 0)
  const rate = efficiency.value.efficiencyRate
  if (attendance <= 0 || rate == null) return { label: '缺少出勤工时', tone: 'missing' }
  if (Number(efficiency.value.standardMatchRate || 0) < 0.9) return { label: '标准工时匹配不足', tone: 'watch' }
  if (rate >= 1) return { label: '达到或超过标准', tone: 'good' }
  if (rate >= 0.8) return { label: '基本正常', tone: 'watch' }
  return { label: '效率偏低', tone: 'bad' }
})
const ratio = (value, total) => Number(total || 0) === 0 ? 0 : Number(value || 0) / Number(total)
const signedHours = value => `${Number(value || 0) > 0 ? '+' : ''}${fmtNum(value, 1)}`
const hoursGapHint = computed(() => {
  if (Number(efficiency.value.attendanceHours || 0) <= 0) return '待补充薪资出勤工时'
  return Number(efficiency.value.hoursGap || 0) >= 0 ? '标准工时高于实际出勤' : '实际出勤高于标准工时'
})

function render() {
  if (!d.value || !valueEl.value || !costEl.value) return
  const names = ['成品生产入库', '半成品生产入库']
  valueChart = valueChart || echarts.init(valueEl.value)
  valueChart.setOption({
    tooltip: { trigger: 'axis', valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
    grid: { left: 32, right: 24, top: 28, bottom: 30, containLabel: true },
    xAxis: { type: 'category', data: names, axisTick: { show: false }, axisLine: { lineStyle: { color: '#dce7f6' } }, axisLabel: { color: '#53657e', fontWeight: 600 } },
    yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: '#edf3fb' } }, axisLabel: { color: '#8291a8' } },
    series: [{
      name: '生产入库产值', type: 'bar', barWidth: 54,
      data: [
        { value: chartValue(finished.value.outputValue), itemStyle: { color: '#2f6fed', borderRadius: [9, 9, 0, 0] } },
        { value: chartValue(semi.value.outputValue), itemStyle: { color: '#24a995', borderRadius: [9, 9, 0, 0] } }
      ],
      label: { show: true, position: 'top', color: '#23344f', fontWeight: 700, formatter: p => `${fmtNum(p.value, props.unit === 'yuan' ? 0 : 1)}${unitLabel()}` }
    }]
  }, true)

  costChart = costChart || echarts.init(costEl.value)
  const series = [
    ['直接材料', '#2f6fed', [finished.value.directMaterial, semi.value.directMaterial]],
    ['委外加工', '#ffad4d', [finished.value.outsourcing, 0]],
    ['包装人工', '#866ef2', [finished.value.packagingLabor, 0]],
    ['机加人工', '#24a995', [0, semi.value.machiningLabor]]
  ]
  costChart.setOption({
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' }, valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
    legend: { bottom: 0, itemWidth: 10, itemHeight: 10, textStyle: { color: '#60728c' } },
    grid: { left: 34, right: 24, top: 20, bottom: 50, containLabel: true },
    xAxis: { type: 'category', data: names, axisTick: { show: false }, axisLine: { lineStyle: { color: '#dce7f6' } }, axisLabel: { color: '#53657e', fontWeight: 600 } },
    yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: '#edf3fb' } }, axisLabel: { color: '#8291a8' } },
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
          efficiencyRate: d.value.efficiency?.efficiencyRate ?? null
        }]
    efficiencyChart.setOption({
      tooltip: {
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        formatter: params => {
          const row = efficiencyRows[params[0]?.dataIndex || 0]
          const rate = row?.efficiencyRate == null ? '--' : fmtPct(row.efficiencyRate)
          return `${row?.ym || '所选期间'}<br/>标准应耗工时：${fmtNum(row?.standardHours, 1)} h<br/>实际出勤总工时：${fmtNum(row?.attendanceHours, 1)} h<br/>生产效率：${rate}`
        }
      },
      legend: { bottom: 0, itemWidth: 10, itemHeight: 10, textStyle: { color: '#60728c' } },
      grid: { left: 28, right: 16, top: 16, bottom: 46, containLabel: true },
      xAxis: {
        type: 'category', data: efficiencyRows.map(row => row.ym), axisTick: { show: false },
        axisLine: { lineStyle: { color: '#dce7f6' } }, axisLabel: { color: '#60728c' }
      },
      yAxis: { type: 'value', name: '小时', splitLine: { lineStyle: { color: '#edf3fb' } }, axisLabel: { color: '#8291a8' } },
      series: [
        {
          name: '标准应耗工时', type: 'bar', barMaxWidth: 34,
          data: efficiencyRows.map(row => Number(row.standardHours || 0)),
          itemStyle: { color: '#24a995', borderRadius: [7, 7, 0, 0] },
          label: { show: efficiencyRows.length <= 4, position: 'top', color: '#37516f', formatter: p => fmtNum(p.value, 1) }
        },
        {
          name: '实际出勤总工时', type: 'bar', barMaxWidth: 34,
          data: efficiencyRows.map(row => Number(row.attendanceHours || 0)),
          itemStyle: { color: '#2f6fed', borderRadius: [7, 7, 0, 0] },
          label: { show: efficiencyRows.length <= 4, position: 'top', color: '#37516f', formatter: p => fmtNum(p.value, 1) }
        }
      ]
    }, true)
  }

  if (trendEl.value && d.value.trend?.length > 1) {
    trendChart = trendChart || echarts.init(trendEl.value)
    trendChart.setOption({
      tooltip: { trigger: 'axis', valueFormatter: value => `${fmtNum(value, props.unit === 'yuan' ? 0 : 2)}${unitLabel()}` },
      legend: { bottom: 0, textStyle: { color: '#60728c' } },
      grid: { left: 34, right: 24, top: 22, bottom: 48, containLabel: true },
      xAxis: { type: 'category', boundaryGap: false, data: d.value.trend.map(x => x.ym), axisLine: { lineStyle: { color: '#dce7f6' } } },
      yAxis: { type: 'value', name: unitLabel(), splitLine: { lineStyle: { color: '#edf3fb' } } },
      series: [
        { name: '成品入库产值', type: 'line', smooth: true, symbolSize: 7, data: d.value.trend.map(x => chartValue(x.finishedOutputValue)), lineStyle: { width: 3, color: '#2f6fed' }, itemStyle: { color: '#2f6fed' }, areaStyle: { color: 'rgba(47,111,237,.08)' } },
        { name: '半成品入库产值', type: 'line', smooth: true, symbolSize: 7, data: d.value.trend.map(x => chartValue(x.semiOutputValue)), lineStyle: { width: 3, color: '#24a995' }, itemStyle: { color: '#24a995' }, areaStyle: { color: 'rgba(36,169,149,.06)' } }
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

onMounted(() => { window.addEventListener('resize', onResize); load() })
onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  valueChart?.dispose()
  costChart?.dispose()
  efficiencyChart?.dispose()
  trendChart?.dispose()
})
watch(() => props.period, load)
watch(() => props.unit, () => nextTick(render))
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <div class="production-grid">
      <section class="production-block finished-block">
        <div class="block-head">
          <div><span class="eyebrow">FINISHED GOODS</span><h2>成品生产入库</h2></div>
          <div class="quantity">入库数量 <strong>{{ fmtNum(finished.receiptQty) }}</strong></div>
        </div>
        <div class="output-value"><span>生产入库产值（未税销售口径）</span><strong>{{ money(finished.outputValue) }}<small>{{ unitLabel() }}</small></strong></div>
        <div class="cost-metrics three">
          <div><span><i class="dot material"></i>直接材料</span><b>{{ money(finished.directMaterial) }}<small>{{ unitLabel() }}</small></b><em>占产值 {{ fmtPct(ratio(finished.directMaterial, finished.outputValue)) }}</em></div>
          <div><span><i class="dot outsourcing"></i>委外加工</span><b>{{ money(finished.outsourcing) }}<small>{{ unitLabel() }}</small></b><em>占产值 {{ fmtPct(ratio(finished.outsourcing, finished.outputValue)) }}</em></div>
          <div><span><i class="dot packaging"></i>包装人工</span><b>{{ money(finished.packagingLabor) }}<small>{{ unitLabel() }}</small></b><em>占产值 {{ fmtPct(ratio(finished.packagingLabor, finished.outputValue)) }}</em></div>
        </div>
        <div class="match-note">未税单价匹配率 {{ fmtPct(finished.priceMatchRate) }}<template v-if="finished.priceUnmatchedQty > 0"> · 未匹配入库数量 {{ fmtNum(finished.priceUnmatchedQty) }}</template></div>
      </section>

      <section class="production-block semi-block">
        <div class="block-head">
          <div><span class="eyebrow">SEMI-FINISHED GOODS</span><h2>半成品生产入库</h2></div>
          <div class="quantity">入库数量 <strong>{{ fmtNum(semi.receiptQty) }}</strong></div>
        </div>
        <div class="output-value"><span>生产入库产值</span><strong>{{ money(semi.outputValue) }}<small>{{ unitLabel() }}</small></strong></div>
        <div class="cost-metrics two">
          <div><span><i class="dot material"></i>直接材料</span><b>{{ money(semi.directMaterial) }}<small>{{ unitLabel() }}</small></b><em>占产值 {{ fmtPct(ratio(semi.directMaterial, semi.outputValue)) }}</em></div>
          <div><span><i class="dot machining"></i>机加人工</span><b>{{ money(semi.machiningLabor) }}<small>{{ unitLabel() }}</small></b><em>占产值 {{ fmtPct(ratio(semi.machiningLabor, semi.outputValue)) }}</em></div>
        </div>
      </section>
    </div>

    <section class="card efficiency-card">
      <div class="efficiency-copy">
        <span class="eyebrow">MACHINING EFFICIENCY</span>
        <h3>机加生产效率</h3>
        <div class="efficiency-rate" :class="efficiencyStatus.tone">
          <strong>{{ efficiency.efficiencyRate == null ? '--' : fmtPct(efficiency.efficiencyRate) }}</strong>
          <span>标准工时达成率</span>
        </div>
        <div class="efficiency-status" :class="efficiencyStatus.tone">{{ efficiencyStatus.label }}</div>
        <p>生产效率＝标准应耗工时÷实际出勤总工时</p>
      </div>

      <div class="efficiency-facts">
        <div>
          <span>标准应耗工时</span>
          <b>{{ fmtNum(efficiency.standardHours, 1) }}<small>小时</small></b>
          <em>半成品入库量 × 各工序单位标准工时</em>
        </div>
        <div>
          <span>实际出勤总工时</span>
          <b>{{ fmtNum(efficiency.attendanceHours, 1) }}<small>小时</small></b>
          <em>机加组 · 生产-直接人工 · 总工时</em>
        </div>
        <div>
          <span>工时差（标准－出勤）</span>
          <b :class="{ positive: Number(efficiency.hoursGap || 0) >= 0, negative: Number(efficiency.hoursGap || 0) < 0 }">{{ signedHours(efficiency.hoursGap) }}<small>小时</small></b>
          <em>{{ hoursGapHint }}</em>
        </div>
        <div>
          <span>标准工时匹配率</span>
          <b>{{ fmtPct(efficiency.standardMatchRate) }}</b>
          <em>未匹配入库数量 {{ fmtNum(efficiency.unmatchedReceiptQty) }}</em>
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

    <div class="row c2 visual-row">
      <div class="card"><h3>生产入库产值对比</h3><div class="hint">成品与半成品 · 单位{{ unitLabel() }}</div><div class="chart production-chart" ref="valueEl"></div></div>
      <div class="card"><h3>指定成本项构成</h3><div class="hint">仅展示直接材料、委外加工、包装人工、机加人工</div><div class="chart production-chart" ref="costEl"></div></div>
    </div>

    <div v-if="d.trend?.length > 1" class="card trend-card">
      <h3>生产入库产值趋势</h3><div class="hint">按月对比成品与半成品生产入库产值</div><div class="chart production-trend" ref="trendEl"></div>
    </div>
    <div class="calculation-note">口径：{{ d.calculation }}</div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>

<style scoped>
.production-grid{display:grid;grid-template-columns:1.12fr .88fr;gap:16px;margin-bottom:16px}
.production-block{position:relative;overflow:hidden;border:1px solid #dce8f7;border-radius:22px;padding:22px;background:linear-gradient(145deg,#fff 0%,#f7faff 100%);box-shadow:0 14px 30px rgba(47,111,237,.07)}
.production-block::after{content:"";position:absolute;width:180px;height:180px;border-radius:50%;right:-70px;top:-90px;background:rgba(47,111,237,.07)}
.semi-block{background:linear-gradient(145deg,#fff 0%,#f4fcfa 100%);border-color:#d7eee9}
.semi-block::after{background:rgba(36,169,149,.08)}
.block-head{position:relative;z-index:1;display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.eyebrow{font-size:10px;font-weight:800;letter-spacing:.12em;color:#7790b5}
.block-head h2{font-size:21px;color:#172b49;margin:4px 0 0}
.quantity{border:1px solid #dce8f7;background:rgba(255,255,255,.78);border-radius:999px;padding:8px 12px;font-size:12px;color:#6f8099;white-space:nowrap}
.quantity strong{color:#213653;margin-left:5px;font-size:14px}
.output-value{position:relative;z-index:1;margin:24px 0 20px;display:flex;align-items:flex-end;justify-content:space-between;gap:12px;padding-bottom:17px;border-bottom:1px solid #e3ebf6}
.output-value>span{font-size:13px;color:#61748e;font-weight:700}
.output-value>strong{font-size:34px;line-height:1;color:#142b50;letter-spacing:-.035em}
.semi-block .output-value>strong{color:#126f64}
.output-value small,.cost-metrics small{font-size:12px;color:#7e8da3;margin-left:4px;font-weight:600}
.cost-metrics{position:relative;z-index:1;display:grid;gap:10px}
.cost-metrics.three{grid-template-columns:repeat(3,1fr)}
.cost-metrics.two{grid-template-columns:repeat(2,1fr)}
.cost-metrics>div{min-width:0;background:rgba(255,255,255,.72);border:1px solid #e4edf8;border-radius:14px;padding:13px}
.cost-metrics span{display:flex;align-items:center;font-size:12px;color:#667992;font-weight:700}
.cost-metrics b{display:block;margin:9px 0 5px;font-size:19px;color:#203653;white-space:nowrap}
.cost-metrics em{display:block;font-style:normal;font-size:11px;color:#8a99ad}
.match-note{position:relative;z-index:1;margin-top:10px;text-align:right;font-size:11px;color:#7d8da4}
.dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:7px}.material{background:#2f6fed}.outsourcing{background:#ffad4d}.packaging{background:#866ef2}.machining{background:#24a995}
.efficiency-card{display:grid;grid-template-columns:230px minmax(360px,.9fr) minmax(420px,1.15fr);gap:22px;align-items:stretch;margin-bottom:16px;padding:20px 22px;border-color:#d7e8e5;background:linear-gradient(135deg,#fff 0%,#f8fcfb 100%)}
.efficiency-copy{padding:4px 18px 4px 2px;border-right:1px solid #e1ecea}
.efficiency-copy h3{margin:5px 0 14px;font-size:20px;color:#17314d}
.efficiency-rate{display:flex;align-items:flex-end;gap:8px}.efficiency-rate strong{font-size:38px;line-height:1;color:#157d70;letter-spacing:-.04em}.efficiency-rate span{padding-bottom:4px;font-size:11px;color:#75869d}
.efficiency-rate.missing strong{color:#91a0b3}.efficiency-rate.watch strong{color:#de8d24}.efficiency-rate.bad strong{color:#e75066}
.efficiency-status{display:inline-flex;margin-top:12px;padding:5px 9px;border-radius:999px;background:#e9f8f4;color:#168071;font-size:11px;font-weight:800}.efficiency-status.missing{background:#f0f3f7;color:#78879a}.efficiency-status.watch{background:#fff4df;color:#c67b19}.efficiency-status.bad{background:#fff0f2;color:#dc4359}
.efficiency-copy p{margin:12px 0 0;color:#7a8ca3;font-size:11px;line-height:1.55}
.efficiency-facts{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px;align-content:center}
.efficiency-facts>div{border:1px solid #e2eceb;border-radius:14px;background:rgba(255,255,255,.82);padding:13px 14px}.efficiency-facts span{font-size:12px;color:#6e8097;font-weight:700}.efficiency-facts b{display:block;margin:7px 0 5px;color:#1b3552;font-size:22px;white-space:nowrap}.efficiency-facts b.positive{color:#157d70}.efficiency-facts b.negative{color:#e75066}.efficiency-facts small{margin-left:4px;color:#8090a3;font-size:11px}.efficiency-facts em{display:block;color:#8a99aa;font-size:10px;font-style:normal;line-height:1.35}
.efficiency-visual{min-width:0}.efficiency-chart-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:2px 4px 0}.efficiency-chart-head b{color:#425975;font-size:12px}.efficiency-chart-head span{color:#e75066;font-size:10px}.efficiency-chart{height:225px}
.visual-row{align-items:stretch}.production-chart{height:310px}.trend-card{margin-top:16px}.production-trend{height:300px}
.calculation-note{margin-top:12px;padding:10px 14px;border-radius:12px;background:#f5f8fc;color:#71829a;font-size:11px;line-height:1.6}
@media(max-width:1350px){.efficiency-card{grid-template-columns:210px 1fr}.efficiency-visual{grid-column:1/-1}.efficiency-chart{height:240px}}
@media(max-width:1100px){.production-grid{grid-template-columns:1fr}.cost-metrics.three{grid-template-columns:repeat(3,1fr)}}
@media(max-width:720px){.block-head,.output-value{align-items:flex-start;flex-direction:column}.cost-metrics.three,.cost-metrics.two{grid-template-columns:1fr}.output-value>strong{font-size:29px}.efficiency-card{grid-template-columns:1fr}.efficiency-copy{border-right:0;border-bottom:1px solid #e1ecea;padding:2px 0 16px}.efficiency-facts{grid-template-columns:1fr}.efficiency-visual{grid-column:auto}}
</style>
