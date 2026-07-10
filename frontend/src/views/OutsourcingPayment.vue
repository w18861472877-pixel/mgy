<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { fmtMoney, fmtNum, getOutsourcingPayment, moneyScale, moneyUnit } from '../api'

const props = defineProps({ period: { type: String, default: 'all' }, unit: { type: String, default: 'wan' } })
const d = ref(null)
const error = ref('')
const trendEl = ref(null)
let trendChart
const showUnmatchedTable = ref(true)
const showSupplierDetailTable = ref(true)
const exportBusy = ref(false)

const rows = computed(() => d.value?.rows || [])
const supplierRows = computed(() => d.value?.bySupplier || [])
const processRows = computed(() => d.value?.byProcess || [])
const unmatchedRows = computed(() => d.value?.unmatchedPrices || [])
const supplierSkuDetails = computed(() => d.value?.supplierSkuDetails || [])
const unmatchedPage = ref(1)
const unmatchedPageSize = ref(10)
const unmatchedTotalPages = computed(() => Math.max(1, Math.ceil(unmatchedRows.value.length / unmatchedPageSize.value)))
const pagedUnmatchedRows = computed(() => {
  const start = (unmatchedPage.value - 1) * unmatchedPageSize.value
  return unmatchedRows.value.slice(start, start + unmatchedPageSize.value)
})
const unmatchedPageStart = computed(() => unmatchedRows.value.length ? (unmatchedPage.value - 1) * unmatchedPageSize.value + 1 : 0)
const unmatchedPageEnd = computed(() => Math.min(unmatchedRows.value.length, unmatchedPage.value * unmatchedPageSize.value))

function money(v, digits = 1) {
  return fmtMoney(v, props.unit, digits)
}

function unitLabel() {
  return moneyUnit(props.unit)
}

function chartValue(v) {
  return +(Number(v || 0) / moneyScale(props.unit)).toFixed(props.unit === 'yuan' ? 0 : 2)
}

function pct(v) {
  return (Number(v || 0) * 100).toFixed(1) + '%'
}

function changeUnmatchedPage(page) {
  unmatchedPage.value = Math.min(Math.max(1, page), unmatchedTotalPages.value)
}

function csvCell(v) {
  const s = String(v ?? '')
  return /[",\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s
}

function exportUnmatchedRows() {
  const headers = ['月份', 'SKU', '品名', '规格', '供应商', '供应商编码', '工艺', '工艺编码', '验收日期', '验收数量', '单位重量(KG)', '计费重量(KG)', '单据均价', `参考金额(${unitLabel()})`, '记录数', '原因']
  const lines = unmatchedRows.value.map((r) => [
    r.ym,
    r.skuCode,
    r.skuName,
    r.spec,
    r.supplierName,
    r.supplierCode,
    r.processName,
    r.processCode,
    r.maxReceiptDate && r.maxReceiptDate !== r.minReceiptDate ? `${r.minReceiptDate} 至 ${r.maxReceiptDate}` : r.minReceiptDate,
    fmtNum(r.receiptQty, 1),
    fmtNum(r.unitWeight, 4),
    fmtNum(r.chargeWeight, 4),
    fmtNum(r.avgDocumentPrice, 2),
    money(r.documentAmount),
    fmtNum(r.rowCount, 0),
    r.reason
  ])
  const csv = [headers, ...lines].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const blob = new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `未匹配单价SKU_${props.period || '全部'}_${unitLabel()}.csv`
  a.click()
  URL.revokeObjectURL(url)
}

function receiptRange(r) {
  return r.maxReceiptDate && r.maxReceiptDate !== r.minReceiptDate ? `${r.minReceiptDate} 至 ${r.maxReceiptDate}` : r.minReceiptDate
}

async function ensureSupplierDetails() {
  if (supplierSkuDetails.value.length) return true
  exportBusy.value = true
  try {
    const full = await getOutsourcingPayment(props.period, true)
    d.value = { ...d.value, supplierSkuDetails: full.supplierSkuDetails || [] }
    return supplierSkuDetails.value.length > 0
  } catch (e) {
    error.value = '导出明细加载失败：' + (e?.response?.data?.detail || e.message)
    return false
  } finally {
    exportBusy.value = false
  }
}

async function exportSupplierSkuDetails() {
  if (!await ensureSupplierDetails()) return
  const headers = ['月份', '供应商', '供应商编码', '工艺', '工艺编码', 'SKU', '品名', '规格', '验收日期', '异动别', '进货/退货单号', '工单单号', '验收数量', '单位重量(KG)', '计费重量(KG)', '重量单价(元/KG)', '单据单价(元)', `加工费金额(${unitLabel()})`, '价格来源', '匹配生效日期']
  const lines = supplierSkuDetails.value.map((r) => [
    r.ym,
    r.supplierName,
    r.supplierCode,
    r.processName,
    r.processCode,
    r.skuCode,
    r.skuName,
    r.spec,
    r.receiptDate || receiptRange(r),
    r.movementType,
    r.documentNo,
    r.workOrderNo,
    fmtNum(r.receiptQty, 1),
    fmtNum(r.unitWeight, 4),
    fmtNum(r.chargeWeight, 4),
    fmtNum(r.effectivePrice, 4),
    fmtNum(r.documentPrice, 4),
    money(r.payable),
    r.priceSource,
    r.matchedEffectiveDate || ''
  ])
  const csv = [headers, ...lines].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const blob = new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `供应商SKU加工费明细_${props.period || '全部'}_${unitLabel()}.csv`
  a.click()
  URL.revokeObjectURL(url)
}

async function exportSupplierDifferenceDetails() {
  if (!await ensureSupplierDetails()) return
  const headers = ['供应商', '供应商编码', '月份', '工艺', '工艺编码', 'SKU', '品名', '规格', '验收日期', '异动别', '进货/退货单号', '工单单号', '验收数量', '单位重量(KG)', '计费重量(KG)', '重量单价(元/KG)', `计算应付(${unitLabel()})`, `原币价税合计(${unitLabel()})`, `差异=原币价税合计-计算应付(${unitLabel()})`, '价格来源', '匹配生效日期']
  const lines = supplierSkuDetails.value.map((r) => {
    const diff = Number(r.originalAmountWithTax || 0) - Number(r.payable || 0)
    return [
      r.supplierName,
      r.supplierCode,
      r.ym,
      r.processName,
      r.processCode,
      r.skuCode,
      r.skuName,
      r.spec,
      r.receiptDate || receiptRange(r),
      r.movementType,
      r.documentNo,
      r.workOrderNo,
      fmtNum(r.receiptQty, 1),
      fmtNum(r.unitWeight, 4),
      fmtNum(r.chargeWeight, 4),
      fmtNum(r.effectivePrice, 4),
      money(r.payable),
      money(r.originalAmountWithTax),
      money(diff),
      r.priceSource,
      r.matchedEffectiveDate || ''
    ]
  })
  const csv = [headers, ...lines].map((line) => line.map(csvCell).join(',')).join('\r\n')
  const blob = new Blob(['\ufeff' + csv], { type: 'text/csv;charset=utf-8;' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `供应商应付与原币差异明细_${props.period || '全部'}_${unitLabel()}.csv`
  a.click()
  URL.revokeObjectURL(url)
}

function render() {
  if (!d.value) return
  const monthly = d.value.monthly || []
  trendChart = trendChart || echarts.init(trendEl.value)
  trendChart.setOption({
    tooltip: { trigger: 'axis', valueFormatter: (v) => fmtNum(v, props.unit === 'yuan' ? 0 : 1) + unitLabel() },
    legend: { bottom: 0, textStyle: { fontSize: 11 } },
    grid: { left: 64, right: 28, top: 24, bottom: 46 },
    xAxis: { type: 'category', data: monthly.map((x) => x.ym) },
    yAxis: { type: 'value', name: unitLabel() },
    series: [
      {
        name: '应付加工费',
        type: 'line',
        smooth: true,
        symbolSize: 7,
        data: monthly.map((x) => chartValue(x.payable)),
        lineStyle: { width: 3, color: '#2f6fed' },
        itemStyle: { color: '#2f6fed' },
        areaStyle: { color: 'rgba(47,111,237,.10)' }
      },
      {
        name: '应扣货款',
        type: 'line',
        smooth: true,
        symbolSize: 7,
        data: monthly.map((x) => chartValue(x.deduct)),
        lineStyle: { width: 3, color: '#ef4d63' },
        itemStyle: { color: '#ef4d63' }
      },
      {
        name: '净应付',
        type: 'line',
        smooth: true,
        symbolSize: 7,
        data: monthly.map((x) => chartValue(x.netPayable)),
        lineStyle: { width: 3, color: '#22a06b' },
        itemStyle: { color: '#22a06b' },
        areaStyle: { color: 'rgba(34,160,107,.08)' }
      }
    ]
  })
}

function onResize() {
  trendChart && trendChart.resize()
}

async function load() {
  error.value = ''
  try {
    d.value = await getOutsourcingPayment(props.period)
    unmatchedPage.value = 1
    await nextTick()
    render()
  } catch (e) {
    error.value = '加载失败：' + (e?.response?.data?.detail || e.message)
  }
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  load()
})

onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  trendChart && trendChart.dispose()
})

watch(() => props.period, load)
watch(() => props.unit, render)
watch(unmatchedPageSize, () => { unmatchedPage.value = 1 })
watch(unmatchedTotalPages, (v) => {
  if (unmatchedPage.value > v) unmatchedPage.value = v
})
</script>

<template>
  <div v-if="error" class="err">{{ error }}</div>
  <template v-if="d">
    <div class="kpis">
      <div class="kpi">
        <div class="lab">应付委外加工费</div>
        <div class="val">{{ money(d.payable) }}<small>{{ unitLabel() }}</small></div>
        <div class="sub">单位重量 × 重量单价 × 验收数量</div>
      </div>
      <div class="kpi">
        <div class="lab">应扣供应商货款</div>
        <div class="val">{{ money(d.deduct) }}<small>{{ unitLabel() }}</small></div>
        <span class="chip d">报废扣款</span>
      </div>
      <div class="kpi">
        <div class="lab">净应付货款</div>
        <div class="val">{{ money(d.netPayable) }}<small>{{ unitLabel() }}</small></div>
        <span class="chip u">应付 - 应扣</span>
      </div>
      <div class="kpi">
        <div class="lab">委外报废率</div>
        <div class="val">{{ pct(d.scrapRate) }}</div>
        <div class="sub">报废 {{ fmtNum(d.scrapQty, 0) }} 件</div>
      </div>
    </div>

    <div class="row">
      <div class="card">
        <h3>月度付款趋势</h3>
        <div class="hint">按验收/退货日归月 · 有效价应付、报废应扣、净应付</div>
        <div class="chart lg" ref="trendEl"></div>
      </div>
    </div>

    <div class="row c2">
      <div class="card">
        <div class="export-head">
          <div>
            <h3>供应商汇总</h3>
            <div class="hint">按供应商汇总应付、单据原币价税合计、应扣和净应付</div>
          </div>
          <button class="btn o sm" :disabled="exportBusy || !rows.length" @click="exportSupplierDifferenceDetails">{{ exportBusy ? '加载明细…' : '导出差异明细' }}</button>
        </div>
        <table>
          <thead>
            <tr><th>供应商</th><th>应付({{ unitLabel() }})</th><th>原币价税合计({{ unitLabel() }})</th><th>应扣({{ unitLabel() }})</th><th>净应付({{ unitLabel() }})</th></tr>
          </thead>
          <tbody>
            <tr v-for="r in supplierRows" :key="r.supplierCode">
              <td>{{ r.supplierName }}<div class="muted">{{ r.supplierCode }}</div></td>
              <td>{{ money(r.payable) }}</td>
              <td>{{ money(r.originalAmountWithTax) }}</td>
              <td class="neg">{{ money(r.deduct) }}</td>
              <td class="pos">{{ money(r.netPayable) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <div class="card">
        <h3>工艺汇总</h3>
        <div class="hint">按工艺查看加工费和扣款压力</div>
        <table>
          <thead>
            <tr><th>工艺</th><th>应付({{ unitLabel() }})</th><th>应扣({{ unitLabel() }})</th><th>净应付({{ unitLabel() }})</th></tr>
          </thead>
          <tbody>
            <tr v-for="r in processRows" :key="r.processCode">
              <td>{{ r.processName }}<div class="muted">{{ r.processCode }}</div></td>
              <td>{{ money(r.payable) }}</td>
              <td class="neg">{{ money(r.deduct) }}</td>
              <td class="pos">{{ money(r.netPayable) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>

    <div class="card">
      <div class="unmatched-head">
        <div>
          <h3>未匹配单价 SKU</h3>
          <div class="hint">未按工艺、委外供应商、生效日期或 SKU 单位重量命中计费依据；缺重量时无法正确计算加工费</div>
        </div>
        <div class="head-actions">
          <button class="btn o sm" type="button" @click="showUnmatchedTable = !showUnmatchedTable">{{ showUnmatchedTable ? '收起' : '展开' }}</button>
          <button class="btn o sm" :disabled="!unmatchedRows.length" @click="exportUnmatchedRows">导出表格</button>
        </div>
      </div>
      <div v-if="showUnmatchedTable && !unmatchedRows.length" class="ph">暂无未匹配单价 SKU</div>
      <div v-else-if="showUnmatchedTable" class="wide-table">
        <table>
          <thead>
            <tr>
              <th>月份</th>
              <th>SKU</th>
              <th>供应商</th>
              <th>工艺</th>
              <th>验收日期</th>
              <th>验收数量</th>
              <th>计费重量</th>
              <th>单据均价</th>
              <th>参考金额({{ unitLabel() }})</th>
              <th>记录数</th>
              <th>原因</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="(r, i) in pagedUnmatchedRows" :key="`${r.ym}-${r.skuCode}-${r.supplierCode}-${r.processCode}-${i}`">
              <td>{{ r.ym }}</td>
              <td>
                {{ r.skuName }}
                <div class="muted">{{ r.skuCode }}</div>
                <div v-if="r.spec" class="muted">{{ r.spec }}</div>
              </td>
              <td>{{ r.supplierName }}<div class="muted">{{ r.supplierCode }}</div></td>
              <td>{{ r.processName }}<div class="muted">{{ r.processCode }}</div></td>
              <td>{{ r.minReceiptDate }}<div v-if="r.maxReceiptDate !== r.minReceiptDate" class="muted">至 {{ r.maxReceiptDate }}</div></td>
              <td>{{ fmtNum(r.receiptQty, 1) }}</td>
              <td>{{ fmtNum(r.chargeWeight, 2) }}</td>
              <td>{{ fmtNum(r.avgDocumentPrice, 2) }}</td>
              <td>{{ money(r.documentAmount) }}</td>
              <td>{{ fmtNum(r.rowCount, 0) }}</td>
              <td class="neg">{{ r.reason }}</td>
            </tr>
          </tbody>
        </table>
        <div class="unmatched-pager">
          <span>第 {{ unmatchedPage }} / {{ unmatchedTotalPages }} 页，显示 {{ unmatchedPageStart }}-{{ unmatchedPageEnd }} 条，共 {{ fmtNum(unmatchedRows.length, 0) }} 条</span>
          <div class="pager-controls">
            <label>每页
              <select v-model.number="unmatchedPageSize">
                <option :value="10">10</option>
                <option :value="20">20</option>
                <option :value="50">50</option>
              </select>
            </label>
            <button class="btn o sm" :disabled="unmatchedPage <= 1" @click="changeUnmatchedPage(unmatchedPage - 1)">上一页</button>
            <button class="btn o sm" :disabled="unmatchedPage >= unmatchedTotalPages" @click="changeUnmatchedPage(unmatchedPage + 1)">下一页</button>
          </div>
        </div>
      </div>
    </div>

    <div class="card">
      <div class="export-head">
        <div>
          <h3>月度供应商工艺明细</h3>
          <div class="hint">每月 × 每个工艺 × 每个供应商；应付按单位重量 × 重量单价 × 验收数量，扣款按报废数量 × 半成品单位成本</div>
        </div>
        <div class="head-actions">
          <button class="btn o sm" type="button" @click="showSupplierDetailTable = !showSupplierDetailTable">{{ showSupplierDetailTable ? '收起' : '展开' }}</button>
          <button class="btn o sm" :disabled="exportBusy || !rows.length" @click="exportSupplierSkuDetails">{{ exportBusy ? '加载明细…' : '导出 SKU 明细' }}</button>
        </div>
      </div>
      <table v-if="showSupplierDetailTable">
        <thead>
          <tr>
            <th>月份</th>
            <th>供应商</th>
            <th>工艺</th>
            <th>验收数量</th>
            <th>计费重量</th>
            <th>重量单价</th>
            <th>应付({{ unitLabel() }})</th>
            <th>报废数</th>
            <th>应扣({{ unitLabel() }})</th>
            <th>净应付({{ unitLabel() }})</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="(r, i) in rows" :key="i">
            <td>{{ r.ym }}</td>
            <td>{{ r.supplierName }}<div class="muted">{{ r.supplierCode }}</div></td>
            <td>{{ r.processName }}<div class="muted">{{ r.processCode }}</div></td>
            <td>{{ fmtNum(r.receiptQty, 1) }}</td>
            <td>{{ fmtNum(r.chargeWeight, 2) }}</td>
            <td>{{ fmtNum(r.avgEffectivePrice, 2) }}</td>
            <td>{{ money(r.payable) }}</td>
            <td>{{ fmtNum(r.scrapQty, 0) }}</td>
            <td class="neg">{{ money(r.deduct) }}</td>
            <td class="pos">{{ money(r.netPayable) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </template>
  <div v-else class="loading">正在加载…</div>
</template>

<style scoped>
.unmatched-head,.export-head{display:flex;align-items:flex-start;justify-content:space-between;gap:14px;margin-bottom:12px}
.unmatched-head .hint,.export-head .hint{margin-bottom:0}
.head-actions{display:flex;align-items:center;gap:8px;flex-wrap:wrap;justify-content:flex-end}
.unmatched-pager{display:flex;align-items:center;justify-content:space-between;gap:14px;padding-top:14px;color:#74859f;font-size:12px}
.pager-controls{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.pager-controls label{display:flex;align-items:center;gap:6px}
.pager-controls select{border:1px solid var(--line);border-radius:8px;background:#fff;color:var(--text);padding:5px 8px;font-size:12px}
@media (max-width: 760px){
  .unmatched-head,.export-head,.unmatched-pager{flex-direction:column}
  .unmatched-head,.export-head{align-items:stretch}
  .head-actions{justify-content:flex-start}
  .pager-controls{width:100%;justify-content:flex-start}
}
</style>
