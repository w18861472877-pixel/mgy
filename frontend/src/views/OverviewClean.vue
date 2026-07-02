<script setup>
import { ref, onMounted, onBeforeUnmount, nextTick, computed, watch } from 'vue'
import * as echarts from 'echarts'
import { getOverview, fmtWan, fmtPct, fmtNum } from '../api'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' }
})

const data = ref(null)
const loading = ref(false)
const error = ref('')
const pie1El = ref(null)
const pie2El = ref(null)
let pie1
let pie2

const ratio = (v) => data.value && data.value.revenue ? v / data.value.revenue : 0
const healthTone = computed(() => {
  const score = Number(data.value?.healthScore || 0)
  if (score >= 80) return { text: '健康', cls: 'u' }
  if (score >= 60) return { text: '关注', cls: 'm' }
  return { text: '预警', cls: 'd' }
})

const pnl = computed(() => {
  const d = data.value
  if (!d) return []
  const c = d.cost
  const e = d.expense
  return [
    { label: '营业收入', v: d.revenue },
    { label: '  直接材料', v: c.material },
    { label: '  委外加工', v: c.outsourcing },
    { label: '  机加人工', v: c.machining },
    { label: '  包装人工', v: c.packaging },
    { label: '营业成本合计', v: c.total, tot: true },
    { label: '毛利', v: d.grossProfit, tot: true },
    { label: '  制造费用', v: e['制造费用'] || 0 },
    { label: '  管理费用', v: e['管理费用'] || 0 },
    { label: '  销售费用', v: e['销售费用'] || 0 },
    { label: '营业利润', v: d.operatingProfit, tot: true }
  ]
})

function donut(el, inst, list, colors) {
  inst = inst || echarts.init(el)
  inst.setOption({
    tooltip: { trigger: 'item', formatter: '{b}: {d}%' },
    legend: { bottom: 0, icon: 'circle', textStyle: { fontSize: 11 }, type: 'scroll' },
    color: colors,
    series: [{
      type: 'pie',
      radius: ['42%', '68%'],
      center: ['50%', '44%'],
      itemStyle: { borderRadius: 5, borderColor: '#fff', borderWidth: 2 },
      label: { show: false },
      data: list.map(x => ({ name: x.name, value: Math.round(x.value) }))
    }]
  })
  return inst
}

function render() {
  if (!data.value) return
  pie1 = donut(pie1El.value, pie1, data.value.productLine || [], ['#2f6fed', '#1f8a80', '#e8843c', '#9b8cf0', '#5bc0be', '#f2a65a', '#7d8bae', '#c97fd0'])
  pie2 = donut(pie2El.value, pie2, data.value.company || [], ['#2f6fed', '#1f8a80', '#e8843c'])
}

async function load() {
  loading.value = true
  error.value = ''
  try {
    data.value = await getOverview(props.period, props.company)
    await nextTick()
    render()
  } catch (e) {
    error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  } finally {
    loading.value = false
  }
}

function onResize() {
  pie1 && pie1.resize()
  pie2 && pie2.resize()
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  load()
})

onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  pie1 && pie1.dispose()
  pie2 && pie2.dispose()
})

watch(() => [props.period, props.company], load)
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="data">
    <div class="kpis">
      <div class="kpi">
        <div class="lab">营业收入</div>
        <div class="val">{{ fmtWan(data.revenue) }}<small>万</small></div>
        <div class="sub">销量 {{ fmtNum(data.qty) }} 件</div>
      </div>
      <div class="kpi">
        <div class="lab">营业成本</div>
        <div class="val">{{ fmtWan(data.cost.total) }}<small>万</small></div>
        <div class="sub">料 / 工 / 委外成本合计</div>
      </div>
      <div class="kpi">
        <div class="lab">毛利率</div>
        <div class="val">{{ fmtPct(data.grossMargin) }}</div>
        <div class="bar"><i :style="{ width: Math.min(100, data.grossMargin * 100) + '%' }"></i></div>
      </div>
      <div class="kpi">
        <div class="lab">净利率</div>
        <div class="val">{{ fmtPct(data.netMargin) }}</div>
        <span class="chip" :class="data.netProfit >= 0 ? 'u' : 'd'">{{ data.netProfit >= 0 ? '▲ 净利润' : '▼ 净亏损' }} {{ fmtWan(Math.abs(data.netProfit)) }}万</span>
      </div>
      <div class="kpi">
        <div class="lab">经营健康分</div>
        <div class="val">{{ fmtNum(data.healthScore, 1) }}<small>分</small></div>
        <span class="chip" :class="healthTone.cls">{{ healthTone.text }}</span>
      </div>
    </div>
    <div class="row c12">
      <div class="card">
        <h3>管理用利润表</h3>
        <div class="hint">期间：{{ period === 'all' ? '全部' : period }} · 单位：万元 · 来源 fact_sales / fact_expense</div>
        <table>
          <thead><tr><th>项目</th><th>金额(万)</th><th>占收入比</th></tr></thead>
          <tbody>
            <tr v-for="(r, i) in pnl" :key="i" :class="{ tot: r.tot }">
              <td>{{ r.label }}</td>
              <td :class="r.label === '营业利润' ? (r.v >= 0 ? 'pos' : 'neg') : ''">{{ fmtWan(r.v) }}</td>
              <td class="muted">{{ fmtPct(ratio(r.v)) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <div style="display:flex;flex-direction:column;gap:16px">
        <div class="card">
          <h3>产品线收入结构</h3>
          <div class="chart" ref="pie1El"></div>
        </div>
        <div class="card">
          <h3>事业部收入结构</h3>
          <div class="chart" ref="pie2El"></div>
        </div>
      </div>
    </div>
  </template>
  <div v-else-if="loading" class="loading">正在加载…</div>
</template>
