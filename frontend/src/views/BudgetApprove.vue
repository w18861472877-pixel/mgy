<script setup>
import { ref, onMounted, watch } from 'vue'
import { getApprovalDashboard, approveBudget, rejectBudget, reopenBudget, fmtNum } from '../api'

const year = ref(new Date().getFullYear())
const version = ref('年初预算')
const data = ref(null)
const busy = ref(false)

async function load() {
  try { data.value = await getApprovalDashboard(year.value, version.value) }
  catch (e) { console.error(e); data.value = null }
}

async function doApprove(templateId, slice, comment) {
  busy.value = true
  try { await approveBudget({ templateId, year: year.value, version: version.value, slice, comment }); await load() }
  catch (e) { alert('批准失败: ' + (e.response?.data?.error || e.message)) }
  finally { busy.value = false }
}

async function doReject(templateId, slice) {
  const cmt = prompt('驳回意见（必填）：')
  if (!cmt) return
  busy.value = true
  try { await rejectBudget({ templateId, year: year.value, version: version.value, slice, comment: cmt }); await load() }
  catch (e) { alert('驳回失败: ' + (e.response?.data?.error || e.message)) }
  finally { busy.value = false }
}

async function doReopen(templateId, slice) {
  if (!confirm('确定解锁该预算？（已批准的预算将被退回草稿状态）')) return
  busy.value = true
  try { await reopenBudget({ templateId, year: year.value, version: version.value, slice }); await load() }
  catch (e) { alert('解锁失败: ' + (e.response?.data?.error || e.message)) }
  finally { busy.value = false }
}

function polColor(item) {
  if (item.yoy == null) return ''
  const isGood = (item.pol === 'up' && item.yoy > 0) || (item.pol === 'down' && item.yoy < 0)
  return isGood ? 'color:#27ae60' : 'color:#e74c3c'
}

function fmtYoy(v) { return v == null ? '—' : ((v >= 0 ? '+' : '') + (v * 100).toFixed(1) + '%') }

onMounted(load)
watch([year, version], load)
</script>

<template>
  <div class="budget-approve">
    <div class="toolbar">
      <span class="muted">年度</span>
      <select class="sel" v-model.number="year">
        <option v-for="y in [2024,2025,2026,2027]" :key="y" :value="y">{{ y }}</option>
      </select>
      <span class="muted">版本</span>
      <select class="sel" v-model="version">
        <option v-for="v in ['年初预算','Q1调整','Q2调整','Q3调整']" :key="v">{{ v }}</option>
      </select>
      <span v-if="data" class="muted" style="margin-left:12px">
        待审批 {{ data.coverage?.pendingCount || 0 }} 项 · 已批准 {{ data.coverage?.approvedCount || 0 }} 项
      </span>
    </div>

    <!-- 管报并表 -->
    <div v-if="data?.pnl?.length" class="card" style="margin-top:10px">
      <h3>预估管理利润表（{{ year }}）</h3>
      <table>
        <thead><tr><th>项目</th><th style="text-align:right">预算</th><th style="text-align:right">{{ year - 1 }} 实际</th><th style="text-align:right">同比</th></tr></thead>
        <tbody>
          <template v-for="row in data.pnl" :key="row.label">
            <tr v-if="row.kind === 'group'" style="font-weight:700;background:var(--bg)">
              <td>{{ row.label }}</td>
              <td style="text-align:right">{{ fmtNum(row.budget) }}</td>
              <td style="text-align:right">{{ fmtNum(row.prevActual) }}</td>
              <td style="text-align:right" :style="polColor(row)">{{ fmtYoy(row.yoy) }}</td>
            </tr>
            <tr v-else-if="row.kind === 'subtotal'" style="font-weight:700">
              <td>{{ row.label }}</td>
              <td style="text-align:right">{{ fmtNum(row.budget) }}</td>
              <td style="text-align:right">{{ fmtNum(row.prevActual) }}</td>
              <td style="text-align:right" :style="polColor(row)">{{ fmtYoy(row.yoy) }}</td>
            </tr>
            <tr v-else-if="row.kind === 'ratio'" style="font-size:12px;color:var(--mut)">
              <td>{{ row.label }}</td>
              <td style="text-align:right">{{ row.budget != null ? (row.budget * 100).toFixed(1) + '%' : '—' }}</td>
              <td style="text-align:right">{{ row.prevActual != null ? (row.prevActual * 100).toFixed(1) + '%' : '—' }}</td>
              <td></td>
            </tr>
            <tr v-else>
              <td style="padding-left:20px">{{ row.label }}</td>
              <td style="text-align:right">{{ fmtNum(row.budget) }}</td>
              <td style="text-align:right">{{ fmtNum(row.prevActual) }}</td>
              <td style="text-align:right" :style="polColor(row)">{{ fmtYoy(row.yoy) }}</td>
            </tr>
          </template>
        </tbody>
      </table>
    </div>

    <!-- 提报明细 -->
    <div v-if="data?.submissions?.length" class="card" style="margin-top:10px">
      <h3>提报明细</h3>
      <table>
        <thead><tr><th>模板</th><th>范围</th><th>金额</th><th>上年同期</th><th>同比</th><th>状态</th><th>提交人</th><th>操作</th></tr></thead>
        <tbody>
          <tr v-for="s in data.submissions" :key="s.templateId + s.slice">
            <td>{{ s.templateName }}<small v-if="s.sliceLabel !== '(整表)'" style="color:var(--mut)"> · {{ s.sliceLabel }}</small></td>
            <td><span class="tag" :class="{ g: s.scope==='revenue', o: s.scope==='cost', m: s.scope==='expense' }">{{ { revenue: '收入', cost: '成本', expense: '费用' }[s.scope] || s.scope }}</span></td>
            <td style="text-align:right">{{ fmtNum(s.amount) }}</td>
            <td style="text-align:right">{{ s.prevActual != null ? fmtNum(s.prevActual) : '—' }}</td>
            <td style="text-align:right" :style="polColor(s)">{{ fmtYoy(s.yoy) }}</td>
            <td><span class="tag" :class="{ o: s.status==='submitted', g: s.status==='approved' }">{{ s.status === 'submitted' ? '待审批' : '已批准' }}</span></td>
            <td>{{ s.submittedBy }}</td>
            <td style="white-space:nowrap">
              <button v-if="s.status === 'submitted'" class="btn p sm" @click="doApprove(s.templateId, s.slice)">批准</button>
              <button v-if="s.status === 'submitted'" class="btn o sm" style="margin-left:4px" @click="doReject(s.templateId, s.slice)">驳回</button>
              <button v-if="s.status === 'approved'" class="btn o sm" @click="doReopen(s.templateId, s.slice)">解锁</button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <div v-if="!data" class="card" style="text-align:center;padding:40px;color:var(--mut)">
      加载中…
    </div>
    <div v-else-if="!data.submissions?.length" class="card" style="text-align:center;padding:40px;color:var(--mut)">
      暂无提交的预算审批项
    </div>
  </div>
</template>
