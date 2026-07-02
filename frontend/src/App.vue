<script setup>
import { computed, onMounted, ref } from 'vue'
import { getCompanies, getPeriods, getWarehouses } from './api'
import Accounts from './views/Accounts.vue'
import Ai from './views/Ai.vue'
import BudgetApprove from './views/BudgetApprove.vue'
import BudgetCompose from './views/BudgetCompose.vue'
import BudgetFill from './views/BudgetFill.vue'
import Cvp from './views/Cvp.vue'
import DetailQuery from './views/DetailQuery.vue'
import Inventory from './views/Inventory.vue'
import LlmConfig from './views/LlmConfig.vue'
import Login from './views/Login.vue'
import Overview from './views/OverviewMetrics.vue'
import Production from './views/Production.vue'
import ReportCenter from './views/ReportCenter.vue'

const user = ref(JSON.parse(localStorage.getItem('user') || 'null'))
const menuOpen = ref(false)
const periods = ref([])
const companies = ref([])
const warehouses = ref([])
const period = ref('all')
const company = ref('all')
const warehouse = ref('all')
const ready = ref(false)

const groups = [
  {
    title: '经营分析',
    items: [
      { key: 'overview', icon: '⌘', name: '经营概览', comp: Overview, period: true },
      { key: 'detail-query', icon: '≣', name: '明细查询', comp: DetailQuery },
      { key: 'inv', icon: '◫', name: '库存分析', comp: Inventory, period: true, dim: 'warehouse' },
      { key: 'cvp', icon: '△', name: '本量利分析', comp: Cvp, period: true },
      { key: 'prod', icon: '▣', name: '生产成本', comp: Production, period: true },
      { key: 'ai', icon: '✦', name: 'AI 分析', comp: Ai, period: true },
      { key: 'report', icon: '☰', name: '报告中心', comp: ReportCenter, period: true }
    ]
  },
  {
    title: '预算管理',
    items: [
      { key: 'budget-compose', icon: '◧', name: '预算编制', comp: BudgetCompose },
      { key: 'budget-fill', icon: '✎', name: '预算填报', comp: BudgetFill },
      { key: 'budget-approve', icon: '✓', name: '预算审批', comp: BudgetApprove }
    ]
  },
  {
    title: '系统设置',
    items: [
      { key: 'acct', icon: '◉', name: '账号设置', comp: Accounts },
      { key: 'llm', icon: '◈', name: '模型配置', comp: LlmConfig }
    ]
  }
]

const allItems = groups.flatMap((group) => group.items)
const active = ref(new URLSearchParams(location.search).get('m') || 'overview')
const open = ref(Object.fromEntries(groups.map((group) => [group.title, true])))

const cur = computed(() => allItems.find((item) => item.key === active.value) || allItems[0])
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

onMounted(async () => {
  try {
    periods.value = await getPeriods()
    if (periods.value.length) period.value = periods.value[0]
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
        <div v-for="group in groups" :key="group.title" class="navgroup">
          <div class="grouphead grouphead-light" @click="toggleGroup(group.title)">
            <span>{{ group.title }}</span>
            <span class="caret" :class="{ closed: !open[group.title] }">⌃</span>
          </div>
          <div v-show="open[group.title]" class="groupitems icon-grid">
            <a
              v-for="item in group.items"
              :key="item.key"
              :class="{ on: active === item.key }"
              @click="active = item.key"
            >
              <span class="ic">{{ item.icon }}</span>
              <span class="navtxt">{{ item.name }}</span>
            </a>
          </div>
        </div>
      </nav>

      <div class="foot foot-light">v0.2 · 已接 PG 5433</div>
    </aside>

    <div class="main main-light">
      <header class="top top-light">
        <div class="top-left">
          <span class="top-pill">真实案例数据</span>
          <span class="top-section">{{ cur.name }}</span>
        </div>

        <div class="sp"></div>

        <div class="toolbar-shell">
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

          <button class="top-btn ghost" @click="openAccountSettings">改密码</button>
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
            v-bind="cur.props || {}"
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
        <div class="umenu-item" @click="openAccountSettings">账号设置</div>
        <div class="umenu-item danger" @click="signOut">退出登录</div>
      </div>
    </template>
  </div>
</template>
