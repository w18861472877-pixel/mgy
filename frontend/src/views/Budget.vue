<script setup>
import { ref, onMounted, computed, watch } from 'vue'
import { getBudget, saveBudget, setBudgetStatus, getPeriods, fmtNum } from '../api'

const props = defineProps({ step: { type: Number, default: 2 }, period: { type: String, default: '' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } })
const step = ref(props.step || 2)
watch(() => props.step, v => { if (v) step.value = v })
const periodOptions = ref(['2026-05', '2026-06'])
const period = ref('2026-05')
const rows = ref([])
const STATUS = { '草稿': 'm', '待审批': 'o', '已通过': 'g', '已驳回': 'r' }
const L1 = ['制造费用', '管理费用', '销售费用']
const COMPANIES = ['机加生产部', '工装组', '时氪']
const form = ref({ company: '机加生产部', accountL1: '制造费用', accountL2: '', amount: null })

async function load() { rows.value = (await getBudget(period.value)).map(r => ({ ...r, _amt: r.amount })) }
async function addLine() {
  if (!form.value.accountL2 || !form.value.amount) { alert('请填写二级科目和金额'); return }
  await saveBudget({ id: 0, company: form.value.company, accountL1: form.value.accountL1, accountL2: form.value.accountL2, period: period.value, amount: Number(form.value.amount), submitter: '王经理' })
  form.value.accountL2 = ''; form.value.amount = null; await load()
}
async function saveAmt(r) { await saveBudget({ id: r.id, company: r.company, accountL1: r.account_l1, accountL2: r.account_l2, period: r.period, amount: Number(r._amt), submitter: r.submitter }); await load() }
async function setStatus(r, s) { await setBudgetStatus(r.id, s); await load() }

const pending = computed(() => rows.value.filter(r => r.status === '待审批'))
const total = computed(() => rows.value.reduce((a, b) => a + Number(b.amount || 0), 0))
const drafts = computed(() => rows.value.filter(r => r.status === '草稿' || r.status === '已驳回'))
onMounted(async () => {
  try {
    const ps = await getPeriods()
    if (ps?.length) { periodOptions.value = ps; if (!ps.includes(period.value)) period.value = ps.includes('2026-05') ? '2026-05' : ps[ps.length - 1] }
  } catch { /* 保留默认 */ }
  await load()
})
</script>

<template>
  <div class="toolbar">
    <span class="muted">预算期间</span>
    <select class="sel" v-model="period" @change="load"><option v-for="p in periodOptions" :key="p" :value="p">{{ p }}</option></select>
    <span class="muted">合计 {{ fmtNum(total) }} 元 · 待审批 {{ pending.length }} 项</span>
  </div>

  <!-- ① 编制 -->
  <div v-if="step === 1" class="row c12">
    <div class="card">
      <h3>预算明细（{{ period }}）</h3><div class="hint">来源 app_budget</div>
      <table>
        <thead><tr><th>事业部</th><th>一级科目</th><th>二级科目</th><th>金额(元)</th><th>状态</th></tr></thead>
        <tbody>
          <tr v-for="r in rows" :key="r.id"><td>{{ r.company }}</td><td>{{ r.account_l1 }}</td><td>{{ r.account_l2 }}</td>
            <td>{{ fmtNum(r.amount) }}</td><td><span class="tag" :class="STATUS[r.status]">{{ r.status }}</span></td></tr>
          <tr v-if="!rows.length"><td colspan="5" class="muted" style="text-align:center">暂无预算行，右侧新增</td></tr>
        </tbody>
      </table>
    </div>
    <div class="card">
      <h3>新增预算行</h3><div class="hint">新增后状态为「草稿」，到「填报」环节提交</div>
      <div class="field"><label>事业部</label><select v-model="form.company"><option v-for="c in COMPANIES" :key="c">{{ c }}</option></select></div>
      <div class="field"><label>一级科目</label><select v-model="form.accountL1"><option v-for="a in L1" :key="a">{{ a }}</option></select></div>
      <div class="field"><label>二级科目</label><input v-model="form.accountL2" placeholder="如 房租 / 折旧 / 办公费" /></div>
      <div class="field"><label>金额(元)</label><input v-model="form.amount" type="number" placeholder="0" /></div>
      <button class="btn p" @click="addLine">+ 添加到预算</button>
    </div>
  </div>

  <!-- ② 填报 -->
  <div v-else-if="step === 2" class="card">
    <h3>预算填报明细（{{ period }}）</h3><div class="hint">可直接改金额 → 保存；草稿/驳回项可「提交审批」</div>
    <table>
      <thead><tr><th>事业部</th><th>一级科目</th><th>二级科目</th><th>金额(元)</th><th>提交人</th><th>状态</th><th>操作</th></tr></thead>
      <tbody>
        <tr v-for="r in rows" :key="r.id">
          <td>{{ r.company }}</td><td>{{ r.account_l1 }}</td><td>{{ r.account_l2 }}</td>
          <td style="width:140px"><input v-model="r._amt" type="number" style="width:120px;border:1px solid var(--line);border-radius:6px;padding:5px 8px;text-align:right" /></td>
          <td>{{ r.submitter }}</td><td><span class="tag" :class="STATUS[r.status]">{{ r.status }}</span></td>
          <td style="white-space:nowrap">
            <button class="btn o sm" @click="saveAmt(r)">保存</button>
            <button v-if="r.status === '草稿' || r.status === '已驳回'" class="btn p sm" style="margin-left:6px" @click="setStatus(r, '待审批')">提交审批</button>
          </td>
        </tr>
        <tr v-if="!rows.length"><td colspan="7" class="muted" style="text-align:center">该期间暂无预算，去「编制」新增</td></tr>
      </tbody>
    </table>
  </div>

  <!-- ③ 审批 -->
  <div v-else class="row c12">
    <div class="card">
      <h3>审批汇总（{{ period }}）</h3><div class="hint">合计 {{ fmtNum(total) }} 元</div>
      <table>
        <thead><tr><th>事业部</th><th>二级科目</th><th>金额(元)</th><th>状态</th></tr></thead>
        <tbody>
          <tr v-for="r in rows" :key="r.id"><td>{{ r.company }}</td><td>{{ r.account_l2 }}</td>
            <td>{{ fmtNum(r.amount) }}</td><td><span class="tag" :class="STATUS[r.status]">{{ r.status }}</span></td></tr>
        </tbody>
      </table>
    </div>
    <div class="card">
      <h3>待我审批</h3><div class="hint">{{ pending.length }} 项待办</div>
      <div v-if="!pending.length" class="muted" style="padding:14px 0;font-size:13px">没有待审批项 🎉</div>
      <div v-for="r in pending" :key="r.id" class="block">
        <div class="between"><b>{{ r.company }} · {{ r.account_l2 }}</b><span class="tag o">待审批</span></div>
        <div class="muted" style="font-size:12px;margin:6px 0">{{ fmtNum(r.amount) }} 元 · 提交人 {{ r.submitter }}</div>
        <div><button class="btn p sm" @click="setStatus(r, '已通过')">通过</button>
          <button class="btn o sm" style="margin-left:8px" @click="setStatus(r, '已驳回')">驳回</button></div>
      </div>
    </div>
  </div>
</template>
