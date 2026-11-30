<script setup>
import { computed, defineAsyncComponent, nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import { changePassword, clearStoredSession, getCompanies, getInventoryPeriods, getPeriods, getStoredUser, getWarehouses, logout, storeSession } from './api'
import Ai from './views/Ai.vue'
import Login from './views/Login.vue'
import ReportCenter from './views/ReportCenter.vue'
import PandaAssistant from './components/PandaAssistant.vue'
const Accounts = defineAsyncComponent(() => import('./views/Accounts.vue'))
const BudgetApprove = defineAsyncComponent(() => import('./views/BudgetApprove.vue'))
const BudgetCompose = defineAsyncComponent(() => import('./views/BudgetCompose.vue'))
const BudgetFill = defineAsyncComponent(() => import('./views/BudgetFill.vue'))
const CashFlow = defineAsyncComponent(() => import('./views/CashFlow.vue'))
const Cvp = defineAsyncComponent(() => import('./views/Cvp.vue'))
const DetailQuery = defineAsyncComponent(() => import('./views/DetailQuery.vue'))
const BomManagement = defineAsyncComponent(() => import('./views/BomManagement.vue'))
const Inventory = defineAsyncComponent(() => import('./views/Inventory.vue'))
const DataLogicGuide = defineAsyncComponent(() => import('./views/DataLogicGuide.vue'))
const LlmConfig = defineAsyncComponent(() => import('./views/LlmConfig.vue'))
const OutsourcingPayment = defineAsyncComponent(() => import('./views/OutsourcingPayment.vue'))
const PurchaseAnalysis = defineAsyncComponent(() => import('./views/PurchaseAnalysis.vue'))
const Production = defineAsyncComponent(() => import('./views/Production.vue'))
const Overview = defineAsyncComponent(() => import('./views/OverviewMetrics.vue'))
const SalesAnalysis = defineAsyncComponent(() => import('./views/SalesAnalysis.vue'))
const SkuProfitability = defineAsyncComponent(() => import('./views/SkuProfitability.vue'))
const DataQuality = defineAsyncComponent(() => import('./views/DataQuality.vue'))
const Monitoring = defineAsyncComponent(() => import('./views/Monitoring.vue'))
const DatabaseBackup = defineAsyncComponent(() => import('./views/DatabaseBackup.vue'))

const user = ref(getStoredUser())
const menuOpen = ref(false)
const mobileNavOpen = ref(false)
const mobileFiltersOpen = ref(false)
const passwordDialog = ref(false)
const passwordSaving = ref(false)
const passwordError = ref('')
const passwordForm = ref({ current: '', next: '', confirm: '' })
const periods = ref([])
const inventoryPeriods = ref([])
const companies = ref([])
const warehouses = ref([])
const selectedYears = ref([])
const selectedMonths = ref([])
const yearMenuOpen = ref(false)
const monthMenuOpen = ref(false)
const months = Array.from({ length: 12 }, (_, index) => String(index + 1).padStart(2, '0'))
const period = computed({
  get() {
    if (!selectedYears.value.length || !selectedMonths.value.length) return 'none'
    if (selectedYears.value.length === years.value.length && selectedMonths.value.length === months.length) return 'all'
    return selectedYears.value.flatMap((year) => selectedMonths.value.map((month) => `${year}-${month}`)).join(',')
  },
  set(value) {
    if (!value || value === 'all') {
      selectedYears.value = [...years.value]
      selectedMonths.value = [...months]
      return
    }
    if (value === 'none') {
      selectedYears.value = []
      selectedMonths.value = []
      return
    }
    const requested = String(value).split(',').map((item) => item.trim()).filter(Boolean)
    const requestedYears = [...new Set(requested.map((item) => item.slice(0, 4)).filter((item) => /^\d{4}$/.test(item)))]
    const orderedYears = years.value.filter((item) => requestedYears.includes(item))
    selectedYears.value = orderedYears
    const requestedMonths = [...new Set(requested
      .filter((item) => /^\d{4}-\d{2}$/.test(item))
      .map((item) => item.slice(5))
      .filter((item) => months.includes(item)))]
    const orderedMonths = months.filter((item) => requestedMonths.includes(item))
    selectedMonths.value = orderedMonths.length ? orderedMonths : [...months]
  }
})
const company = ref('all')
const warehouse = ref('all')
const storedUnit = localStorage.getItem('amountUnit')
const unit = ref(storedUnit === 'yuan' || storedUnit === 'wan' ? storedUnit : 'wan')
const storedTheme = localStorage.getItem('uiTheme')
const themeMode = ref(storedTheme === 'light' ? 'light' : 'dark')
const ready = ref(false)
const drill = ref(null)
const moduleDataVersions = ref({})

const themeLabel = computed(() => themeMode.value === 'dark' ? '护眼亮色' : '深色模式')

function applyTheme(mode) {
  const nextTheme = mode === 'light' ? 'light' : 'dark'
  themeMode.value = nextTheme
  localStorage.setItem('uiTheme', nextTheme)
  document.documentElement.dataset.theme = nextTheme
  window.dispatchEvent(new CustomEvent('theme-change', { detail: { theme: nextTheme } }))
}

function toggleTheme() {
  applyTheme(themeMode.value === 'dark' ? 'light' : 'dark')
}

const groups = [
  {
    title: '经营分析',
    items: [
      { key: 'overview', permission: 'overview', icon: '⌘', name: '经营概览', comp: Overview, period: true },
      { key: 'cashflow', permission: 'overview', icon: '≋', name: '现金流量', comp: CashFlow, period: true },
      { key: 'inv', permission: 'inv', icon: '◫', name: '库存分析', comp: Inventory, period: true, dim: 'warehouse' },
      { key: 'cvp', permission: 'cvp', icon: '△', name: '本量利分析', comp: Cvp, period: true },
      { key: 'sales-analysis', permission: 'overview', icon: '↗', name: '销售分析', comp: SalesAnalysis, period: true },
      { key: 'sku-profitability', permission: 'overview', icon: '◇', name: 'SKU 盈利', comp: SkuProfitability, period: true },
      { key: 'bom', permission: 'detailview', icon: '料', name: 'BOM 核价基础', badge: '开发中', comp: BomManagement },
      { key: 'prod', permission: 'prod', icon: '▣', name: '生产成本', comp: Production, period: true },
      { key: 'outsourcing-payment', permission: 'outsourcing', icon: '￥', name: '委外付款', comp: OutsourcingPayment, period: true },
      { key: 'purchase-analysis', permission: 'outsourcing', icon: '购', name: '采购分析', comp: PurchaseAnalysis, period: true },
      { key: 'ai', permission: 'ai', icon: '✦', name: 'AI 分析', comp: Ai, period: true },
      { key: 'report', permission: 'ai', icon: '☰', name: '报告中心', comp: ReportCenter, period: true }
    ]
  },
  {
    title: '数据导入导出',
    items: [
      { key: 'detail-query', permission: 'detailview', icon: '≣', name: '明细查询', comp: DetailQuery, children: [
        { key: 'detail-dim', permission: 'detailview', icon: '◇', name: '维度表库', comp: DetailQuery, props: { tableType: 'dim' } },
        { key: 'detail-fact', permission: 'detailview', icon: '▤', name: '事实表库', comp: DetailQuery, props: { tableType: 'fact' } }
      ] }
    ]
  },
  {
    title: '预算管理',
    items: [
      { key: 'budget-compose', permission: 'budget', icon: '◧', name: '预算编制', comp: BudgetCompose },
      { key: 'budget-fill', permission: 'budget', icon: '✎', name: '预算填报', comp: BudgetFill },
      { key: 'budget-approve', permission: 'budget', icon: '✓', name: '预算审批', comp: BudgetApprove }
    ]
  },
  {
    title: '系统设置',
    items: [
      { key: 'acct', permission: 'acct', icon: '◉', name: '账号设置', comp: Accounts },
      { key: 'data-logic', permission: 'acct', icon: '册', name: '取值逻辑说明', comp: DataLogicGuide },
      { key: 'data-quality', permission: 'acct', icon: '◆', name: '数据质量', comp: DataQuality },
      { key: 'monitoring', permission: 'acct', icon: '◌', name: '运行监控', comp: Monitoring },
      { key: 'database-backup', permission: 'acct', icon: '▣', name: '数据库备份', comp: DatabaseBackup },
      { key: 'llm', permission: 'llm', icon: '◈', name: '模型配置', comp: LlmConfig }
    ]
  }
]

function canAccess(permission) {
  const modules = user.value?.modules || ''
  return modules === 'ALL' || modules.split(',').map((item) => item.trim()).includes(permission)
}

function scopeAllows(item) {
  const scope = (user.value?.data_scope || '').trim()
  if (scope.includes('全部厂区') && scope.includes('全部事业部')) return true
  if (scope === '仅查看汇总') return item.key === 'overview'
  if (companies.value.includes(scope)) {
    return ['overview', 'cashflow', 'cvp', 'sales-analysis', 'sku-profitability', 'budget-compose', 'budget-fill', 'budget-approve', 'ai', 'report'].includes(item.key)
  }
  if (scope.endsWith('厂区')) return ['outsourcing-payment', 'purchase-analysis', 'ai', 'report'].includes(item.key)
  return false
}

const canUseAi = computed(() => canAccess('ai') && scopeAllows({ key: 'ai' }))
const visibleGroups = computed(() => groups
  .map((group) => ({ ...group, items: group.items.filter((item) => canAccess(item.permission || item.key) && scopeAllows(item)) }))
  .filter((group) => group.items.length))
const allItems = computed(() => visibleGroups.value.flatMap((group) => group.items.flatMap((item) => [item, ...(item.children || [])])))
const active = ref(new URLSearchParams(location.search).get('m') || 'overview')
if (active.value === 'material-prices') { active.value = 'detail-dim'; drill.value = { module: 'detail-dim', table: 'dim_material_unit_price' } }
const moduleViewStates = new Map()
const open = ref(Object.fromEntries(groups.map((group) => [group.title, true])))

const cur = computed(() => allItems.value.find((item) => item.key === active.value) || allItems.value[0] || groups[0].items[0])
const years = computed(() => [...new Set(periods.value.map((item) => item.slice(0, 4)))].sort().reverse())
const inventoryYears = computed(() => [...new Set(inventoryPeriods.value.map((item) => item.slice(0, 4)))].sort().reverse())
const dateYears = computed(() => cur.value?.key === 'inv' ? inventoryYears.value : years.value)
const allYearsSelected = computed(() => dateYears.value.length > 0 && selectedYears.value.length === dateYears.value.length)
const allMonthsSelected = computed(() => cur.value?.key !== 'inv' && selectedMonths.value.length === months.length)
const yearSelectionLabel = computed(() => {
  if (!selectedYears.value.length) return '未选年份'
  if (cur.value?.key !== 'inv' && allYearsSelected.value) return '全部年份'
  return selectedYears.value.join('、')
})
const monthSelectionLabel = computed(() => {
  if (!selectedMonths.value.length) return '未选月份'
  if (allMonthsSelected.value) return '全部月份'
  if (selectedMonths.value.length <= 3) return selectedMonths.value.map((item) => `${item}月`).join('、')
  return `已选 ${selectedMonths.value.length} 个月`
})
const avatar = computed(() => (user.value?.display_name || '?')[0])

function inventoryMonthAvailable(month, selectedYear = selectedYears.value[0]) {
  return Boolean(selectedYear) && inventoryPeriods.value.includes(`${selectedYear}-${month}`)
}

function selectInventoryPeriod(preferredPeriod = '') {
  const selectedPeriod = selectedYears.value.length === 1 && selectedMonths.value.length === 1
    ? `${selectedYears.value[0]}-${selectedMonths.value[0]}`
    : ''
  const target = inventoryPeriods.value.includes(preferredPeriod)
    ? preferredPeriod
    : inventoryPeriods.value.includes(selectedPeriod)
      ? selectedPeriod
      : inventoryPeriods.value[0]
  if (!target) {
    selectedYears.value = []
    selectedMonths.value = []
    return
  }
  selectedYears.value = [target.slice(0, 4)]
  selectedMonths.value = [target.slice(5)]
}

function isYearSelected(year) {
  return selectedYears.value.includes(year)
}

function selectAllYears() {
  if (cur.value?.key === 'inv') {
    selectInventoryPeriod()
    yearMenuOpen.value = false
    return
  }
  selectedYears.value = allYearsSelected.value ? [] : [...years.value]
}

function selectAllMonths() {
  if (cur.value?.key === 'inv') {
    selectInventoryPeriod()
    monthMenuOpen.value = false
    return
  }
  selectedMonths.value = allMonthsSelected.value ? [] : [...months]
}

function closeDateMenus() {
  yearMenuOpen.value = false
  monthMenuOpen.value = false
}

function toggleYearMenu() {
  monthMenuOpen.value = false
  yearMenuOpen.value = !yearMenuOpen.value
}

function toggleMonthMenu() {
  yearMenuOpen.value = false
  monthMenuOpen.value = !monthMenuOpen.value
}

function toggleYear(year) {
  if (cur.value?.key === 'inv') {
    const latestForYear = inventoryPeriods.value.find((item) => item.startsWith(`${year}-`))
    selectInventoryPeriod(latestForYear)
    yearMenuOpen.value = false
    return
  }
  const next = new Set(selectedYears.value)
  if (next.has(year)) next.delete(year)
  else next.add(year)
  selectedYears.value = years.value.filter((item) => next.has(item))
}

function isMonthSelected(month) {
  return selectedMonths.value.includes(month)
}

function toggleMonth(month) {
  if (cur.value?.key === 'inv') {
    if (!inventoryMonthAvailable(month)) return
    selectedMonths.value = [month]
    monthMenuOpen.value = false
    return
  }
  const next = new Set(selectedMonths.value)
  if (next.has(month)) next.delete(month)
  else next.add(month)
  selectedMonths.value = months.filter((item) => next.has(item))
}

function validPeriodSelection(value) {
  if (value === 'all' || value === 'none') return true
  const values = String(value || '').split(',').filter(Boolean)
  return values.length > 0 && values.every((item) => /^\d{4}(-\d{2})?$/.test(item))
}

async function onLogin(session) {
  storeSession(session.user)
  user.value = session.user
  menuOpen.value = false
  mobileNavOpen.value = false
  mobileFiltersOpen.value = false
  moduleViewStates.clear()
  await loadLookups()
}

function clearSession() {
  menuOpen.value = false
  mobileNavOpen.value = false
  mobileFiltersOpen.value = false
  moduleViewStates.clear()
  user.value = null
  clearStoredSession()
}

async function signOut() {
  try { await logout() } catch { /* session may already be expired */ }
  clearSession()
}

function openPasswordDialog() {
  menuOpen.value = false
  passwordError.value = ''
  passwordForm.value = { current: '', next: '', confirm: '' }
  passwordDialog.value = true
}

async function submitPasswordChange() {
  passwordError.value = ''
  if (passwordForm.value.next.length < 8) { passwordError.value = '新密码至少需要 8 个字符'; return }
  if (passwordForm.value.next !== passwordForm.value.confirm) { passwordError.value = '两次输入的新密码不一致'; return }
  passwordSaving.value = true
  try {
    await changePassword(passwordForm.value.current, passwordForm.value.next)
    passwordDialog.value = false
    clearSession()
  } catch (error) {
    passwordError.value = error?.response?.data?.message || '密码修改失败'
  } finally {
    passwordSaving.value = false
  }
}

function toggleGroup(title) {
  open.value[title] = !open.value[title]
}

function openAccountSettings() {
  const item = allItems.value.find((candidate) => candidate.key === 'acct')
  if (item) activateItem(item)
  menuOpen.value = false
  mobileNavOpen.value = false
  mobileFiltersOpen.value = false
}

function rememberActiveView() {
  moduleViewStates.set(active.value, {
    selectedYears: [...selectedYears.value],
    selectedMonths: [...selectedMonths.value],
    company: company.value,
    warehouse: warehouse.value,
    scrollTop: window.scrollY
  })
}

function activateItem(item, overrides = {}) {
  const targetKey = item?.key
  if (!targetKey) return
  const changed = targetKey !== active.value
  if (changed) rememberActiveView()
  const saved = moduleViewStates.get(targetKey)
  active.value = targetKey

  if (saved) {
    selectedYears.value = [...saved.selectedYears]
    selectedMonths.value = [...saved.selectedMonths]
    company.value = saved.company
    warehouse.value = saved.warehouse
  } else if (item.key === 'inv') {
    selectInventoryPeriod()
  } else if (item.key === 'cashflow' || item.key === 'sales-analysis' || item.key === 'sku-profitability') {
    period.value = 'all'
  }

  if (overrides.period && validPeriodSelection(overrides.period)) period.value = overrides.period
  if (overrides.company) company.value = overrides.company
  if (overrides.warehouse) warehouse.value = overrides.warehouse

  if (changed) {
    nextTick(() => window.scrollTo({
      top: saved?.scrollTop || 0,
      left: 0,
      behavior: 'auto'
    }))
  }
}

function selectItem(item) {
  drill.value = null
  activateItem(item)
  mobileNavOpen.value = false
  mobileFiltersOpen.value = false
}

function invalidateCachedDataViews() {
  const next = { ...moduleDataVersions.value }
  for (const item of allItems.value) {
    if (item.key === active.value) continue
    next[item.key] = (next[item.key] || 0) + 1
  }
  moduleDataVersions.value = next
}

function navigateFromInsight(target) {
  const item = allItems.value.find((candidate) => candidate.key === target?.module)
  if (!item) return
  drill.value = { module: item.key, ...(target.params || {}), nonce: Date.now() }
  activateItem(item, {
    period: target.period,
    company: target.company,
    warehouse: target.params?.warehouse
  })
  history.replaceState(null, '', `${location.pathname}?m=${encodeURIComponent(item.key)}`)
  mobileNavOpen.value = false
  mobileFiltersOpen.value = false
}

function changeUnit() {
  localStorage.setItem('amountUnit', unit.value)
}

async function loadLookups() {
  ready.value = false
  try {
    periods.value = await getPeriods()
    if (periods.value.length) period.value = periods.value[0]
    if (active.value === 'cashflow' || active.value === 'sales-analysis') period.value = 'all'
  } catch {
    periods.value = []
  }

  try {
    companies.value = await getCompanies()
    const scopedCompany = user.value?.data_scope || ''
    if (companies.value.includes(scopedCompany)) company.value = scopedCompany
    else if (company.value !== 'all' && !companies.value.includes(company.value)) company.value = 'all'
  } catch {
    companies.value = []
  }

  try {
    warehouses.value = await getWarehouses()
  } catch {
    warehouses.value = []
  }

  try {
    inventoryPeriods.value = await getInventoryPeriods()
    if (active.value === 'inv') selectInventoryPeriod()
  } catch {
    inventoryPeriods.value = []
  }

  ready.value = true
}

onMounted(async () => {
  applyTheme(themeMode.value)
  window.addEventListener('auth-expired', clearSession)
  window.addEventListener('click', closeDateMenus)
  window.addEventListener('resize', closeMobilePanelsOnDesktop)
  if (user.value) await loadLookups()
  else ready.value = true
})
onBeforeUnmount(() => {
  window.removeEventListener('auth-expired', clearSession)
  window.removeEventListener('click', closeDateMenus)
  window.removeEventListener('resize', closeMobilePanelsOnDesktop)
})

function closeMobilePanelsOnDesktop() {
  if (window.innerWidth > 720) {
    mobileNavOpen.value = false
    mobileFiltersOpen.value = false
  }
}
</script>

<template>
  <Login v-if="!user" @login="onLogin" />

  <div v-else class="app app-shell">
    <header class="top top-light">
      <div class="brand brand-light top-brand">
        <div class="brand-copy">
          <strong>经营管理驾驶舱</strong>
          <small>经营分析平台</small>
        </div>
      </div>

        <div class="mobile-header-actions">
          <button
            type="button"
            class="mobile-header-btn"
            :class="{ on: mobileNavOpen }"
            :aria-expanded="mobileNavOpen"
            aria-label="打开功能菜单"
            @click.stop="mobileNavOpen = !mobileNavOpen"
          ><span aria-hidden="true">☰</span>菜单</button>
          <button
            type="button"
            class="mobile-header-btn"
            :class="{ on: mobileFiltersOpen }"
            :aria-expanded="mobileFiltersOpen"
            aria-label="打开筛选条件"
            @click.stop="mobileFiltersOpen = !mobileFiltersOpen"
          ><span aria-hidden="true">⌁</span>筛选</button>
        </div>

        <div class="sp"></div>

        <button type="button" class="theme-toggle" :aria-label="`切换到${themeLabel}`" :title="`切换到${themeLabel}`" @click="toggleTheme">
          <span class="theme-toggle-mark" aria-hidden="true">{{ themeMode === 'dark' ? '☼' : '◐' }}</span>
          <span class="theme-toggle-text">{{ themeMode === 'dark' ? '护眼亮色' : '深色模式' }}</span>
        </button>

        <div class="toolbar-shell" :class="{ 'mobile-open': mobileFiltersOpen }">
          <div class="toolbar-field">
            <label>单位</label>
            <select v-model="unit" class="sel shell-sel unit-sel" @change="changeUnit">
              <option value="wan">万元</option>
              <option value="yuan">元</option>
            </select>
          </div>

          <template v-if="cur.period">
            <div class="toolbar-field">
              <label>年份</label>
              <div class="year-multi" @click.stop>
                <button
                  type="button"
                  class="year-trigger shell-sel"
                  :class="{ open: yearMenuOpen }"
                  :aria-expanded="yearMenuOpen"
                  @click="toggleYearMenu"
                >
                  <span>{{ yearSelectionLabel }}</span>
                  <i>⌄</i>
                </button>
                <div v-if="yearMenuOpen" class="year-menu">
                  <button v-if="cur.key !== 'inv'" type="button" class="year-option" :class="{ on: allYearsSelected }" @click="selectAllYears">
                    <span class="slice-check" :class="{ checked: allYearsSelected }">{{ allYearsSelected ? '✓' : '' }}</span>
                    <b>全部年份</b>
                  </button>
                  <button v-for="year in dateYears" :key="year" type="button" class="year-option" :class="{ on: isYearSelected(year) }" @click="toggleYear(year)">
                    <span class="slice-check" :class="{ checked: isYearSelected(year) }">{{ isYearSelected(year) ? '✓' : '' }}</span>
                    <b>{{ year }} 年</b>
                    <small>{{ cur.key === 'inv' ? '单选' : '可多选' }}</small>
                  </button>
                </div>
              </div>
            </div>

            <div class="toolbar-field">
              <label>月份</label>
              <div class="month-multi" @click.stop>
                <button
                  type="button"
                  class="month-trigger shell-sel"
                  :class="{ open: monthMenuOpen }"
                  :aria-expanded="monthMenuOpen"
                  @click="toggleMonthMenu"
                >
                  <span>{{ monthSelectionLabel }}</span>
                  <i>⌄</i>
                </button>
                <div v-if="monthMenuOpen" class="month-menu">
                  <button v-if="cur.key !== 'inv'" type="button" class="month-option month-option-all" :class="{ on: allMonthsSelected }" @click="selectAllMonths">
                    <span class="slice-check" :class="{ checked: allMonthsSelected }">{{ allMonthsSelected ? '✓' : '' }}</span>
                    <b>全部月份</b>
                  </button>
                  <div class="month-options-grid">
                    <button
                      v-for="month in months"
                      :key="month"
                      type="button"
                      class="month-option"
                      :class="{ on: isMonthSelected(month) }"
                      :disabled="cur.key === 'inv' && !inventoryMonthAvailable(month)"
                      @click="toggleMonth(month)"
                    >
                      <span class="slice-check" :class="{ checked: isMonthSelected(month) }">{{ isMonthSelected(month) ? '✓' : '' }}</span>
                      <b>{{ month }} 月</b>
                    </button>
                  </div>
                </div>
              </div>
            </div>

            <div class="toolbar-field">
              <label>{{ cur.dim === 'warehouse' ? '仓库' : '公司' }}</label>
              <select v-if="cur.dim === 'warehouse'" v-model="warehouse" class="sel shell-sel">
                <option value="all">全部</option>
                <option v-for="item in warehouses" :key="item" :value="item">{{ item }}</option>
              </select>
              <select v-else v-model="company" class="sel shell-sel">
                <option value="all">全部</option>
                <option v-for="item in companies" :key="item" :value="item">{{ item }}</option>
              </select>
            </div>
          </template>

          <button v-if="canAccess('acct')" class="top-btn ghost" @click="openAccountSettings">账号设置</button>
          <button class="top-btn" @click="signOut">退出</button>

          <div class="user user-light" @click="menuOpen = !menuOpen">
            <div class="ava ava-light">{{ avatar }}</div>
            <div>
              <div class="user-name">{{ user.display_name }}</div>
              <small>{{ user.role }} · {{ user.data_scope || '全部范围' }}</small>
            </div>
          </div>
        </div>
    </header>

    <div class="shell-body">
      <button
        v-if="mobileNavOpen"
        type="button"
        class="mobile-nav-back"
        aria-label="关闭功能菜单"
        @click="mobileNavOpen = false"
      ></button>
      <aside class="side side-light" :class="{ 'mobile-open': mobileNavOpen }">
        <div class="mobile-nav-head">
          <div><strong>功能菜单</strong><small>{{ cur.name }}</small></div>
          <button type="button" aria-label="关闭功能菜单" @click="mobileNavOpen = false">×</button>
        </div>
        <nav class="nav nav-light">
          <div v-for="group in visibleGroups" :key="group.title" class="navgroup">
            <div class="grouphead grouphead-light" @click="toggleGroup(group.title)">
              <span>{{ group.title }}</span>
              <span class="caret" :class="{ closed: !open[group.title] }">⌃</span>
            </div>
            <div v-show="open[group.title]" class="groupitems icon-grid">
              <template v-for="item in group.items" :key="item.key">
                <a :class="{ on: active === item.key }" @click="selectItem(item)">
                  <span class="ic">{{ item.icon }}</span>
                  <span class="navtxt">{{ item.name }}<span v-if="item.badge" class="nav-badge">{{ item.badge }}</span></span>
                  <span v-if="item.children" class="nav-parent-caret">⌄</span>
                </a>
                <a
                  v-for="child in item.children || []"
                  :key="child.key"
                  class="nav-child"
                  :class="{ on: active === child.key }"
                  @click="selectItem(child)"
                >
                  <span class="ic">{{ child.icon }}</span>
                  <span class="navtxt">{{ child.name }}</span>
                </a>
              </template>
            </div>
          </div>
        </nav>

        <div class="foot foot-light">v0.9.0 · 已接 PG 5433</div>
      </aside>

      <div class="main main-light">
      <div class="wrap wrap-light">
        <keep-alive :max="32">
          <component
            :is="cur.comp"
            :key="`${cur.key}:${moduleDataVersions[cur.key] || 0}`"
            v-if="ready"
            :period="period"
            :company="company"
            :warehouse="warehouse"
            :unit="unit"
            :user="user"
            :drill="drill"
            v-bind="cur.props || {}"
            @navigate="navigateFromInsight"
            @data-changed="invalidateCachedDataViews"
          />
        </keep-alive>
        <div v-if="!ready" class="loading">正在初始化...</div>
      </div>
    </div>
    </div>

    <template v-if="menuOpen">
      <div class="umenu-back" @click="menuOpen = false"></div>
      <div class="umenu">
        <div class="umenu-hd">
          <div class="ava sm">{{ avatar }}</div>
          <div>
            <b>{{ user.display_name }}</b>
            <small>{{ user.role }}</small>
          </div>
        </div>
        <div v-if="canAccess('acct')" class="umenu-item" @click="openAccountSettings">账号设置</div>
        <div class="umenu-item" @click="openPasswordDialog">修改密码</div>
        <div class="umenu-item danger" @click="signOut">退出登录</div>
      </div>
    </template>

    <div v-if="passwordDialog" class="password-modal-back" @click.self="passwordDialog = false">
      <div class="password-modal">
        <div class="between">
          <h3>修改密码</h3>
          <button class="btn o sm" @click="passwordDialog = false">关闭</button>
        </div>
        <div class="password-fields">
          <label>当前密码<input v-model="passwordForm.current" type="password" autocomplete="current-password" /></label>
          <label>新密码<input v-model="passwordForm.next" type="password" autocomplete="new-password" placeholder="至少 8 个字符" /></label>
          <label>确认新密码<input v-model="passwordForm.confirm" type="password" autocomplete="new-password" /></label>
        </div>
        <div v-if="passwordError" class="password-error">{{ passwordError }}</div>
        <button class="btn p" style="width:100%;margin-top:14px" :disabled="passwordSaving" @click="submitPasswordChange">
          {{ passwordSaving ? '提交中…' : '修改并重新登录' }}
        </button>
      </div>
    </div>

    <PandaAssistant
      v-if="canUseAi"
      :period="period"
      :company="company"
      :page-name="cur.name"
    />
  </div>
</template>
