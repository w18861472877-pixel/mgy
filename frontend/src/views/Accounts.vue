<script setup>
import { ref, onMounted } from 'vue'
import { getUsers, saveUser } from '../api'

defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 配置页不使用切片，仅吸收
const users = ref([])
const ROLE = { '财务总监': 'b', '成本会计': 'b', '车间主管': 'o', '只读': 'm' }
const ROLES = ['财务总监', '成本会计', '车间主管', '只读']
const MODS = [['overview', '概览'], ['inv', '库存'], ['cvp', '本量利'], ['prod', '生产'], ['ai', 'AI'], ['budget', '预算'], ['acct', '账号'], ['llm', '大模型']]
function has(u, k) { return u.modules === 'ALL' || (u.modules || '').split(',').includes(k) }

const showForm = ref(false)
const blank = () => ({ id: 0, username: '', displayName: '', role: '成本会计', modules: 'overview,inv,cvp,prod', dataScope: '机加生产部', status: '启用', password: '' })
const form = ref(blank())

async function load() { users.value = await getUsers() }
function add() { form.value = blank(); showForm.value = true }
function edit(u) { form.value = { id: u.id, username: u.username, displayName: u.display_name, role: u.role, modules: u.modules, dataScope: u.data_scope, status: u.status, password: '' }; showForm.value = true }
async function save() {
  if (!form.value.username || !form.value.displayName) { alert('请填写用户名和姓名'); return }
  if (!form.value.id && form.value.password.length < 12) { alert('创建账号时密码至少需要 12 个字符'); return }
  if (form.value.id && form.value.password && form.value.password.length < 12) { alert('新密码至少需要 12 个字符'); return }
  await saveUser(form.value); showForm.value = false; await load()
}
function toggleMod(k) {
  if (form.value.modules === 'ALL') return
  const arr = form.value.modules ? form.value.modules.split(',') : []
  const i = arr.indexOf(k); if (i >= 0) arr.splice(i, 1); else arr.push(k)
  form.value.modules = arr.join(',')
}
onMounted(load)
</script>

<template>
  <div class="card" style="margin-bottom:16px">
    <div class="between"><div><h3>账号管理</h3><div class="hint">不同角色看到的模块与数据权限不同 · 来源 app_user</div></div>
      <button class="btn p" @click="add">+ 新增账号</button></div>
    <table>
      <thead><tr><th>用户</th><th>角色</th><th>可见模块</th><th>数据权限</th><th>状态</th><th>操作</th></tr></thead>
      <tbody>
        <tr v-for="u in users" :key="u.id">
          <td>{{ u.display_name }}<span class="muted" style="font-size:11px"> @{{ u.username }}</span></td>
          <td><span class="tag" :class="ROLE[u.role] || 'm'">{{ u.role }}</span></td>
          <td class="muted" style="font-size:12px">{{ u.modules === 'ALL' ? '全部 9 个模块' : u.modules }}</td>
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
      <div class="field"><label>可见模块</label><input v-model="form.modules" placeholder="ALL 或 overview,inv,..." /></div>
      <div class="field"><label>{{ form.id ? '重置密码（留空不修改）' : '初始密码' }}</label><input v-model="form.password" type="password" autocomplete="new-password" placeholder="至少 12 个字符，不能使用默认密码" /></div>
    </div>
    <div class="field"><label>快捷勾选模块（modules=ALL 时忽略）</label>
      <div style="display:flex;flex-wrap:wrap;gap:6px;margin-top:4px">
        <span v-for="m in MODS" :key="m[0]" class="tag" :class="has(form, m[0]) ? 'g' : 'm'" style="cursor:pointer" @click="toggleMod(m[0])">{{ m[1] }}</span>
      </div>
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
