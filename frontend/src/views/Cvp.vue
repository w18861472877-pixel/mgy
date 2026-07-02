<script setup>
import { ref, onMounted, onBeforeUnmount, nextTick, watch } from 'vue'
import * as echarts from 'echarts'
import { getCvp, fmtWan, fmtPct, fmtNum } from '../api'

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } })
const d = ref(null); const error = ref('')
const chartEl = ref(null); let chart

function render() {
  if (!d.value) return
  const v = d.value
  const maxQty = Math.max(v.breakevenQty * 1.8, v.qty * 1.5, 100)
  const xs = [0, v.breakevenQty * 0.5, v.breakevenQty, v.qty, maxQty].map(x => Math.round(x)).sort((a, b) => a - b)
  chart = chart || echarts.init(chartEl.value)
  chart.setOption({
    tooltip: { trigger: 'axis', valueFormatter: x => (x / 1e4).toFixed(1) + '万' },
    legend: { bottom: 0, textStyle: { fontSize: 11 } }, grid: { left: 56, right: 20, top: 16, bottom: 44 },
    xAxis: { type: 'category', data: xs, name: '销量(件)', nameLocation: 'middle', nameGap: 26, axisLabel: { fontSize: 11 } },
    yAxis: { type: 'value', name: '金额(万)', axisLabel: { formatter: x => (x / 1e4).toFixed(0) } },
    series: [
      { name: '销售收入', type: 'line', symbol: 'none', lineStyle: { width: 3, color: '#2f6fed' }, itemStyle: { color: '#2f6fed' }, data: xs.map(x => Math.round(x * v.unitPrice)) },
      { name: '总成本', type: 'line', symbol: 'none', lineStyle: { width: 3, color: '#dc2626' }, itemStyle: { color: '#dc2626' }, data: xs.map(x => Math.round(v.fixedCost + x * v.unitVar)) },
      { name: '固定成本', type: 'line', symbol: 'none', lineStyle: { width: 2, type: 'dashed', color: '#9aa6bd' }, data: xs.map(() => Math.round(v.fixedCost)) },
      { name: '保本点', type: 'scatter', symbolSize: 12, itemStyle: { color: '#e8843c' }, data: [[String(Math.round(v.breakevenQty)), Math.round(v.breakevenRev)]], markLine: { silent: true, lineStyle: { color: '#e8843c', type: 'dotted' }, data: [{ xAxis: String(Math.round(v.breakevenQty)) }] } },
    ]
  })
}
function onResize() { chart && chart.resize() }
async function load() {
  try { d.value = await getCvp(props.period, props.company); await nextTick(); render() }
  catch (e) { error.value = '加载失败：' + (e?.response?.data?.detail || e.message) }
}
onMounted(() => { window.addEventListener('resize', onResize); load() })
onBeforeUnmount(() => { window.removeEventListener('resize', onResize); chart && chart.dispose() })
watch(() => [props.period, props.company], load)
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <div class="kpis">
      <div class="kpi"><div class="lab">边际贡献率</div><div class="val">{{ fmtPct(d.cmRatio) }}</div><div class="sub">(收入−变动成本)/收入</div></div>
      <div class="kpi"><div class="lab">保本收入</div><div class="val">{{ fmtWan(d.breakevenRev) }}<small>万</small></div><div class="sub">固定成本/边际贡献率</div></div>
      <div class="kpi"><div class="lab">安全边际率</div><div class="val">{{ fmtPct(d.safetyMargin) }}</div>
        <span class="chip" :class="d.safetyMargin >= 0 ? 'u' : 'd'">{{ d.safetyMargin >= 0 ? '安全' : '低于保本' }}</span></div>
      <div class="kpi"><div class="lab">单位边际贡献</div><div class="val">{{ fmtNum(d.unitCm, 1) }}<small>元</small></div></div>
      <div class="kpi"><div class="lab">固定成本</div><div class="val">{{ fmtWan(d.fixedCost) }}<small>万</small></div><div class="sub">期间费用</div></div>
      <div class="kpi"><div class="lab">保本销量</div><div class="val">{{ fmtNum(d.breakevenQty) }}<small>件</small></div></div>
    </div>
    <div class="row c21">
      <div class="card"><h3>CVP 本量利模型</h3><div class="hint">收入线 / 总成本线 / 固定成本线 · 交点为保本点</div><div class="chart lg" ref="chartEl"></div></div>
      <div class="card">
        <h3>SKU 盈亏平衡表</h3><div class="hint">边际贡献 = 收入 − 变动成本</div>
        <table>
          <thead><tr><th>SKU</th><th>销量</th><th>收入(万)</th><th>变动成本(万)</th><th>边际贡献率</th></tr></thead>
          <tbody>
            <tr v-for="(r, i) in d.skus" :key="i">
              <td>{{ r.sku2 }}</td><td>{{ fmtNum(r.qty) }}</td><td>{{ fmtWan(r.rev) }}</td><td>{{ fmtWan(r.varCost) }}</td>
              <td :class="r.cmRatio >= d.cmRatio ? 'pos' : 'neg'">{{ fmtPct(r.cmRatio) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>
