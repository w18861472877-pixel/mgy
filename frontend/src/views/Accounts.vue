<script setup>
import { computed, ref, onMounted } from 'vue'
import { getUsers, saveUser } from '../api'

defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 配置页不使用切片，仅吸收
const users = ref([])
const ROLE = { '财务总监': 'b', '成本会计': 'b', '车间主管': 'o', '只读': 'm' }
const ROLES = ['财务总监', '成本会计', '车间主管', '只读']
const MODS = [['overview', '概览'], ['detailview', '明细查询（只读）'], ['dataio', '数据导入/成本重算'], ['inv', '库存'], ['cvp', '本量利'], ['prod', '生产成本'], ['outsourcing', '委外付款/采购分析'], ['ai', 'AI提问/报告'], ['budget', '预算'], ['acct', '账号'], ['llm', '大模型']]
function has(u, k) { return u.modules === 'ALL' || (u.modules || '').split(',').includes(k) }
function hasFullScope(u) { return (u.data_scope || u.dataScope || '').includes('全部厂区') && (u.data_scope || u.dataScope || '').includes('全部事业部') }

const showForm = ref(false)
const blank = () => ({ id: 0, username: '', displayName: '', role: '成本会计', modules: 'overview,inv,cvp,prod', dataScope: '机加生产部', status: '启用', password: '' })
const form = ref(blank())
const detailBusy = ref(0)
const scopeWarnings = computed(() => {
  const scope = (form.value.dataScope || '').trim()
  const fullScope = scope.includes('全部厂区') && scope.includes('全部事业部')
  const siteScope = scope.endsWith('厂区')
  const warnings = []
  if (has(form.value, 'prod') && !fullScope)
    warnings.push('“生产成本”目前只能用于“全部厂区 / 全部事业部”；当前数据范围下即使勾选也不会显示。')
  if (has(form.value, 'outsourcing') && !fullScope && !siteScope)
    warnings.push('“委外付款”支持全部范围或厂区范围；当前公司/汇总范围下即使勾选也不会显示。')
  if (has(form.value, 'detailview') && !fullScope)
    warnings.push('原始明细表目前无法按公司或厂区可靠拆分；要让该账号真正进入明细查询，数据权限还需设为“全部厂区 / 全部事业部”。')
  return warnings
})

async function load() { users.value = await getUsers() }
function add() { form.value = blank(); showForm.value = true }
function edit(u) { form.value = { id: u.id, username: u.username, displayName: u.display_name, role: u.role, modules: u.modules, dataScope: u.data_scope, status: u.status, password: '' }; showForm.value = true }
async function save() {
  if (!form.value.username || !form.value.displayName) { alert('请填写用户名和姓名'); return }
  if (!form.value.id && form.value.password.length < 8) { alert('创建账号时密码至少需要 8 个字符'); return }
  if (form.value.id && form.value.password && form.value.password.length < 8) { alert('新密码至少需要 8 个字符'); return }
  await saveUser(form.value); showForm.value = false; await load()
}
function moduleList(value) {
  return (value || '').split(',').map(item => item.trim()).filter(Boolean)
}
function setModules(items) {
  form.value.modules = [...new Set(items)].join(',')
}
function toggleMod(k) {
  if (form.value.modules === 'ALL') return
  const arr = moduleList(form.value.modules)
  const i = arr.indexOf(k)
  if (i >= 0) {
    arr.splice(i, 1)
    if (k === 'detailview') {
      const writeIndex = arr.indexOf('dataio')
      if (writeIndex >= 0) arr.splice(writeIndex, 1)
    }
  } else {
    arr.push(k)
    if (k === 'dataio' && !arr.includes('detailview')) arr.push('detailview')
  }
  setModules(arr)
}
function setPermissionMode(event) {
  form.value.modules = event.target.value === 'ALL' ? 'ALL' : ''
}
async function toggleDetailAccess(u) {
  if (detailBusy.value === u.id) return
  if (u.modules === 'ALL') {
    alert('该账号拥有全部模块权限，明细查询已固定为允许。请进入“编辑”改为自定义权限后再关闭。')
    return
  }
  detailBusy.value = u.id
  const modules = moduleList(u.modules)
  const enabled = modules.includes('detailview')
  const next = enabled
    ? modules.filter(item => item !== 'detailview' && item !== 'dataio')
    : [...modules, 'detailview']
  try {
    await saveUser({
      id: u.id,
      username: u.username,
      displayName: u.display_name,
      role: u.role,
      modules: [...new Set(next)].join(','),
      dataScope: u.data_scope,
      status: u.status,
      password: ''
    })
    await load()
  } finally {
    detailBusy.value = 0
  }
}
onMounted(load)
</script>

<template>
  <div class="card" style="margin-bottom:16px">
    <div class="between"><div><h3>账号管理</h3><div class="hint">不同角色看到的模块与数据权限不同 · 来源 app_user</div></div>
      <button class="btn p" @click="add">+ 新增账号</button></div>
    <table>
      <thead><tr><th>用户</th><th>角色</th><th>明细查询</th><th>可见模块</th><th>数据权限</th><th>状态</th><th>操作</th></tr></thead>
      <tbody>
        <tr v-for="u in users" :key="u.id">
          <td>{{ u.display_name }}<span class="muted" style="font-size:11px"> @{{ u.username }}</span></td>
          <td><span class="tag" :class="ROLE[u.role] || 'm'">{{ u.role }}</span></td>
          <td>
            <button class="detail-access-toggle" :class="{ on: has(u, 'detailview') }" :disabled="detailBusy === u.id" @click="toggleDetailAccess(u)">
              {{ has(u, 'detailview') ? (hasFullScope(u) ? '允许' : '已授权·范围受限') : '不允许' }}
            </button>
          </td>
          <td class="muted" style="font-size:12px">{{ u.modules === 'ALL' ? `全部 ${MODS.length} 个模块` : u.modules }}</td>
          <td>{{ u.data_scope }}</td>
          <td><span class="tag" :class="u.status === '启用' ? 'g' : 'r'">{{ u.status }}</span></td>
          <td><a class="muted" style="cursor:pointer;color:var(--accent)" @click="edit(u)">编辑</a></td>
        </tr>
      </tbody>
    </table>
  </div>

  <div v-if="showForm" class="card" style="margin-bottom:16px;border-color:var(--accent)">
    <div class="between"><h3>{{ form.id ? '编辑账号 #' + form.id : '新增账号' }}</h3>
      <a class="muted" style="cursor:pointer" @click="showForm = false">✕ 关闭</a></div>
    <div class="row c3" style="margin-top:12px">
      <div class="field"><label>用户名(登录)</label><input v-model="form.username" :disabled="form.id > 0" placeholder="如 zhangsan" /></div>
      <div class="field"><label>显示姓名</label><input v-model="form.displayName" placeholder="如 张三" /></div>
      <div class="field"><label>角色</label><select v-model="form.role"><option v-for="r in ROLES" :key="r">{{ r }}</option></select></div>
      <div class="field"><label>数据权限</label><input v-model="form.dataScope" placeholder="如 机加生产部 / 丹阳厂区" /></div>
      <div class="field"><label>状态</label><select v-model="form.status"><option>启用</option><option>停用</option></select></div>
      <div class="field"><label>权限模式</label><select :value="form.modules === 'ALL' ? 'ALL' : 'CUSTOM'" @change="setPermissionMode"><option value="CUSTOM">按模块选择</option><option value="ALL">全部模块</option></select></div>
      <div class="field"><label>{{ form.id ? '重置密码（留空不修改）' : '初始密码' }}</label><input v-model="form.password" type="password" autocomplete="new-password" placeholder="至少 8 个字符，不能使用默认密码" /></div>
    </div>
    <div class="field"><label>账号可见与可操作模块（全部模块模式时固定全选）</label>
      <div class="hint" style="margin-top:4px">“明细查询（只读）”只允许查看和导出；“数据导入/成本重算”才允许修改数据。数据权限还会二次限制菜单和接口。</div>
      <div style="display:flex;flex-wrap:wrap;gap:6px;margin-top:4px">
        <span v-for="m in MODS" :key="m[0]" class="tag" :class="has(form, m[0]) ? 'g' : 'm'" style="cursor:pointer" @click="toggleMod(m[0])">{{ m[1] }}</span>
      </div>
    </div>
    <div v-if="scopeWarnings.length" style="margin:10px 0;padding:10px 12px;border:1px solid var(--state-attention);background:var(--state-attention-soft);border-radius:8px;color:var(--state-attention);font-size:12px;line-height:1.7">
      <b>权限与数据范围存在冲突</b>
      <div v-for="warning in scopeWarnings" :key="warning">• {{ warning }}</div>
    </div>
    <button class="btn p" @click="save">{{ form.id ? '保存修改' : '创建账号' }}</button>
  </div>

  <div class="card">
    <h3>角色 · 模块权限矩阵</h3>
    <table class="permmx">
      <thead><tr><th>角色</th><th v-for="m in MODS" :key="m[0]">{{ m[1] }}</th></tr></thead>
      <tbody>
        <tr v-for="u in users" :key="u.id">
          <td>{{ u.role }}</td>
          <td v-for="m in MODS" :key="m[0]" style="text-align:center">
            <span :class="has(u, m[0]) ? 'ck' : 'x'">{{ has(u, m[0]) ? '✓' : '—' }}</span>
          </td>
        </tr>
      </tbody>
    </table>
  </div>
</template>

<style scoped>
.detail-access-toggle{border:1px solid var(--border-subtle);background:var(--surface-raised);color:var(--text-muted);border-radius:999px;padding:5px 10px;font-size:11px;font-weight:700;cursor:pointer}
.detail-access-toggle.on{border-color:var(--state-positive);background:var(--state-positive-soft);color:var(--state-positive)}
.detail-access-toggle:disabled{opacity:.55;cursor:wait}
</style>
