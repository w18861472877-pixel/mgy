<script setup>
import { computed, onMounted, ref, watch } from 'vue'
import { exportDetailTable, exportUnmatchedStandardCosts, fmtNum, getDetailPreview, getDetailTables, getSalesCostRecalculationPreview, importDetailTable, recalculateSalesCosts } from '../api'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  warehouse: { type: String, default: 'all' },
  user: { type: Object, default: () => ({}) }
})
const emit = defineEmits(['data-changed'])

const tables = ref([])
const selectedTable = ref('')
const searchText = ref('')
const preview = ref(null)
const loadingTables = ref(false)
const loadingPreview = ref(false)
const exportBusy = ref(false)
const error = ref('')
const page = ref(1)
const pageSize = 100
const importFile = ref(null)
const importInput = ref(null)
const importBusy = ref(false)
const importResult = ref(null)
const importError = ref('')
const importMode = ref('replace')
const importValidation = ref(null)
const importCostUnmatched = ref([])
const salesCostPeriod = ref(/^\d{4}-\d{2}$/.test(props.period) ? props.period : '')
const salesCostPreview = ref(null)
const salesCostBusy = ref(false)
const salesCostError = ref('')
const salesCostResult = ref(null)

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
const isLaborAllocation = computed(() => selectedTable.value === 'fact_labor_allocation')
const isPayroll = computed(() => selectedTable.value === 'fact_payroll')
const isSales = computed(() => selectedTable.value === 'fact_sales')
const isProduct = computed(() => selectedTable.value === 'dim_product')
const isItemMaster = computed(() => selectedTable.value === 'dim_item_master')
const isInventoryAging = computed(() => selectedTable.value === 'fact_inventory_aging')
const isInventoryCostMapping = computed(() => selectedTable.value === 'dim_inventory_cost_mapping')
const isProductPrice = computed(() => selectedTable.value === 'dim_product_price')
const isStandardCost = computed(() => selectedTable.value === 'fact_standard_cost')
const isSemiFinishedCost = computed(() => selectedTable.value === 'fact_semi_finished_cost')
const isOutsourcingPrice = computed(() => selectedTable.value === 'dim_outsourcing_price')
const isOutsourcingWeight = computed(() => selectedTable.value === 'dim_outsourcing_weight')
const supportsXlsxImport = computed(() => isLaborAllocation.value || isInventoryCostMapping.value)
const hasImportTemplate = computed(() => isLaborAllocation.value || isPayroll.value || isSales.value || isProduct.value || isItemMaster.value || isInventoryAging.value || isInventoryCostMapping.value || isProductPrice.value || isStandardCost.value || isSemiFinishedCost.value || isOutsourcingPrice.value || isOutsourcingWeight.value)
const salesCostCompany = computed(() => props.company || 'all')
const canManageData = computed(() => {
  const role = props.user?.role || ''
  if (role === 'admin' || role === '财务总监') return true
  const modules = props.user?.modules || ''
  return modules === 'ALL' || modules.split(',').map(item => item.trim()).includes('dataio')
})

const mappingTableAvailable = computed(() =>
  tables.value.some(item => item.name === 'dim_inventory_cost_mapping')
)
const itemMasterTableAvailable = computed(() =>
  tables.value.some(item => item.name === 'dim_item_master')
)
const inventoryAgingTableAvailable = computed(() =>
  tables.value.some(item => item.name === 'fact_inventory_aging')
)

const quickPicks = computed(() => {
  const preferred = ['dim_item_master', 'fact_inventory_aging', 'dim_inventory_cost_mapping']
  const picked = preferred
    .map(name => tables.value.find(item => item.name === name))
    .filter(Boolean)
  const rest = tables.value.filter(item => !preferred.includes(item.name)).slice(0, Math.max(0, 6 - picked.length))
  return [...picked, ...rest]
})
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
  importValidation.value = null
  importCostUnmatched.value = []
  salesCostPreview.value = null
  salesCostError.value = ''
  salesCostResult.value = null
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

async function exportCurrentTable() {
  if (!selectedTable.value || exportBusy.value) return
  const table = selectedTable.value
  exportBusy.value = true
  error.value = ''
  try {
    const response = await exportDetailTable(table)
    const url = URL.createObjectURL(response.data)
    const link = document.createElement('a')
    const disposition = response.headers?.['content-disposition'] || ''
    const responseName = disposition.match(/filename="?([^";]+)"?/i)?.[1]
    link.href = url
    link.download = responseName || `${table}.csv`
    document.body.appendChild(link)
    link.click()
    link.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) {
    let detail = e?.response?.data
    if (detail instanceof Blob) {
      try { detail = JSON.parse(await detail.text()) } catch { detail = null }
    }
    error.value = '导出失败：' + (detail?.message || detail?.detail || e.message)
  } finally {
    exportBusy.value = false
  }
}

function onImportFileChange(event) {
  importResult.value = null
  importError.value = ''
  importValidation.value = null
  importCostUnmatched.value = []
  const file = event.target.files?.[0] || null
  importFile.value = file
  const tableFromFile = file?.name?.replace(/\.(csv|xlsx)$/i, '')
  if (tableFromFile && tables.value.some((item) => item.name === tableFromFile) && selectedTable.value !== tableFromFile) {
    selectedTable.value = tableFromFile
    page.value = 1
  }
}

async function importCsv() {
  if (!selectedTable.value || !importFile.value || importBusy.value) return
  const confirming = Boolean(importValidation.value)
  if (confirming && (importMode.value === 'replace' || importValidation.value.duplicateFile)) {
    const actionText = importMode.value === 'replace'
      ? `用 ${importValidation.value.importedRows.toLocaleString('zh-CN')} 条数据覆盖 ${selectedTable.value} 当前 ${importValidation.value.existingRows.toLocaleString('zh-CN')} 条数据`
      : `向 ${selectedTable.value} 追加 ${importValidation.value.importedRows.toLocaleString('zh-CN')} 条数据`
    if (!window.confirm(`${importValidation.value.duplicateFile ? '⚠ 检测到相同文件内容以前已经导入过！\n\n' : ''}确认${actionText}？\n\n系统会先自动保存原表快照。`)) return
  }
  importBusy.value = true
  importResult.value = null
  importError.value = ''
  error.value = ''
  try {
    const result = await importDetailTable(selectedTable.value, importFile.value, importMode.value, confirming)
    if (result.requiresConfirmation) {
      importValidation.value = result
    } else {
      importResult.value = result
      importValidation.value = null
      importCostUnmatched.value = []
      importFile.value = null
      if (importInput.value) importInput.value.value = ''
      page.value = 1
      await loadTables()
      await loadPreview()
      emit('data-changed', { table: result.table, action: 'import' })
    }
  } catch (e) {
    const data = e?.response?.data
    importError.value = data?.message || data?.detail || e.message
    importCostUnmatched.value = Array.isArray(data?.unmatchedCosts) ? data.unmatchedCosts : []
  } finally {
    importBusy.value = false
  }
}

function csvCell(value) {
  const text = String(value ?? '')
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
}

function downloadCsv(name, headers, rows) {
  const csv = [headers, ...rows].map(row => row.map(csvCell).join(',')).join('\r\n')
  const url = URL.createObjectURL(new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8' }))
  const link = document.createElement('a')
  link.href = url
  link.download = name
  document.body.appendChild(link)
  link.click()
  link.remove()
  setTimeout(() => URL.revokeObjectURL(url), 0)
}

function exportImportCostUnmatched() {
  const headers = ['CSV行号', '订单时间', 'SKU', 'SKU2', '公司', '未匹配原因']
  downloadCsv('销售导入未匹配标准成本明细.csv', headers, importCostUnmatched.value.map(row => [row.rowNumber, row.orderDate, row.sku, row.sku2, row.company, row.reason]))
}

async function previewSalesCostRecalculation() {
  if (!salesCostPeriod.value || salesCostBusy.value) return
  salesCostBusy.value = true
  salesCostError.value = ''
  salesCostResult.value = null
  try {
    salesCostPreview.value = await getSalesCostRecalculationPreview(salesCostPeriod.value, salesCostCompany.value)
  } catch (e) {
    salesCostError.value = e?.response?.data?.message || e?.response?.data?.detail || e.message
  } finally {
    salesCostBusy.value = false
  }
}

async function exportExistingCostUnmatched() {
  if (!salesCostPeriod.value || salesCostBusy.value) return
  salesCostBusy.value = true
  salesCostError.value = ''
  try {
    const response = await exportUnmatchedStandardCosts(salesCostPeriod.value, salesCostCompany.value)
    const url = URL.createObjectURL(response.data)
    const link = document.createElement('a')
    link.href = url
    link.download = `销售未匹配标准成本_${salesCostPeriod.value}_${salesCostCompany.value}.csv`
    document.body.appendChild(link)
    link.click()
    link.remove()
    setTimeout(() => URL.revokeObjectURL(url), 0)
  } catch (e) {
    let detail = e?.response?.data
    if (detail instanceof Blob) {
      try { detail = JSON.parse(await detail.text()) } catch { detail = null }
    }
    salesCostError.value = detail?.message || detail?.detail || e.message
  } finally {
    salesCostBusy.value = false
  }
}

async function executeSalesCostRecalculation() {
  const summary = salesCostPreview.value?.summary
  if (!summary || summary.unmatchedRows || salesCostBusy.value) return
  if (!window.confirm(`确认重算 ${salesCostPeriod.value} / ${salesCostCompany.value} 的 ${fmtNum(summary.matchedRows)} 行销售成本？\n\n预计成本变化：${Number(summary.delta || 0).toLocaleString('zh-CN', { maximumFractionDigits: 2 })} 元。系统会先备份整张销售表。`)) return
  salesCostBusy.value = true
  salesCostError.value = ''
  try {
    const result = await recalculateSalesCosts(salesCostPeriod.value, salesCostCompany.value)
    salesCostBusy.value = false
    await previewSalesCostRecalculation()
    salesCostResult.value = result
    await loadPreview()
    emit('data-changed', { table: 'fact_sales', action: 'sales-cost-recalculation' })
  } catch (e) {
    salesCostError.value = e?.response?.data?.message || e?.response?.data?.detail || e.message
  } finally {
    salesCostBusy.value = false
  }
}

function displayCell(value) {
  if (value == null || value === '') return '--'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}

watch(selectedTable, loadPreview)
watch(page, loadPreview)
watch(importMode, () => {
  importValidation.value = null
  importResult.value = null
  importError.value = ''
  importCostUnmatched.value = []
})
watch(() => props.period, value => {
  if (/^\d{4}-\d{2}$/.test(value || '')) salesCostPeriod.value = value
})
watch(() => props.company, () => {
  salesCostPreview.value = null
  salesCostResult.value = null
  salesCostError.value = ''
})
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
      <div
        v-if="canManageData && (itemMasterTableAvailable || inventoryAgingTableAvailable || mappingTableAvailable)"
        class="detail-import-shortcuts"
      >
        <div class="detail-import-shortcuts-copy">
          <b>数据导入入口</b>
          <span>选中表后，在下方内容区上传 CSV 并覆盖导入；库龄需先导入品号信息，再填写快照日期后导入存货库龄。</span>
        </div>
        <div class="detail-import-shortcuts-actions">
          <button
            v-if="itemMasterTableAvailable"
            class="btn p sm"
            @click="selectTable('dim_item_master')"
          >
            1. 品号信息
          </button>
          <span v-if="itemMasterTableAvailable && inventoryAgingTableAvailable" class="detail-import-shortcuts-arrow">→</span>
          <button
            v-if="inventoryAgingTableAvailable"
            class="btn p sm"
            @click="selectTable('fact_inventory_aging')"
          >
            2. 存货库龄
          </button>
          <button
            v-if="mappingTableAvailable"
            class="btn o sm"
            @click="selectTable('dim_inventory_cost_mapping')"
          >
            库存成本映射
          </button>
        </div>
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
            <div class="detail-table-import" :class="{ empty: !item.latestImportAt }">
              <span>最新导入</span>
              <b>{{ item.latestImportAt || '暂无成功导入记录' }}</b>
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
                <span :class="selectedMeta.latestImportAt ? 'detail-imported-at' : 'detail-not-imported'">
                  最新导入：{{ selectedMeta.latestImportAt || '暂无记录' }}
                  <template v-if="selectedMeta.latestImportFile"> · {{ selectedMeta.latestImportFile }} · {{ selectedMeta.latestImportMode === 'append' ? '追加' : '覆盖' }}</template>
                </span>
              </div>
            </div>
            <div class="detail-actions">
              <button class="btn p sm" :disabled="exportBusy" @click="exportCurrentTable">
                {{ exportBusy ? '导出中...' : '导出全部 CSV' }}
              </button>
              <button class="btn o sm" :disabled="page <= 1 || loadingPreview" @click="prevPage">上一页</button>
              <button class="btn o sm" :disabled="page >= totalPages || loadingPreview" @click="nextPage">下一页</button>
            </div>
          </div>

          <div v-if="!canManageData" class="detail-readonly-notice">
            当前账号为只读明细权限：可以查询和导出，但不能导入数据或执行销售成本重算。
          </div>

          <div v-if="canManageData" class="detail-import-box">
            <div class="detail-import-copy">
              <b>{{ isLaborAllocation ? '人工工时分摊安全导入' : isInventoryCostMapping ? '库存标准成本映射安全导入' : 'CSV 安全导入' }}</b>
              <span>先模拟导入并回滚，确认影响行数后才正式执行；正式导入前会自动备份原表。</span>
              <span v-if="isLaborAllocation">可直接上传系统 Excel 模板；只读取“月度工时分摊”中的维护字段，自动公式列不会写入数据库。</span>
              <span v-if="isInventoryCostMapping">支持 XLSX 和 CSV；XLSX 固定读取“映射导入”工作表，只导入前 8 个维护字段，“系统读取成本表”和“校验结果”不会写入数据库。</span>
              <span v-if="isInventoryCostMapping">映射表可以先于成本表完整维护，不要求映射表、成品 SKU 表和标准成本表的 SKU 数量一致。导入仅拦截必填字段、日期、状态、重复版本和生效期间重叠；成本暂缺会提示“待补成本”，不会停止导入。</span>
              <span v-if="isPayroll">薪资模板已增加“用工性质”；旧模板未提供该列时自动按“正式员工”兼容。</span>
              <span v-if="isSales">销售收入按“导入实际收入 → 导入成交单价 → 生效价格表”处理；直接材料、委外加工、机加人工、包装人工由系统按销售日期匹配标准成本并乘销量，导入文件无需再填四项成本。</span>
              <span v-if="isProduct">成品主数据只维护 SKU、SKU2、品号、中文名和产品类别。新增产品时先导入本表，再到“成品销售价格历史”追加对应的生效价格记录。</span>
              <span v-if="isItemMaster">品号类别编码可直接使用 ERP 品号信息的“会计”列：10/S101=原材料、20/S201=半成品、30/S301=成品，辅材、工具和服务归入其他；主要仓库只保留作物料主数据，不参与存货分类。ERP 导出若品名为空，系统会自动用品号回填，不影响存货分类。</span>
              <span v-if="isInventoryAging">新版无仓库库龄模板按品号关联“品号信息”判定存货分类；请先覆盖导入品号信息，再填写本次库龄快照日期。仓库和仓库名称可省略，旧版带仓库模板仍兼容。</span>
              <span v-if="isProductPrice">按成品 SKU、公司和生效期间维护不含税基准价；同一日期不能存在重叠的启用价格。</span>
              <span v-if="isStandardCost">按 SKU2 维护四项单位标准成本、成本版本及生效期间；旧模板缺少版本字段时按 STANDARD-INIT 初始版本兼容。</span>
              <span v-if="isSemiFinishedCost">半成品单位成本必须满足：合计＝材料成本＋人工成本＋委外成本＋制造费用＋管理费用；任一行不一致、元件品号为空或合计为空都会整批回滚。</span>
              <span v-if="isOutsourcingPrice">计价方式填写“按重量”或“按件”；品名与委外进货表的品名匹配，品名为空表示供应商＋工艺通用价，填写品名表示品名专用价并优先匹配。旧模板中的“品号”会兼容转换为“品名”，未提供计价方式时按单位自动识别。</span>
              <span v-if="isOutsourcingWeight">仅按重量计价的 SKU 需要维护重量；优先按品号匹配，品号为空时兼容原有品名匹配。按件计价无需在本表维护重量。</span>
              <span v-if="selectedMeta.latestImportAt" class="detail-last-import">
                上次成功导入：{{ selectedMeta.latestImportAt }}，{{ selectedMeta.latestImportBy || '未知用户' }} 使用 {{ selectedMeta.latestImportFile }} {{ selectedMeta.latestImportMode === 'append' ? '追加' : '覆盖' }} {{ fmtNum(selectedMeta.latestImportRows || 0) }} 条。
              </span>
            </div>
            <div class="detail-import-actions">
              <label class="detail-import-mode">
                <span>导入方式</span>
                <select v-model="importMode" class="sel">
                  <option value="replace">覆盖导入</option>
                  <option value="append">追加导入</option>
                </select>
              </label>
              <label class="btn o sm detail-file-btn">
                {{ supportsXlsxImport ? '选择 XLSX / CSV' : '选择 CSV' }}
                <input ref="importInput" type="file" :accept="supportsXlsxImport ? '.xlsx,.csv,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet,text/csv' : '.csv,text/csv'" @change="onImportFileChange" />
              </label>
              <template v-if="isInventoryCostMapping">
                <a class="btn o sm" :href="`/api/detail/import-template?table=${selectedTable}`">下载 XLSX 模板</a>
                <a class="btn o sm" :href="`/api/detail/import-template?table=${selectedTable}&format=csv`">下载 CSV 模板</a>
              </template>
              <a v-else-if="hasImportTemplate" class="btn o sm" :href="`/api/detail/import-template?table=${selectedTable}`">下载导入模板</a>
              <span class="detail-file-name" :title="importFile?.name || ''">
                {{ importFile?.name || '未选择文件' }}
              </span>
              <button class="btn p sm" :disabled="!importFile || importBusy" @click="importCsv">
                {{ importBusy ? (importValidation ? '正式导入中...' : '校验中...') : importValidation ? `确认${importMode === 'replace' ? '覆盖' : '追加'}导入` : '校验并预览' }}
              </button>
            </div>
            <div v-if="importValidation" class="detail-import-confirm" :class="importMode">
              <div>
                <b>数据库模拟校验通过</b>
                <span>{{ importValidation.message }}</span>
              </div>
              <dl>
                <div><dt>现有数据</dt><dd>{{ fmtNum(importValidation.existingRows) }} 条</dd></div>
                <div><dt>{{ importMode === 'replace' ? '覆盖数据' : '追加数据' }}</dt><dd>{{ fmtNum(importValidation.importedRows) }} 条</dd></div>
                <div><dt>导入后预计</dt><dd>{{ fmtNum(importValidation.finalRows) }} 条</dd></div>
                <div><dt>保护措施</dt><dd>原表快照 + 事务回滚</dd></div>
              </dl>
              <p v-if="importValidation.duplicateFile" class="detail-duplicate-warning">
                ⚠ 相同内容已于 {{ importValidation.previousImport?.importedAt }} 由 {{ importValidation.previousImport?.importedBy || '未知用户' }} 导入，文件名 {{ importValidation.previousImport?.fileName }}。请勿重复导入。
              </p>
              <p v-if="importValidation.salesPricing" class="detail-pricing-summary">
                收入处理：实际收入 {{ fmtNum(importValidation.salesPricing.actualRevenueRows) }} 行，
                成交单价计算 {{ fmtNum(importValidation.salesPricing.transactionPriceRows) }} 行，
                价格表估算 {{ fmtNum(importValidation.salesPricing.priceTableRows) }} 行；
                未匹配价格基准 {{ fmtNum(importValidation.salesPricing.unmatchedBaselineRows) }} 行；
                四项成本自动匹配 {{ fmtNum(importValidation.salesPricing.costMatchedRows) }} 行。
              </p>
              <p v-if="importValidation.inventoryCostMappingQuality" class="detail-pricing-summary">
                映射覆盖：成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.finishedMappings) }} 条、半成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.semiMappings) }} 条；
                待补成本：成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.finishedCostMissing) }} 个编码、半成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.semiCostMissing) }} 个编码；
                事实表未映射：成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.finishedInventoryUnmapped) }} 个 SKU、半成品 {{ fmtNum(importValidation.inventoryCostMappingQuality.semiInventoryUnmapped) }} 个 SKU。
                成品映射目标未进入 SKU2 维度 {{ fmtNum(importValidation.inventoryCostMappingQuality.finishedProductSku2Missing) }} 个。
                以上缺口不会阻止本次映射导入。
              </p>
              <p v-if="importMode === 'replace'">确认后将清空原表再导入，请再次核对目标表和文件。</p>
              <p v-else>追加不会清空原表，但重复数据也会一并写入，请确认文件不含已导入记录。</p>
            </div>
            <div v-if="importResult" class="detail-import-ok">
              {{ importResult.mode === 'replace' ? '覆盖' : '追加' }}导入成功：本次 {{ fmtNum(importResult.importedRows || 0) }} 条，表内现有 {{ fmtNum(importResult.rows || 0) }} 条。
              原表快照：<code>{{ importResult.backup?.relativePath }}</code>。
              <template v-if="importResult.salesPricing">
                实际收入 {{ fmtNum(importResult.salesPricing.actualRevenueRows) }} 行，成交单价计算 {{ fmtNum(importResult.salesPricing.transactionPriceRows) }} 行，价格表估算 {{ fmtNum(importResult.salesPricing.priceTableRows) }} 行，四项成本自动计算 {{ fmtNum(importResult.salesPricing.costMatchedRows) }} 行。
              </template>
              <template v-if="importResult.inventoryCostMappingQuality">
                待补成本：成品 {{ fmtNum(importResult.inventoryCostMappingQuality.finishedCostMissing) }} 个编码、半成品 {{ fmtNum(importResult.inventoryCostMappingQuality.semiCostMissing) }} 个编码；事实表未映射：成品 {{ fmtNum(importResult.inventoryCostMappingQuality.finishedInventoryUnmapped) }} 个 SKU、半成品 {{ fmtNum(importResult.inventoryCostMappingQuality.semiInventoryUnmapped) }} 个 SKU；成品映射目标未进入 SKU2 维度 {{ fmtNum(importResult.inventoryCostMappingQuality.finishedProductSku2Missing) }} 个。
              </template>
            </div>
            <div v-if="importError" class="detail-import-err">
              <span>{{ importError }}</span>
              <button v-if="importCostUnmatched.length" class="btn o sm" @click="exportImportCostUnmatched">导出未匹配明细（{{ fmtNum(importCostUnmatched.length) }}）</button>
            </div>
          </div>

          <div v-if="isSales && canManageData" class="sales-cost-box">
            <div class="sales-cost-head">
              <div>
                <b>指定月份销售标准成本重算</b>
                <span>先预检、再导出未匹配项；只有全部匹配后才能执行。重算前自动备份 fact_sales，其他月份不受影响。</span>
              </div>
              <div class="sales-cost-actions">
                <label><span>月份</span><input v-model="salesCostPeriod" type="month" /></label>
                <label><span>公司范围</span><b>{{ salesCostCompany === 'all' ? '全部公司' : salesCostCompany }}</b></label>
                <button class="btn o sm" :disabled="!salesCostPeriod || salesCostBusy" @click="previewSalesCostRecalculation">{{ salesCostBusy ? '处理中...' : '预检成本' }}</button>
                <button class="btn o sm" :disabled="!salesCostPeriod || salesCostBusy || !salesCostPreview?.summary?.unmatchedRows" @click="exportExistingCostUnmatched">导出未匹配</button>
                <button class="btn p sm" :disabled="salesCostBusy || !salesCostPreview || salesCostPreview.summary.unmatchedRows > 0 || salesCostPreview.summary.rowCount === 0" @click="executeSalesCostRecalculation">确认重算</button>
              </div>
            </div>
            <template v-if="salesCostPreview">
              <div class="sales-cost-summary">
                <div><span>销售记录</span><b>{{ fmtNum(salesCostPreview.summary.rowCount) }}</b></div>
                <div><span>成本匹配</span><b>{{ fmtNum(salesCostPreview.summary.matchedRows) }} 行 / {{ (Number(salesCostPreview.summary.matchRate || 0) * 100).toFixed(1) }}%</b></div>
                <div><span>未匹配</span><b :class="salesCostPreview.summary.unmatchedRows ? 'neg' : 'pos'">{{ fmtNum(salesCostPreview.summary.unmatchedRows) }} 行 / {{ fmtNum(salesCostPreview.summary.unmatchedSkuCount) }} 个 SKU2</b></div>
                <div><span>预计成本变化</span><b :class="salesCostPreview.summary.delta > 0 ? 'neg' : 'pos'">{{ Number(salesCostPreview.summary.delta || 0).toLocaleString('zh-CN', { maximumFractionDigits: 2 }) }} 元</b></div>
              </div>
              <div class="sales-cost-components">
                <div v-for="item in salesCostPreview.summary.components" :key="item.name">
                  <b>{{ item.name }}</b>
                  <span>重算前 {{ Number(item.previous || 0).toLocaleString('zh-CN', { maximumFractionDigits: 2 }) }}</span>
                  <span>重算后 {{ Number(item.recalculated || 0).toLocaleString('zh-CN', { maximumFractionDigits: 2 }) }}</span>
                  <em :class="item.delta > 0 ? 'neg' : 'pos'">差额 {{ Number(item.delta || 0).toLocaleString('zh-CN', { maximumFractionDigits: 2 }) }}</em>
                </div>
              </div>
              <p v-if="salesCostPreview.summary.unmatchedRows" class="sales-cost-warning">存在未匹配记录，本次不会修改任何成本。请导出明细，在标准成本表补齐对应 SKU2 和生效日期后重新预检。</p>
            </template>
            <div v-if="salesCostResult" class="detail-import-ok">{{ salesCostResult.message }} 快照：<code>{{ salesCostResult.backup?.relativePath }}</code></div>
            <div v-if="salesCostError" class="detail-import-err">{{ salesCostError }}</div>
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

<style scoped>
.detail-header{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}
.detail-import-shortcuts{margin-top:12px;padding-top:12px;border-top:1px solid var(--border-subtle);display:flex;align-items:flex-start;justify-content:space-between;gap:12px;flex-wrap:wrap}
.detail-import-shortcuts-copy{display:flex;flex-direction:column;gap:4px;max-width:560px}
.detail-import-shortcuts-copy b{font-size:12px}
.detail-import-shortcuts-copy span{color:var(--text-muted);font-size:11px;line-height:1.5}
.detail-import-shortcuts-actions{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.detail-import-shortcuts-arrow{color:var(--text-muted);font-size:12px;font-weight:700}
.detail-import-err{display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap}
.detail-readonly-notice{margin:12px 0;padding:10px 12px;border:1px solid var(--border-subtle);background:var(--surface-raised);border-radius:8px;color:var(--text-muted);font-size:11px}
.sales-cost-box{margin:14px 0;padding:16px;border:1px solid var(--border-subtle);border-radius:12px;background:var(--surface-raised)}
.sales-cost-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px}.sales-cost-head>div:first-child{display:flex;flex-direction:column;gap:5px}.sales-cost-head>div:first-child span{color:var(--mut);font-size:11px;line-height:1.5}
.sales-cost-actions{display:flex;align-items:flex-end;justify-content:flex-end;gap:8px;flex-wrap:wrap}.sales-cost-actions label{display:flex;flex-direction:column;gap:4px;color:var(--mut);font-size:10px}.sales-cost-actions label b{min-height:31px;display:flex;align-items:center;padding:0 9px;border:1px solid var(--line);border-radius:7px;background:var(--surface-panel);color:var(--text);font-size:11px}.sales-cost-actions input{min-height:31px;border:1px solid var(--line);border-radius:7px;padding:0 8px;background:var(--surface-panel);color:var(--text)}
.sales-cost-summary{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px;margin-top:14px}.sales-cost-summary>div{padding:10px 12px;border:1px solid var(--border-subtle);border-radius:9px;background:var(--surface-panel)}.sales-cost-summary span{display:block;color:var(--mut);font-size:10px;margin-bottom:4px}.sales-cost-summary b{font-size:13px}
.sales-cost-components{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px;margin-top:8px}.sales-cost-components>div{display:flex;flex-direction:column;gap:3px;padding:9px 11px;border-radius:8px;background:var(--surface-raised);font-size:10px}.sales-cost-components b{font-size:11px}.sales-cost-components span{color:var(--text-muted)}.sales-cost-components em{font-style:normal;font-weight:700}
.sales-cost-warning{margin:9px 0 0;padding:9px 11px;border-radius:8px;background:var(--state-attention-soft);color:var(--state-attention);font-size:11px;border:1px solid var(--state-attention)}
@container page-content (max-width:1000px){.detail-header{flex-direction:column}.sales-cost-head{flex-direction:column}.sales-cost-actions{justify-content:flex-start}.sales-cost-summary,.sales-cost-components{grid-template-columns:repeat(2,minmax(0,1fr))}}
</style>
