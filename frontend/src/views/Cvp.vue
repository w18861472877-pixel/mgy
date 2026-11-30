<script setup>
import { computed, ref, onActivated, onMounted, onBeforeUnmount, onDeactivated, nextTick, watch } from 'vue'
import * as echarts from 'echarts'
import { getCvp, fmtMoney, fmtPct, fmtNum, moneyScale, moneyUnit } from '../api'
import { themeColors } from '../themeColors'

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' }, unit: { type: String, default: 'wan' } })
const d = ref(null); const error = ref('')
const chartEl = ref(null); let chart
const skuRankMetric = ref('cm')
const skuTopN = ref(10)
const skuMetricLabels = { cm: '边际贡献', cmRatio: '边际贡献率', rev: '收入', qty: '数量' }
const skuRankRows = computed(() => [...(d.value?.skus || [])]
  .sort((a, b) => Number(b[skuRankMetric.value] || 0) - Number(a[skuRankMetric.value] || 0)
    || Number(b.rev || 0) - Number(a.rev || 0)
    || String(a.sku2 || '').localeCompare(String(b.sku2 || ''), 'zh-CN'))
  .slice(0, Number(skuTopN.value)))
const skuRankLabel = computed(() => `${skuMetricLabels[skuRankMetric.value]} Top${skuTopN.value}`)
const money = (v) => fmtMoney(v, props.unit)
const unitLabel = () => moneyUnit(props.unit)
const chartValue = (v) => +(Number(v || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
const hasBreakevenRevenue = (v = d.value) => v?.breakevenRev != null && v?.safetyMargin != null
const hasBreakevenPoint = (v = d.value) => hasBreakevenRevenue(v) && v?.breakevenQty != null

function render() {
  if (!d.value || !chartEl.value) return
  const v = d.value
  const t = themeColors()
  const showBreakevenPoint = hasBreakevenPoint(v)
  const maxQty = Math.max(showBreakevenPoint ? v.breakevenQty * 1.8 : 0, v.qty * 1.5, 100)
  const points = [0, v.qty, maxQty]
  if (showBreakevenPoint) points.push(v.breakevenQty * 0.5, v.breakevenQty)
  const xs = [...new Set(points.map(x => Math.max(0, Math.round(x))))].sort((a, b) => a - b)
  chart = chart || echarts.init(chartEl.value)
  chart.setOption({
    tooltip: {
      trigger: 'axis',
      backgroundColor: t.surfaceRaised,
      borderColor: t.borderStrong,
      textStyle: { color: t.textBody },
      valueFormatter: x => fmtNum(x, props.unit === 'yuan' ? 0 : 1) + unitLabel()
    },
    legend: { bottom: 4, textStyle: { fontSize: 11, color: t.textMuted } },
    grid: { left: 12, right: 20, top: 38, bottom: 70, containLabel: true },
    xAxis: {
      type: 'category',
      data: xs,
      name: '销量(件)',
      nameLocation: 'middle',
      nameGap: 30,
      nameTextStyle: { color: t.textMuted },
      axisLine: { lineStyle: { color: t.borderStrong } },
      axisTick: { lineStyle: { color: t.borderStrong } },
      axisLabel: { fontSize: 11, color: t.textFaint, hideOverlap: true }
    },
    yAxis: {
      type: 'value',
      name: `金额(${unitLabel()})`,
      nameTextStyle: { color: t.textMuted, padding: [0, 0, 0, 4] },
      axisLabel: { color: t.textFaint, margin: 10, formatter: x => fmtNum(x, 0) },
      axisLine: { show: true, lineStyle: { color: t.borderStrong } },
      splitLine: { lineStyle: { color: t.border } }
    },
    series: [
      { name: '销售收入', type: 'line', symbol: 'none', lineStyle: { width: 3, color: t.info }, itemStyle: { color: t.info }, data: xs.map(x => chartValue(x * v.unitPrice)) },
      { name: '总成本', type: 'line', symbol: 'none', lineStyle: { width: 3, color: t.negative }, itemStyle: { color: t.negative }, data: xs.map(x => chartValue(v.fixedCost + x * v.unitVar)) },
      { name: '固定成本', type: 'line', symbol: 'none', lineStyle: { width: 2, type: 'dashed', color: t.textMuted }, itemStyle: { color: t.textMuted }, data: xs.map(() => chartValue(v.fixedCost)) },
      ...(showBreakevenPoint ? [{
        name: '保本点',
        type: 'scatter',
        symbolSize: 12,
        itemStyle: { color: t.attention },
        data: [[String(Math.round(v.breakevenQty)), chartValue(v.breakevenRev)]],
        markLine: {
          silent: true,
          lineStyle: { color: t.attention, type: 'dotted' },
          label: {
            color: t.textBody,
            backgroundColor: t.surfaceRaised,
            borderColor: t.border,
            borderWidth: 1,
            borderRadius: 4,
            padding: [4, 6],
            formatter: ({ value }) => `保本销量 ${fmtNum(value)} 件`
          },
          data: [{ xAxis: String(Math.round(v.breakevenQty)) }]
        }
      }] : []),
    ]
  }, true)
}
function onResize() { chart && chart.resize() }
function onThemeChange() { nextTick(render) }
async function load() {
  try { d.value = await getCvp(props.period, props.company); await nextTick(); render() }
  catch (e) { error.value = '加载失败：' + (e?.response?.data?.detail || e.message) }
}
onMounted(() => { window.addEventListener('resize', onResize); window.addEventListener('theme-change', onThemeChange); load() })
onActivated(() => {
  window.addEventListener('resize', onResize)
  window.addEventListener('theme-change', onThemeChange)
  nextTick(onResize)
})
onDeactivated(() => { window.removeEventListener('resize', onResize); window.removeEventListener('theme-change', onThemeChange) })
onBeforeUnmount(() => { window.removeEventListener('resize', onResize); window.removeEventListener('theme-change', onThemeChange); chart && chart.dispose() })
watch(() => [props.period, props.company], load)
watch(() => props.unit, render)
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <section class="cvp-title">
      <h2>本量利分析</h2>
      <p>分析收入、成本与边际贡献，识别盈亏平衡点</p>
    </section>

    <div v-if="Number(d.salesQuality?.revenueInvalidRows || 0) || Number(d.salesQuality?.zeroRevenueRows || 0) || Number(d.salesQuality?.costInvalidRows || 0) || Number(d.salesQuality?.standardCostUnmatchedRows || 0)" class="err" style="margin-bottom:12px">
      销售盈利口径待核对：未定价 {{ fmtNum(d.salesQuality?.revenueInvalidRows || 0) }} 行，非零销量零收入 {{ fmtNum(d.salesQuality?.zeroRevenueRows || 0) }} 行，成本快照缺失 {{ fmtNum(d.salesQuality?.costInvalidRows || 0) }} 行，标准成本版本未匹配 {{ fmtNum(d.salesQuality?.standardCostUnmatchedRows || 0) }} 行。
    </div>
    <div class="kpis cvp-kpis">
      <div class="kpi"><div class="lab">营业收入</div><div class="val">{{ money(d.revenue) }}<small>{{ unitLabel() }}</small></div><div class="sub">当前筛选口径</div></div>
      <div class="kpi"><div class="lab">变动成本</div><div class="val">{{ money(d.varCost) }}<small>{{ unitLabel() }}</small></div><div class="sub" title="直接材料 + 委外加工 + 机加人工 + 包装人工">仅销售四项成本</div></div>
      <div class="kpi"><div class="lab">边际贡献率</div><div class="val">{{ fmtPct(d.cmRatio) }}</div><div class="sub">(收入−变动成本)/收入</div></div>
      <div class="kpi"><div class="lab">保本收入</div><div class="val">{{ d.breakevenRev == null ? '--' : money(d.breakevenRev) }}<small v-if="d.breakevenRev != null">{{ unitLabel() }}</small></div><div class="sub">{{ d.breakevenRev == null ? '当前成本结构下无法保本' : '固定成本/边际贡献率' }}</div></div>
      <div class="kpi"><div class="lab">安全边际率</div><div class="val">{{ d.safetyMargin == null ? '--' : fmtPct(d.safetyMargin) }}</div>
        <span class="chip" :class="hasBreakevenRevenue() && d.safetyMargin >= 0 ? 'u' : 'd'">{{ !hasBreakevenRevenue() ? '无法保本' : (d.safetyMargin >= 0 ? '安全' : '低于保本') }}</span></div>
      <div class="kpi"><div class="lab">单位边际贡献</div><div class="val">{{ fmtNum(d.unitCm, 1) }}<small>元</small></div></div>
      <div class="kpi"><div class="lab">固定成本</div><div class="val">{{ money(d.fixedCost) }}<small>{{ unitLabel() }}</small></div><div class="sub">固定成本 + 固定费用 + 原变动费用池</div></div>
      <div class="kpi"><div class="lab">保本销量</div><div class="val">{{ d.breakevenQty == null ? '--' : fmtNum(d.breakevenQty) }}<small v-if="d.breakevenQty != null">件</small></div></div>
    </div>
    <div class="row c21">
      <div class="card cvp-model-card"><h3>CVP 本量利模型</h3><div class="hint">收入线 / 总成本线 / 固定成本线 · 交点为保本点</div><div class="chart lg cvp-chart" ref="chartEl"></div></div>
      <div class="card">
        <div class="cvp-sku-head">
          <div>
            <h3>SKU 盈亏平衡表</h3>
            <div class="hint">边际贡献 = 收入 − 变动成本 · 当前：{{ skuRankLabel }}</div>
          </div>
          <div class="cvp-sku-filters">
            <label>
              <span>排序指标</span>
              <select v-model="skuRankMetric" class="sel">
                <option value="cm">边际贡献</option>
                <option value="cmRatio">边际贡献率</option>
                <option value="rev">收入</option>
                <option value="qty">数量</option>
              </select>
            </label>
            <label>
              <span>展示范围</span>
              <select v-model.number="skuTopN" class="sel">
                <option :value="10">Top10</option>
                <option :value="20">Top20</option>
                <option :value="30">Top30</option>
              </select>
            </label>
          </div>
        </div>
        <table>
          <thead><tr><th>排名</th><th>SKU</th><th>销量</th><th>收入({{ unitLabel() }})</th><th>变动成本({{ unitLabel() }})</th><th>边际贡献({{ unitLabel() }})</th><th>边际贡献率</th></tr></thead>
          <tbody>
            <tr v-for="(r, i) in skuRankRows" :key="`${r.sku2 || '未编码'}-${i}`">
              <td>{{ i + 1 }}</td><td>{{ r.sku2 || '未编码' }}</td><td>{{ fmtNum(r.qty) }}</td><td>{{ money(r.rev) }}</td><td>{{ money(r.varCost) }}</td><td :class="r.cm >= 0 ? 'pos' : 'neg'">{{ money(r.cm) }}</td>
              <td :class="r.cmRatio >= d.cmRatio ? 'pos' : 'neg'">{{ fmtPct(r.cmRatio) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>

<style scoped>
.cvp-title{margin-bottom:16px}
.cvp-title h2{font-size:28px;line-height:1.1;margin-bottom:6px}
.cvp-title p{font-size:13px;color:var(--mut)}
.cvp-kpis{grid-template-columns:repeat(4,minmax(0,1fr))}
.cvp-kpis .kpi{overflow:hidden}
.cvp-kpis .val{display:flex;align-items:baseline;min-width:0;font-size:clamp(22px,2.15cqw,30px);font-variant-numeric:tabular-nums}
.cvp-kpis .val small{flex:none}
.cvp-model-card{overflow:hidden}
.cvp-chart{height:360px}
.cvp-sku-head{display:flex;align-items:flex-start;justify-content:space-between;gap:14px;margin-bottom:10px}
.cvp-sku-head h3{margin-bottom:4px}
.cvp-sku-filters{display:flex;align-items:flex-end;justify-content:flex-end;gap:8px;flex-wrap:wrap}
.cvp-sku-filters label{display:flex;flex-direction:column;gap:4px;color:var(--mut);font-size:10px}
.cvp-sku-filters .sel{min-width:104px}
@container page-content (max-width:1050px){.cvp-kpis{grid-template-columns:repeat(2,minmax(0,1fr))}}
@container page-content (max-width:900px){.cvp-sku-head{flex-direction:column}.cvp-sku-filters{justify-content:flex-start}.cvp-chart{height:330px}}
@container page-content (max-width:520px){.cvp-kpis{grid-template-columns:minmax(0,1fr)}}
</style>
