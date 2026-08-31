<script setup>
import { computed, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref } from 'vue'
import { fmtNum, fmtPct, getMonitoring } from '../api'

defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const loading = ref(false)
const error = ref('')
const autoRefresh = ref(true)
const activeTab = ref('slowRequests')
let timer

const requestSummary = computed(() => data.value?.requests?.summary || {})
const healthTone = computed(() => {
  const summary = requestSummary.value
  if (Number(summary.errorRate || 0) > 0.05 || Number(summary.p95Ms || 0) > 2000 || Number(data.value?.database?.deadlocks || 0) > 0) return 'bad'
  if (Number(summary.errorRate || 0) > 0.01 || Number(summary.p95Ms || 0) > 800 || Number(data.value?.database?.idleInTransaction || 0) > 0) return 'warn'
  return 'good'
})
const tabRows = computed(() => data.value?.requests?.[activeTab.value] || [])

function healthLabel() {
  return healthTone.value === 'good' ? '运行正常' : healthTone.value === 'warn' ? '需要关注' : '存在异常'
}
function formatTime(value) {
  if (!value) return '--'
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}
function formatDuration(ms) {
  const value = Number(ms || 0)
  return value >= 1000 ? `${(value / 1000).toFixed(2)} s` : `${Math.round(value)} ms`
}
function formatBytes(bytes) {
  const value = Number(bytes || 0)
  if (value >= 1024 ** 3) return `${(value / 1024 ** 3).toFixed(2)} GB`
  if (value >= 1024 ** 2) return `${(value / 1024 ** 2).toFixed(1)} MB`
  if (value >= 1024) return `${(value / 1024).toFixed(1)} KB`
  return `${value} B`
}
function formatUptime(seconds) {
  const total = Number(seconds || 0)
  const days = Math.floor(total / 86400)
  const hours = Math.floor(total % 86400 / 3600)
  const minutes = Math.floor(total % 3600 / 60)
  return `${days ? `${days}天 ` : ''}${hours}小时 ${minutes}分`
}
async function load(silent = false) {
  if (!silent) loading.value = true
  try {
    error.value = ''
    data.value = await getMonitoring()
  } catch (e) {
    error.value = '运行监控加载失败：' + (e?.response?.data?.message || e?.response?.data?.detail || e.message)
  } finally {
    loading.value = false
  }
}
function setupTimer() {
  clearInterval(timer)
  timer = setInterval(() => { if (autoRefresh.value && document.visibilityState === 'visible') load(true) }, 10000)
}

onMounted(() => {
  load()
  setupTimer()
})
onActivated(setupTimer)
onDeactivated(() => clearInterval(timer))
onBeforeUnmount(() => clearInterval(timer))
</script>

<template>
  <div class="monitor-page">
    <div class="monitor-title">
      <div>
        <h2>运行监控</h2>
        <p>统一查看接口耗时、异常日志、慢请求、慢 SQL 和 PostgreSQL 状态</p>
      </div>
      <div class="monitor-actions">
        <label class="monitor-auto"><input v-model="autoRefresh" type="checkbox" /> 每10秒自动刷新</label>
        <span v-if="data" class="monitor-time">{{ data.checkedAt }}</span>
        <button class="btn p" :disabled="loading" @click="load()">{{ loading ? '刷新中…' : '立即刷新' }}</button>
      </div>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-if="loading && !data" class="loading">正在读取运行指标…</div>

    <template v-if="data">
      <div class="monitor-health" :class="healthTone">
        <span class="health-dot"></span>
        <div><b>{{ healthLabel() }}</b><small>服务已运行 {{ formatUptime(data.process.uptimeSeconds) }} · 内存 {{ data.process.memoryMb }} MB · {{ data.process.threads }} 个线程</small></div>
        <div class="health-file"><span>统一日志</span><code>backend/logs/finance-api-YYYY-MM-DD.jsonl</code></div>
      </div>

      <div class="monitor-kpis">
        <div><span>窗口请求</span><b>{{ fmtNum(requestSummary.windowRequests) }}</b><small>常规 {{ fmtNum(requestSummary.latencyRequests) }} · 长任务 {{ fmtNum(requestSummary.expectedLongRunningRequests) }} · 累计 {{ fmtNum(requestSummary.totalRequests) }}</small></div>
        <div><span>平均耗时</span><b>{{ formatDuration(requestSummary.avgMs) }}</b><small>P50 {{ formatDuration(requestSummary.p50Ms) }}</small></div>
        <div :class="requestSummary.p95Ms > requestSummary.slowRequestThresholdMs ? 'warn' : ''"><span>P95 耗时</span><b>{{ formatDuration(requestSummary.p95Ms) }}</b><small>P99 {{ formatDuration(requestSummary.p99Ms) }}</small></div>
        <div :class="requestSummary.errorRate > 0 ? 'bad' : ''"><span>错误率</span><b>{{ fmtPct(requestSummary.errorRate) }}</b><small>累计 {{ requestSummary.totalErrors }} 次</small></div>
        <div :class="requestSummary.slowRequests > 0 ? 'warn' : ''"><span>慢接口</span><b>{{ requestSummary.slowRequests }}</b><small>阈值 {{ requestSummary.slowRequestThresholdMs }} ms</small></div>
        <div :class="requestSummary.slowSql > 0 ? 'warn' : ''"><span>慢 SQL</span><b>{{ requestSummary.slowSql }}</b><small>阈值 {{ requestSummary.slowSqlThresholdMs }} ms</small></div>
        <div><span>数据库连接</span><b>{{ data.database.connections }}</b><small>活动 {{ data.database.active }} · 事务空闲 {{ data.database.idleInTransaction }}</small></div>
        <div :class="data.database.cacheHitRate < 0.95 ? 'warn' : ''"><span>缓存命中率</span><b>{{ fmtPct(data.database.cacheHitRate) }}</b><small>临时文件 {{ data.database.tempFiles }}</small></div>
      </div>

      <div class="row c2">
        <div class="card monitor-endpoints-card">
          <h3>接口性能排行</h3>
          <div class="hint">按最近内存窗口中的最大耗时排序，监控接口和预期长任务不参与常规耗时统计</div>
          <div class="monitor-table-wrap">
            <table>
              <thead><tr><th>接口</th><th>次数</th><th>平均</th><th>最大</th><th>错误</th><th>状态</th></tr></thead>
              <tbody>
                <tr v-for="row in data.requests.endpoints" :key="row.endpoint">
                  <td><code>{{ row.endpoint }}</code><small>{{ formatTime(row.lastAt) }}</small></td>
                  <td>{{ row.count }}</td><td>{{ formatDuration(row.avgMs) }}</td>
                  <td :class="row.maxMs >= requestSummary.slowRequestThresholdMs ? 'warn-text' : ''">{{ formatDuration(row.maxMs) }}</td>
                  <td :class="row.errors ? 'bad-text' : ''">{{ row.errors }}</td>
                  <td><span class="status-code" :class="row.lastStatus >= 500 ? 'bad' : row.lastStatus >= 400 ? 'warn' : 'good'">{{ row.lastStatus }}</span></td>
                </tr>
                <tr v-if="!data.requests.endpoints.length"><td colspan="6" class="monitor-empty">等待业务请求进入监控窗口</td></tr>
              </tbody>
            </table>
          </div>
        </div>

        <div class="card monitor-db-card">
          <h3>PostgreSQL 状态</h3>
          <div class="hint">连接、事务、缓存、临时文件和表扫描统计</div>
          <div class="db-summary-grid">
            <div><span>提交事务</span><b>{{ fmtNum(data.database.commits) }}</b></div>
            <div><span>回滚事务</span><b>{{ fmtNum(data.database.rollbacks) }}</b></div>
            <div><span>回滚率</span><b>{{ fmtPct(data.database.rollbackRate) }}</b></div>
            <div><span>最长活动 SQL</span><b>{{ formatDuration(data.database.longestActiveMs) }}</b></div>
            <div><span>临时文件空间</span><b>{{ formatBytes(data.database.tempBytes) }}</b></div>
            <div><span>死锁</span><b :class="data.database.deadlocks ? 'bad-text' : ''">{{ data.database.deadlocks }}</b></div>
          </div>
          <div class="monitor-table-wrap db-table-wrap">
            <table>
              <thead><tr><th>数据表</th><th>活跃行</th><th>死元组</th><th>顺序扫描</th><th>索引扫描</th></tr></thead>
              <tbody><tr v-for="table in data.database.tables" :key="table.tableName"><td><code>{{ table.tableName }}</code></td><td>{{ fmtNum(table.liveRows) }}</td><td :class="table.deadRows > 1000 ? 'warn-text' : ''">{{ fmtNum(table.deadRows) }}</td><td>{{ fmtNum(table.seqScans) }}</td><td>{{ fmtNum(table.indexScans) }}</td></tr></tbody>
            </table>
          </div>
        </div>
      </div>

      <div class="card monitor-events-card">
        <div class="monitor-tabs">
          <button :class="{ active: activeTab === 'slowRequests' }" @click="activeTab = 'slowRequests'">慢接口 {{ data.requests.slowRequests.length }}</button>
          <button :class="{ active: activeTab === 'longRunningRequests' }" @click="activeTab = 'longRunningRequests'">长任务 {{ data.requests.longRunningRequests?.length || 0 }}</button>
          <button :class="{ active: activeTab === 'slowSql' }" @click="activeTab = 'slowSql'">慢 SQL {{ data.requests.slowSql.length }}</button>
          <button :class="{ active: activeTab === 'errors' }" @click="activeTab = 'errors'">异常 {{ data.requests.errors.length }}</button>
          <button :class="{ active: activeTab === 'recentRequests' }" @click="activeTab = 'recentRequests'">最近请求</button>
        </div>

        <div v-if="activeTab === 'slowSql'" class="monitor-event-list">
          <div v-for="(row, index) in tabRows" :key="`${row.pid}-${row.timestamp}-${index}`" class="monitor-event sql">
            <div><b>{{ formatDuration(row.durationMs) }}</b><span>PID {{ row.pid }} · {{ row.user }} · {{ formatTime(row.timestamp) }}</span></div>
            <code>{{ row.query }}</code>
            <small v-if="row.waitType">等待：{{ row.waitType }} / {{ row.waitEvent || '--' }}</small>
          </div>
        </div>
        <div v-else-if="activeTab === 'errors'" class="monitor-event-list">
          <div v-for="(row, index) in tabRows" :key="`${row.requestId}-${index}`" class="monitor-event error">
            <div><b>{{ row.source }}</b><span>{{ formatTime(row.timestamp) }} · 请求 {{ row.requestId }}</span></div>
            <code>{{ row.message }}</code>
          </div>
        </div>
        <div v-else class="monitor-table-wrap">
          <table>
            <thead><tr><th>时间</th><th>请求编号</th><th>接口</th><th>用户</th><th>状态</th><th>耗时</th></tr></thead>
            <tbody><tr v-for="(row, index) in tabRows" :key="`${row.requestId}-${index}`"><td>{{ formatTime(row.timestamp) }}</td><td><code>{{ row.requestId }}</code></td><td><code>{{ row.method }} {{ row.path }}</code></td><td>{{ row.user || '匿名' }}</td><td><span class="status-code" :class="row.status >= 500 ? 'bad' : row.status >= 400 ? 'warn' : 'good'">{{ row.status }}</span></td><td :class="activeTab !== 'longRunningRequests' && row.durationMs >= requestSummary.slowRequestThresholdMs ? 'warn-text' : ''">{{ formatDuration(row.durationMs) }}</td></tr></tbody>
          </table>
        </div>
        <div v-if="!tabRows.length" class="monitor-empty">当前没有{{ activeTab === 'slowSql' ? '慢 SQL' : activeTab === 'errors' ? '异常' : activeTab === 'slowRequests' ? '慢接口' : activeTab === 'longRunningRequests' ? '长任务' : '请求记录' }}</div>
      </div>
    </template>
  </div>
</template>

<style scoped>
.monitor-page{display:flex;flex-direction:column;gap:16px}.monitor-title{display:flex;align-items:flex-start;justify-content:space-between;gap:18px}.monitor-title h2{margin:0 0 5px}.monitor-title p{margin:0;color:var(--mut);font-size:13px}.monitor-actions{display:flex;align-items:center;justify-content:flex-end;gap:9px;flex-wrap:wrap}.monitor-auto{display:flex;align-items:center;gap:5px;font-size:11px;color:var(--text-muted)}.monitor-time{font-size:11px;color:var(--mut)}
.monitor-health{display:flex;align-items:center;gap:12px;border-radius:11px;padding:12px 15px;border:1px solid var(--state-positive);background:var(--state-positive-soft)}.monitor-health.warn{border-color:var(--state-attention);background:var(--state-attention-soft)}.monitor-health.bad{border-color:var(--state-negative);background:var(--state-negative-soft)}.health-dot{width:12px;height:12px;border-radius:50%;background:var(--state-positive);box-shadow:0 0 0 5px var(--state-positive-soft)}.warn .health-dot{background:var(--state-attention);box-shadow:0 0 0 5px var(--state-attention-soft)}.bad .health-dot{background:var(--state-negative);box-shadow:0 0 0 5px var(--state-negative-soft)}.monitor-health>div:nth-child(2){display:flex;flex-direction:column}.monitor-health small{font-size:10px;color:var(--mut);margin-top:2px}.health-file{margin-left:auto;display:flex;flex-direction:column;align-items:flex-end;gap:2px}.health-file span{font-size:9px;color:var(--mut)}.health-file code{font-size:10px}
.monitor-kpis{display:grid;grid-template-columns:repeat(8,minmax(0,1fr));gap:10px}.monitor-kpis>div{background:var(--surface-panel);border:1px solid var(--line);border-radius:10px;padding:12px;box-shadow:var(--shadow-panel);min-height:88px;display:flex;flex-direction:column;justify-content:center}.monitor-kpis span{font-size:10px;color:var(--mut)}.monitor-kpis b{font-size:20px;margin:5px 0 2px}.monitor-kpis small{font-size:9px;color:var(--mut)}.monitor-kpis .warn b,.warn-text{color:var(--gold)!important}.monitor-kpis .bad b,.bad-text{color:var(--down)!important}
.monitor-table-wrap{overflow:auto;max-height:390px}.monitor-table-wrap table{min-width:680px}.monitor-table-wrap th{position:sticky;top:0;z-index:1}.monitor-table-wrap th,.monitor-table-wrap td{font-size:10px}.monitor-table-wrap td:first-child{max-width:310px}.monitor-table-wrap td code{font-size:9px;word-break:break-all}.monitor-table-wrap td small{display:block;color:var(--mut);font-size:8px;margin-top:2px}.status-code{display:inline-flex;min-width:34px;justify-content:center;padding:2px 5px;border-radius:5px;font-size:9px;font-weight:700}.status-code.good{background:var(--state-positive-soft);color:var(--up)}.status-code.warn{background:var(--state-attention-soft);color:var(--gold)}.status-code.bad{background:var(--state-negative-soft);color:var(--down)}
.db-summary-grid{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:7px;margin:12px 0}.db-summary-grid div{background:var(--surface-raised);border-radius:7px;padding:8px 9px}.db-summary-grid span,.db-summary-grid b{display:block}.db-summary-grid span{font-size:9px;color:var(--mut)}.db-summary-grid b{font-size:13px;margin-top:3px}.db-table-wrap{max-height:265px}.monitor-tabs{display:flex;gap:6px;border-bottom:1px solid var(--line);padding-bottom:9px;margin-bottom:10px}.monitor-tabs button{border:0;background:var(--surface-raised);color:var(--text-muted);border-radius:7px;padding:7px 11px;font-size:11px;cursor:pointer}.monitor-tabs button.active{background:var(--accent-finance-soft);color:var(--accent-finance);font-weight:700}.monitor-event-list{display:flex;flex-direction:column;gap:7px;max-height:430px;overflow:auto}.monitor-event{border:1px solid var(--line);border-radius:8px;padding:9px 11px;background:var(--surface-raised)}.monitor-event>div{display:flex;align-items:center;justify-content:space-between;gap:8px}.monitor-event span,.monitor-event small{font-size:9px;color:var(--mut)}.monitor-event code{display:block;margin-top:6px;font-size:10px;white-space:pre-wrap;word-break:break-all;color:var(--text)}.monitor-event.error{border-left:4px solid var(--down)}.monitor-event.sql{border-left:4px solid var(--gold)}.monitor-empty{text-align:center;color:var(--mut);font-size:11px;padding:24px}
@container page-content (max-width:1400px){.monitor-kpis{grid-template-columns:repeat(4,minmax(0,1fr))}}
@container page-content (max-width:900px){.monitor-title,.monitor-health{flex-direction:column;align-items:flex-start}.monitor-actions{justify-content:flex-start}.health-file{margin-left:0;align-items:flex-start}.monitor-kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.db-summary-grid{grid-template-columns:repeat(2,minmax(0,1fr))}.monitor-tabs{overflow:auto}}
</style>
