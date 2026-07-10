<script setup>
import { computed, defineAsyncComponent, onMounted, ref } from 'vue'
import { getCompanies, getPeriods, getStoredUser, getWarehouses } from './api'
import Ai from './views/Ai.vue'
import Login from './views/Login.vue'
const Accounts = defineAsyncComponent(() => import('./views/Accounts.vue'))
const BudgetApprove = defineAsyncComponent(() => import('./views/BudgetApprove.vue'))
const BudgetCompose = defineAsyncComponent(() => import('./views/BudgetCompose.vue'))
const BudgetFill = defineAsyncComponent(() => import('./views/BudgetFill.vue'))
const CashFlow = defineAsyncComponent(() => import('./views/CashFlow.vue'))
const Cvp = defineAsyncComponent(() => import('./views/Cvp.vue'))
const DetailQuery = defineAsyncComponent(() => import('./views/DetailQuery.vue'))
const Inventory = defineAsyncComponent(() => import('./views/Inventory.vue'))
const LlmConfig = defineAsyncComponent(() => import('./views/LlmConfig.vue'))
const OutsourcingPayment = defineAsyncComponent(() => import('./views/OutsourcingPayment.vue'))
const Production = defineAsyncComponent(() => import('./views/Production.vue'))
const ReportCenter = defineAsyncComponent(() => import('./views/ReportCenter.vue'))
const Overview = defineAsyncComponent(() => import('./views/OverviewMetrics.vue'))
const SkuProfitability = defineAsyncComponent(() => import('./views/SkuProfitability.vue'))
const DataQuality = defineAsyncComponent(() => import('./views/DataQuality.vue'))
const Monitoring = defineAsyncComponent(() => import('./views/Monitoring.vue'))
const DatabaseBackup = defineAsyncComponent(() => import('./views/DatabaseBackup.vue'))

const user = ref(getStoredUser())
const menuOpen = ref(false)
const periods = ref([])
const companies = ref([])
const warehouses = ref([])
const period = ref('all')
const company = ref('all')
const warehouse = ref('all')
const storedUnit = localStorage.getItem('amountUnit')
const unit = ref(storedUnit === 'yuan' || storedUnit === 'wan' ? storedUnit : 'wan')
const ready = ref(false)
const drill = ref(null)

const groups = [
  {
    title: '经营分析',
    items: [
      { key: 'overview', permission: 'overview', icon: '⌘', name: '经营概览', comp: Overview, period: true },
      { key: 'detail-query', permission: 'overview', icon: '≣', name: '明细查询', comp: DetailQuery },
      { key: 'cashflow', permission: 'overview', icon: '≋', name: '现金流量', comp: CashFlow, period: true },
      { key: 'inv', permission: 'inv', icon: '◫', name: '库存分析', comp: Inventory, period: true, dim: 'warehouse' },
      { key: 'cvp', permission: 'cvp', icon: '△', name: '本量利分析', comp: Cvp, period: true },
      { key: 'sku-profitability', permission: 'overview', icon: '◇', name: 'SKU 盈利', comp: SkuProfitability, period: true },
      { key: 'prod', permission: 'prod', icon: '▣', name: '生产成本', comp: Production, period: true },
      { key: 'outsourcing-payment', permission: 'prod', icon: '￥', name: '委外付款', comp: OutsourcingPayment, period: true },
      { key: 'ai', permission: 'ai', icon: '✦', name: 'AI 分析', comp: Ai, period: true },
      { key: 'report', permission: 'ai', icon: '☰', name: '报告中心', comp: ReportCenter, period: true }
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

const visibleGroups = computed(() => groups
  .map((group) => ({ ...group, items: group.items.filter((item) => canAccess(item.permission || item.key)) }))
  .filter((group) => group.items.length))
const allItems = computed(() => visibleGroups.value.flatMap((group) => group.items))
const active = ref(new URLSearchParams(location.search).get('m') || 'overview')
const open = ref(Object.fromEntries(groups.map((group) => [group.title, true])))

const cur = computed(() => allItems.value.find((item) => item.key === active.value) || allItems.value[0] || groups[0].items[0])
const years = computed(() => [...new Set(periods.value.map((item) => item.slice(0, 4)))].sort().reverse())
const avatar = computed(() => (user.value?.display_name || '?')[0])

function onLogin(loginUser) {
  user.value = loginUser
  localStorage.setItem('user', JSON.stringify(loginUser))
  menuOpen.value = false
}

function signOut() {
  menuOpen.value = false
  user.value = null
  localStorage.removeItem('user')
}

function toggleGroup(title) {
  open.value[title] = !open.value[title]
}

function openAccountSettings() {
  active.value = 'acct'
  menuOpen.value = false
}

function selectItem(item) {
  active.value = item.key
  drill.value = null
  if (item.key === 'cashflow' || item.key === 'sku-profitability') period.value = 'all'
}

function navigateFromInsight(target) {
  const item = allItems.value.find((candidate) => candidate.key === target?.module)
  if (!item) return
  if (target.period && (target.period === 'all' || /^\d{4}(-\d{2})?$/.test(target.period))) period.value = target.period
  if (target.company) company.value = target.company
  if (target.params?.warehouse) warehouse.value = target.params.warehouse
  drill.value = { module: item.key, ...(target.params || {}), nonce: Date.now() }
  active.value = item.key
  history.replaceState(null, '', `${location.pathname}?m=${encodeURIComponent(item.key)}`)
}

function changeUnit() {
  localStorage.setItem('amountUnit', unit.value)
}

onMounted(async () => {
  try {
    periods.value = await getPeriods()
    if (periods.value.length) period.value = periods.value[0]
    if (active.value === 'cashflow') period.value = 'all'
  } catch {
    periods.value = []
  }

  try {
    companies.value = await getCompanies()
  } catch {
    companies.value = []
  }

  try {
    warehouses.value = await getWarehouses()
  } catch {
    warehouses.value = []
  }

  ready.value = true
})
</script>

<template>
  <Login v-if="!user" @login="onLogin" />

  <div v-else class="app app-shell">
    <aside class="side side-light">
      <div class="brand brand-light">
        <div class="brand-mark">◫</div>
        <div class="brand-copy">
          <strong>经营管理驾驶仓</strong>
          <small>经营分析平台</small>
        </div>
      </div>

      <nav class="nav nav-light">
        <div v-for="group in visibleGroups" :key="group.title" class="navgroup">
          <div class="grouphead grouphead-light" @click="toggleGroup(group.title)">
            <span>{{ group.title }}</span>
            <span class="caret" :class="{ closed: !open[group.title] }">⌃</span>
          </div>
          <div v-show="open[group.title]" class="groupitems icon-grid">
            <a
              v-for="item in group.items"
              :key="item.key"
              :class="{ on: active === item.key }"
              @click="selectItem(item)"
            >
              <span class="ic">{{ item.icon }}</span>
              <span class="navtxt">{{ item.name }}</span>
            </a>
          </div>
        </div>
      </nav>

      <div class="foot foot-light">v0.4.0 · 已接 PG 5433</div>
    </aside>

    <div class="main main-light">
      <header class="top top-light">
        <div class="top-left">
          <span class="top-pill">真实案例数据</span>
          <span class="top-section">{{ cur.name }}</span>
        </div>

        <div class="sp"></div>

        <div class="toolbar-shell">
          <div class="toolbar-field">
            <label>单位</label>
            <select v-model="unit" class="sel shell-sel unit-sel" @change="changeUnit">
              <option value="wan">万元</option>
              <option value="yuan">元</option>
            </select>
          </div>

          <template v-if="cur.period">
            <div class="toolbar-field">
              <label>期间</label>
              <select v-model="period" class="sel shell-sel">
                <option value="all">全部</option>
                <optgroup label="按年">
                  <option v-for="year in years" :key="year" :value="year">{{ year }} 年</option>
                </optgroup>
                <optgroup label="按月">
                  <option v-for="item in periods" :key="item" :value="item">{{ item }}</option>
                </optgroup>
              </select>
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

      <div class="wrap wrap-light">
        <keep-alive include="Ai">
          <component
            :is="cur.comp"
            v-if="ready"
            :period="period"
            :company="company"
            :warehouse="warehouse"
            :unit="unit"
            :user="user"
            :drill="drill"
            v-bind="cur.props || {}"
            @navigate="navigateFromInsight"
          />
        </keep-alive>
        <div v-if="!ready" class="loading">正在初始化...</div>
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
        <div class="umenu-item danger" @click="signOut">退出登录</div>
      </div>
    </template>
  </div>
</template>
