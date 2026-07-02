<script setup>
import { ref, onMounted } from 'vue'
import { getTemplates, getTemplate, createTemplate, updateTemplate, deleteTemplate, openTask, unopenTask, getAssignments, saveAssignments, getBudgetUsers, getBatches, fmtNum } from '../api'

const templates = ref([])
const scopeTab = ref('expense')
const versions = ref(['年初预算', 'Q1调整', 'Q2调整', 'Q3调整'])

// 编辑弹窗
const ed = ref({ show: false, id: 0, name: '', scope: 'expense', dims: [], measures: [] })

// 开启编制弹窗
const op = ref({ show: false, templateId: 0, year: new Date().getFullYear(), version: '年初预算' })

// 分发现状弹窗
const dist = ref({ show: false, templateId: 0, dimKey: '', dims: [], assignments: [], users: [] })

const filtered = ref([])
function filter() {
  filtered.value = templates.value.filter(t => t.scope === scopeTab.value)
}

async function load() {
  try { const r = await getTemplates(); templates.value = r.templates || []; versions.value = r.versions || versions.value; filter() }
  catch (e) { console.error(e) }
}

function scopeCn(s) { return { revenue: '收入', cost: '成本', expense: '费用', comprehensive: '综合' }[s] || s }

function startNew() { ed.value = { show: true, id: 0, name: '', scope: scopeTab.value, dims: [], measures: [{ key: '金额', label: '预算金额', unit: '元' }] } }

async function startEdit(id) {
  try { const r = await getTemplate(id); const t = r.template;
    ed.value = { show: true, id, name: t.name, scope: t.scope, dims: JSON.parse(JSON.stringify(t.dims || [])), measures: JSON.parse(JSON.stringify(t.measures || [])) }
  } catch (e) { alert('加载模板失败') }
}

async function doSaveTemplate() {
  const d = { name: ed.value.name, scope: ed.value.scope, dims: ed.value.dims, measures: ed.value.measures }
  try {
    if (ed.value.id) await updateTemplate(ed.value.id, d)
    else await createTemplate(d)
    ed.value.show = false; await load()
  } catch (e) { alert('保存失败: ' + (e.response?.data?.error || e.message)) }
}

async function doDelete(id) {
  if (!confirm('确定删除该模板？')) return
  try { await deleteTemplate(id); await load() } catch (e) { alert('删除失败') }
}

async function doOpen() {
  try {
    await openTask({ templateId: op.value.templateId, year: op.value.year, version: op.value.version })
    op.value.show = false; await load()
  } catch (e) { alert('开启失败: ' + (e.response?.data?.error || e.message)) }
}

async function doUnopen(tid, year, version) {
  if (!confirm(`确定撤回 ${year} ${version} 的编制任务？`)) return
  try { await unopenTask({ templateId: tid, year, version }); await load() } catch (e) { alert('撤回失败: ' + (e.response?.data?.error || e.message)) }
}

async function showAssignments(tid) {
  try {
    const [a, u] = await Promise.all([getAssignments(tid), getBudgetUsers()])
    dist.value = { show: true, templateId: tid, dimKey: a.dimKey || '', dims: a.dims || [], assignments: a.assignments || [], users: u.users || [] }
  } catch (e) { alert('加载分发现状失败') }
}

async function doSaveAssignments() {
  try {
    await saveAssignments({ templateId: dist.value.templateId, dimKey: dist.value.dimKey, assignments: dist.value.assignments })
    dist.value.show = false
  } catch (e) { alert('保存分发失败: ' + (e.response?.data?.error || e.message)) }
}

function toggleAssign(val, username) {
  const asg = dist.value.assignments.find(a => a.value === val)
  if (!asg) { dist.value.assignments.push({ value: val, usernames: [username] }); return }
  const idx = asg.usernames.indexOf(username)
  if (idx >= 0) asg.usernames.splice(idx, 1); else asg.usernames.push(username)
  if (!asg.usernames.length) dist.value.assignments = dist.value.assignments.filter(a => a.value !== val)
}

onMounted(load)
</script>

<template>
  <div class="budget-compose">
    <!-- 分类 tab -->
    <div class="toolbar">
      <button v-for="s in ['revenue','cost','expense']" :key="s" class="btn" :class="{ p: scopeTab === s }" style="margin-right:6px" @click="scopeTab = s">{{ { revenue: '收入', cost: '成本', expense: '费用' }[s] }}</button>
      <span class="sp"></span>
      <button class="btn p" @click="startNew">+ 新建模板</button>
    </div>

    <!-- 模板卡片 -->
    <div style="display:grid;grid-template-columns:repeat(auto-fill,minmax(320px,1fr));gap:12px;margin-top:10px">
      <div v-for="t in filtered" :key="t.id" class="card" style="padding:14px">
        <div class="between">
          <b>{{ t.name }}</b>
          <span class="tag" :class="{ g: t.published, m: !t.published }">{{ t.published ? '已发布' : '草稿' }}</span>
        </div>
        <div class="muted" style="font-size:12px;margin:6px 0">
          <span v-for="d in t.dims" :key="d.label" class="tag" style="margin-right:4px">{{ d.label }}({{ d.count }})</span>
          <span v-for="m in t.measures" :key="m.label" class="tag o" style="margin-right:4px">{{ m.label }}</span>
        </div>
        <!-- 编制任务 -->
        <div v-if="t.openTasks && t.openTasks.length" style="font-size:12px;margin:6px 0">
          <div v-for="ot in t.openTasks" :key="ot.year + ot.version" class="between" style="padding:2px 0">
            <span>{{ ot.year }} {{ ot.version }} · {{ ot.slices }} 切片 · 合计 {{ fmtNum(ot.total) }}</span>
            <span>
              <span v-if="ot.locked" class="tag o">已锁定</span>
              <span v-else class="tag m">编制中</span>
              <button class="btn o sm" style="margin-left:4px" @click="doUnopen(t.id, ot.year, ot.version)">撤回</button>
            </span>
          </div>
        </div>
        <div class="muted" v-else style="font-size:12px;margin:6px 0">尚未开启编制</div>
        <!-- 操作 -->
        <div style="margin-top:8px">
          <button class="btn o sm" @click="startEdit(t.id)">编辑</button>
          <button class="btn o sm" style="margin-left:4px" @click="op = { show: true, templateId: t.id, year: new Date().getFullYear(), version: '年初预算' }">开启编制</button>
          <button class="btn o sm" style="margin-left:4px" @click="showAssignments(t.id)">分发</button>
          <button v-if="!t.builtin" class="btn o sm" style="margin-left:4px;color:#e74c3c" @click="doDelete(t.id)">删除</button>
        </div>
      </div>
      <div v-if="!filtered.length" class="card" style="text-align:center;padding:40px;color:var(--mut)">暂无模板，点击「新建模板」创建</div>
    </div>

    <!-- 编辑弹窗 -->
    <div v-if="ed.show" class="modal-back" @click.self="ed.show = false">
      <div class="modal" style="max-width:600px">
        <h3>{{ ed.id ? '编辑模板' : '新建模板' }}</h3>
        <div class="field"><label>模板名</label><input v-model="ed.name" /></div>
        <div class="field"><label>类别</label><select v-model="ed.scope"><option value="revenue">收入</option><option value="cost">成本</option><option value="expense">费用</option></select></div>
        <div class="field"><label>度量</label>
          <div v-for="(m, mi) in ed.measures" :key="mi" style="display:flex;gap:8px;margin-bottom:4px">
            <input v-model="m.key" placeholder="键" style="width:100px" />
            <input v-model="m.label" placeholder="显示名" style="width:120px" />
            <input v-model="m.unit" placeholder="单位" style="width:60px" />
            <button class="btn o sm" @click="ed.measures.splice(mi, 1)">×</button>
          </div>
          <button class="btn o sm" @click="ed.measures.push({ key: '', label: '', unit: '元' })">+ 度</button>
        </div>
        <div style="margin-top:16px;text-align:right">
          <button class="btn o" @click="ed.show = false">取消</button>
          <button class="btn p" style="margin-left:8px" @click="doSaveTemplate">保存</button>
        </div>
      </div>
    </div>

    <!-- 开启编制弹窗 -->
    <div v-if="op.show" class="modal-back" @click.self="op.show = false">
      <div class="modal" style="max-width:360px">
        <h3>开启编制</h3>
        <div class="field"><label>年度</label><input v-model.number="op.year" type="number" /></div>
        <div class="field"><label>版本</label><select v-model="op.version"><option v-for="v in versions" :key="v">{{ v }}</option></select></div>
        <div style="margin-top:16px;text-align:right">
          <button class="btn o" @click="op.show = false">取消</button>
          <button class="btn p" @click="doOpen">确认开启</button>
        </div>
      </div>
    </div>

    <!-- 分发弹窗 -->
    <div v-if="dist.show" class="modal-back" @click.self="dist.show = false">
      <div class="modal" style="max-width:700px">
        <h3>行级分发</h3>
        <table>
          <thead><tr><th>维度取值</th><th v-for="u in dist.users" :key="u.username" style="font-size:11px">{{ u.displayName }}</th></tr></thead>
          <tbody>
            <tr v-for="d in dist.dims" :key="d.key">
              <td><b>{{ d.label }}</b></td>
              <td v-for="u in dist.users" :key="u.username" colspan="99" style="padding:4px">
                <span v-for="o in d.options" :key="o.value" style="margin-right:8px;white-space:nowrap">
                  <label style="font-size:12px;cursor:pointer">
                    <input type="checkbox" style="margin-right:2px"
                      :checked="dist.assignments.some(a => a.value === o.value && a.usernames.includes(u.username))"
                      @change="toggleAssign(o.value, u.username)" />{{ o.label || o.value }}
                  </label>
                </span>
              </td>
            </tr>
          </tbody>
        </table>
        <div style="margin-top:16px;text-align:right">
          <button class="btn o" @click="dist.show = false">取消</button>
          <button class="btn p" @click="doSaveAssignments">保存分发</button>
        </div>
      </div>
    </div>
  </div>
</template>
