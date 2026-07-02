<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { fmtNum, getDetailPreview, getDetailTables } from '../api'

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
