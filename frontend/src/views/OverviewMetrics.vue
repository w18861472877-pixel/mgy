<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { aiStream, getOverview, fmtNum, fmtPct, fmtWan } from '../api'
import { renderMd } from '../md'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' }
})

const data = ref(null)
const ytdData = ref(null)
const prevMonthData = ref(null)
const prevYearData = ref(null)
const loading = ref(false)
const error = ref('')
const aiOpen = ref(false)
const aiBusy = ref(false)
const aiError = ref('')
const aiQuestion = ref('')
const aiMessages = ref([])
const aiChatEl = ref(null)
const expanded = ref({
  制造费用: false,
  管理费用: false,
  销售费用: false,
  营业税金及附加: false,
  财务费用: false,
  资产减值损失: false,
  营业外收入: false,
  营业外支出: false
})

const pieProductEl = ref(null)
const pieCompanyEl = ref(null)
const flowChartEl = ref(null)
let pieProduct
let pieCompany
let flowChart

const monthPattern = /^\d{4}-\d{2}$/

const healthTone = computed(() => {
  const score = Number(data.value?.healthScore || 0)
  if (score >= 80) return { text: '健康', cls: 'u' }
  if (score >= 60) return { text: '关注', cls: 'm' }
  return { text: '预警', cls: 'd' }
})

const periodLabel = computed(() => {
  if (props.period === 'all') return '全部期间'
  if (/^\d{4}$/.test(props.period)) return `${props.period} 年`
  return props.period
})

const ratio = (v) => (data.value && Number(data.value.revenue) !== 0 ? v / data.value.revenue : 0)
const ytdRatio = (v) => (ytdData.value && Number(ytdData.value.revenue) !== 0 ? v / ytdData.value.revenue : 0)

function isMonthPeriod(period) {
  return monthPattern.test(period || '')
}

function shiftMonth(period, offsetMonths) {
  if (!isMonthPeriod(period)) return null
  const [yearText, monthText] = period.split('-')
  const base = new Date(Number(yearText), Number(monthText) - 1 + offsetMonths, 1)
  return `${base.getFullYear()}-${String(base.getMonth() + 1).padStart(2, '0')}`
}

function shiftYear(period, offsetYears) {
  if (!isMonthPeriod(period)) return null
  const [yearText, monthText] = period.split('-')
  return `${Number(yearText) + offsetYears}-${monthText}`
}

function monthPeriodsToDate(period) {
  if (!isMonthPeriod(period)) return []
  const [yearText, monthText] = period.split('-')
  const month = Number(monthText)
  return Array.from({ length: month }, (_, index) => `${yearText}-${String(index + 1).padStart(2, '0')}`)
}

function mergeExpenseBreakdown(list) {
  const merged = {}
  for (const source of list) {
    for (const [cat, items] of Object.entries(source?.expenseBreakdown || {})) {
      if (!merged[cat]) merged[cat] = {}
      for (const item of items || []) {
        const name = item.name || '其他'
        merged[cat][name] = (merged[cat][name] || 0) + Number(item.amount || 0)
      }
    }
  }
  return Object.fromEntries(
    Object.entries(merged).map(([cat, items]) => [
      cat,
      Object.entries(items).map(([name, amount]) => ({ name, amount }))
    ])
  )
}

function sumOverview(list, period) {
  const cost = { material: 0, outsourcing: 0, machining: 0, packaging: 0, total: 0 }
  const expense = {
    制造费用: 0,
    管理费用: 0,
    销售费用: 0,
    营业税金及附加: 0,
    财务费用: 0,
    资产减值损失: 0,
    营业外收入: 0,
    营业外支出: 0,
    total: 0
  }
  const result = list.reduce((acc, item) => {
    acc.revenue += Number(item?.revenue || 0)
    acc.qty += Number(item?.qty || 0)
    for (const key of Object.keys(cost)) cost[key] += Number(item?.cost?.[key] || 0)
    for (const key of Object.keys(expense)) expense[key] += Number(item?.expense?.[key] || 0)
    return acc
  }, { period, revenue: 0, qty: 0 })

  const grossProfit = result.revenue - cost.total
  const operatingProfit = grossProfit - expense.total
  const netProfit = operatingProfit
    - expense.营业税金及附加
    - expense.财务费用
    - expense.资产减值损失
    + expense.营业外收入
    - expense.营业外支出

  return {
    ...result,
    cost,
    grossProfit,
    grossMargin: result.revenue === 0 ? 0 : grossProfit / result.revenue,
    expense,
    expenseBreakdown: mergeExpenseBreakdown(list),
    belowOperating: [
      { label: '营业税金及附加', amount: expense.营业税金及附加, polarity: 'down' },
      { label: '财务费用', amount: expense.财务费用, polarity: 'down' },
      { label: '资产减值损失', amount: expense.资产减值损失, polarity: 'down' },
      { label: '营业外收入', amount: expense.营业外收入, polarity: 'up' },
      { label: '营业外支出', amount: expense.营业外支出, polarity: 'down' },
      { label: '净利润', amount: netProfit, polarity: netProfit >= 0 ? 'up' : 'down', subtotal: true }
    ],
    operatingProfit,
    operatingMargin: result.revenue === 0 ? 0 : operatingProfit / result.revenue,
    netProfit,
    netMargin: result.revenue === 0 ? 0 : netProfit / result.revenue
  }
}

async function getYtdOverview(period, company, current) {
  if (!isMonthPeriod(period)) return current
  const periods = monthPeriodsToDate(period)
  const monthly = await Promise.all(periods.map((item) => (item === period ? Promise.resolve(current) : getOverview(item, company))))
  return sumOverview(monthly, `${period.slice(0, 4)}-01~${period}`)
}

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

function signedPercent(change, digits = 1) {
  if (change == null) return '--'
  const sign = change > 0 ? '+' : ''
  return `${sign}${(change * 100).toFixed(digits)}%`
}

function signedPoint(change, digits = 1) {
  if (change == null) return '--'
  const sign = change > 0 ? '+' : ''
  return `${sign}${(change * 100).toFixed(digits)}pp`
}

function comparisonValue(source, key) {
  if (!source) return null
  if (key === 'revenue') return source.revenue
  if (key === 'grossProfit') return source.grossProfit
  if (key === 'grossMargin') return source.grossMargin
  if (key === 'expense') return source.expense?.total
  if (key === 'operatingProfit') return source.operatingProfit
  if (key === 'netMargin') return source.netMargin
  if (key === 'healthScore') return source.healthScore
  return null
}

function trendValues(key) {
  const values = [
    comparisonValue(prevYearData.value, key),
    comparisonValue(prevMonthData.value, key),
    comparisonValue(data.value, key)
  ]
  const fallback = Number(comparisonValue(data.value, key) || 0)
  return values.map((item) => (item == null ? fallback : Number(item)))
}

function sparklinePoints(values) {
  const width = 132
  const height = 40
  const padding = 4
  const nums = values.map((v) => Number(v || 0))
  const min = Math.min(...nums)
  const max = Math.max(...nums)
  const span = max - min || 1
  return nums
    .map((value, index) => {
      const x = padding + (index * (width - padding * 2)) / Math.max(nums.length - 1, 1)
      const y = height - padding - ((value - min) / span) * (height - padding * 2)
      return `${x},${y}`
    })
    .join(' ')
}

const heroCard = computed(() => {
  if (!data.value) return null
  const current = data.value
  const mom = calcChange(current.operatingProfit, comparisonValue(prevMonthData.value, 'operatingProfit'))
  const yoy = calcChange(current.operatingProfit, comparisonValue(prevYearData.value, 'operatingProfit'))
  return {
    label: '营业利润',
    value: current.operatingProfit,
    margin: current.operatingMargin,
    tone: current.operatingProfit >= 0 ? 'u' : 'd',
    chip: healthTone.value.text,
    chipClass: healthTone.value.cls,
    mom,
    yoy,
    trend: trendValues('operatingProfit')
  }
})

const summaryCards = computed(() => {
  if (!data.value) return []
  return [
    {
      key: 'revenue',
      label: '营业收入',
      value: data.value.revenue,
      formatter: fmtWan,
      unit: '万',
      primaryChange: calcChange(data.value.revenue, comparisonValue(prevYearData.value, 'revenue')),
      secondaryChange: calcChange(data.value.revenue, comparisonValue(prevMonthData.value, 'revenue')),
      secondaryLabel: '环比',
      inverse: false
    },
    {
      key: 'grossProfit',
      label: '毛利',
      value: data.value.grossProfit,
      formatter: fmtWan,
      unit: '万',
      primaryChange: calcChange(data.value.grossProfit, comparisonValue(prevYearData.value, 'grossProfit')),
      secondaryChange: calcChange(data.value.grossProfit, comparisonValue(prevMonthData.value, 'grossProfit')),
      secondaryLabel: '环比',
      inverse: false
    },
    {
      key: 'grossMargin',
      label: '毛利率',
      value: data.value.grossMargin,
      formatter: fmtPct,
      primaryChange: calcChange(data.value.grossMargin, comparisonValue(prevYearData.value, 'grossMargin')),
      secondaryChange: calcChange(data.value.grossMargin, comparisonValue(prevMonthData.value, 'grossMargin')),
      secondaryLabel: '环比',
      inverse: false,
      pointMode: true
    },
    {
      key: 'expense',
      label: '期间费用',
      value: data.value.expense?.total || 0,
      formatter: fmtWan,
      unit: '万',
      primaryChange: calcChange(data.value.expense?.total || 0, comparisonValue(prevYearData.value, 'expense')),
      secondaryChange: calcChange(data.value.expense?.total || 0, comparisonValue(prevMonthData.value, 'expense')),
      secondaryLabel: '环比',
      inverse: true
    }
  ].map((item) => ({
    ...item,
    trend: trendValues(item.key)
  }))
})

const benchmarkItems = computed(() => {
  if (!data.value) return []
  const revenueYoY = calcChange(data.value.revenue, comparisonValue(prevYearData.value, 'revenue'))
  const expenseRate = ratio(data.value.expense?.total || 0)
  return [
    {
      label: '收入同比',
      value: signedPercent(revenueYoY),
      tone: metricTone(revenueYoY)
    },
    {
      label: '成本率',
      value: fmtPct(ratio(data.value.cost?.total || 0)),
      tone: 'm'
    },
    {
      label: '毛利率',
      value: fmtPct(data.value.grossMargin || 0),
      tone: metricTone(calcChange(data.value.grossMargin, comparisonValue(prevYearData.value, 'grossMargin')))
    },
    {
      label: '费用率',
      value: fmtPct(expenseRate),
      tone: metricTone(calcChange(expenseRate, prevYearData.value ? ((prevYearData.value.expense?.total || 0) / Math.max(prevYearData.value.revenue || 0, 1)) : null), true)
    }
  ]
})

function buildPnlRows(d) {
  if (!d) return []

  const c = d.cost || {}
  const e = d.expense || {}
  const detail = d.expenseBreakdown || {}
  const expandableExpenseKeys = [
    '制造费用',
    '管理费用',
    '销售费用',
    '营业税金及附加',
    '财务费用',
    '资产减值损失',
    '营业外收入',
    '营业外支出'
  ]

  const rows = [
    { key: 'revenue', type: 'item', label: '营业收入', value: d.revenue, indent: 0 },
    { key: 'cost.material', type: 'item', label: '直接材料', value: c.material || 0, indent: 1 },
    { key: 'cost.outsourcing', type: 'item', label: '委外加工', value: c.outsourcing || 0, indent: 1 },
    { key: 'cost.machining', type: 'item', label: '机加人工', value: c.machining || 0, indent: 1 },
    { key: 'cost.packaging', type: 'item', label: '包装人工', value: c.packaging || 0, indent: 1 },
    { key: 'cost.total', type: 'subtotal', label: '营业成本', value: c.total || 0 },
    { key: 'grossProfit', type: 'subtotal', label: '毛利', value: d.grossProfit || 0 }
  ]

  for (const name of ['制造费用', '管理费用', '销售费用']) {
    const children = (detail[name] || []).map((item) => ({
      key: `expenseDetail.${name}.${item.name}`,
      type: 'detail',
      label: item.name,
      value: item.amount,
      indent: 2,
      parent: name
    }))

    rows.push({
      key: `expense.${name}`,
      type: 'group',
      label: name,
      value: e[name] || 0,
      expandable: children.length > 0,
      expanded: !!expanded.value[name],
      indent: 1
    })

    if (expanded.value[name]) rows.push(...children)
  }

  rows.push({ key: 'operatingProfit', type: 'subtotal', label: '营业利润', value: d.operatingProfit || 0, emphasize: true })

  for (const item of d.belowOperating || []) {
    const children = (detail[item.label] || []).map((subItem) => ({
      key: `expenseDetail.${item.label}.${subItem.name}`,
      type: 'detail',
      label: subItem.name,
      value: subItem.amount,
      indent: 2,
      parent: item.label
    }))

    const isExpandable = !item.subtotal && expandableExpenseKeys.includes(item.label) && children.length > 0

    rows.push({
      key: item.subtotal ? 'netProfit' : `expense.${item.label}`,
      type: isExpandable ? 'group' : (item.subtotal ? 'subtotal' : 'item'),
      label: item.label,
      value: item.amount,
      indent: item.subtotal ? 0 : 1,
      polarity: item.polarity,
      emphasize: !!item.subtotal,
      expandable: isExpandable,
      expanded: isExpandable ? !!expanded.value[item.label] : false
    })

    if (isExpandable && expanded.value[item.label]) rows.push(...children)
  }

  return rows
}

const pnlRows = computed(() => buildPnlRows(data.value))

const flowBars = computed(() => {
  if (!data.value) return []
  const revenue = Math.max(Number(data.value.revenue || 0), 0)
  const base = revenue || Math.max(
    Number(data.value.cost?.total || 0),
    Number(data.value.expense?.total || 0),
    Math.abs(Number(data.value.operatingProfit || 0)),
    1
  )
  return [
    { label: '营业收入', value: data.value.revenue || 0, ratio: (Number(data.value.revenue || 0) / base) * 100, tone: 'teal' },
    { label: '营业成本', value: data.value.cost?.total || 0, ratio: (Number(data.value.cost?.total || 0) / base) * 100, tone: 'sand' },
    { label: '毛利', value: data.value.grossProfit || 0, ratio: (Math.abs(Number(data.value.grossProfit || 0)) / base) * 100, tone: 'blue' },
    { label: '期间费用', value: data.value.expense?.total || 0, ratio: (Number(data.value.expense?.total || 0) / base) * 100, tone: 'orange' },
    { label: '营业利润', value: data.value.operatingProfit || 0, ratio: (Math.abs(Number(data.value.operatingProfit || 0)) / base) * 100, tone: data.value.operatingProfit >= 0 ? 'green' : 'red' }
  ]
})

const flowDiagram = computed(() => {
  if (!data.value) return null

  const revenue = Math.max(Number(data.value.revenue || 0), 0)
  const cost = Math.max(Number(data.value.cost?.total || 0), 0)
  const gross = Math.max(Number(data.value.grossProfit || 0), 0)
  const expense = Math.max(Number(data.value.expense?.total || 0), 0)
  const operating = Number(data.value.operatingProfit || 0)

  const revenueBase = Math.max(revenue, 1)
  const grossBase = Math.max(gross || revenue, 1)
  const stroke = (ratio, min = 10, max = 24) => `${Math.max(min, Math.min(max, ratio * max))}px`

  return {
    revenue: { label: '营业收入', value: data.value.revenue || 0, note: '利润起点' },
    cost: { label: '营业成本', value: data.value.cost?.total || 0, note: `占营收 ${fmtPct(cost / revenueBase)}` },
    gross: { label: '毛利', value: data.value.grossProfit || 0, note: `毛利率 ${fmtPct(data.value.grossMargin || 0)}` },
    expense: { label: '期间费用', value: data.value.expense?.total || 0, note: `占毛利 ${fmtPct(expense / grossBase)}` },
    operating: {
      label: '营业利润',
      value: data.value.operatingProfit || 0,
      note: `营业利润率 ${fmtPct(data.value.operatingMargin || 0)}`,
      tone: operating >= 0 ? 'positive' : 'negative'
    },
    widths: {
      revenue: stroke(1, 12, 24),
      cost: stroke(cost / revenueBase),
      gross: stroke(gross / revenueBase),
      expense: stroke(expense / grossBase),
      operating: stroke(Math.abs(operating) / grossBase)
    }
  }
})

const flowSankey = computed(() => {
  if (!data.value) return null

  const revenue = Math.max(Number(data.value.revenue || 0), 0)
  const cost = Math.max(Number(data.value.cost?.total || 0), 0)
  const gross = Math.max(Number(data.value.grossProfit || 0), 0)
  const expense = Math.max(Number(data.value.expense?.total || 0), 0)
  const operatingActual = Number(data.value.operatingProfit || 0)
  const operatingAbs = Math.abs(operatingActual)
  const grossSplitBase = Math.max(expense + operatingAbs, 1)
  const expenseDisplay = gross > 0 ? gross * (expense / grossSplitBase) : 0
  const operatingDisplay = gross > 0 ? gross * (operatingAbs / grossSplitBase) : 0
  const operating = operatingAbs

  return {
    nodes: [
      { name: '营业收入' },
      { name: '毛利' },
      { name: '期间费用' },
      { name: '营业利润' },
      { name: '营业成本' }
    ],
    links: [
      { source: '营业收入', target: '毛利', value: gross },
      { source: '营业收入', target: '营业成本', value: cost },
      { source: '毛利', target: '期间费用', value: expense },
      { source: '毛利', target: '营业利润', value: operating }
    ],
    values: {
      revenue: data.value.revenue || 0,
      gross: data.value.grossProfit || 0,
      expense: data.value.expense?.total || 0,
      operating: data.value.operatingProfit || 0,
      cost: data.value.cost?.total || 0
    }
  }
})

const flowWaterfall = computed(() => {
  if (!data.value) return null

  const revenue = Number(data.value.revenue || 0)
  const cost = Number(data.value.cost?.total || 0)
  const gross = Number(data.value.grossProfit || 0)
  const expense = Number(data.value.expense?.total || 0)
  const operating = Number(data.value.operatingProfit || 0)
  const revenueBase = Math.max(Math.abs(revenue), 1)

  const categories = ['营业收入', '营业成本', '毛利', '期间费用', '营业利润']
  const amounts = [revenue, -cost, gross, -expense, operating]
  const totals = amounts.map((value) => value / revenueBase)
  const isTotal = [true, false, true, false, true]

  let running = 0
  const base = totals.map((value, index) => {
    if (isTotal[index]) {
      const start = Math.min(0, value)
      running = value
      return start
    }
    const next = running + value
    const start = Math.min(running, next)
    running = next
    return start
  })

  const barValues = totals.map((value, index) => {
    if (isTotal[index]) return Math.abs(value)
    return Math.abs(value)
  })

  const colors = totals.map((value, index) => {
    if (index === 4) return value >= 0 ? '#5a92c8' : '#9b87c8'
    if (isTotal[index]) return '#2f8e95'
    return '#f2a78f'
  })

  return {
    categories,
    totals,
    amounts,
    isTotal,
    base,
    barValues,
    colors
  }
})

function expandAll() {
  Object.keys(expanded.value).forEach((key) => {
    expanded.value[key] = true
  })
}

function collapseAll() {
  Object.keys(expanded.value).forEach((key) => {
    expanded.value[key] = false
  })
}

function toggleGroup(label) {
  expanded.value[label] = !expanded.value[label]
}

function rowClass(row) {
  return {
    tot: row.type === 'subtotal',
    detail: row.type === 'detail',
    group: row.type === 'group',
    emph: row.emphasize
  }
}

function amountClass(row) {
  if (row.label === '营业利润' || row.label === '净利润') return row.value >= 0 ? 'pos' : 'neg'
  if (row.polarity === 'up') return 'pos'
  if (row.polarity === 'down' && row.value > 0) return 'neg'
  return ''
}

function indentStyle(row) {
  return row.indent ? { paddingLeft: `${14 + row.indent * 18}px` } : undefined
}

function rowRatio(row) {
  if (!data.value?.revenue) return '--'
  return fmtPct(ratio(row.value))
}

function rowYtdValue(row) {
  if (!ytdData.value) return 0
  const rows = buildPnlRows(ytdData.value)
  return rows.find((item) => item.key === row.key)?.value || 0
}

function rowYtdRatio(row) {
  if (!ytdData.value?.revenue) return '--'
  return fmtPct(ytdRatio(rowYtdValue(row)))
}

function donut(el, inst, list, colors) {
  if (!el) return inst
  const chart = inst || echarts.init(el)
  chart.setOption({
    tooltip: { trigger: 'item', formatter: '{b}: {d}%' },
    legend: { bottom: 6, icon: 'circle', textStyle: { fontSize: 11, color: '#6f96a8' }, type: 'scroll' },
    color: colors,
    series: [{
      type: 'pie',
      radius: ['34%', '68%'],
      center: ['33%', '46%'],
      itemStyle: { borderRadius: 6, borderColor: '#fff', borderWidth: 3 },
      label: { show: false },
      data: list.map((item) => ({ name: item.name, value: Math.round(item.value || 0) }))
    }]
  })
  return chart
}

function renderFlow() {
  if (!flowChartEl.value || !flowSankey.value) return
  const chart = flowChart || echarts.init(flowChartEl.value)
  const values = flowSankey.value.values
  chart.setOption({
    animationDuration: 500,
    animationDurationUpdate: 350,
    tooltip: {
      trigger: 'item',
      confine: true,
      formatter(params) {
        if (params.dataType === 'edge') {
          return `${params.data.source} → ${params.data.target}<br/>${fmtWan(params.data.actualValue ?? params.data.value)}万`
        }
        const valueMap = {
          营业收入: values.revenue,
          毛利: values.gross,
          期间费用: values.expense,
          营业利润: values.operating,
          营业成本: values.cost
        }
        return `${params.name}<br/>${fmtWan(valueMap[params.name] || 0)}万`
      }
    },
    series: [{
      type: 'sankey',
      left: 6,
      right: 8,
      top: 12,
      bottom: 8,
      emphasis: { focus: 'adjacency' },
      draggable: false,
      nodeAlign: 'justify',
      nodeGap: 18,
      nodeWidth: 14,
      layoutIterations: 0,
      data: flowSankey.value.nodes.map((node) => ({
        ...node,
        itemStyle: {
          color: ({
            '钀ヤ笟鏀跺叆': '#2f8e95',
            '姣涘埄': '#3b9aa0',
            '鏈熼棿璐圭敤': '#c98a55',
            '钀ヤ笟鍒╂鼎': values.operating >= 0 ? '#2f8e95' : '#d76a7b',
            '钀ヤ笟鎴愭湰': '#c98a55'
          })[node.name]
        },
      })),
      label: {
        color: '#2d5365',
        fontSize: 12,
        fontWeight: 600,
        formatter(params) {
          const valueMap = {
            营业收入: values.revenue,
            毛利: values.gross,
            期间费用: values.expense,
            营业利润: values.operating,
            营业成本: values.cost
          }
          return `${params.name}  ${fmtWan(valueMap[params.name] || 0)}`
        }
      },
      lineStyle: {
        color: 'gradient',
        curveness: 0.5,
        opacity: 0.42
      },
      edgeLabel: {
        show: true,
        color: '#365c6e',
        fontSize: 12,
        formatter(params) {
          return `${params.data.target}  ${fmtWan(params.data.value)}`
        }
      },
      levels: [
        { depth: 0, itemStyle: { color: '#2f8e95' }, lineStyle: { color: '#8bbdc2', opacity: 0.55 } },
        { depth: 1, itemStyle: { color: '#3b9aa0' }, lineStyle: { color: '#b7c6c2', opacity: 0.5 } },
        { depth: 2, itemStyle: { color: '#c98a55' }, lineStyle: { color: '#d6b89d', opacity: 0.5 } }
      ],
      links: flowSankey.value.links
    }]
  })
  flowChart = chart
}

function renderFlowWaterfall() {
  if (!flowChartEl.value || !flowWaterfall.value) return
  const chart = flowChart || echarts.init(flowChartEl.value)
  const wf = flowWaterfall.value
  chart.setOption({
    animationDuration: 500,
    animationDurationUpdate: 350,
    grid: { left: 44, right: 18, top: 22, bottom: 48 },
    tooltip: {
      trigger: 'item',
      confine: true,
      formatter(params) {
        if (params.seriesName !== 'value') return ''
        const ratioValue = Number(wf.totals[params.dataIndex] || 0)
        const amountValue = Number(wf.amounts[params.dataIndex] || 0)
        const sign = ratioValue > 0 ? '+' : ''
        return `${wf.categories[params.dataIndex]}<br/>${sign}${(ratioValue * 100).toFixed(1)}%<br/>${fmtWan(amountValue)}万`
      }
    },
    xAxis: {
      type: 'category',
      data: wf.categories,
      axisTick: { show: false },
      axisLine: { lineStyle: { color: '#d8e3e5' } },
      axisLabel: { color: '#6f96a8', fontSize: 12, interval: 0 }
    },
    yAxis: {
      type: 'value',
      splitNumber: 4,
      axisTick: { show: false },
      axisLine: { show: false },
      axisLabel: {
        color: '#8aa3af',
        formatter(value) {
          return `${Math.round(value * 100)}%`
        }
      },
      splitLine: { lineStyle: { color: '#e9eeef', type: 'dashed' } }
    },
    series: [
      {
        name: 'base',
        type: 'bar',
        stack: 'profit-waterfall',
        silent: true,
        barWidth: 42,
        itemStyle: { color: 'rgba(0,0,0,0)' },
        emphasis: { disabled: true },
        data: wf.base
      },
      {
        name: 'value',
        type: 'bar',
        stack: 'profit-waterfall',
        barWidth: 42,
        z: 3,
        itemStyle: {
          borderRadius: [6, 6, 0, 0],
          color(params) {
            return wf.colors[params.dataIndex]
          }
        },
        label: {
          show: true,
          position: 'top',
          color: '#5c7c8e',
          fontSize: 12,
          formatter(params) {
            const raw = Number(wf.totals[params.dataIndex] || 0)
            const sign = raw > 0 ? '+' : ''
            return `${sign}${(raw * 100).toFixed(1)}%`
          }
        },
        data: wf.barValues
      }
    ]
  })
  flowChart = chart
}

function render() {
  if (!data.value) return
  renderFlowWaterfall()
  pieProduct = donut(pieProductEl.value, pieProduct, data.value.productLine || [], ['#109ea0', '#5ecfd0', '#ffa98f', '#f06c81', '#b7e4de'])
  pieCompany = donut(pieCompanyEl.value, pieCompany, data.value.company || [], ['#109ea0', '#5ecfd0', '#ffa98f'])
}

async function load() {
  loading.value = true
  error.value = ''
  aiError.value = ''
  ytdData.value = null
  prevMonthData.value = null
  prevYearData.value = null
  try {
    const monthPeriod = shiftMonth(props.period, -1)
    const yearPeriod = shiftYear(props.period, -1)
    const [current, prevMonth, prevYear] = await Promise.all([
      getOverview(props.period, props.company),
      monthPeriod ? getOverview(monthPeriod, props.company) : Promise.resolve(null),
      yearPeriod ? getOverview(yearPeriod, props.company) : Promise.resolve(null)
    ])
    const ytd = await getYtdOverview(props.period, props.company, current)
    data.value = current
    ytdData.value = ytd
    prevMonthData.value = prevMonth
    prevYearData.value = prevYear
    await nextTick()
    render()
  } catch (e) {
    error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  } finally {
    loading.value = false
  }
}

function toggleAiPanel() {
  aiOpen.value = !aiOpen.value
  if (aiOpen.value && !aiMessages.value.length) {
    aiMessages.value = [{
      role: 'a',
      text: `你好，我是小A。你可以问我关于${periodLabel.value}经营表现、利润变化、费用异常、产品线结构或改善建议的问题。`
    }]
  }
  nextTick(scrollAiChat)
}

function aiMessageHtml(text) {
  return renderMd(text || '')
}

async function scrollAiChat() {
  await nextTick()
  if (aiChatEl.value) aiChatEl.value.scrollTop = aiChatEl.value.scrollHeight
}

async function askSmallA() {
  const question = aiQuestion.value.trim()
  if (!question || aiBusy.value) return
  aiOpen.value = true
  if (aiBusy.value) return
  aiBusy.value = true
  aiError.value = ''
  aiMessages.value.push({ role: 'u', text: question })
  aiQuestion.value = ''
  const answer = aiMessages.value[aiMessages.value.push({ role: 'a', text: '', model: '', streaming: true }) - 1]
  await scrollAiChat()
  try {
    await aiStream(question, props.period, props.company, null, {
      onMeta: (meta) => { answer.model = meta.model || '' },
      onDelta: async (text) => {
        answer.text += text
        await scrollAiChat()
      }
    })
    if (!answer.text) answer.text = '小A没有返回内容，请换个问题再试。'
  } catch (e) {
    aiError.value = '小A分析失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
    answer.text = aiError.value
  } finally {
    answer.streaming = false
    aiBusy.value = false
    await scrollAiChat()
  }
}

function askPreset(question) {
  if (aiBusy.value) return
  aiQuestion.value = question
  askSmallA()
}

function onResize() {
  flowChart?.resize()
  pieProduct?.resize()
  pieCompany?.resize()
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  load()
})

onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  flowChart?.dispose()
  pieProduct?.dispose()
  pieCompany?.dispose()
})

watch(() => [props.period, props.company], () => {
  aiMessages.value = []
  aiQuestion.value = ''
  aiError.value = ''
  load()
})
</script>

<template>
  <div class="overview-shell">
    <div class="overview-head">
      <div>
        <h2>经营概览</h2>
        <p>管理利润表 · 单期对比</p>
      </div>
      <button class="ai-action" :disabled="loading || !data" @click="toggleAiPanel">
        {{ aiOpen ? '收起小A' : '问小A' }}
      </button>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-else-if="loading && !data" class="loading">正在加载...</div>

    <template v-else-if="data">
      <section v-if="aiOpen" class="ai-panel card">
        <div class="ai-panel-head">
          <div>
            <h3>小A经营分析</h3>
            <span>{{ periodLabel }} · {{ props.company === 'all' ? '全部公司' : props.company }}</span>
          </div>
          <span v-if="aiBusy" class="ai-status">分析中...</span>
        </div>

        <div ref="aiChatEl" class="ai-chat">
          <div v-for="(msg, index) in aiMessages" :key="index" class="ai-msg" :class="msg.role">
            <div class="ai-avatar">{{ msg.role === 'a' ? '小A' : '我' }}</div>
            <div class="ai-bubble">
              <div v-if="msg.role === 'a'" class="ai-answer" v-html="aiMessageHtml(msg.text || (msg.streaming ? '正在分析...' : ''))"></div>
              <div v-else>{{ msg.text }}</div>
              <small v-if="msg.model">{{ msg.model }}</small>
            </div>
          </div>
        </div>

        <div v-if="aiError" class="ai-error">{{ aiError }}</div>

        <div class="ai-presets">
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('本期营业利润变化的主要原因是什么？')">利润变化</button>
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('期间费用里有哪些异常项需要关注？')">费用异常</button>
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('请给出本期经营改善建议。')">改善建议</button>
        </div>

        <div class="ai-input-row">
          <input
            v-model="aiQuestion"
            :disabled="aiBusy"
            placeholder="问小A，例如：本期毛利率为什么下降？"
            @keyup.enter="askSmallA"
          />
          <button class="btn p" :disabled="aiBusy || !aiQuestion.trim()" @click="askSmallA">
            {{ aiBusy ? '分析中' : '发送' }}
          </button>
        </div>
      </section>

      <div class="overview-top-grid">
        <section class="hero-panel">
          <div class="hero-copy">
            <div class="hero-kicker">营业利润 · {{ periodLabel }}</div>
            <div class="hero-value" :class="heroCard?.tone">
              {{ fmtWan(heroCard?.value || 0) }}<small>万</small>
            </div>
            <div class="hero-meta">
              <span>营业利润率 <b>{{ fmtPct(heroCard?.margin || 0) }}</b></span>
              <span :class="`tone-${heroCard?.chipClass || 'm'}`">{{ heroCard?.chip }}</span>
            </div>
          </div>

          <div class="hero-visual">
            <div class="hero-chip" :class="heroCard?.chipClass">{{ heroCard?.chip }}</div>
            <svg class="hero-spark" viewBox="0 0 132 40" preserveAspectRatio="none">
              <polyline :points="sparklinePoints(heroCard?.trend || [0, 0, 0])" fill="none" stroke="#12a3a5" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <div class="hero-mini-note">营业利润 · 同比 {{ signedPercent(heroCard?.yoy) }}</div>
          </div>

          <div class="hero-benchmarks">
            <div v-for="item in benchmarkItems" :key="item.label" class="benchmark-item">
              <span>{{ item.label }}</span>
              <strong :class="`tone-${item.tone}`">{{ item.value }}</strong>
            </div>
          </div>
        </section>

        <section class="summary-panel">
          <article v-for="card in summaryCards" :key="card.key" class="summary-stat">
            <div class="summary-head">
              <span>{{ card.label }}</span>
              <b :class="`tone-${metricTone(card.primaryChange, card.inverse)}`">
                {{ card.pointMode ? signedPoint(card.primaryChange) : signedPercent(card.primaryChange) }}
              </b>
            </div>
            <div class="summary-value">
              {{ card.formatter(card.value) }}<small v-if="card.unit">{{ card.unit }}</small>
            </div>
            <div class="summary-sub" :class="`tone-${metricTone(card.secondaryChange, card.inverse)}`">
              {{ card.secondaryLabel }} {{ card.pointMode ? signedPoint(card.secondaryChange) : signedPercent(card.secondaryChange) }}
            </div>
            <svg class="summary-spark" viewBox="0 0 132 40" preserveAspectRatio="none">
              <polyline :points="sparklinePoints(card.trend)" fill="none" stroke="#12a3a5" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
          </article>
        </section>
      </div>

      <div class="overview-main-grid">
        <section class="statement-panel card">
          <div class="statement-head">
            <div>
              <h3>管理利润表</h3>
              <div class="hint">{{ periodLabel }} · {{ props.company === 'all' ? '全部公司' : props.company }} · 单位：万元</div>
            </div>
            <div class="statement-actions">
              <button class="btn o sm" @click="expandAll">全部展开</button>
              <button class="btn o sm" @click="collapseAll">全部收起</button>
            </div>
          </div>

          <div class="statement-table-wrap">
            <table class="statement-table">
              <thead>
                <tr>
                  <th>项目</th>
                  <th>金额</th>
                  <th>占收入</th>
                  <th>本年累计</th>
                  <th>总占收入</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="(row, index) in pnlRows" :key="`${row.label}-${index}`" :class="rowClass(row)">
                  <td :style="indentStyle(row)">
                    <button
                      v-if="row.type === 'group' && row.expandable"
                      class="row-toggle"
                      @click="toggleGroup(row.label)"
                    >{{ expanded[row.label] ? '▾' : '▸' }}</button>
                    <span v-else-if="row.indent" class="row-spacer"></span>
                    {{ row.label }}
                  </td>
                  <td :class="amountClass(row)">{{ fmtWan(row.value) }}</td>
                  <td class="muted">{{ rowRatio(row) }}</td>
                  <td :class="amountClass({ ...row, value: rowYtdValue(row) })">{{ fmtWan(rowYtdValue(row)) }}</td>
                  <td class="muted">{{ rowYtdRatio(row) }}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </section>

        <aside class="overview-side-stack">
          <section class="flow-panel card">
            <div class="panel-head">
              <h3>利润流向</h3>
              <span>营收 → 毛利 → 营业利润</span>
            </div>
            <div v-if="flowWaterfall" class="chart chart-flow" ref="flowChartEl"></div>
            <div v-if="false && flowDiagram" class="flow-diagram">
              <svg class="flow-svg" viewBox="0 0 560 280" preserveAspectRatio="none" aria-hidden="true">
                <path class="flow-branch branch-teal" d="M 138 136 C 170 136, 195 136, 230 136" :style="{ '--branch-width': flowDiagram.widths.revenue }" />
                <path class="flow-branch branch-sand" d="M 230 136 C 278 136, 294 74, 352 74" :style="{ '--branch-width': flowDiagram.widths.cost }" />
                <path class="flow-branch branch-blue" d="M 230 136 C 250 136, 264 136, 288 136" :style="{ '--branch-width': flowDiagram.widths.gross }" />
                <path class="flow-branch branch-orange" d="M 382 136 C 414 136, 420 196, 458 196" :style="{ '--branch-width': flowDiagram.widths.expense }" />
                <path :class="`flow-branch ${flowDiagram.operating.tone === 'positive' ? 'branch-green' : 'branch-red'}`" d="M 382 136 C 414 136, 424 244, 458 244" :style="{ '--branch-width': flowDiagram.widths.operating }" />
              </svg>

              <article class="flow-node node-revenue">
                <span>{{ flowDiagram.revenue.label }}</span>
                <strong>{{ fmtWan(flowDiagram.revenue.value) }}万</strong>
                <small>{{ flowDiagram.revenue.note }}</small>
              </article>

              <article class="flow-node node-cost">
                <span>{{ flowDiagram.cost.label }}</span>
                <strong>{{ fmtWan(flowDiagram.cost.value) }}万</strong>
                <small>{{ flowDiagram.cost.note }}</small>
              </article>

              <article class="flow-node node-gross">
                <span>{{ flowDiagram.gross.label }}</span>
                <strong>{{ fmtWan(flowDiagram.gross.value) }}万</strong>
                <small>{{ flowDiagram.gross.note }}</small>
              </article>

              <article class="flow-node node-expense">
                <span>{{ flowDiagram.expense.label }}</span>
                <strong>{{ fmtWan(flowDiagram.expense.value) }}万</strong>
                <small>{{ flowDiagram.expense.note }}</small>
              </article>

              <article class="flow-node node-operating" :class="flowDiagram.operating.tone">
                <span>{{ flowDiagram.operating.label }}</span>
                <strong>{{ fmtWan(flowDiagram.operating.value) }}万</strong>
                <small>{{ flowDiagram.operating.note }}</small>
              </article>
            </div>
            <div v-if="false" class="flow-list legacy-flow-list">
              <div v-for="item in flowBars" :key="item.label" class="flow-item">
                <div class="flow-meta">
                  <span>{{ item.label }}</span>
                  <b>{{ fmtWan(item.value) }}万</b>
                </div>
                <div class="flow-track">
                  <i :class="`tone-${item.tone}`" :style="{ width: `${Math.max(item.ratio, 6)}%` }"></i>
                </div>
              </div>
            </div>
          </section>

          <section class="donut-panel card">
            <div class="panel-head">
              <h3>产品线 · 收入占比</h3>
              <span>当前期间结构</span>
            </div>
            <div v-if="(data.productLine || []).length" class="chart chart-donut" ref="pieProductEl"></div>
            <div v-else class="empty-plot">当前期间暂无产品线收入数据</div>
          </section>

          <section class="donut-panel card">
            <div class="panel-head">
              <h3>事业部 · 收入占比</h3>
              <span>当前期间结构</span>
            </div>
            <div v-if="(data.company || []).length" class="chart chart-donut" ref="pieCompanyEl"></div>
            <div v-else class="empty-plot">当前期间暂无事业部收入数据</div>
          </section>
        </aside>
      </div>
    </template>
  </div>
</template>

<style scoped>
.overview-shell{display:flex;flex-direction:column;gap:18px}
.overview-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.overview-head h2{font-size:33px;line-height:1;color:#0d5a78;letter-spacing:-.02em}
.overview-head p{margin-top:6px;color:#6f96a8;font-size:14px}
.ai-action{border:1px solid rgba(18,163,165,.28);background:linear-gradient(135deg,#109ea0,#5ecfd0);color:#fff;border-radius:12px;padding:10px 16px;font-size:14px;font-weight:800;cursor:pointer;box-shadow:0 10px 22px rgba(18,163,165,.16);white-space:nowrap}
.ai-action:disabled{opacity:.58;cursor:not-allowed;box-shadow:none}
.ai-panel{padding:18px 20px;background:linear-gradient(180deg,#fcfbfa,#f7fbfb)}
.ai-panel-head{display:flex;align-items:flex-start;justify-content:space-between;gap:12px;margin-bottom:12px}
.ai-panel-head h3{font-size:20px;color:#0d5a78;margin-bottom:4px}
.ai-panel-head span{font-size:12px;color:#6f96a8}
.ai-status{padding:5px 9px;border-radius:999px;background:#e6f7f5;color:#109ea0;font-size:12px;font-weight:800}
.ai-chat{height:260px;overflow:auto;padding:12px;border:1px solid #e5e2de;border-radius:14px;background:rgba(255,255,255,.64);display:flex;flex-direction:column;gap:12px}
.ai-msg{display:flex;align-items:flex-start;gap:9px}
.ai-msg.u{flex-direction:row-reverse}
.ai-avatar{width:34px;height:34px;border-radius:10px;background:#e6f7f5;color:#109ea0;display:flex;align-items:center;justify-content:center;font-size:12px;font-weight:800;flex-shrink:0}
.ai-msg.u .ai-avatar{background:#f3f1ee;color:#6f96a8}
.ai-bubble{max-width:min(760px,82%);padding:10px 12px;border-radius:14px;background:#fff;border:1px solid #ebe7e2;color:#173949;font-size:13px;line-height:1.75;box-shadow:0 8px 18px rgba(13,90,120,.04)}
.ai-msg.u .ai-bubble{background:#109ea0;color:#fff;border-color:#109ea0}
.ai-bubble small{display:block;margin-top:6px;color:#8aa6b3;font-size:11px}
.ai-error{font-size:13px;line-height:1.8;color:#6f96a8;padding:8px 0}
.ai-error{color:#e84a5f}
.ai-answer{font-size:13px;line-height:1.85;color:#173949}
.ai-answer :deep(p){margin:8px 0}
.ai-answer :deep(ul),.ai-answer :deep(ol){padding-left:20px;margin:8px 0}
.ai-answer :deep(li){margin:4px 0}
.ai-answer :deep(strong){color:#0d5a78}
.ai-presets{display:flex;gap:8px;flex-wrap:wrap;margin-top:12px}
.ai-input-row{display:grid;grid-template-columns:1fr 88px;gap:10px;margin-top:10px}
.ai-input-row input{width:100%;border:1px solid #dfe5e6;border-radius:12px;padding:10px 12px;font-size:13px;color:#173949;outline:none;background:#fff}
.ai-input-row input:focus{border-color:#8ed7d3;box-shadow:0 0 0 3px rgba(18,163,165,.10)}
.ai-input-row input:disabled{background:#f6f4f1;color:#8aa6b3}
.overview-top-grid{display:grid;grid-template-columns:1.6fr 1fr;gap:16px}
.hero-panel,.summary-panel,.statement-panel,.flow-panel,.donut-panel{background:#fcfbfa;border:1px solid #e5e2de;border-radius:22px;box-shadow:0 12px 24px rgba(13,90,120,.06)}
.hero-panel{display:grid;grid-template-columns:1.2fr .9fr;gap:16px;padding:22px 22px 14px;position:relative;overflow:hidden;background:linear-gradient(135deg,#0fa1a3 0%,#37b8bb 46%,#69d8d8 100%);border-color:rgba(255,255,255,.35);box-shadow:0 18px 34px rgba(18,163,165,.18)}
.hero-panel::before{content:'';position:absolute;inset:auto -80px -120px auto;width:260px;height:260px;background:radial-gradient(circle at center,rgba(255,255,255,.24),transparent 68%)}
.hero-copy{position:relative;z-index:1}
.hero-kicker{font-size:14px;color:rgba(244,252,252,.92);font-weight:600}
.hero-value{margin-top:10px;font-size:62px;line-height:1;font-weight:800;color:#efffff;letter-spacing:-.04em;text-shadow:0 8px 24px rgba(5,96,98,.18)}
.hero-value.u{color:#efffff}.hero-value.d{color:#fff2f4}
.hero-value small{font-size:24px;font-weight:600;color:rgba(236,255,255,.82);margin-left:6px}
.hero-meta{display:flex;gap:14px;flex-wrap:wrap;margin-top:14px;color:rgba(236,255,255,.86);font-size:15px}
.hero-meta b{color:#ffffff}
.hero-visual{display:flex;flex-direction:column;justify-content:space-between;align-items:flex-end;position:relative;z-index:1}
.hero-chip{display:inline-flex;align-items:center;gap:6px;padding:8px 14px;border-radius:999px;font-size:12px;font-weight:700}
.hero-chip.u{background:rgba(255,255,255,.2);color:#ffffff;border:1px solid rgba(255,255,255,.32)}.hero-chip.m{background:rgba(255,255,255,.18);color:#f4ffff;border:1px solid rgba(255,255,255,.28)}.hero-chip.d{background:rgba(255,236,239,.22);color:#ffffff;border:1px solid rgba(255,255,255,.3)}
.hero-spark{width:100%;max-width:260px;height:88px;margin-top:auto;filter:drop-shadow(0 8px 16px rgba(7,118,120,.12))}
.hero-mini-note{font-size:13px;color:rgba(240,255,255,.88)}
.hero-benchmarks{grid-column:1/-1;display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-top:4px}
.benchmark-item{border:1px solid rgba(255,255,255,.24);border-radius:16px;padding:13px 14px;background:rgba(255,255,255,.14);backdrop-filter:blur(8px)}
.benchmark-item span{display:block;font-size:12px;color:rgba(242,255,255,.86);margin-bottom:6px}
.benchmark-item strong{font-size:24px;line-height:1.1;color:#ffffff}
.summary-panel{display:grid;grid-template-columns:1fr 1fr;background:rgba(252,251,250,.84);backdrop-filter:blur(8px)}
.summary-stat{padding:18px 18px 16px;min-height:132px;border-right:1px solid #ebe7e2;border-bottom:1px solid #ebe7e2;background:linear-gradient(180deg,#fdfcfb,#f7f5f2)}
.summary-stat:nth-child(2n){border-right:none}
.summary-stat:nth-last-child(-n+2){border-bottom:none}
.summary-head{display:flex;align-items:center;justify-content:space-between;gap:12px;font-size:14px;color:#5f89a0}
.summary-head b{font-size:12px}
.summary-value{margin-top:10px;font-size:42px;line-height:1;font-weight:800;color:#0d5a78;letter-spacing:-.03em}
.summary-value small{font-size:18px;color:#6f96a8;font-weight:600;margin-left:4px}
.summary-sub{margin-top:10px;font-size:13px;font-weight:600}
.summary-spark{width:100%;height:38px;margin-top:8px}
.overview-main-grid{display:grid;grid-template-columns:1.55fr .95fr;gap:16px;align-items:stretch}
.statement-panel{padding:0;overflow:hidden;height:100%}
.statement-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:18px 20px;border-bottom:1px solid #ebe7e2}
.statement-head h3{font-size:24px;color:#0d5a78}
.statement-actions{display:flex;gap:8px}
.statement-table-wrap{max-height:820px;overflow:auto}
.statement-table{width:100%;border-collapse:collapse;font-size:13px}
.statement-table thead th{position:sticky;top:0;z-index:1;background:#f3f1ee;color:#6f96a8;font-weight:700}
.statement-table th,.statement-table td{padding:12px 14px;text-align:right;border-bottom:1px solid #ece8e3}
.statement-table th:first-child,.statement-table td:first-child{text-align:left}
.statement-table tbody tr:hover{background:#faf8f6}
.overview-side-stack{display:flex;flex-direction:column;gap:16px;height:100%}
.flow-panel,.donut-panel{padding:18px 18px 16px}
.panel-head{display:flex;align-items:baseline;justify-content:space-between;gap:12px;margin-bottom:14px}
.panel-head h3{font-size:20px;color:#0d5a78}
.panel-head span{font-size:12px;color:#7d9cab}
.chart-flow{height:210px;border-radius:16px;background:linear-gradient(180deg,#fcfbfa,#f6f3ef);border:1px solid #ebe6df}
.flow-diagram{position:relative;min-height:280px;border-radius:18px;background:linear-gradient(180deg,#fdfcfb,#f6f3ef);border:1px solid #ece7e1;overflow:hidden}
.flow-svg{position:absolute;inset:0;width:100%;height:100%}
.flow-branch{fill:none;stroke-linecap:round;stroke-width:var(--branch-width,12px);opacity:.95}
.branch-teal{stroke:#17a5a6}
.branch-sand{stroke:#ffb8a3}
.branch-blue{stroke:#82d4d7}
.branch-orange{stroke:#ff9f86}
.branch-green{stroke:#22b7a8}
.branch-red{stroke:#e86a7a}
.flow-node{position:absolute;width:138px;padding:12px 14px;border-radius:18px;background:rgba(255,255,255,.9);border:1px solid rgba(225,219,211,.95);box-shadow:0 10px 22px rgba(13,90,120,.08);backdrop-filter:blur(6px)}
.flow-node span{display:block;font-size:12px;font-weight:700;letter-spacing:.02em;color:#6f96a8}
.flow-node strong{display:block;margin-top:6px;font-size:27px;line-height:1.05;color:#0d5a78}
.flow-node small{display:block;margin-top:6px;font-size:12px;color:#87a2af}
.node-revenue{left:18px;top:88px}
.node-cost{right:18px;top:20px}
.node-gross{left:236px;top:88px}
.node-expense{right:18px;top:142px}
.node-operating{right:18px;top:206px}
.node-operating.negative strong,.node-operating.negative small{color:#c94d61}
.legacy-flow-list{display:none}
.flow-list{display:flex;flex-direction:column;gap:14px}
.flow-item{display:flex;flex-direction:column;gap:8px}
.flow-meta{display:flex;align-items:center;justify-content:space-between;gap:12px;font-size:13px;color:#5f89a0}
.flow-meta b{font-size:14px;color:#0d5a78}
.flow-track{height:16px;border-radius:999px;background:#f1efec;overflow:hidden}
.flow-track i{display:block;height:100%;border-radius:999px}
.chart-donut{height:238px}
.empty-plot{display:flex;align-items:center;justify-content:center;height:238px;border:1px dashed #e5e2de;border-radius:18px;background:#f8f6f3;color:#7d9cab;font-size:13px}
.tone-u,.tone-green{color:#109ea0}
.tone-d,.tone-red{color:#e84a5f}
.tone-m{color:#6f96a8}
.tone-teal{background:linear-gradient(90deg,#109ea0,#61d3d3)}
.tone-blue{background:linear-gradient(90deg,#9fdede,#71c8cd)}
.tone-sand{background:linear-gradient(90deg,#ffd8cb,#ffb5a0)}
.tone-orange{background:linear-gradient(90deg,#ffc5b0,#ffa98f)}
.tone-green{background:linear-gradient(90deg,#7dd9d7,#29b7b7)}
.tone-red{background:linear-gradient(90deg,#ff9fb0,#e84a5f)}

@media (max-width: 1360px){
  .overview-top-grid,.overview-main-grid{grid-template-columns:1fr}
}

@media (max-width: 860px){
  .overview-head{flex-direction:column}
  .ai-action{width:100%}
  .ai-chat{height:320px}
  .ai-bubble{max-width:86%}
  .ai-input-row{grid-template-columns:1fr}
  .hero-panel{grid-template-columns:1fr;padding:18px}
  .hero-value{font-size:48px}
  .hero-benchmarks{grid-template-columns:1fr 1fr}
  .summary-panel{grid-template-columns:1fr}
  .summary-stat{border-right:none}
  .summary-stat:not(:last-child){border-bottom:1px solid #ebe7e2}
  .statement-head,.panel-head{flex-direction:column;align-items:flex-start}
  .chart-flow{height:260px}
  .flow-diagram{min-height:400px}
  .flow-node{width:calc(100% - 32px)}
  .node-revenue{left:16px;top:18px}
  .node-cost{left:16px;right:auto;top:94px}
  .node-gross{left:16px;top:170px}
  .node-expense{left:16px;right:auto;top:246px}
  .node-operating{left:16px;right:auto;top:322px}
}
</style>
