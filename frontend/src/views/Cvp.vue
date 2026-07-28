<script setup>
import { ref, onMounted, onBeforeUnmount, nextTick, watch } from 'vue'
import * as echarts from 'echarts'
import { getCvp, fmtMoney, fmtPct, fmtNum, moneyScale, moneyUnit } from '../api'

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' }, unit: { type: String, default: 'wan' } })
const d = ref(null); const error = ref('')
const chartEl = ref(null); let chart
const money = (v) => fmtMoney(v, props.unit)
const unitLabel = () => moneyUnit(props.unit)
const chartValue = (v) => +(Number(v || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
const hasBreakevenRevenue = (v = d.value) => v?.breakevenRev != null && v?.safetyMargin != null
const hasBreakevenPoint = (v = d.value) => hasBreakevenRevenue(v) && v?.breakevenQty != null

function render() {
  if (!d.value) return
  const v = d.value
  const showBreakevenPoint = hasBreakevenPoint(v)
  const maxQty = Math.max(showBreakevenPoint ? v.breakevenQty * 1.8 : 0, v.qty * 1.5, 100)
  const points = [0, v.qty, maxQty]
  if (showBreakevenPoint) points.push(v.breakevenQty * 0.5, v.breakevenQty)
  const xs = [...new Set(points.map(x => Math.max(0, Math.round(x))))].sort((a, b) => a - b)
  chart = chart || echarts.init(chartEl.value)
  chart.setOption({
    tooltip: { trigger: 'axis', valueFormatter: x => fmtNum(x, props.unit === 'yuan' ? 0 : 1) + unitLabel() },
    legend: { bottom: 0, textStyle: { fontSize: 11 } }, grid: { left: 56, right: 20, top: 16, bottom: 44 },
    xAxis: { type: 'category', data: xs, name: '销量(件)', nameLocation: 'middle', nameGap: 26, axisLabel: { fontSize: 11 } },
    yAxis: { type: 'value', name: `金额(${unitLabel()})`, axisLabel: { formatter: x => fmtNum(x, 0) } },
    series: [
      { name: '销售收入', type: 'line', symbol: 'none', lineStyle: { width: 3, color: '#2f6fed' }, itemStyle: { color: '#2f6fed' }, data: xs.map(x => chartValue(x * v.unitPrice)) },
      { name: '总成本', type: 'line', symbol: 'none', lineStyle: { width: 3, color: '#dc2626' }, itemStyle: { color: '#dc2626' }, data: xs.map(x => chartValue(v.fixedCost + x * v.unitVar)) },
      { name: '固定成本', type: 'line', symbol: 'none', lineStyle: { width: 2, type: 'dashed', color: '#9aa6bd' }, data: xs.map(() => chartValue(v.fixedCost)) },
      ...(showBreakevenPoint ? [{ name: '保本点', type: 'scatter', symbolSize: 12, itemStyle: { color: '#e8843c' }, data: [[String(Math.round(v.breakevenQty)), chartValue(v.breakevenRev)]], markLine: { silent: true, lineStyle: { color: '#e8843c', type: 'dotted' }, data: [{ xAxis: String(Math.round(v.breakevenQty)) }] } }] : []),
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
watch(() => props.unit, render)
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <div v-if="Number(d.salesQuality?.revenueInvalidRows || 0) || Number(d.salesQuality?.zeroRevenueRows || 0) || Number(d.salesQuality?.costInvalidRows || 0) || Number(d.salesQuality?.standardCostUnmatchedRows || 0)" class="err" style="margin-bottom:12px">
      销售盈利口径待核对：未定价 {{ fmtNum(d.salesQuality?.revenueInvalidRows || 0) }} 行，非零销量零收入 {{ fmtNum(d.salesQuality?.zeroRevenueRows || 0) }} 行，成本快照缺失 {{ fmtNum(d.salesQuality?.costInvalidRows || 0) }} 行，标准成本版本未匹配 {{ fmtNum(d.salesQuality?.standardCostUnmatchedRows || 0) }} 行。
    </div>
    <div class="kpis">
      <div class="kpi"><div class="lab">营业收入</div><div class="val">{{ money(d.revenue) }}<small>{{ unitLabel() }}</small></div><div class="sub">当前筛选口径</div></div>
      <div class="kpi"><div class="lab">变动成本</div><div class="val">{{ money(d.varCost) }}<small>{{ unitLabel() }}</small></div><div class="sub">销售四项成本 + 变动费用</div></div>
      <div class="kpi"><div class="lab">边际贡献率</div><div class="val">{{ fmtPct(d.cmRatio) }}</div><div class="sub">(收入−变动成本)/收入</div></div>
      <div class="kpi"><div class="lab">保本收入</div><div class="val">{{ d.breakevenRev == null ? '--' : money(d.breakevenRev) }}<small v-if="d.breakevenRev != null">{{ unitLabel() }}</small></div><div class="sub">{{ d.breakevenRev == null ? '当前成本结构下无法保本' : '固定成本/边际贡献率' }}</div></div>
      <div class="kpi"><div class="lab">安全边际率</div><div class="val">{{ d.safetyMargin == null ? '--' : fmtPct(d.safetyMargin) }}</div>
        <span class="chip" :class="hasBreakevenRevenue() && d.safetyMargin >= 0 ? 'u' : 'd'">{{ !hasBreakevenRevenue() ? '无法保本' : (d.safetyMargin >= 0 ? '安全' : '低于保本') }}</span></div>
      <div class="kpi"><div class="lab">单位边际贡献</div><div class="val">{{ fmtNum(d.unitCm, 1) }}<small>元</small></div></div>
      <div class="kpi"><div class="lab">固定成本</div><div class="val">{{ money(d.fixedCost) }}<small>{{ unitLabel() }}</small></div><div class="sub">按费用结构表归集固定成本 + 固定费用</div></div>
      <div class="kpi"><div class="lab">保本销量</div><div class="val">{{ d.breakevenQty == null ? '--' : fmtNum(d.breakevenQty) }}<small v-if="d.breakevenQty != null">件</small></div></div>
    </div>
    <div class="row c21">
      <div class="card"><h3>CVP 本量利模型</h3><div class="hint">收入线 / 总成本线 / 固定成本线 · 交点为保本点</div><div class="chart lg" ref="chartEl"></div></div>
      <div class="card">
        <h3>SKU 盈亏平衡表</h3><div class="hint">边际贡献 = 收入 − 变动成本</div>
        <table>
          <thead><tr><th>SKU</th><th>销量</th><th>收入({{ unitLabel() }})</th><th>变动成本({{ unitLabel() }})</th><th>边际贡献率</th></tr></thead>
          <tbody>
            <tr v-for="(r, i) in d.skus" :key="i">
              <td>{{ r.sku2 }}</td><td>{{ fmtNum(r.qty) }}</td><td>{{ money(r.rev) }}</td><td>{{ money(r.varCost) }}</td>
              <td :class="r.cmRatio >= d.cmRatio ? 'pos' : 'neg'">{{ fmtPct(r.cmRatio) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>
