<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { fmtMoney, fmtNum, fmtPct, getCashFlow, moneyUnit } from '../api'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const error = ref('')
const expandedCategories = ref({})
const detailMonth = ref('all')
const detailCompany = ref('all')
const detailCategory = ref('all')
const detailPage = ref(1)
const detailPageSize = ref(20)

const DETAIL_PAGE_SIZES = [20, 30, 50, 100]

const maxOutflow = computed(() => {
  const rows = data.value?.categories || []
  return [...rows].sort((a, b) => Number(b.payment || 0) - Number(a.payment || 0))[0]
})

const bestNetItem = computed(() => {
  const rows = data.value?.items || []
  return [...rows].sort((a, b) => Number(b.net || 0) - Number(a.net || 0))[0]
})

const cashflowGroups = computed(() => {
  const currentCategories = data.value?.categories || []
  const ytdCategories = data.value?.ytd?.categories || []
  const currentCategoryMap = new Map(currentCategories.map((item) => [item.name, item]))
  const ytdCategoryMap = new Map(ytdCategories.map((item) => [item.name, item]))
  const currentItems = data.value?.items || []
  const ytdItems = data.value?.ytd?.items || []
  const currentItemMap = new Map(currentItems.map((item) => [`${item.category}\u0000${item.name}`, item]))
  const ytdItemMap = new Map(ytdItems.map((item) => [`${item.category}\u0000${item.name}`, item]))
  const itemNamesByCategory = new Map()

  for (const item of [...currentItems, ...ytdItems]) {
    const categoryName = item.category || '未分类'
    const itemNames = itemNamesByCategory.get(categoryName) || []
    if (!itemNames.includes(item.name)) itemNames.push(item.name)
    itemNamesByCategory.set(categoryName, itemNames)
  }

  const categoryNames = [...new Set([
    ...currentCategories.map((item) => item.name),
    ...ytdCategories.map((item) => item.name),
    ...currentItems.map((item) => item.category || '未分类'),
    ...ytdItems.map((item) => item.category || '未分类')
  ])]

  return categoryNames.map((name) => {
    const category = currentCategoryMap.get(name) || { name, income: 0, payment: 0, net: 0 }
    return {
      ...category,
      currentAmount: Number(category.net || 0),
      ytdAmount: Number(ytdCategoryMap.get(name)?.net || 0),
      items: (itemNamesByCategory.get(name) || []).map((itemName) => {
        const key = `${name}\u0000${itemName}`
        const item = currentItemMap.get(key) || { name: itemName, category: name, income: 0, payment: 0, net: 0 }
        return { ...item, ytdAmount: Number(ytdItemMap.get(key)?.net || 0) }
      })
    }
  }).filter((category) => category.items.length || category.currentAmount || category.ytdAmount)
})

const detailMonthOptions = computed(() => uniqueOptions((data.value?.rows || []).map((row) => normalizeMonth(row.month))))
const detailCompanyOptions = computed(() => uniqueOptions((data.value?.rows || []).map((row) => row.company)))
const detailCategoryOptions = computed(() => uniqueOptions((data.value?.rows || []).map((row) => row.category)))

const filteredDetailRows = computed(() => {
  return (data.value?.rows || []).filter((row) => {
    const monthMatched = detailMonth.value === 'all' || normalizeMonth(row.month) === detailMonth.value
    const companyMatched = detailCompany.value === 'all' || row.company === detailCompany.value
    const categoryMatched = detailCategory.value === 'all' || row.category === detailCategory.value
    return monthMatched && companyMatched && categoryMatched
  })
})

const detailTotalPages = computed(() => Math.max(1, Math.ceil(filteredDetailRows.value.length / detailPageSize.value)))
const pagedDetailRows = computed(() => {
  const start = (detailPage.value - 1) * detailPageSize.value
  return filteredDetailRows.value.slice(start, start + detailPageSize.value)
})
const detailPageStart = computed(() => filteredDetailRows.value.length ? (detailPage.value - 1) * detailPageSize.value + 1 : 0)
const detailPageEnd = computed(() => Math.min(detailPage.value * detailPageSize.value, filteredDetailRows.value.length))

function normalizeMonth(value) {
  const text = String(value || '').trim()
  if (/^\d{6}$/.test(text)) return `${text.slice(0, 4)}-${text.slice(4, 6)}`
  return text.slice(0, 7)
}

function uniqueOptions(values) {
  return [...new Set(values.map((value) => String(value || '').trim()).filter(Boolean))].sort()
}

function money(value) {
  return fmtMoney(value, props.unit)
}

function unitLabel() {
  return moneyUnit(props.unit)
}

function signedMoney(value) {
  const n = Number(value || 0)
  const sign = n > 0 ? '+' : ''
  return sign + money(n)
}

function toggleCategory(name) {
  expandedCategories.value = {
    ...expandedCategories.value,
    [name]: expandedCategories.value[name] === false
  }
}

function isCategoryOpen(name) {
  return expandedCategories.value[name] !== false
}

function prevDetailPage() {
  if (detailPage.value > 1) detailPage.value -= 1
}

function nextDetailPage() {
  if (detailPage.value < detailTotalPages.value) detailPage.value += 1
}

async function load() {
  try {
    error.value = ''
    data.value = await getCashFlow(props.period, props.company)
    const categoryNames = new Set([
      ...(data.value.categories || []).map((category) => category.name),
      ...(data.value.ytd?.categories || []).map((category) => category.name),
      ...(data.value.items || []).map((item) => item.category || '未分类'),
      ...(data.value.ytd?.items || []).map((item) => item.category || '未分类')
    ])
    expandedCategories.value = Object.fromEntries([...categoryNames].map((name) => [name, true]))
  } catch (e) {
    error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  }
}

onMounted(() => {
  load()
})

watch(() => [props.period, props.company], load)
watch([detailMonth, detailCompany, detailCategory, detailPageSize], () => {
  detailPage.value = 1
})
watch(detailTotalPages, (total) => {
  if (detailPage.value > total) detailPage.value = total
})
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="data">
    <div class="cashflow-page">
      <section class="cashflow-title">
        <div>
          <h2>现金流量分析</h2>
          <p>流入按正数、流出按负数展示，并同步查看本年累计</p>
        </div>
        <div class="cashflow-badge">{{ data.summary.rows }} 笔流水</div>
      </section>

      <div class="kpis">
        <div class="kpi">
          <div class="lab">净现金流</div>
          <div class="val" :class="data.summary.net >= 0 ? 'pos' : 'neg'">{{ signedMoney(data.summary.net) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">现金流入 - 现金流出</div>
        </div>
        <div class="kpi">
          <div class="lab">现金流入</div>
          <div class="val">{{ money(data.summary.income) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">收款及其他流入合计</div>
        </div>
        <div class="kpi">
          <div class="lab">现金流出</div>
          <div class="val">{{ money(data.summary.payment) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">付款及其他流出合计</div>
        </div>
        <div class="kpi">
          <div class="lab">收付比</div>
          <div class="val">{{ fmtPct(data.summary.receiptPaymentRatio) }}</div>
          <span class="chip" :class="data.summary.receiptPaymentRatio >= 1 ? 'u' : 'd'">{{ data.summary.receiptPaymentRatio >= 1 ? '流入覆盖' : '流出承压' }}</span>
        </div>
        <div class="kpi">
          <div class="lab">经营净现金流</div>
          <div class="val" :class="data.summary.operatingNet >= 0 ? 'pos' : 'neg'">{{ signedMoney(data.summary.operatingNet) }}<small>{{ unitLabel() }}</small></div>
          <div class="sub">现金流量大类含“经营”</div>
        </div>
        <div class="kpi">
          <div class="lab">主要流出类别</div>
          <div class="val cashflow-text">{{ maxOutflow?.name || '-' }}</div>
          <div class="sub">流出 {{ money(maxOutflow?.payment || 0) }} {{ unitLabel() }}</div>
        </div>
      </div>

      <div class="row">
        <div class="card">
          <h3>现金流项目 Top</h3>
          <div class="hint">现金流量大类为一级项目，现金流量明细为二级项目；历史倒置记录已按标准现金流项目归位。本年累计期间 {{ data.ytd.start }} 至 {{ data.ytd.end }}</div>
          <table class="cashflow-tree-table">
            <thead>
              <tr><th>一级项目（现金流量大类）/ 二级项目（现金流量明细）</th><th>本期发生额({{ unitLabel() }})</th><th>本年累计({{ unitLabel() }})</th></tr>
            </thead>
            <tbody>
              <template v-for="group in cashflowGroups" :key="group.name">
                <tr class="cashflow-tree-parent" data-tree-level="1" @click="toggleCategory(group.name)">
                  <td>
                    <button class="row-toggle" :class="{ closed: !isCategoryOpen(group.name) }" type="button">⌃</button>
                    <strong>{{ group.name }}</strong>
                    <span class="cashflow-count">{{ group.items.length }} 项</span>
                  </td>
                  <td :class="group.currentAmount >= 0 ? 'pos' : 'neg'">{{ signedMoney(group.currentAmount) }}</td>
                  <td :class="group.ytdAmount >= 0 ? 'pos' : 'neg'">{{ signedMoney(group.ytdAmount) }}</td>
                </tr>
                <tr
                  v-for="item in group.items"
                  v-show="isCategoryOpen(group.name)"
                  :key="`${group.name}\u0000${item.name}`"
                  class="cashflow-tree-child"
                  data-tree-level="2"
                >
                  <td><span class="cashflow-branch"></span>{{ item.name }}</td>
                  <td :class="item.net >= 0 ? 'pos' : 'neg'">{{ signedMoney(item.net) }}</td>
                  <td :class="item.ytdAmount >= 0 ? 'pos' : 'neg'">{{ signedMoney(item.ytdAmount) }}</td>
                </tr>
              </template>
            </tbody>
          </table>
          <div v-if="bestNetItem" class="cashflow-note">
            本期流入贡献最高：{{ bestNetItem.name }}，{{ signedMoney(bestNetItem.net) }} {{ unitLabel() }}。
          </div>
        </div>
      </div>

      <div class="card">
        <div class="cashflow-detail-head">
          <div>
            <h3>现金流量表</h3>
            <div class="hint">按明细筛选查看现金流水</div>
          </div>
          <div class="cashflow-detail-filters">
            <label>
              <span>月份</span>
              <select v-model="detailMonth" class="sel cashflow-detail-sel">
                <option value="all">全部</option>
                <option v-for="month in detailMonthOptions" :key="month" :value="month">{{ month }}</option>
              </select>
            </label>
            <label>
              <span>公司</span>
              <select v-model="detailCompany" class="sel cashflow-detail-sel">
                <option value="all">全部</option>
                <option v-for="company in detailCompanyOptions" :key="company" :value="company">{{ company }}</option>
              </select>
            </label>
            <label>
              <span>一级项目</span>
              <select v-model="detailCategory" class="sel cashflow-detail-sel">
                <option value="all">全部</option>
                <option v-for="category in detailCategoryOptions" :key="category" :value="category">{{ category }}</option>
              </select>
            </label>
          </div>
        </div>
        <div class="cashflow-table-wrap">
          <table>
            <thead>
              <tr>
                <th>月份</th><th>公司</th><th>一级项目（大类）</th><th>二级项目（明细）</th><th>对方账户</th><th>摘要</th><th>流入({{ unitLabel() }})</th><th>流出({{ unitLabel() }})</th><th>净额({{ unitLabel() }})</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="(row, i) in pagedDetailRows" :key="`${row.month}-${row.company}-${row.category}-${row.item}-${i}`">
                <td>{{ row.month }}</td>
                <td>{{ row.company }}</td>
                <td>{{ row.category }}</td>
                <td>{{ row.item }}</td>
                <td>{{ row.counterparty || '-' }}</td>
                <td class="cashflow-summary">{{ row.summary || '-' }}</td>
                <td>{{ money(row.income) }}</td>
                <td>{{ money(row.payment) }}</td>
                <td :class="row.net >= 0 ? 'pos' : 'neg'">{{ signedMoney(row.net) }}</td>
              </tr>
              <tr v-if="!pagedDetailRows.length">
                <td colspan="9" class="cashflow-empty">暂无匹配流水</td>
              </tr>
            </tbody>
          </table>
        </div>
        <div class="cashflow-pager">
          <div>显示 {{ detailPageStart }}-{{ detailPageEnd }} / 共 {{ filteredDetailRows.length }} 条</div>
          <div class="cashflow-page-controls">
            <label>
              <span>每页</span>
              <select v-model.number="detailPageSize" class="sel cashflow-page-size">
                <option v-for="size in DETAIL_PAGE_SIZES" :key="size" :value="size">{{ size }} 行</option>
              </select>
            </label>
            <button class="btn o sm" type="button" :disabled="detailPage <= 1" @click="prevDetailPage">上一页</button>
            <span class="cashflow-page-index">第 {{ detailPage }} / {{ detailTotalPages }} 页</span>
            <button class="btn o sm" type="button" :disabled="detailPage >= detailTotalPages" @click="nextDetailPage">下一页</button>
          </div>
        </div>
      </div>
    </div>
  </template>
  <div v-else class="loading">正在加载...</div>
</template>

<style scoped>
.cashflow-page{display:flex;flex-direction:column;gap:16px}
.cashflow-title{display:flex;align-items:flex-end;justify-content:space-between;gap:16px}
.cashflow-title h2{font-size:28px;line-height:1.1;margin-bottom:6px}
.cashflow-title p{font-size:13px;color:var(--mut)}
.cashflow-badge{border:1px solid var(--line);background:var(--surface-raised);border-radius:999px;padding:8px 13px;color:var(--text-muted);font-size:12px;font-weight:700;white-space:nowrap}
.cashflow-text{font-size:22px;line-height:1.2;letter-spacing:0}
.cashflow-note{margin-top:12px;padding:10px 12px;border-radius:10px;background:var(--surface-raised);color:var(--text-muted);font-size:12px}
.cashflow-tree-table th:first-child,.cashflow-tree-table td:first-child{text-align:left}
.cashflow-tree-parent{background:var(--surface-raised);cursor:pointer}
.cashflow-tree-parent:hover{background:var(--surface-hover)}
.cashflow-tree-parent td{font-weight:800;border-top:1px solid var(--border-subtle)}
.cashflow-tree-parent .row-toggle{display:inline-flex;align-items:center;justify-content:center;width:18px;height:18px;margin-right:8px;border-radius:6px;background:var(--surface-panel);border:1px solid var(--border-subtle);color:var(--accent);transition:transform .16s}
.cashflow-tree-parent .row-toggle.closed{transform:rotate(180deg)}
.cashflow-count{display:inline-flex;margin-left:8px;padding:2px 7px;border-radius:999px;background:var(--accent-finance-soft);color:var(--text-muted);font-size:11px;font-weight:700}
.cashflow-tree-child td:first-child{padding-left:38px;color:var(--accent-finance)}
.cashflow-tree-child:hover{background:var(--surface-hover)}
.cashflow-branch{display:inline-block;width:16px;height:12px;margin-right:8px;border-left:1px solid var(--border-strong);border-bottom:1px solid var(--border-strong);border-bottom-left-radius:5px;vertical-align:2px}
.cashflow-detail-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;margin-bottom:8px}
.cashflow-detail-filters{display:flex;align-items:flex-end;justify-content:flex-end;gap:10px;flex-wrap:wrap}
.cashflow-detail-filters label{display:flex;flex-direction:column;gap:5px;font-size:12px;color:var(--text-muted);font-weight:700}
.cashflow-detail-sel{min-width:132px;padding:8px 11px;font-size:13px}
.cashflow-table-wrap{overflow:auto;max-height:430px}
.cashflow-table-wrap table{min-width:1180px}
.cashflow-table-wrap th{position:sticky;top:0;z-index:1}
.cashflow-summary{max-width:360px;text-align:left;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:var(--text-muted)}
.cashflow-empty{text-align:center!important;color:var(--text-muted);padding:24px 12px!important}
.cashflow-pager{display:flex;align-items:center;justify-content:space-between;gap:14px;padding-top:14px;color:var(--text-muted);font-size:12px}
.cashflow-page-controls{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}
.cashflow-page-controls label{display:flex;align-items:center;gap:6px;font-weight:700}
.cashflow-page-size{min-width:92px;padding:7px 10px;font-size:12px}
.cashflow-page-index{font-weight:700;color:var(--text-strong);white-space:nowrap}
@container page-content (max-width: 900px){
  .cashflow-title{align-items:flex-start;flex-direction:column}
  .cashflow-detail-head{flex-direction:column}
  .cashflow-detail-filters{width:100%;justify-content:flex-start}
  .cashflow-pager{align-items:flex-start;flex-direction:column}
  .cashflow-page-controls{justify-content:flex-start}
}
</style>
