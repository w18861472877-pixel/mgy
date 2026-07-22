<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { aiStream, getOverview, fmtMoney, fmtNum, fmtPct, moneyUnit } from '../api'
import { renderMd } from '../md'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' },
  user: { type: Object, default: () => ({}) }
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
const aiStopping = ref(false)
const currentTime = ref(new Date())
let aiRequestController = null
let greetingTimer = null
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

const flowChartEl = ref(null)
let flowChart

const monthPattern = /^\d{4}-\d{2}$/

const healthTone = computed(() => {
  const score = Number(data.value?.healthScore || 0)
  if (score >= 80) return { text: '健康', cls: 'green' }
  if (score >= 60) return { text: '关注', cls: 'yellow' }
  return { text: '预警', cls: 'red' }
})

const greetingMeta = computed(() => {
  const hour = currentTime.value.getHours()
  if (hour < 5) return { text: '夜深了', icon: '☾' }
  if (hour < 9) return { text: '早上好', icon: '☀' }
  if (hour < 12) return { text: '上午好', icon: '☀' }
  if (hour < 14) return { text: '中午好', icon: '☀' }
  if (hour < 18) return { text: '下午好', icon: '☀' }
  return { text: '晚上好', icon: '☾' }
})

const greetingName = computed(() => props.user?.display_name || '')
const todayLabel = computed(() => currentTime.value.toLocaleDateString('zh-CN', {
  year: 'numeric',
  month: 'long',
  day: 'numeric',
  weekday: 'long'
}))

const periodLabel = computed(() => {
  if (props.period === 'all') return '全部期间'
  const values = periodParts(props.period).sort()
  if (values.length === 1 && /^\d{4}$/.test(values[0])) return `${values[0]} 年`
  if (values.length <= 2) return values.join('、')
  return `已选 ${values.length} 个期间`
})

const ratio = (v) => (data.value && Number(data.value.revenue) !== 0 ? v / data.value.revenue : 0)
const ytdRatio = (v) => (ytdData.value && Number(ytdData.value.revenue) !== 0 ? v / ytdData.value.revenue : 0)

function periodParts(period) {
  return period === 'all' ? [] : String(period || '').split(',').map((item) => item.trim()).filter(Boolean)
}

function monthPeriodParts(period) {
  const values = periodParts(period)
  return values.length > 0 && values.every((item) => monthPattern.test(item)) ? values : []
}

function isMonthPeriod(period) {
  return monthPeriodParts(period).length > 0
}

function shiftMonth(period, offsetMonths) {
  if (!isMonthPeriod(period)) return null
  return monthPeriodParts(period).map((item) => {
    const [yearText, monthText] = item.split('-')
    const base = new Date(Number(yearText), Number(monthText) - 1 + offsetMonths, 1)
    return `${base.getFullYear()}-${String(base.getMonth() + 1).padStart(2, '0')}`
  }).join(',')
}

function shiftYear(period, offsetYears) {
  if (!isMonthPeriod(period)) return null
  return monthPeriodParts(period).map((item) => {
    const [yearText, monthText] = item.split('-')
    return `${Number(yearText) + offsetYears}-${monthText}`
  }).join(',')
}

function monthPeriodsToDate(period) {
  if (!isMonthPeriod(period)) return []
  const values = monthPeriodParts(period).sort()
  const years = [...new Set(values.map((item) => item.slice(0, 4)))]
  if (years.length !== 1) return []
  const yearText = years[0]
  const month = Number(values[values.length - 1].slice(5))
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
  const cost = { material: 0, outsourcing: 0, machining: 0, packaging: 0, manufacturing: 0, directTotal: 0, total: 0 }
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
  if (!periods.length) return current
  const monthly = await Promise.all(periods.map((item) => getOverview(item, company)))
  return sumOverview(monthly, `${periods[0]}~${periods[periods.length - 1]}`)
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

function money(value, digits = 1) {
  return fmtMoney(value, props.unit, digits)
}

function unitLabel() {
  return moneyUnit(props.unit)
}

function fmtStatementMoney(value) {
  return fmtMoney(value, props.unit, 2)
}

function moneyWithUnit(value, digits = 1) {
  return `${money(value, digits)}${unitLabel()}`
}

function fmtScore(value) {
  const num = Number(value || 0)
  return Number.isFinite(num) ? num.toFixed(1).replace(/\.0$/, '') : '0'
}

function fmtAbsPoint(value) {
  const num = Math.abs(Number(value || 0))
  return `${(num * 100).toFixed(1)}pp`
}

function healthTargetMeta(item) {
  const lowerIsBetter = item.label === '费用率' || item.label === '委外占比'
  const target = Number(item.target || 0)
  const ratioValue = Number(item.ratio || 0)
  const gap = lowerIsBetter ? target - ratioValue : ratioValue - target
  return {
    targetText: `${lowerIsBetter ? '目标≤' : '目标≥'}${fmtPct(target)}`,
    gapText: gap >= 0 ? `达标 +${fmtAbsPoint(gap)}` : `差 ${fmtAbsPoint(gap)}`,
    gapTone: gap >= 0 ? 'u' : 'd'
  }
}

const healthBreakdown = computed(() => {
  const parts = data.value?.healthBreakdown
  if (!parts) return []
  return [
    parts.grossMargin,
    parts.netMargin,
    parts.expenseRatio,
    parts.outsourcingRatio
  ].filter(Boolean).map((item) => ({
    label: item.label,
    score: Number(item.score || 0),
    max: Number(item.max || 0),
    ratio: Number(item.ratio || 0),
    target: Number(item.target || 0),
    ...healthTargetMeta(item)
  }))
})

function comparisonValue(source, key) {
  if (!source) return null
  if (key === 'revenue') return source.revenue
  if (key === 'cost') return source.cost?.total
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

const summaryCards = computed(() => {
  if (!data.value) return []
  return [
    {
      key: 'revenue',
      label: '营业收入',
      value: data.value.revenue,
      formatter: money,
      unit: unitLabel(),
      primaryChange: calcChange(data.value.revenue, comparisonValue(prevYearData.value, 'revenue')),
      secondaryChange: calcChange(data.value.revenue, comparisonValue(prevMonthData.value, 'revenue')),
      secondaryLabel: '环比',
      inverse: false
    },
    {
      key: 'cost',
      label: '营业成本',
      value: data.value.cost?.total || 0,
      formatter: money,
      unit: unitLabel(),
      primaryChange: calcChange(data.value.cost?.total || 0, comparisonValue(prevYearData.value, 'cost')),
      secondaryChange: calcChange(data.value.cost?.total || 0, comparisonValue(prevMonthData.value, 'cost')),
      secondaryLabel: '环比',
      inverse: true
    },
    {
      key: 'grossProfit',
      label: '毛利',
      value: data.value.grossProfit,
      formatter: money,
      unit: unitLabel(),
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
      primaryChange: prevYearData.value ? Number(data.value.grossMargin || 0) - Number(prevYearData.value.grossMargin || 0) : null,
      secondaryChange: prevMonthData.value ? Number(data.value.grossMargin || 0) - Number(prevMonthData.value.grossMargin || 0) : null,
      secondaryLabel: '环比',
      inverse: false,
      pointMode: true
    },
    {
      key: 'netMargin',
      label: '净利率',
      value: data.value.netMargin,
      formatter: fmtPct,
      primaryChange: prevYearData.value ? Number(data.value.netMargin || 0) - Number(prevYearData.value.netMargin || 0) : null,
      secondaryChange: prevMonthData.value ? Number(data.value.netMargin || 0) - Number(prevMonthData.value.netMargin || 0) : null,
      secondaryLabel: '环比',
      inverse: false,
      pointMode: true
    }
  ].map((item) => ({
    ...item,
    trend: trendValues(item.key)
  }))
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

  const manufacturingChildren = (detail.制造费用 || []).map((item) => ({
    key: `expenseDetail.制造费用.${item.name}`,
    type: 'detail',
    label: item.name,
    value: item.amount,
    indent: 2,
    parent: '制造费用'
  }))

  const rows = [
    { key: 'revenue', type: 'item', label: '营业收入', value: d.revenue, indent: 0 },
    { key: 'cost.material', type: 'item', label: '直接材料', value: c.material || 0, indent: 1 },
    { key: 'cost.outsourcing', type: 'item', label: '委外加工', value: c.outsourcing || 0, indent: 1 },
    { key: 'cost.machining', type: 'item', label: '机加人工', value: c.machining || 0, indent: 1 },
    { key: 'cost.packaging', type: 'item', label: '包装人工', value: c.packaging || 0, indent: 1 },
    {
      key: 'cost.manufacturing',
      type: 'group',
      label: '制造费用',
      value: c.manufacturing ?? e.制造费用 ?? 0,
      expandable: manufacturingChildren.length > 0,
      expanded: !!expanded.value.制造费用,
      indent: 1
    },
    ...(expanded.value.制造费用 ? manufacturingChildren : []),
    { key: 'cost.total', type: 'subtotal', label: '营业成本', value: c.total || 0 },
    { key: 'grossProfit', type: 'subtotal', label: '毛利', value: d.grossProfit || 0 }
  ]

  for (const name of ['营业税金及附加', '管理费用', '销售费用', '财务费用']) {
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
const previousPnlByKey = computed(() => new Map(
  buildPnlRows(prevMonthData.value).map((row) => [row.key, Number(row.value || 0)])
))

function rowPreviousValue(row) {
  return previousPnlByKey.value.has(row.key) ? previousPnlByKey.value.get(row.key) : null
}

function rowPreviousMoney(row) {
  const value = rowPreviousValue(row)
  return value == null ? '--' : fmtStatementMoney(value)
}

function rowPeriodChange(row) {
  return calcChange(row.value, rowPreviousValue(row))
}

function rowPeriodChangeClass(row) {
  const change = rowPeriodChange(row)
  if (change == null || change === 0) return 'muted'
  const lowerIsBetter = row.key.startsWith('cost.') ||
    (row.key.startsWith('expense.') && row.polarity !== 'up')
  const favorable = lowerIsBetter ? change < 0 : change > 0
  return favorable ? 'pos' : 'neg'
}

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
    { label: '营业利润前费用', value: data.value.expense?.total || 0, ratio: (Number(data.value.expense?.total || 0) / base) * 100, tone: 'orange' },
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
    expense: { label: '营业利润前费用', value: data.value.expense?.total || 0, note: `占毛利 ${fmtPct(expense / grossBase)}` },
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
      { name: '营业利润前费用' },
      { name: '营业利润' },
      { name: '营业成本' }
    ],
    links: [
      { source: '营业收入', target: '毛利', value: gross },
      { source: '营业收入', target: '营业成本', value: cost },
      { source: '毛利', target: '营业利润前费用', value: expense },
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

  const categories = ['营业收入', '营业成本', '毛利', '营业利润前费用', '营业利润']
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
    if (index === 4) return value >= 0 ? '#2f6fed' : '#8b7cf6'
    if (isTotal[index]) return '#2f6fed'
    return '#ffb15c'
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
          return `${params.data.source} → ${params.data.target}<br/>${moneyWithUnit(params.data.actualValue ?? params.data.value)}`
        }
        const valueMap = {
          营业收入: values.revenue,
          毛利: values.gross,
          营业利润前费用: values.expense,
          营业利润: values.operating,
          营业成本: values.cost
        }
        return `${params.name}<br/>${moneyWithUnit(valueMap[params.name] || 0)}`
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
            '钀ヤ笟鏀跺叆': '#2f6fed',
            '姣涘埄': '#5da2ff',
            '鏈熼棿璐圭敤': '#ffb15c',
            '钀ヤ笟鍒╂鼎': values.operating >= 0 ? '#2f6fed' : '#ef4d63',
            '钀ヤ笟鎴愭湰': '#ffb15c'
          })[node.name]
        },
      })),
      label: {
        color: '#40516b',
        fontSize: 12,
        fontWeight: 600,
        formatter(params) {
          const valueMap = {
            营业收入: values.revenue,
            毛利: values.gross,
            营业利润前费用: values.expense,
            营业利润: values.operating,
            营业成本: values.cost
          }
          return `${params.name}  ${moneyWithUnit(valueMap[params.name] || 0)}`
        }
      },
      lineStyle: {
        color: 'gradient',
        curveness: 0.5,
        opacity: 0.42
      },
      edgeLabel: {
        show: true,
        color: '#4b5d76',
        fontSize: 12,
        formatter(params) {
          return `${params.data.target}  ${moneyWithUnit(params.data.value)}`
        }
      },
      levels: [
        { depth: 0, itemStyle: { color: '#2f6fed' }, lineStyle: { color: '#8ebcff', opacity: 0.55 } },
        { depth: 1, itemStyle: { color: '#5da2ff' }, lineStyle: { color: '#bcd8ff', opacity: 0.5 } },
        { depth: 2, itemStyle: { color: '#ffb15c' }, lineStyle: { color: '#f5cf9b', opacity: 0.5 } }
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
        return `${wf.categories[params.dataIndex]}<br/>${sign}${(ratioValue * 100).toFixed(1)}%<br/>${moneyWithUnit(amountValue)}`
      }
    },
    xAxis: {
      type: 'category',
      data: wf.categories,
      axisTick: { show: false },
      axisLine: { lineStyle: { color: '#dce8f8' } },
      axisLabel: { color: '#74859f', fontSize: 12, interval: 0 }
    },
    yAxis: {
      type: 'value',
      splitNumber: 4,
      axisTick: { show: false },
      axisLine: { show: false },
      axisLabel: {
        color: '#8a99ae',
        formatter(value) {
          return `${Math.round(value * 100)}%`
        }
      },
      splitLine: { lineStyle: { color: '#e9f0fb', type: 'dashed' } }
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
          color: '#63738b',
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

function stopSmallA() {
  if (!aiBusy.value || !aiRequestController || aiStopping.value) return
  aiStopping.value = true
  aiRequestController.abort()
}

async function askSmallA() {
  const question = aiQuestion.value.trim()
  if (!question || aiBusy.value) return
  aiOpen.value = true
  if (aiBusy.value) return
  const controller = new AbortController()
  aiRequestController = controller
  aiBusy.value = true
  aiStopping.value = false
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
      },
      signal: controller.signal
    })
    if (!answer.text) answer.text = '小A没有返回内容，请换个问题再试。'
  } catch (e) {
    if (controller.signal.aborted || e?.name === 'AbortError') {
      answer.stopped = true
      if (!answer.text) answer.text = '已停止本次分析，可以重新提问。'
    } else {
      aiError.value = '小A分析失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
      answer.text = aiError.value
    }
  } finally {
    if (aiRequestController === controller) aiRequestController = null
    answer.streaming = false
    aiBusy.value = false
    aiStopping.value = false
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
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  currentTime.value = new Date()
  greetingTimer = window.setInterval(() => { currentTime.value = new Date() }, 60_000)
  load()
})

onBeforeUnmount(() => {
  aiRequestController?.abort()
  if (greetingTimer) window.clearInterval(greetingTimer)
  window.removeEventListener('resize', onResize)
  flowChart?.dispose()
})

watch(() => [props.period, props.company], () => {
  aiRequestController?.abort()
  aiMessages.value = []
  aiQuestion.value = ''
  aiError.value = ''
  load()
})
watch(() => props.unit, render)
</script>

<template>
  <div class="overview-shell">
    <div class="overview-head">
      <div class="overview-title">
        <h2>经营概览</h2>
        <p>管理利润表 · 所选期间对比</p>
      </div>
      <div class="time-greeting" aria-live="polite">
        <span class="greeting-icon" aria-hidden="true">{{ greetingMeta.icon }}</span>
        <div>
          <strong>{{ greetingMeta.text }}<template v-if="greetingName">，{{ greetingName }}</template></strong>
          <small>{{ todayLabel }}</small>
        </div>
      </div>
      <button class="ai-action" :disabled="loading || !data" @click="toggleAiPanel">
        {{ aiOpen ? '收起小A' : '问小A' }}
      </button>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-else-if="loading && !data" class="loading">正在加载...</div>

    <template v-else-if="data">
      <div v-if="Number(data.salesQuality?.revenueInvalidRows || 0) || Number(data.salesQuality?.zeroRevenueRows || 0) || Number(data.salesQuality?.costInvalidRows || 0) || Number(data.salesQuality?.standardCostUnmatchedRows || 0)" class="sales-quality-note">
        <b>销售盈利口径待核对</b>
        <span v-if="data.salesQuality.revenueInvalidRows">未定价 {{ fmtNum(data.salesQuality.revenueInvalidRows) }} 行</span>
        <span v-if="data.salesQuality.zeroRevenueRows">非零销量零收入 {{ fmtNum(data.salesQuality.zeroRevenueRows) }} 行</span>
        <span v-if="data.salesQuality.costInvalidRows">成本快照缺失 {{ fmtNum(data.salesQuality.costInvalidRows) }} 行</span>
        <span v-if="data.salesQuality.standardCostUnmatchedRows">标准成本版本未匹配 {{ fmtNum(data.salesQuality.standardCostUnmatchedRows) }} 行</span>
      </div>
      <section v-if="aiOpen" class="ai-panel card">
        <div class="ai-panel-head">
          <div>
            <h3>小A经营分析</h3>
            <span>{{ periodLabel }} · {{ props.company === 'all' ? '全部公司' : props.company }}</span>
          </div>
          <span v-if="aiBusy" class="ai-status">{{ aiStopping ? '正在停止...' : '分析中...' }}</span>
        </div>

        <div ref="aiChatEl" class="ai-chat">
          <div v-for="(msg, index) in aiMessages" :key="index" class="ai-msg" :class="msg.role">
            <div class="ai-avatar">{{ msg.role === 'a' ? '小A' : '我' }}</div>
            <div class="ai-bubble">
              <div v-if="msg.role === 'a'" class="ai-answer" v-html="aiMessageHtml(msg.text || (msg.streaming ? '正在分析...' : ''))"></div>
              <div v-else>{{ msg.text }}</div>
              <small v-if="msg.stopped">已停止 · 可在下方重新提问</small>
              <small v-else-if="msg.model">{{ msg.model }}</small>
            </div>
          </div>
        </div>

        <div v-if="aiError" class="ai-error">{{ aiError }}</div>

        <div class="ai-presets">
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('本期营业利润变化的主要原因是什么？')">利润变化</button>
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('营业利润前费用里有哪些异常项需要关注？')">费用异常</button>
          <button class="btn o sm" :disabled="aiBusy" @click="askPreset('请给出本期经营改善建议。')">改善建议</button>
        </div>

        <div class="ai-input-row">
          <input
            v-model="aiQuestion"
            :placeholder="aiBusy ? '可先输入下一条问题，停止后发送…' : '问小A，例如：本期毛利率为什么下降？'"
            @keyup.enter="askSmallA"
          />
          <button class="btn" :class="aiBusy ? 'ai-stop' : 'p'" :disabled="aiBusy ? aiStopping : !aiQuestion.trim()" @click="aiBusy ? stopSmallA() : askSmallA()">
            {{ aiBusy ? (aiStopping ? '停止中…' : '■ 停止') : '发送' }}
          </button>
        </div>
      </section>

      <section class="summary-panel">
        <article v-for="card in summaryCards" :key="card.key" class="summary-stat">
          <div class="summary-head">
            <span>{{ card.label }}</span>
            <b :class="`tone-${card.primaryTone || metricTone(card.primaryChange, card.inverse)}`">
              {{ card.primaryText || (card.pointMode ? signedPoint(card.primaryChange) : signedPercent(card.primaryChange)) }}
            </b>
          </div>
          <div class="summary-value">
            {{ card.formatter(card.value) }}<small v-if="card.unit">{{ card.unit }}</small>
          </div>
          <div class="summary-sub" :class="`tone-${card.secondaryTone || metricTone(card.secondaryChange, card.inverse)}`">
            {{ card.secondaryText || `${card.secondaryLabel} ${card.pointMode ? signedPoint(card.secondaryChange) : signedPercent(card.secondaryChange)}` }}
          </div>
          <svg class="summary-spark" viewBox="0 0 132 40" preserveAspectRatio="none">
            <polyline :points="sparklinePoints(card.trend)" fill="none" stroke="#2f6fed" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </article>
      </section>

      <div class="overview-main-grid">
        <section class="statement-panel card">
          <div class="statement-head">
            <div>
              <h3>管理利润表</h3>
              <div class="hint">{{ periodLabel }} · {{ props.company === 'all' ? '全部公司' : props.company }} · 单位：{{ unitLabel() }}</div>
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
                  <th>上期金额</th>
                  <th>环比</th>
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
                  <td :class="amountClass(row)">{{ fmtStatementMoney(row.value) }}</td>
                  <td class="muted">{{ rowRatio(row) }}</td>
                  <td :class="rowPreviousValue(row) == null ? 'muted' : amountClass({ ...row, value: rowPreviousValue(row) })">
                    {{ rowPreviousMoney(row) }}
                  </td>
                  <td :class="rowPeriodChangeClass(row)">{{ signedPercent(rowPeriodChange(row)) }}</td>
                  <td :class="amountClass({ ...row, value: rowYtdValue(row) })">{{ fmtStatementMoney(rowYtdValue(row)) }}</td>
                  <td class="muted">{{ rowYtdRatio(row) }}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </section>

        <aside class="overview-side-stack">
          <section class="health-panel card" :class="`health-status-${healthTone.cls}`">
            <div class="panel-head">
              <h3>经营健康分</h3>
              <span class="health-status-text">{{ healthTone.text }}</span>
            </div>
            <div class="health-hero">
              <div>
                <strong>{{ Math.round(Number(data.healthScore || 0)) }}</strong><small>分</small>
                <p>经营状态 {{ healthTone.text }}</p>
              </div>
              <svg class="health-spark" viewBox="0 0 132 40" preserveAspectRatio="none">
                <polyline :points="sparklinePoints(trendValues('healthScore'))" fill="none" stroke="#2f6fed" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" />
              </svg>
            </div>
            <div v-if="healthBreakdown.length" class="health-score-detail">
              <div v-for="item in healthBreakdown" :key="item.label" class="health-score-row">
                <span>{{ item.label }}</span>
                <b>{{ fmtScore(item.score) }}/{{ fmtScore(item.max) }}</b>
                <em>{{ fmtPct(item.ratio) }}</em>
                <small>
                  {{ item.targetText }}
                  <i :class="`tone-${item.gapTone}`">{{ item.gapText }}</i>
                </small>
              </div>
            </div>
          </section>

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
                <strong>{{ moneyWithUnit(flowDiagram.revenue.value) }}</strong>
                <small>{{ flowDiagram.revenue.note }}</small>
              </article>

              <article class="flow-node node-cost">
                <span>{{ flowDiagram.cost.label }}</span>
                <strong>{{ moneyWithUnit(flowDiagram.cost.value) }}</strong>
                <small>{{ flowDiagram.cost.note }}</small>
              </article>

              <article class="flow-node node-gross">
                <span>{{ flowDiagram.gross.label }}</span>
                <strong>{{ moneyWithUnit(flowDiagram.gross.value) }}</strong>
                <small>{{ flowDiagram.gross.note }}</small>
              </article>

              <article class="flow-node node-expense">
                <span>{{ flowDiagram.expense.label }}</span>
                <strong>{{ moneyWithUnit(flowDiagram.expense.value) }}</strong>
                <small>{{ flowDiagram.expense.note }}</small>
              </article>

              <article class="flow-node node-operating" :class="flowDiagram.operating.tone">
                <span>{{ flowDiagram.operating.label }}</span>
                <strong>{{ moneyWithUnit(flowDiagram.operating.value) }}</strong>
                <small>{{ flowDiagram.operating.note }}</small>
              </article>
            </div>
            <div v-if="false" class="flow-list legacy-flow-list">
              <div v-for="item in flowBars" :key="item.label" class="flow-item">
                <div class="flow-meta">
                  <span>{{ item.label }}</span>
                  <b>{{ moneyWithUnit(item.value) }}</b>
                </div>
                <div class="flow-track">
                  <i :class="`tone-${item.tone}`" :style="{ width: `${Math.max(item.ratio, 6)}%` }"></i>
                </div>
              </div>
            </div>
          </section>

        </aside>
      </div>
    </template>
  </div>
</template>

<style scoped>
.overview-shell{display:flex;flex-direction:column;gap:18px}
.sales-quality-note{display:flex;align-items:center;gap:9px;flex-wrap:wrap;padding:10px 13px;border:1px solid #ffd9a5;border-radius:12px;background:#fff8ed;color:#8a5a16;font-size:12px}.sales-quality-note b{color:#a05f00}.sales-quality-note span{padding-left:9px;border-left:1px solid #efc98f}
.overview-head{display:grid;grid-template-columns:auto minmax(260px,1fr) auto;align-items:center;gap:28px}
.overview-head h2{font-size:33px;line-height:1;color:#182b47;letter-spacing:-.02em}
.overview-head p{margin-top:6px;color:#74859f;font-size:14px}
.time-greeting{justify-self:start;display:flex;align-items:center;gap:12px;min-width:280px;padding:9px 18px 9px 12px;border:1px solid rgba(47,111,237,.12);border-radius:16px;background:linear-gradient(135deg,rgba(255,255,255,.86),rgba(234,243,255,.72));box-shadow:0 10px 24px rgba(47,111,237,.07)}
.greeting-icon{display:flex;align-items:center;justify-content:center;width:38px;height:38px;border-radius:12px;background:linear-gradient(135deg,#e9f2ff,#d9e9ff);color:#2f6fed;font-size:21px;line-height:1;box-shadow:inset 0 0 0 1px rgba(47,111,237,.08)}
.time-greeting strong{display:block;color:#284263;font-size:17px;line-height:1.25;font-weight:800;letter-spacing:.01em}
.time-greeting small{display:block;margin-top:4px;color:#7b8da7;font-size:12px;line-height:1.2}
.ai-action{border:1px solid rgba(47,111,237,.28);background:linear-gradient(135deg,#2f6fed,#65a8ff);color:#fff;border-radius:12px;padding:10px 16px;font-size:14px;font-weight:800;cursor:pointer;box-shadow:0 10px 22px rgba(47,111,237,.18);white-space:nowrap}
.ai-action:disabled{opacity:.58;cursor:not-allowed;box-shadow:none}
.ai-panel{padding:18px 20px;background:linear-gradient(180deg,#ffffff,#f7fbff)}
.ai-panel-head{display:flex;align-items:flex-start;justify-content:space-between;gap:12px;margin-bottom:12px}
.ai-panel-head h3{font-size:20px;color:#182b47;margin-bottom:4px}
.ai-panel-head span{font-size:12px;color:#74859f}
.ai-status{padding:5px 9px;border-radius:999px;background:#eaf3ff;color:#2f6fed;font-size:12px;font-weight:800}
.ai-chat{height:260px;overflow:auto;padding:12px;border:1px solid #e5edf8;border-radius:14px;background:rgba(255,255,255,.72);display:flex;flex-direction:column;gap:12px}
.ai-msg{display:flex;align-items:flex-start;gap:9px}
.ai-msg.u{flex-direction:row-reverse}
.ai-avatar{width:34px;height:34px;border-radius:10px;background:#eaf3ff;color:#2f6fed;display:flex;align-items:center;justify-content:center;font-size:12px;font-weight:800;flex-shrink:0}
.ai-msg.u .ai-avatar{background:#f2f6fc;color:#74859f}
.ai-bubble{max-width:min(760px,82%);padding:10px 12px;border-radius:14px;background:#fff;border:1px solid #e5edf8;color:#1b2b44;font-size:13px;line-height:1.75;box-shadow:0 8px 18px rgba(47,111,237,.05)}
.ai-msg.u .ai-bubble{background:#2f6fed;color:#fff;border-color:#2f6fed}
.ai-bubble small{display:block;margin-top:6px;color:#8c9bb0;font-size:11px}
.ai-error{font-size:13px;line-height:1.8;color:#74859f;padding:8px 0}
.ai-error{color:#ef4d63}
.ai-answer{font-size:13px;line-height:1.85;color:#1b2b44}
.ai-answer :deep(p){margin:8px 0}
.ai-answer :deep(ul),.ai-answer :deep(ol){padding-left:20px;margin:8px 0}
.ai-answer :deep(li){margin:4px 0}
.ai-answer :deep(strong){color:#182b47}
.ai-presets{display:flex;gap:8px;flex-wrap:wrap;margin-top:12px}
.ai-input-row{display:grid;grid-template-columns:1fr 88px;gap:10px;margin-top:10px}
.ai-input-row input{width:100%;border:1px solid #dce8f8;border-radius:12px;padding:10px 12px;font-size:13px;color:#1b2b44;outline:none;background:#fff}
.ai-input-row input:focus{border-color:#9bc2ff;box-shadow:0 0 0 3px rgba(47,111,237,.12)}
.ai-input-row input:disabled{background:#f2f6fc;color:#8c9bb0}
.ai-input-row .ai-stop{background:#fff1f2;border-color:#ef4d63;color:#d9364e}
.ai-input-row .ai-stop:hover{background:#ffe5e8}
.summary-panel{display:grid;grid-template-columns:repeat(5,minmax(0,1fr));gap:14px;margin-bottom:16px}
.summary-stat{display:flex;flex-direction:column;justify-content:space-between;min-height:158px;padding:18px 18px 16px;border:1px solid #e5edf8;border-radius:22px;background:linear-gradient(180deg,#ffffff,#f7fbff);box-shadow:0 14px 30px rgba(47,111,237,.08)}
.statement-panel,.flow-panel,.health-panel{background:#ffffff;border:1px solid #e5edf8;border-radius:22px;box-shadow:0 14px 30px rgba(47,111,237,.08)}
.summary-head{display:flex;align-items:center;justify-content:space-between;gap:12px;font-size:14px;color:#617793}
.summary-head b{font-size:12px}
.summary-value{margin-top:10px;font-size:32px;line-height:1;font-weight:800;color:#182b47;letter-spacing:-.02em}
.summary-value small{font-size:16px;color:#74859f;font-weight:600;margin-left:4px}
.summary-sub{margin-top:10px;font-size:13px;font-weight:600}
.summary-spark{width:100%;height:34px;margin-top:8px}
.health-score-detail{display:flex;flex-direction:column;gap:7px;margin-top:12px;padding-top:10px;border-top:1px solid #e5edf8}
.health-score-row{display:grid;grid-template-columns:minmax(0,1fr) auto auto;align-items:center;gap:4px 8px;font-size:12px;color:#617793}
.health-score-row span{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.health-score-row b{font-size:12px;color:#182b47;font-weight:800;white-space:nowrap}
.health-score-row em{font-style:normal;color:#74859f;white-space:nowrap}
.health-score-row small{grid-column:1/-1;display:flex;align-items:center;justify-content:space-between;gap:8px;font-size:11px;color:#8c9bb0}
.health-score-row small i{font-style:normal;font-weight:800;white-space:nowrap}
.overview-main-grid{display:grid;grid-template-columns:1.55fr .95fr;gap:16px;align-items:stretch;min-height:760px}
.statement-panel{padding:0;overflow:hidden;height:100%}
.statement-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:18px 20px;border-bottom:1px solid #e5edf8}
.statement-head h3{font-size:24px;color:#182b47}
.statement-actions{display:flex;gap:8px}
.statement-table-wrap{height:calc(100% - 85px);min-height:675px;overflow:auto}
.statement-table{width:100%;border-collapse:collapse;font-size:13px}
.statement-table thead th{position:sticky;top:0;z-index:1;background:#f3f8ff;color:#74859f;font-weight:700}
.statement-table th,.statement-table td{padding:12px 14px;text-align:right;border-bottom:1px solid #e8eff9}
.statement-table th:first-child,.statement-table td:first-child{text-align:left}
.statement-table th:not(:first-child),.statement-table td:not(:first-child){min-width:104px;white-space:nowrap}
.statement-table tbody tr:hover{background:#f8fbff}
.overview-side-stack{display:grid;grid-template-rows:minmax(0,.45fr) minmax(0,.55fr);gap:16px;height:100%;min-height:760px}
.flow-panel,.health-panel{display:flex;flex-direction:column;padding:22px 22px 20px}
.panel-head{display:flex;align-items:baseline;justify-content:space-between;gap:12px;margin-bottom:14px}
.panel-head h3{font-size:20px;color:#182b47}
.panel-head span{font-size:12px;color:#7f8fa8}
.health-panel{order:0}
.health-status-text{font-weight:900}
.health-hero{display:grid;grid-template-columns:auto minmax(160px,1fr);align-items:end;gap:24px;margin-bottom:18px}
.health-hero strong{font-size:58px;line-height:1;color:#182b47;font-weight:900;letter-spacing:-.02em}
.health-hero small{margin-left:5px;font-size:16px;color:#74859f;font-weight:800}
.health-hero p{margin-top:8px;font-size:13px;color:#617793;font-weight:700}
.health-status-green .health-status-text,.health-status-green .health-hero strong,.health-status-green .health-hero p{color:#16a34a}
.health-status-yellow .health-status-text,.health-status-yellow .health-hero strong,.health-status-yellow .health-hero p{color:#d97706}
.health-status-red .health-status-text,.health-status-red .health-hero strong,.health-status-red .health-hero p{color:#ef4d63}
.health-spark{width:100%;height:82px}
.chart-flow{flex:1;min-height:300px;border-radius:16px;background:linear-gradient(180deg,#ffffff,#f7fbff);border:1px solid #e5edf8}
.flow-diagram{position:relative;min-height:280px;border-radius:18px;background:linear-gradient(180deg,#ffffff,#f7fbff);border:1px solid #e5edf8;overflow:hidden}
.flow-svg{position:absolute;inset:0;width:100%;height:100%}
.flow-branch{fill:none;stroke-linecap:round;stroke-width:var(--branch-width,12px);opacity:.95}
.branch-teal{stroke:#2f6fed}
.branch-sand{stroke:#ffbf72}
.branch-blue{stroke:#7db8ff}
.branch-orange{stroke:#ffb15c}
.branch-green{stroke:#4f9cff}
.branch-red{stroke:#ef4d63}
.flow-node{position:absolute;width:138px;padding:12px 14px;border-radius:18px;background:rgba(255,255,255,.92);border:1px solid rgba(229,237,248,.96);box-shadow:0 10px 22px rgba(47,111,237,.08);backdrop-filter:blur(6px)}
.flow-node span{display:block;font-size:12px;font-weight:700;letter-spacing:.02em;color:#74859f}
.flow-node strong{display:block;margin-top:6px;font-size:27px;line-height:1.05;color:#182b47}
.flow-node small{display:block;margin-top:6px;font-size:12px;color:#8c9bb0}
.node-revenue{left:18px;top:88px}
.node-cost{right:18px;top:20px}
.node-gross{left:236px;top:88px}
.node-expense{right:18px;top:142px}
.node-operating{right:18px;top:206px}
.node-operating.negative strong,.node-operating.negative small{color:#ef4d63}
.legacy-flow-list{display:none}
.flow-list{display:flex;flex-direction:column;gap:14px}
.flow-item{display:flex;flex-direction:column;gap:8px}
.flow-meta{display:flex;align-items:center;justify-content:space-between;gap:12px;font-size:13px;color:#617793}
.flow-meta b{font-size:14px;color:#182b47}
.flow-track{height:16px;border-radius:999px;background:#edf3fb;overflow:hidden}
.flow-track i{display:block;height:100%;border-radius:999px}
.empty-plot{display:flex;align-items:center;justify-content:center;height:238px;border:1px dashed #dce8f8;border-radius:18px;background:#f8fbff;color:#7f8fa8;font-size:13px}
.tone-u,.tone-green{color:#2f6fed}
.tone-d,.tone-red{color:#ef4d63}
.tone-m{color:#74859f}
.tone-teal{background:linear-gradient(90deg,#2f6fed,#65a8ff)}
.tone-blue{background:linear-gradient(90deg,#9bc2ff,#63a8ff)}
.tone-sand{background:linear-gradient(90deg,#ffd9a8,#ffb15c)}
.tone-orange{background:linear-gradient(90deg,#ffc987,#ff9f43)}
.tone-green{background:linear-gradient(90deg,#8fc4ff,#4f9cff)}
.tone-red{background:linear-gradient(90deg,#ff9cad,#ef4d63)}

@media (max-width: 1360px){
  .summary-panel{grid-template-columns:repeat(3,minmax(0,1fr))}
  .overview-main-grid{grid-template-columns:1fr;min-height:0}
  .overview-side-stack{display:flex;min-height:0}
  .statement-table-wrap{height:auto;max-height:820px;min-height:0}
}

@media (max-width: 860px){
  .overview-head{grid-template-columns:1fr;align-items:start;gap:14px}
  .time-greeting{justify-self:stretch;min-width:0}
  .ai-action{width:100%}
  .ai-chat{height:320px}
  .ai-bubble{max-width:86%}
  .ai-input-row{grid-template-columns:1fr}
  .summary-panel{grid-template-columns:repeat(2,minmax(0,1fr))}
  .statement-head,.panel-head{flex-direction:column;align-items:flex-start}
  .health-hero{grid-template-columns:1fr;align-items:start}
  .health-spark{height:64px}
  .chart-flow{height:260px;min-height:260px;flex:none}
  .flow-diagram{min-height:400px}
  .flow-node{width:calc(100% - 32px)}
  .node-revenue{left:16px;top:18px}
  .node-cost{left:16px;right:auto;top:94px}
  .node-gross{left:16px;top:170px}
  .node-expense{left:16px;right:auto;top:246px}
  .node-operating{left:16px;right:auto;top:322px}
}

@media (max-width: 560px){
  .summary-panel{grid-template-columns:1fr}
}
</style>
