<script setup>
import { computed, onMounted, ref } from 'vue'
import { fmtNum, getDataQuality } from '../api'

defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' }
})

const data = ref(null)
const loading = ref(false)
const error = ref('')
const categoryFilter = ref('all')
const severityFilter = ref('all')
const statusFilter = ref('issue')
const tableFilter = ref('all')
const search = ref('')
const expanded = ref({})

const filteredRules = computed(() => {
  const keyword = search.value.trim().toLowerCase()
  return (data.value?.rules || []).filter((rule) => {
    const categoryMatched = categoryFilter.value === 'all' || rule.category === categoryFilter.value
    const severityMatched = severityFilter.value === 'all' || rule.severity === severityFilter.value
    const statusMatched = statusFilter.value === 'all' || (statusFilter.value === 'issue' ? rule.status !== 'passed' : rule.status === statusFilter.value)
    const tableMatched = tableFilter.value === 'all' || rule.table === tableFilter.value
    const keywordMatched = !keyword || `${rule.title} ${rule.description} ${rule.table} ${rule.tableName}`.toLowerCase().includes(keyword)
    return categoryMatched && severityMatched && statusMatched && tableMatched && keywordMatched
  })
})
const scoreTone = computed(() => {
  const score = Number(data.value?.summary?.score || 0)
  return score >= 85 ? 'good' : score >= 65 ? 'warn' : 'bad'
})

function toggleRule(code) {
  expanded.value = { ...expanded.value, [code]: !expanded.value[code] }
}
function sampleColumns(rule) {
  const columns = new Set()
  for (const sample of rule.samples || []) Object.keys(sample || {}).forEach((key) => columns.add(key))
  return [...columns]
}
function displayCell(value) {
  if (value == null || value === '') return '--'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}
function categoryName(code) {
  return data.value?.categories?.find((item) => item.code === code)?.name || code
}
function severityName(value) {
  return value === 'error' ? '错误' : '预警'
}
function statusName(value) {
  if (value === 'passed') return '通过'
  if (value === 'failed') return '执行失败'
  return '发现问题'
}
function csvCell(value) {
  const text = String(value ?? '')
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
}
function exportRules() {
  const headers = ['规则编码', '数据表', '表名称', '类别', '等级', '规则名称', '状态', '影响行数', '问题说明', '修复建议']
  const rows = filteredRules.value.map((rule) => [rule.code, rule.table, rule.tableName, categoryName(rule.category), severityName(rule.severity), rule.title, statusName(rule.status), rule.issueCount, rule.description, rule.suggestion])
  const csv = [headers, ...rows].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = `数据质量检查_${data.value?.checkedAt?.replace(/[: ]/g, '-') || '当前'}.csv`
  anchor.click()
  URL.revokeObjectURL(url)
}
async function runCheck() {
  loading.value = true
  error.value = ''
  try {
    data.value = await getDataQuality()
    expanded.value = {}
  } catch (e) {
    error.value = '数据质量检查失败：' + (e?.response?.data?.message || e?.response?.data?.detail || e.message)
  } finally {
    loading.value = false
  }
}

onMounted(runCheck)
</script>

<template>
  <div class="quality-page">
    <div class="quality-title">
      <div>
        <h2>数据质量中心</h2>
        <p>检查缺字段、重复行、日期异常、金额勾稽和跨表关联完整性</p>
      </div>
      <div class="quality-actions">
        <span v-if="data" class="quality-time">检查于 {{ data.checkedAt }} · {{ data.durationMs }} ms</span>
        <button class="btn o" :disabled="!data" @click="exportRules">导出检查结果</button>
        <button class="btn p" :disabled="loading" @click="runCheck">{{ loading ? '检查中…' : '重新检查' }}</button>
      </div>
    </div>

    <div v-if="error" class="err">{{ error }}</div>
    <div v-if="loading && !data" class="loading">正在扫描核心业务表并执行质量规则…</div>

    <template v-if="data">
      <div class="quality-summary">
        <div class="quality-score-card" :class="scoreTone">
          <div class="score-ring"><strong>{{ data.summary.score }}</strong><span>质量分</span></div>
          <div><b>{{ scoreTone === 'good' ? '数据整体良好' : scoreTone === 'warn' ? '存在改进项' : '需要优先治理' }}</b><small>分数用于问题优先级，不改变原始数据</small></div>
        </div>
        <div class="quality-metric"><span>扫描数据表</span><b>{{ data.summary.scannedTables }}</b><small>{{ fmtNum(data.summary.scannedRows) }} 行</small></div>
        <div class="quality-metric"><span>检查规则</span><b>{{ data.summary.totalRules }}</b><small>{{ data.summary.passedRules }} 项通过</small></div>
        <div class="quality-metric error"><span>错误规则</span><b>{{ data.summary.errorRules }}</b><small>需优先处理</small></div>
        <div class="quality-metric warning"><span>预警规则</span><b>{{ data.summary.warningRules }}</b><small>建议人工确认</small></div>
        <div class="quality-metric"><span>问题记录</span><b>{{ fmtNum(data.summary.issueRows) }}</b><small>不同规则可能重复计数</small></div>
      </div>

      <div class="quality-categories">
        <button v-for="category in data.categories" :key="category.code" :class="{ active: categoryFilter === category.code }" @click="categoryFilter = categoryFilter === category.code ? 'all' : category.code">
          <span>{{ category.name }}</span>
          <b>{{ category.issues }}</b>
          <small>{{ category.passed }}/{{ category.rules }} 通过 · {{ fmtNum(category.issueRows) }} 行</small>
          <i><em :style="{ width: `${category.rules ? category.passed / category.rules * 100 : 100}%` }"></em></i>
        </button>
      </div>

      <div class="row c2 quality-overview-row">
        <div class="card">
          <h3>数据表健康度</h3>
          <div class="hint">按异常规则数量排序，点击可筛选对应数据表</div>
          <div class="quality-table-health">
            <button v-for="table in data.tables" :key="table.table" :class="{ active: tableFilter === table.table }" @click="tableFilter = tableFilter === table.table ? 'all' : table.table">
              <span><b>{{ table.name }}</b><small>{{ table.table }} · {{ fmtNum(table.rows) }} 行</small></span>
              <em :class="table.issueRules ? 'has-issue' : 'passed'">{{ table.issueRules ? `${table.issueRules} 项异常` : '全部通过' }}</em>
            </button>
          </div>
        </div>
        <div class="card quality-guide">
          <h3>处理原则</h3>
          <div class="hint">系统只识别问题，不会自动修改业务数据</div>
          <ol>
            <li><b>先处理错误</b><span>关键字段、金额勾稽、唯一键和主数据关联错误会直接影响报表。</span></li>
            <li><b>再确认预警</b><span>负数、未来月份和疑似重复可能是合法冲销，需要结合业务单据判断。</span></li>
            <li><b>源头修正</b><span>优先修改源 CSV/ERP，再通过明细查询覆盖导入，保留一致的数据来源。</span></li>
            <li><b>重新检查</b><span>修复后再次执行检查，确认影响行数归零和质量分提升。</span></li>
          </ol>
        </div>
      </div>

      <div class="card quality-rules-card">
        <div class="quality-rules-head">
          <div>
            <h3>质量规则明细</h3>
            <div class="hint">点击问题规则查看最多 10 条样例，不会暴露账号和模型配置表</div>
          </div>
          <div class="quality-filters">
            <input v-model="search" placeholder="搜索规则或数据表" />
            <select v-model="statusFilter" class="sel"><option value="issue">只看问题</option><option value="passed">只看通过</option><option value="all">全部状态</option></select>
            <select v-model="severityFilter" class="sel"><option value="all">全部等级</option><option value="error">错误</option><option value="warning">预警</option></select>
            <button v-if="categoryFilter !== 'all' || tableFilter !== 'all'" class="btn o sm" @click="categoryFilter = 'all'; tableFilter = 'all'">清除分类</button>
          </div>
        </div>

        <div class="quality-rule-list">
          <div v-for="rule in filteredRules" :key="rule.code" class="quality-rule" :class="[rule.status, rule.severity]">
            <button class="quality-rule-main" @click="rule.samples?.length && toggleRule(rule.code)">
              <span class="rule-state">{{ rule.status === 'passed' ? '✓' : rule.severity === 'error' ? '!' : '△' }}</span>
              <span class="rule-copy">
                <b>{{ rule.title }}</b>
                <small>{{ rule.tableName }} · {{ rule.table }} · {{ categoryName(rule.category) }}</small>
                <em>{{ rule.description }}</em>
              </span>
              <span class="rule-count" :class="rule.status === 'passed' ? 'passed' : rule.severity">
                {{ rule.status === 'passed' ? '通过' : `${fmtNum(rule.issueCount)} 行` }}
              </span>
              <span class="rule-expand">{{ rule.samples?.length ? (expanded[rule.code] ? '收起' : '样例') : '' }}</span>
            </button>
            <div v-if="expanded[rule.code]" class="quality-samples">
              <div class="sample-suggestion"><b>建议：</b>{{ rule.suggestion }}</div>
              <div class="sample-table-wrap">
                <table>
                  <thead><tr><th v-for="column in sampleColumns(rule)" :key="column">{{ column }}</th></tr></thead>
                  <tbody><tr v-for="(sample, index) in rule.samples" :key="index"><td v-for="column in sampleColumns(rule)" :key="column" :title="displayCell(sample[column])">{{ displayCell(sample[column]) }}</td></tr></tbody>
                </table>
              </div>
            </div>
          </div>
          <div v-if="!filteredRules.length" class="quality-empty">没有符合当前筛选条件的规则</div>
        </div>
      </div>
    </template>
  </div>
</template>

<style scoped>
.quality-page{display:flex;flex-direction:column;gap:16px}.quality-title{display:flex;align-items:flex-start;justify-content:space-between;gap:18px}.quality-title h2{margin:0 0 5px}.quality-title p{margin:0;color:var(--mut);font-size:13px}.quality-actions{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.quality-time{color:var(--mut);font-size:11px;margin-right:5px}
.quality-summary{display:grid;grid-template-columns:1.6fr repeat(5,minmax(0,1fr));gap:12px}.quality-score-card,.quality-metric{background:var(--surface-panel);border:1px solid var(--line);border-radius:12px;min-height:108px;padding:15px;box-shadow:var(--shadow-panel)}.quality-score-card{display:flex;align-items:center;gap:14px}.score-ring{width:76px;height:76px;flex:0 0 76px;border-radius:50%;display:flex;flex-direction:column;align-items:center;justify-content:center;border:7px solid var(--state-info-soft);background:var(--surface-raised)}.score-ring strong{font-size:22px}.score-ring span{font-size:10px;color:var(--mut)}.quality-score-card.good .score-ring{border-color:var(--state-positive)}.quality-score-card.warn .score-ring{border-color:var(--state-attention)}.quality-score-card.bad .score-ring{border-color:var(--state-negative)}.quality-score-card>div:last-child{display:flex;flex-direction:column;gap:5px}.quality-score-card small{font-size:11px;color:var(--mut);line-height:1.45}.quality-metric{display:flex;flex-direction:column;justify-content:center}.quality-metric span{font-size:11px;color:var(--mut)}.quality-metric b{font-size:24px;margin:6px 0 2px}.quality-metric small{font-size:10px;color:var(--mut)}.quality-metric.error b{color:var(--down)}.quality-metric.warning b{color:var(--gold)}
.quality-categories{display:grid;grid-template-columns:repeat(5,minmax(0,1fr));gap:10px}.quality-categories button{border:1px solid var(--line);background:var(--surface-panel);border-radius:10px;padding:12px;text-align:left;display:grid;grid-template-columns:1fr auto;gap:3px 8px;cursor:pointer}.quality-categories button:hover,.quality-categories button.active{border-color:var(--accent-finance);background:var(--accent-finance-soft)}.quality-categories span{font-size:12px;font-weight:700}.quality-categories b{font-size:18px;color:var(--down)}.quality-categories small{grid-column:1/3;color:var(--mut);font-size:10px}.quality-categories i{grid-column:1/3;height:4px;background:var(--surface-hover);border-radius:4px;margin-top:5px;overflow:hidden}.quality-categories em{display:block;height:100%;background:var(--state-positive);border-radius:4px}
.quality-overview-row{align-items:stretch}.quality-table-health{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:7px;max-height:330px;overflow:auto}.quality-table-health button{border:1px solid var(--line);background:var(--surface-raised);border-radius:8px;padding:8px 10px;display:flex;align-items:center;justify-content:space-between;gap:8px;text-align:left;cursor:pointer}.quality-table-health button.active{border-color:var(--accent-finance);background:var(--accent-finance-soft)}.quality-table-health span{min-width:0}.quality-table-health b,.quality-table-health small{display:block}.quality-table-health b{font-size:12px}.quality-table-health small{font-size:9px;color:var(--mut);white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.quality-table-health em{font-size:10px;font-style:normal;white-space:nowrap}.quality-table-health em.has-issue{color:var(--down)}.quality-table-health em.passed{color:var(--up)}.quality-guide ol{display:flex;flex-direction:column;gap:11px;margin:16px 0 0;padding-left:22px}.quality-guide li{padding-left:5px}.quality-guide li b,.quality-guide li span{display:block}.quality-guide li b{font-size:12px}.quality-guide li span{font-size:11px;color:var(--mut);line-height:1.5;margin-top:2px}
.quality-rules-head{display:flex;align-items:flex-start;justify-content:space-between;gap:14px;margin-bottom:12px}.quality-filters{display:flex;align-items:center;justify-content:flex-end;gap:8px;flex-wrap:wrap}.quality-filters input{min-width:210px}.quality-filters .sel{min-width:116px}.quality-rule-list{display:flex;flex-direction:column;gap:7px}.quality-rule{border:1px solid var(--line);border-radius:9px;overflow:hidden}.quality-rule.issue.error,.quality-rule.failed{border-left:4px solid var(--down)}.quality-rule.issue.warning{border-left:4px solid var(--gold)}.quality-rule.passed{border-left:4px solid var(--state-positive)}.quality-rule-main{width:100%;border:0;background:var(--surface-panel);display:grid;grid-template-columns:32px minmax(0,1fr) 86px 42px;align-items:center;gap:9px;padding:11px 12px;text-align:left;cursor:pointer}.quality-rule-main:hover{background:var(--surface-hover)}.rule-state{width:25px;height:25px;border-radius:50%;display:flex;align-items:center;justify-content:center;font-weight:800;background:var(--state-positive-soft);color:var(--up)}.error .rule-state,.failed .rule-state{background:var(--state-negative-soft);color:var(--down)}.warning .rule-state{background:var(--state-attention-soft);color:var(--gold)}.rule-copy{min-width:0}.rule-copy b,.rule-copy small,.rule-copy em{display:block}.rule-copy b{font-size:13px}.rule-copy small{font-size:9px;color:var(--text-faint);margin:2px 0}.rule-copy em{font-size:11px;color:var(--text-muted);font-style:normal;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.rule-count{text-align:center;font-size:11px;font-weight:700}.rule-count.passed{color:var(--up)}.rule-count.error{color:var(--down)}.rule-count.warning{color:var(--gold)}.rule-expand{font-size:10px;color:var(--accent);text-align:right}.quality-samples{background:var(--surface-raised);border-top:1px solid var(--line);padding:11px 14px}.sample-suggestion{font-size:11px;color:var(--text-muted);margin-bottom:9px}.sample-table-wrap{overflow:auto;max-height:260px}.sample-table-wrap table{min-width:720px;background:var(--surface-panel)}.sample-table-wrap th,.sample-table-wrap td{font-size:10px;white-space:nowrap;max-width:260px;overflow:hidden;text-overflow:ellipsis}.quality-empty{text-align:center;color:var(--mut);padding:30px}
@container page-content (max-width:1300px){.quality-summary{grid-template-columns:repeat(3,minmax(0,1fr))}.quality-score-card{grid-column:span 2}}
@container page-content (max-width:900px){.quality-title,.quality-rules-head{flex-direction:column}.quality-actions,.quality-filters{justify-content:flex-start}.quality-summary{grid-template-columns:repeat(2,minmax(0,1fr))}.quality-score-card{grid-column:1/3}.quality-categories{grid-template-columns:repeat(2,minmax(0,1fr))}.quality-table-health{grid-template-columns:1fr}.quality-rule-main{grid-template-columns:28px minmax(0,1fr) 62px}.rule-expand{display:none}}
</style>
