<script setup>
import { ref, onMounted, computed, watch } from 'vue'
import { getBudgetTasks, getGrid, saveGrid, submitBudget, reopenBudget, copyBudget, getBatches, fmtNum } from '../api'

const tasks = ref([])
const taskIdx = ref(-1)
const cur = computed(() => tasks.value[taskIdx.value] || null)
const grid = ref(null)
const dirty = ref(new Map())
const offset = ref(0)
const limit = ref(100)
const measureIdx = ref(0)
const busy = ref(false)
const copyFrom = ref({ year: 2026, version: '' })

const taskOptions = computed(() => {
  return tasks.value.map((t, i) => ({
    label: `${t.templateName} · ${t.year} · ${t.version} · ${t.sliceLabel || '(整表)'}`,
    value: i,
    status: t.status
  }))
})

const curMeasure = computed(() => {
  return (grid.value?.template?.measures || [])[measureIdx.value] || { key: '金额', label: '金额' }
})

const isDirty = computed(() => dirty.value.size > 0)
const locked = computed(() => cur.value && (cur.value.status === 'submitted' || cur.value.status === 'approved'))
const canEdit = computed(() => grid.value?.scope?.canEdit !== false && !locked.value)

async function loadTasks() {
  try { const r = await getBudgetTasks(); tasks.value = r.tasks || []; if (tasks.value.length && taskIdx.value < 0) taskIdx.value = 0 }
  catch (e) { console.error(e) }
}

async function loadGrid() {
  if (!cur.value) return
  dirty.value.clear()
  try {
    grid.value = await getGrid(cur.value.templateId, cur.value.year, cur.value.version, offset.value, limit.value, cur.value.slice)
  } catch (e) { console.error(e) }
}

function onCellInput(rowKey, month, val) {
  const key = `${curMeasure.value.key}|${rowKey}|${month}`
  if (val === '' || val === null || val === undefined) dirty.value.delete(key)
  else dirty.value.set(key, { rowKey, month, measure: curMeasure.value.key, amount: Number(val) })
}

function getCellValue(rowKey, month) {
  const key = `${curMeasure.value.key}|${rowKey}|${month}`
  if (dirty.value.has(key)) return dirty.value.get(key).amount
  const vals = grid.value?.values?.[rowKey]
  if (!vals) return ''
  const m = vals[month]
  if (!m) return ''
  return m[curMeasure.value.key] !== undefined ? m[curMeasure.value.key] : ''
}

async function doSave() {
  if (!dirty.value.size) return
  busy.value = true
  try {
    const cells = []
    for (const [key, d] of dirty.value) {
      const row = grid.value.rows.find(r => r.key === d.rowKey)
      if (!row) continue
      cells.push({ dimValues: row.dimValues, period: d.month, measure: d.measure, amount: d.amount })
    }
    await saveGrid({ templateId: cur.value.templateId, year: cur.value.year, version: cur.value.version, cells, slice: cur.value.slice })
    dirty.value.clear()
    await loadGrid()
  } catch (e) { alert('保存失败: ' + (e.response?.data?.error || e.message)) }
  finally { busy.value = false }
}

async function doSubmit() {
  if (isDirty.value && !confirm('还有未保存的修改，是否直接提交？')) return
  try {
    await submitBudget({ templateId: cur.value.templateId, year: cur.value.year, version: cur.value.version, slice: cur.value.slice })
    await loadTasks(); await loadGrid()
  } catch (e) { alert('提交失败: ' + (e.response?.data?.error || e.message)) }
}

async function doReopen() {
  try {
    await reopenBudget({ templateId: cur.value.templateId, year: cur.value.year, version: cur.value.version, slice: cur.value.slice })
    await loadTasks(); await loadGrid()
  } catch (e) { alert('撤回失败: ' + (e.response?.data?.error || e.message)) }
}

async function doCopy() {
  if (!copyFrom.value.year || !copyFrom.value.version) { alert('请选择来源年度和版本'); return }
  try {
    await copyBudget({ templateId: cur.value.templateId, fromYear: copyFrom.value.year, fromVersion: copyFrom.value.version, toYear: cur.value.year, toVersion: cur.value.version })
    await loadGrid()
  } catch (e) { alert('复制失败: ' + (e.response?.data?.error || e.message)) }
}

async function loadCopyBatches() {
  if (!cur.value) return
  try {
    const r = await getBatches(cur.value.templateId)
    copyFrom.value._batches = r.batches || []
  } catch (e) { /* ignore */ }
}

watch(taskIdx, () => { offset.value = 0; loadGrid(); loadCopyBatches() })
watch(offset, () => { if (cur.value) loadGrid() })
onMounted(loadTasks)
</script>

<template>
  <div class="budget-fill">
    <!-- 任务选择器 -->
    <div class="toolbar">
      <span class="muted">编制任务</span>
      <select class="sel" v-model="taskIdx">
        <option :value="-1" disabled>请选择任务</option>
        <option v-for="(t, i) in taskOptions" :key="i" :value="i">{{ t.label }} · {{ t.status }}</option>
      </select>
      <template v-if="cur">
        <span class="tag" :class="{ m: cur.status==='draft'||cur.status==='rejected', o: cur.status==='submitted', g: cur.status==='approved' }">{{ cur.status }}</span>
        <span v-if="isDirty" style="color:#e6a23c;font-weight:600;margin-left:8px">● 未保存</span>
        <span class="sp"></span>
        <button v-if="canEdit" class="btn p sm" @click="doSave" :disabled="busy || !isDirty">保存</button>
        <button v-if="canEdit" class="btn p sm" style="margin-left:6px" @click="doSubmit" :disabled="busy">提交审批</button>
        <button v-if="cur.status==='submitted'" class="btn o sm" style="margin-left:6px" @click="doReopen">撤回</button>
        <button v-if="!canEdit" class="btn o sm" style="margin-left:6px" @click="doReopen">解锁</button>
      </template>
    </div>

    <!-- 复制工具 -->
    <div v-if="cur && canEdit" class="toolbar" style="margin-top:4px;padding:6px 16px;background:var(--bg);border-radius:8px;font-size:12px">
      <span class="muted">从其他版本复制：</span>
      <select class="sel" v-model="copyFrom.year" style="width:80px">
        <option v-for="y in [2025,2026,2027]" :key="y" :value="y">{{ y }}</option>
      </select>
      <select class="sel" v-model="copyFrom.version" style="width:120px">
        <option v-for="v in ['年初预算','Q1调整','Q2调整','Q3调整']" :key="v" :value="v">{{ v }}</option>
      </select>
      <button class="btn o sm" @click="doCopy">复制</button>
    </div>

    <!-- 网格 -->
    <div v-if="grid && cur" class="card" style="margin-top:10px">
      <div class="between" style="margin-bottom:10px">
        <div>
          <span v-for="(m, mi) in grid.template.measures" :key="m.key"
            class="tag" :class="{ p: mi === measureIdx }" style="cursor:pointer;margin-right:4px"
            @click="measureIdx = mi">{{ m.label }}({{ m.unit || '元' }})</span>
        </div>
        <div style="font-size:12px;color:var(--mut)">
          共 {{ grid.total }} 行
          <button class="btn o sm" style="margin-left:8px" :disabled="offset <= 0" @click="offset = Math.max(0, offset - limit)">◀</button>
          <button class="btn o sm" :disabled="offset + limit >= grid.total" @click="offset = offset + limit">▶</button>
        </div>
      </div>

      <div style="overflow-x:auto">
        <table>
          <thead>
            <tr>
              <th v-for="col in grid.columns" :key="col" style="position:sticky;left:0;background:var(--bg);z-index:1">{{ col }}</th>
              <th v-for="m in grid.months" :key="m" style="text-align:right;min-width:90px">{{ m.slice(5) }}月</th>
              <th style="text-align:right">合计</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in grid.rows" :key="row.key">
              <td v-for="(col, ci) in grid.columns" :key="col" style="position:sticky;left:0;background:var(--surface-panel);z-index:0">{{ row.labels[ci] || row.dimValues[grid.template.dims[ci]?.key] }}</td>
              <td v-for="m in grid.months" :key="m" style="text-align:right">
                <input v-if="canEdit" type="number" style="width:80px;text-align:right;border:1px solid var(--line);border-radius:4px;padding:4px 6px"
                  :value="getCellValue(row.key, m)" @input="onCellInput(row.key, m, $event.target.value)" />
                <span v-else>{{ getCellValue(row.key, m) || '-' }}</span>
              </td>
              <td style="text-align:right;font-weight:600">
                {{ fmtNum(grid.months.reduce((s, m) => s + Number(getCellValue(row.key, m) || 0), 0)) }}
              </td>
            </tr>
          </tbody>
          <tfoot v-if="grid.totals">
            <tr style="font-weight:700;background:var(--bg)">
              <td v-for="col in grid.columns" :key="col">合计</td>
              <td v-for="m in grid.months" :key="m" style="text-align:right">{{ fmtNum((grid.totals[curMeasure.key] || {})[m] || 0) }}</td>
              <td style="text-align:right">{{ fmtNum(grid.grand[curMeasure.key] || 0) }}</td>
            </tr>
          </tfoot>
        </table>
      </div>
    </div>

    <div v-if="!tasks.length" class="card" style="text-align:center;padding:40px;color:var(--mut)">
      暂无可填报的编制任务。请联系管理员在「预算编制」中开启编制。
    </div>
  </div>
</template>
