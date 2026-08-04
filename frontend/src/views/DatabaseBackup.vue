<script setup>
import { computed, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref } from 'vue'
import { createDatabaseBackup, getDatabaseBackups, runRestoreDrill } from '../api'

defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const loading = ref(false)
const action = ref('')
const error = ref('')
const notice = ref('')
let timer

const latest = computed(() => data.value?.latestBackup)
const latestDrill = computed(() => data.value?.latestRestoreDrill?.result)

function formatTime(value) {
  if (!value) return '--'
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}
function formatBytes(bytes) {
  const value = Number(bytes || 0)
  if (value >= 1024 ** 3) return `${(value / 1024 ** 3).toFixed(2)} GB`
  if (value >= 1024 ** 2) return `${(value / 1024 ** 2).toFixed(2)} MB`
  if (value >= 1024) return `${(value / 1024).toFixed(1)} KB`
  return `${value} B`
}
function formatDuration(ms) {
  const value = Number(ms || 0)
  if (value >= 60000) return `${(value / 60000).toFixed(1)} 分钟`
  if (value >= 1000) return `${(value / 1000).toFixed(1)} 秒`
  return `${value} ms`
}
function errorMessage(e) {
  return e?.response?.data?.message || e?.response?.data?.detail || e.message || '操作失败'
}
async function load(silent = false) {
  if (!silent) loading.value = true
  try {
    error.value = ''
    data.value = await getDatabaseBackups()
  } catch (e) {
    error.value = `备份状态加载失败：${errorMessage(e)}`
  } finally {
    loading.value = false
  }
}
async function createBackup() {
  if (!window.confirm('现在创建一份完整数据库备份？')) return
  action.value = 'backup'
  notice.value = ''
  error.value = ''
  try {
    const result = await createDatabaseBackup()
    notice.value = `备份成功：${result.fileName}（${formatBytes(result.sizeBytes)}）`
    await load(true)
  } catch (e) {
    error.value = `备份失败：${errorMessage(e)}`
  } finally {
    action.value = ''
  }
}
async function restoreDrill(backup) {
  if (!window.confirm(`将把 ${backup.fileName} 还原到临时数据库并逐表核对，正式库不会被修改。继续吗？`)) return
  action.value = backup.fileName
  notice.value = ''
  error.value = ''
  try {
    const result = await runRestoreDrill(backup.fileName)
    notice.value = `恢复演练通过：${result.tableCount} 张表、${Number(result.rowCount).toLocaleString('zh-CN')} 行数据全部一致。`
    await load(true)
  } catch (e) {
    error.value = `恢复演练失败：${errorMessage(e)}`
    await load(true)
  } finally {
    action.value = ''
  }
}

function setupTimer() {
  clearInterval(timer)
  timer = setInterval(() => { if (data.value?.busy && document.visibilityState === 'visible') load(true) }, 5000)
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
  <div class="backup-page">
    <div class="backup-title">
      <div>
        <h2>数据库备份</h2>
        <p>每日自动备份，并通过临时数据库恢复演练验证备份真正可用</p>
      </div>
      <div class="backup-actions">
        <span v-if="data" class="checked">更新于 {{ data.checkedAt }}</span>
        <button class="btn" :disabled="loading || !!action" @click="load()">{{ loading ? '刷新中…' : '刷新' }}</button>
        <button class="btn p" :disabled="loading || !!action || data?.busy" @click="createBackup">
          {{ action === 'backup' ? '正在备份…' : '立即备份' }}
        </button>
      </div>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-if="notice" class="backup-notice">{{ notice }}</div>
    <div v-if="loading && !data" class="loading">正在读取备份状态…</div>

    <template v-if="data">
      <div class="backup-health" :class="latest ? 'good' : 'warn'">
        <span class="health-dot"></span>
        <div>
          <b>{{ data.busy ? '备份任务正在执行' : latest ? '备份机制运行正常' : '尚无可用备份' }}</b>
          <small>{{ data.enabled ? `每天 ${data.schedule} 自动备份` : '自动备份已停用' }} · 保留 {{ data.retentionDays }} 天/最多 {{ data.maxFiles }} 份</small>
        </div>
        <code>{{ data.directory }}</code>
      </div>

      <div class="backup-kpis">
        <div><span>可用备份</span><b>{{ data.successfulBackups }}</b><small>共 {{ formatBytes(data.totalBytes) }}</small></div>
        <div><span>最近备份</span><b>{{ latest ? formatTime(latest.createdAt) : '--' }}</b><small>{{ latest ? `${formatBytes(latest.sizeBytes)} · ${latest.reason === 'scheduled' ? '自动' : '手动'}` : '等待首次备份' }}</small></div>
        <div><span>下次自动备份</span><b>{{ data.enabled ? formatTime(data.nextRunAt) : '已停用' }}</b><small>每日 {{ data.schedule }}</small></div>
        <div :class="latestDrill && !latestDrill.success ? 'bad' : ''"><span>最近恢复演练</span><b>{{ latestDrill ? (latestDrill.success ? '通过' : '失败') : '未演练' }}</b><small>{{ latestDrill ? `${formatTime(latestDrill.checkedAt)} · ${formatDuration(latestDrill.durationMs)}` : '建议首次备份后执行' }}</small></div>
      </div>

      <div class="card backup-guide">
        <div><b>自动备份</b><span>压缩格式保存并计算 SHA-256 校验值</span></div>
        <i>→</i>
        <div><b>恢复到临时库</b><span>不会覆盖当前正式数据库</span></div>
        <i>→</i>
        <div><b>逐表核对</b><span>表结构和每张表行数必须一致</span></div>
        <i>→</i>
        <div><b>自动清理</b><span>演练结束删除临时数据库</span></div>
      </div>

      <div class="card backup-list">
        <div class="section-title">
          <div><h3>备份记录</h3><p>恢复演练只读取所选备份，不修改正式库</p></div>
          <span>{{ data.backups.length }} 条记录</span>
        </div>
        <div class="table-wrap">
          <table>
            <thead><tr><th>创建时间</th><th>备份文件</th><th>方式</th><th>大小</th><th>文件校验</th><th>恢复演练</th><th>操作</th></tr></thead>
            <tbody>
              <tr v-for="backup in data.backups" :key="backup.fileName">
                <td>{{ formatTime(backup.createdAt) }}</td>
                <td><code>{{ backup.fileName }}</code><small v-if="backup.error" class="bad-text">{{ backup.error }}</small></td>
                <td><span class="tag">{{ backup.reason === 'scheduled' ? '自动' : '手动' }}</span></td>
                <td>{{ backup.success ? formatBytes(backup.sizeBytes) : '--' }}</td>
                <td><span :class="backup.success ? 'ok-text' : 'bad-text'">{{ backup.success ? 'SHA-256 已记录' : '失败' }}</span><small v-if="backup.sha256">{{ backup.sha256.slice(0, 12) }}…</small></td>
                <td>
                  <span v-if="backup.lastRestoreDrill" :class="backup.lastRestoreDrill.success ? 'ok-text' : 'bad-text'">{{ backup.lastRestoreDrill.success ? '已通过' : '失败' }}</span>
                  <span v-else class="muted">未演练</span>
                  <small v-if="backup.lastRestoreDrill">{{ formatTime(backup.lastRestoreDrill.checkedAt) }}</small>
                </td>
                <td><button class="btn drill" :disabled="!backup.success || !!action || data.busy" @click="restoreDrill(backup)">{{ action === backup.fileName ? '演练中…' : '恢复演练' }}</button></td>
              </tr>
              <tr v-if="!data.backups.length"><td colspan="7" class="empty">暂无备份，点击“立即备份”创建第一份</td></tr>
            </tbody>
          </table>
        </div>
      </div>
    </template>
  </div>
</template>

<style scoped>
.backup-page{display:flex;flex-direction:column;gap:16px}.backup-title{display:flex;align-items:flex-start;justify-content:space-between;gap:18px}.backup-title h2{margin:0 0 5px}.backup-title p,.section-title p{margin:0;color:var(--mut);font-size:12px}.backup-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px}.checked{font-size:10px;color:var(--mut)}.backup-notice{padding:10px 13px;border:1px solid var(--state-positive);background:var(--state-positive-soft);color:var(--state-positive);border-radius:8px;font-size:12px}.backup-health{display:flex;align-items:center;gap:12px;padding:14px 16px;border:1px solid var(--state-positive);background:var(--state-positive-soft);border-radius:11px}.backup-health.warn{border-color:var(--state-attention);background:var(--state-attention-soft)}.health-dot{width:12px;height:12px;border-radius:50%;background:var(--state-positive);box-shadow:0 0 0 5px var(--state-positive-soft)}.warn .health-dot{background:var(--state-attention);box-shadow:0 0 0 5px var(--state-attention-soft)}.backup-health>div{display:flex;flex-direction:column}.backup-health small{font-size:10px;color:var(--mut);margin-top:2px}.backup-health code{margin-left:auto;font-size:10px;color:var(--text-muted)}.backup-kpis{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px}.backup-kpis>div{background:var(--surface-panel);border:1px solid var(--line);border-radius:10px;padding:13px;box-shadow:var(--shadow-panel);display:flex;flex-direction:column;min-height:86px;justify-content:center}.backup-kpis span{font-size:10px;color:var(--mut)}.backup-kpis b{font-size:16px;margin:7px 0 3px}.backup-kpis small{font-size:9px;color:var(--mut)}.backup-kpis .bad b,.bad-text{color:var(--down)!important}.backup-guide{display:grid;grid-template-columns:1fr auto 1fr auto 1fr auto 1fr;align-items:center;gap:14px}.backup-guide div{display:flex;flex-direction:column;gap:4px}.backup-guide b{font-size:12px}.backup-guide span{font-size:9px;color:var(--mut)}.backup-guide i{font-style:normal;color:var(--text-faint)}.section-title{display:flex;align-items:center;justify-content:space-between;margin-bottom:10px}.section-title h3{margin:0 0 3px}.section-title>span{font-size:10px;color:var(--mut)}.table-wrap{overflow:auto}.table-wrap table{min-width:900px}.table-wrap th,.table-wrap td{font-size:10px}.table-wrap td code{font-size:9px}.table-wrap td small{display:block;margin-top:3px;font-size:8px;color:var(--mut)}.tag{padding:3px 7px;border-radius:5px;background:var(--surface-raised);color:var(--text-muted)}.ok-text{color:var(--up);font-weight:700}.muted{color:var(--mut)}.drill{padding:5px 8px;font-size:9px}.empty{text-align:center;color:var(--mut);padding:28px!important}
@container page-content (max-width:1000px){.backup-title{flex-direction:column}.backup-actions{justify-content:flex-start;flex-wrap:wrap}.backup-kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.backup-guide{grid-template-columns:1fr}.backup-guide i{transform:rotate(90deg);justify-self:center}.backup-health{align-items:flex-start;flex-wrap:wrap}.backup-health code{margin-left:0;width:100%;word-break:break-all}}
</style>
