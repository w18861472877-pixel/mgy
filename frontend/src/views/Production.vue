<script setup>
import { ref, onMounted, onBeforeUnmount, nextTick, watch } from 'vue'
import * as echarts from 'echarts'
import { getProduction, fmtMoney, fmtPct, fmtNum, moneyScale, moneyUnit } from '../api'

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' }, unit: { type: String, default: 'wan' } })
const d = ref(null); const error = ref('')
const effEl = ref(null); const varEl = ref(null); let effC, varC
const money = (v) => fmtMoney(v, props.unit)
const unitLabel = () => moneyUnit(props.unit)
const chartValue = (v) => +(Number(v || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)

function render() {
  if (!d.value) return
  const t = d.value.trend
  effC = effC || echarts.init(effEl.value)
  effC.setOption({
    tooltip: { trigger: 'axis' }, legend: { bottom: 0, textStyle: { fontSize: 11 } }, grid: { left: 50, right: 50, top: 16, bottom: 40 },
    xAxis: { type: 'category', data: t.map(x => x.ym) },
    yAxis: [{ type: 'value', name: '工时' }, { type: 'value', name: '利用率%', max: 120, position: 'right' }],
    series: [
      { name: '标准工时', type: 'bar', data: t.map(x => Math.round(x.stdH)), itemStyle: { color: '#9bc1ff', borderRadius: [4, 4, 0, 0] } },
      { name: '实际工时', type: 'bar', data: t.map(x => Math.round(x.actH)), itemStyle: { color: '#2f6fed', borderRadius: [4, 4, 0, 0] } },
      { name: '利用率', type: 'line', yAxisIndex: 1, data: t.map(x => +(x.util * 100).toFixed(1)), lineStyle: { width: 3, color: '#e8843c' }, itemStyle: { color: '#e8843c' } },
    ]
  })
  varC = varC || echarts.init(varEl.value)
  varC.setOption({
    tooltip: { trigger: 'axis', valueFormatter: x => fmtNum(x, props.unit === 'yuan' ? 0 : 1) + unitLabel() }, legend: { bottom: 0, textStyle: { fontSize: 11 } }, grid: { left: 50, right: 20, top: 16, bottom: 40 },
    xAxis: { type: 'category', data: d.value.variance.map(x => x.name) }, yAxis: { type: 'value', name: unitLabel(), axisLabel: { formatter: x => fmtNum(x, 0) } },
    series: [
      { name: '标准', type: 'bar', data: d.value.variance.map(x => chartValue(x.std)), itemStyle: { color: '#9bc1ff', borderRadius: [4, 4, 0, 0] } },
      { name: '实际', type: 'bar', data: d.value.variance.map(x => chartValue(x.act)), itemStyle: { color: '#2f6fed', borderRadius: [4, 4, 0, 0] } },
    ]
  })
}
function onResize() { effC && effC.resize(); varC && varC.resize() }
async function load() {
  try { d.value = await getProduction(props.period); await nextTick(); render() }
  catch (e) { error.value = '加载失败：' + (e?.response?.data?.detail || e.message) }
}
onMounted(() => { window.addEventListener('resize', onResize); load() })
onBeforeUnmount(() => { window.removeEventListener('resize', onResize); effC && effC.dispose(); varC && varC.dispose() })
watch(() => props.period, load)
watch(() => props.unit, render)
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <div class="kpis">
      <div class="kpi"><div class="lab">单位生产成本</div><div class="val">{{ fmtNum(d.unitCost, 1) }}<small>元</small></div><div class="sub">成品入库口径</div></div>
      <div class="kpi"><div class="lab">标准成本差异率</div><div class="val">{{ fmtPct(d.costDiffRate) }}</div>
        <span class="chip" :class="d.costDiffRate > 0 ? 'd' : 'u'">{{ d.costDiffRate > 0 ? '超支' : '节约' }}</span></div>
      <div class="kpi"><div class="lab">机加工时利用率</div><div class="val">{{ fmtPct(d.utilization) }}</div><div class="bar"><i :style="{ width: Math.min(100, d.utilization * 100) + '%' }"></i></div></div>
      <div class="kpi"><div class="lab">委外报废率</div><div class="val">{{ fmtPct(d.scrapRate) }}</div><div class="sub">报废 {{ fmtNum(d.scrapQty) }} 件</div></div>
      <div class="kpi"><div class="lab">委外报废扣款</div><div class="val">{{ money(d.scrapDeduct) }}<small>{{ unitLabel() }}</small></div><span class="chip o">应追回</span></div>
    </div>
    <div class="row c2">
      <div class="card"><h3>机加效率趋势</h3><div class="hint">标准工时 vs 实际工时 · 工时利用率</div><div class="chart lg" ref="effEl"></div></div>
      <div class="card"><h3>标准 vs 实际成本差异（料/工/费）</h3><div class="hint">匹配 SKU 口径 · 单位{{ unitLabel() }}</div><div class="chart lg" ref="varEl"></div></div>
    </div>
    <div class="card">
      <h3>成本差异 TOP SKU</h3><div class="hint">实际单位成本 vs 标准单位成本</div>
      <table>
        <thead><tr><th>SKU</th><th>实际单位成本</th><th>标准单位成本</th><th>差异率</th></tr></thead>
        <tbody>
          <tr v-for="(r, i) in d.diffTop" :key="i">
            <td>{{ r.sku2 }}</td><td>{{ fmtNum(r.actual, 1) }}</td><td>{{ fmtNum(r.standard, 1) }}</td>
            <td :class="r.diffRate > 0 ? 'neg' : 'pos'">{{ fmtPct(r.diffRate) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>
