<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { fmtNum, getDetailPreview, getDetailTables, importDetailTable } from '../api'

defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' }
})

const tables = ref([])
const selectedTable = ref('')
const searchText = ref('')
const preview = ref(null)
const loadingTables = ref(false)
const loadingPreview = ref(false)
const error = ref('')
const page = ref(1)
const pageSize = 100
const importFile = ref(null)
const importInput = ref(null)
const importBusy = ref(false)
const importResult = ref(null)
const importError = ref('')

const filteredTables = computed(() => {
  const keyword = searchText.value.trim().toLowerCase()
  if (!keyword) return tables.value
  return tables.value.filter((item) =>
    item.name.toLowerCase().includes(keyword) ||
    (item.cnName || '').toLowerCase().includes(keyword) ||
    (item.comment || '').toLowerCase().includes(keyword)
  )
})

const selectedMeta = computed(() =>
  tables.value.find((item) => item.name === selectedTable.value) || null
)

const quickPicks = computed(() => tables.value.slice(0, 6))
const totalPages = computed(() => {
  const total = Number(preview.value?.total || 0)
  return Math.max(1, Math.ceil(total / pageSize))
})

function selectTable(name) {
  if (!name || selectedTable.value === name) return
  selectedTable.value = name
  page.value = 1
  importFile.value = null
  importResult.value = null
  importError.value = ''
  if (importInput.value) importInput.value.value = ''
}

function locateTable() {
  if (filteredTables.value.length) selectTable(filteredTables.value[0].name)
}

async function loadTables() {
  loadingTables.value = true
  error.value = ''
  try {
    tables.value = await getDetailTables()
    if (!selectedTable.value && tables.value.length) {
      selectedTable.value = tables.value[0].name
    }
  } catch (e) {
    error.value = '数据表列表加载失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
  } finally {
    loadingTables.value = false
  }
}

async function loadPreview() {
  if (!selectedTable.value) return
  loadingPreview.value = true
  error.value = ''
  try {
    preview.value = await getDetailPreview(selectedTable.value, page.value, pageSize)
  } catch (e) {
    error.value = '明细数据加载失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message)
  } finally {
    loadingPreview.value = false
  }
}

function prevPage() {
  if (page.value > 1) page.value -= 1
}

function nextPage() {
  if (page.value < totalPages.value) page.value += 1
}

function onImportFileChange(event) {
  importResult.value = null
  importError.value = ''
  const file = event.target.files?.[0] || null
  importFile.value = file
  const tableFromFile = file?.name?.replace(/\.csv$/i, '')
  if (tableFromFile && tables.value.some((item) => item.name === tableFromFile) && selectedTable.value !== tableFromFile) {
    selectedTable.value = tableFromFile
    page.value = 1
  }
}

async function importCsv() {
  if (!selectedTable.value || !importFile.value || importBusy.value) return
  importBusy.value = true
  importResult.value = null
  importError.value = ''
  error.value = ''
  try {
    const result = await importDetailTable(selectedTable.value, importFile.value, true)
    importResult.value = result
    page.value = 1
    await loadTables()
    await loadPreview()
  } catch (e) {
    const data = e?.response?.data
    importError.value = data?.message || data?.detail || e.message
  } finally {
    importBusy.value = false
  }
}

function displayCell(value) {
  if (value == null || value === '') return '--'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}

watch(selectedTable, loadPreview)
watch(page, loadPreview)
onMounted(loadTables)
</script>

<template>
  <div class="detail-page">
    <div class="detail-header">
      <div>
        <h2>明细查询</h2>
        <p>查看数据库现有数据表，按中英文表名快速定位，并直接预览表内明细。</p>
      </div>
    </div>

    <div v-if="error" class="err">{{ error }}</div>

    <div class="detail-search card">
      <div class="detail-search-main">
        <textarea
          v-model="searchText"
          class="detail-search-box"
          placeholder="输入中文表名、英文表名或备注，快速定位要查看的明细表"
        ></textarea>
        <button class="btn t detail-search-btn" @click="locateTable">定位表</button>
      </div>
      <div class="detail-chips">
        <button
          v-for="item in quickPicks"
          :key="item.name"
          class="detail-chip"
          @click="selectTable(item.name)"
        >
          {{ item.cnName || item.name }}
        </button>
      </div>
    </div>

    <div class="detail-layout">
      <aside class="detail-sidebar card">
        <div class="detail-sidebar-title">
          <span>数据库表</span>
          <small>{{ loadingTables ? '加载中...' : `${filteredTables.length} 张` }}</small>
        </div>
        <div class="detail-table-list">
          <button
            v-for="item in filteredTables"
            :key="item.name"
            class="detail-table-item"
            :class="{ on: selectedTable === item.name }"
            @click="selectTable(item.name)"
          >
            <div class="detail-table-top">
              <strong>{{ item.cnName || item.name }}</strong>
              <span>{{ fmtNum(item.rowCount || 0) }}</span>
            </div>
            <div class="detail-table-en">{{ item.name }}</div>
            <div class="detail-table-meta">
              <span>{{ item.category }}</span>
              <span>{{ item.columnCount }} 列</span>
            </div>
          </button>
          <div v-if="!loadingTables && !filteredTables.length" class="detail-empty">
            没有找到匹配的数据表
          </div>
        </div>
      </aside>

      <section class="detail-content card">
        <template v-if="selectedMeta">
          <div class="detail-content-head">
            <div>
              <h3>{{ selectedMeta.cnName || selectedMeta.name }}</h3>
              <div class="detail-content-sub">
                <span>{{ selectedMeta.name }}</span>
                <span>{{ selectedMeta.category }}</span>
                <span>预计 {{ fmtNum(selectedMeta.rowCount || 0) }} 条</span>
              </div>
            </div>
            <div class="detail-actions">
              <button class="btn o sm" :disabled="page <= 1 || loadingPreview" @click="prevPage">上一页</button>
              <button class="btn o sm" :disabled="page >= totalPages || loadingPreview" @click="nextPage">下一页</button>
            </div>
          </div>

          <div class="detail-import-box">
            <div class="detail-import-copy">
              <b>CSV 覆盖导入</b>
              <span>导入前会校验 CSV 表头与当前表字段一致，表头中的空格会自动兼容，文件名匹配表名时会自动定位对应表。</span>
            </div>
            <div class="detail-import-actions">
              <label class="btn o sm detail-file-btn">
                选择 CSV
                <input ref="importInput" type="file" accept=".csv,text/csv" @change="onImportFileChange" />
              </label>
              <span class="detail-file-name" :title="importFile?.name || ''">
                {{ importFile?.name || '未选择文件' }}
              </span>
              <button class="btn p sm" :disabled="!importFile || importBusy" @click="importCsv">
                {{ importBusy ? '导入中...' : '覆盖导入' }}
              </button>
            </div>
            <div v-if="importResult" class="detail-import-ok">
              已导入 {{ selectedMeta.cnName || importResult.table }}：{{ fmtNum(importResult.rows || 0) }} 条，{{ importResult.columns }} 列。
            </div>
            <div v-if="importError" class="detail-import-err">{{ importError }}</div>
          </div>

          <div v-if="selectedMeta.comment" class="detail-comment">{{ selectedMeta.comment }}</div>

          <div v-if="preview" class="detail-columns">
            <span v-for="col in preview.columns" :key="col.name" class="detail-column-pill">
              {{ col.name }}
            </span>
          </div>

          <div class="detail-table-wrap">
            <table v-if="preview && preview.columns.length">
              <thead>
                <tr>
                  <th v-for="col in preview.columns" :key="col.name">
                    <div>{{ col.name }}</div>
                    <small>{{ col.dataType }}</small>
                  </th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="(row, rowIndex) in preview.rows" :key="rowIndex">
                  <td v-for="col in preview.columns" :key="col.name" :title="displayCell(row[col.name])">
                    {{ displayCell(row[col.name]) }}
                  </td>
                </tr>
                <tr v-if="!loadingPreview && preview.rows.length === 0">
                  <td :colspan="preview.columns.length" class="detail-empty-row">当前表暂无数据</td>
                </tr>
              </tbody>
            </table>
            <div v-else-if="loadingPreview" class="loading">正在加载明细数据...</div>
            <div v-else class="detail-empty-row">当前表暂无字段信息</div>
          </div>

          <div v-if="preview" class="detail-footer">
            <span>第 {{ preview.page }} / {{ totalPages }} 页</span>
            <span>共 {{ fmtNum(preview.total || 0) }} 条，每页 {{ preview.pageSize }} 条</span>
          </div>
        </template>

        <div v-else class="loading">请选择左侧数据表</div>
      </section>
    </div>
  </div>
</template>
