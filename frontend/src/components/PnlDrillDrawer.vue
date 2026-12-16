<script setup>
import { computed, ref, watch } from 'vue'
import { fmtMoney, fmtNum, fmtPct, getOverviewDrilldown, moneyUnit } from '../api'

const props = defineProps({
  open: { type: Boolean, default: false },
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  unit: { type: String, default: 'wan' },
  row: { type: Object, default: null }
})
const emit = defineEmits(['close'])

const loading = ref(false)
const error = ref('')
const data = ref(null)
const search = ref('')
const activeSource = ref('')
const salesSort = ref('amount') // amount | delta

let seq = 0

async function load() {
  if (!props.open || !props.row) return
  const reqId = ++seq
  loading.value = true
  error.value = ''
  try {
    const params = {
      period: props.period,
      company: props.company,
      rowKey: props.row.key,
      level1: props.row.parent || (props.row.type === 'group' ? props.row.label : ''),
      level2: props.row.type === 'detail' ? props.row.label : '',
      search: search.value.trim() || undefined,
      source: activeSource.value || undefined
    }
    const res = await getOverviewDrilldown(params)
    if (reqId === seq) data.value = res
  } catch (e) {
    if (reqId === seq) error.value = e?.response?.data?.message || e?.message || '加载穿透明细失败'
  } finally {
    if (reqId === seq) loading.value = false
  }
}

watch(() => [props.open, props.row?.key, props.period, props.company], () => {
  if (props.open) {
    search.value = ''
    activeSource.value = ''
    salesSort.value = 'amount'
    load()
  }
})

function switchSource(src) {
  activeSource.value = activeSource.value === src ? '' : src
  load()
}

const sortedSalesItems = computed(() => {
  const list = [...(data.value?.items || [])]
  if (salesSort.value === 'delta') {
    list.sort((a, b) => Math.abs(Number(b.deltaAmount || 0)) - Math.abs(Number(a.deltaAmount || 0)))
  } else {
    list.sort((a, b) => Math.abs(Number(b.amount || 0)) - Math.abs(Number(a.amount || 0)))
  }
  return list
})

function fmtAmt(v) {
  return `${fmtMoney(v, props.unit, 2)}${moneyUnit(props.unit)}`
}

function fmtYuan(v) {
  if (v == null || Number.isNaN(Number(v))) return '--'
  return Number(v).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
}

function exportCsv() {
  if (!data.value?.items?.length) return
  const esc = (v) => {
    const s = String(v ?? '')
    return /[",\r\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s
  }
  let headers = []
  let rows = []
  if (data.value.kind === 'sales') {
    headers = ['SKU', 'SKU2', '品名', '产品类别', '品类', '公司', '销量', '单位指标(元)', '本期金额(元)', '占比', '上期金额(元)', '环比增减(元)']
    rows = sortedSalesItems.value.map(r => [
      r.sku, r.sku2, r.name, r.productLine, r.category, r.company, r.qty,
      Number(r.unitMetric || 0).toFixed(2), Number(r.amount || 0).toFixed(2),
      `${(Number(r.share || 0) * 100).toFixed(2)}%`,
      Number(r.prevAmount || 0).toFixed(2), Number(r.deltaAmount || 0).toFixed(2)
    ])
  } else {
    headers = ['月份', '公司', '一级科目', '二级科目', '数据来源', '业务日期', '单据/凭证号', '来源编码', '摘要/原因', '对方/仓库', '品号', '品名', '规格', '数量', '来源金额(元)', '标准成本编码', '标准单价', '计价方式', '核算金额(元)', '来源文件']
    rows = data.value.items.map(r => [
      r.ym, r.company, r.level1, r.level2, r.dataSource, r.businessDate, r.docNo, r.sourceCode,
      r.summary, r.counterparty, r.partNo, r.partName, r.spec, r.quantity ?? '',
      r.sourceAmount ?? '', r.standardCostCode, r.standardUnitCost ?? '', r.costMethod,
      r.accountingAmount ?? '', r.sourceFile
    ])
  }
  const csv = '\uFEFF' + [headers, ...rows].map(line => line.map(esc).join(',')).join('\r\n')
  const blob = new Blob([csv], { type: 'text/csv;charset=utf-8;' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `${data.value.title || '利润表穿透明细'}_${props.period}.csv`
  a.click()
  URL.revokeObjectURL(url)
}
</script>

<template>
  <Teleport to="body">
    <div v-if="open" class="drill-backdrop" @click.self="emit('close')">
      <aside class="drill-drawer" role="dialog" aria-modal="true">
        <header class="drill-head">
          <div>
            <h3>{{ data?.title || row?.label || '明细穿透' }}</h3>
            <p class="drill-sub">{{ period === 'all' ? '全部期间' : period }} · {{ company === 'all' ? '全部公司' : company }}</p>
          </div>
          <div class="drill-head-actions">
            <button v-if="data?.items?.length" class="btn o sm" @click="exportCsv">导出 CSV</button>
            <button class="btn o sm" @click="emit('close')">关闭</button>
          </div>
        </header>

        <div class="drill-toolbar">
          <input
            v-model="search"
            class="drill-search"
            :placeholder="data?.kind === 'sales' ? '搜索 SKU / 品名 / 产品类别...' : '搜索摘要 / 凭证号 / 品号 / 品名 / 供应商...'"
            @keyup.enter="load"
          />
          <button class="btn sm" @click="load">筛选</button>
          <template v-if="data?.kind === 'sales'">
            <button class="btn o sm" :class="{ active: salesSort === 'amount' }" @click="salesSort = 'amount'">按金额</button>
            <button class="btn o sm" :class="{ active: salesSort === 'delta' }" @click="salesSort = 'delta'">按环比变动</button>
          </template>
        </div>

        <div v-if="loading" class="drill-state">正在加载发生明细...</div>
        <div v-else-if="error" class="drill-err">{{ error }}</div>

        <div v-else-if="data" class="drill-body">
          <!-- 销售 / 四项直接成本穿透 -->
          <template v-if="data.kind === 'sales'">
            <div class="drill-kpis">
              <div class="kpi"><span>本期合计</span><b>{{ fmtAmt(data.summary.totalAmount) }}</b></div>
              <div class="kpi"><span>上期合计</span><b>{{ data.prevPeriod ? fmtAmt(data.summary.prevTotalAmount) : '--' }}</b></div>
              <div class="kpi">
                <span>环比增减</span>
                <b :class="data.summary.deltaAmount >= 0 ? 'pos' : 'neg'">
                  {{ data.prevPeriod ? ((data.summary.deltaAmount >= 0 ? '+' : '') + fmtAmt(data.summary.deltaAmount)) : '--' }}
                </b>
              </div>
              <div class="kpi"><span>涉及 SKU / 销量</span><b>{{ fmtNum(data.summary.skuCount) }} 款 / {{ fmtNum(data.summary.totalQty) }}</b></div>
            </div>

            <div class="drill-table-wrap">
              <table class="drill-table">
                <thead>
                  <tr>
                    <th>SKU / 品名</th>
                    <th>事业部</th>
                    <th class="num">销量</th>
                    <th class="num">本期金额(元)</th>
                    <th class="num">占比</th>
                    <th class="num">上期金额(元)</th>
                    <th class="num">环比增减(元)</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="(item, idx) in sortedSalesItems" :key="`${item.sku}-${item.company}-${idx}`">
                    <td>
                      <div class="main-cell">{{ item.sku }} <small v-if="item.sku2 && item.sku2 !== item.sku">({{ item.sku2 }})</small></div>
                      <div class="sub-cell">{{ item.name || item.productLine }}</div>
                    </td>
                    <td>{{ item.company || '未填' }}</td>
                    <td class="num">{{ fmtNum(item.qty) }}</td>
                    <td class="num"><b>{{ fmtYuan(item.amount) }}</b></td>
                    <td class="num muted">{{ fmtPct(item.share) }}</td>
                    <td class="num muted">{{ data.prevPeriod ? fmtYuan(item.prevAmount) : '--' }}</td>
                    <td class="num" :class="item.deltaAmount > 0 ? 'pos' : item.deltaAmount < 0 ? 'neg' : 'muted'">
                      {{ data.prevPeriod ? ((item.deltaAmount > 0 ? '+' : '') + fmtYuan(item.deltaAmount)) : '--' }}
                    </td>
                  </tr>
                  <tr v-if="!sortedSalesItems.length">
                    <td colspan="7" class="empty-row">当前条件下无销售明细</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </template>

          <!-- 费用与营业外收支穿透 -->
          <template v-else>
            <div class="drill-kpis">
              <div class="kpi"><span>利润表汇总额</span><b>{{ fmtAmt(data.reconciliation.summaryAmount) }}</b></div>
              <div class="kpi"><span>明细归集额</span><b>{{ data.hasDetail ? fmtAmt(data.reconciliation.detailAmount) : '未导明细' }}</b></div>
              <div class="kpi">
                <span>勾稽差异</span>
                <b :class="Math.abs(data.reconciliation.diffAmount) < 0.05 ? 'pos' : 'warn'">
                  {{ data.hasDetail ? fmtYuan(data.reconciliation.diffAmount) + ' 元' : '--' }}
                </b>
              </div>
              <div class="kpi"><span>发生笔数</span><b>{{ fmtNum(data.reconciliation.detailRowCount) }} 笔</b></div>
            </div>

            <div v-if="data.sourceSummary?.length" class="source-chips">
              <button class="chip" :class="{ active: !activeSource }" @click="activeSource = ''; load()">
                全部来源 ({{ fmtNum(data.reconciliation.detailRowCount) }})
              </button>
              <button
                v-for="s in data.sourceSummary"
                :key="s.dataSource"
                class="chip"
                :class="{ active: activeSource === s.dataSource }"
                @click="switchSource(s.dataSource)"
              >
                {{ s.dataSource }} · {{ s.rowCount }}笔 · {{ fmtAmt(s.accountingAmount) }}
              </button>
            </div>

            <div v-if="data.hasDetail" class="drill-table-wrap">
              <table class="drill-table">
                <thead>
                  <tr>
                    <th>日期 / 来源</th>
                    <th>凭证/单号 · 编码</th>
                    <th>摘要 / 物料明细</th>
                    <th class="num">数量</th>
                    <th class="num">来源金额(元)</th>
                    <th class="num">核算金额(元)</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="item in data.items" :key="item.id">
                    <td>
                      <div class="main-cell">{{ item.businessDate || item.ym }}</div>
                      <div class="sub-cell">{{ item.company }} · {{ item.dataSource }}</div>
                    </td>
                    <td>
                      <div class="main-cell">{{ item.docNo || '--' }}</div>
                      <div class="sub-cell">{{ item.sourceCode }} {{ item.level2 }}</div>
                    </td>
                    <td>
                      <div class="main-cell">{{ item.partNo ? `${item.partNo} ${item.partName}` : (item.summary || item.sourceName) }}</div>
                      <div class="sub-cell">
                        <span v-if="item.partNo && item.spec">{{ item.spec }} · </span>
                        <span v-if="item.partNo && item.summary">{{ item.summary }} · </span>
                        <span v-if="item.counterparty">{{ item.counterparty }} · </span>
                        <span class="tag" :class="{ std: item.costMethod.includes('标准成本') }">{{ item.costMethod }}</span>
                        <span v-if="item.standardCostCode" class="muted"> ({{ item.standardCostCode }} @{{ item.standardUnitCost }})</span>
                      </div>
                    </td>
                    <td class="num">{{ item.quantity != null ? `${fmtNum(item.quantity)}${item.unit || ''}` : '--' }}</td>
                    <td class="num muted">{{ fmtYuan(item.sourceAmount) }}</td>
                    <td class="num"><b>{{ fmtYuan(item.accountingAmount) }}</b></td>
                  </tr>
                  <tr v-if="!data.items.length">
                    <td colspan="6" class="empty-row">当前筛选条件下无匹配明细</td>
                  </tr>
                </tbody>
              </table>
            </div>

            <div v-else class="no-detail-box">
              <p><b>当前所选期间尚未导入底层凭证/存货单据明细</b>（仅包含历史汇总表 <code>fact_expense</code> 数据）。可在【数据导入导出 → 明细查询 → 期间费用发生明细】中直接拖入易飞原表导入。</p>
              <table v-if="data.summaryBreakdown?.length" class="drill-table">
                <thead>
                  <tr><th>月份</th><th>事业部</th><th>一级科目</th><th>二级科目</th><th class="num">汇总金额(元)</th></tr>
                </thead>
                <tbody>
                  <tr v-for="(s, i) in data.summaryBreakdown" :key="i">
                    <td>{{ s.ym }}</td>
                    <td>{{ s.company }}</td>
                    <td>{{ s.level1 }}</td>
                    <td>{{ s.level2 }}</td>
                    <td class="num"><b>{{ fmtYuan(s.amount) }}</b></td>
                  </tr>
                </tbody>
              </table>
            </div>

            <details v-if="data.payrollReference?.length" class="payroll-ref">
              <summary>交叉参考：同期间薪资明细（制费-间接人工，共 {{ data.payrollReference.length }} 个岗位）</summary>
              <table class="drill-table">
                <thead>
                  <tr><th>月份</th><th>分组</th><th>岗位</th><th>用工性质</th><th class="num">人数</th><th class="num">总工时</th><th class="num">企业人工成本(元)</th></tr>
                </thead>
                <tbody>
                  <tr v-for="(p, i) in data.payrollReference" :key="i">
                    <td>{{ p.ym }}</td>
                    <td>{{ p.groupName }}</td>
                    <td>{{ p.position }}</td>
                    <td>{{ p.employmentType }}</td>
                    <td class="num">{{ p.headcount }}</td>
                    <td class="num">{{ fmtNum(p.totalHours) }}</td>
                    <td class="num"><b>{{ fmtYuan(p.companyCost) }}</b></td>
                  </tr>
                </tbody>
              </table>
            </details>
          </template>
        </div>
      </aside>
    </div>
  </Teleport>
</template>

<style scoped>
.drill-backdrop{position:fixed;inset:0;background:rgba(10,14,20,.56);z-index:2600;display:flex;justify-content:flex-end}
.drill-drawer{width:min(920px,94vw);height:100vh;background:var(--surface-panel,#fff);color:var(--text-strong,#0f172a);display:flex;flex-direction:column;box-shadow:var(--shadow-float,-8px 0 32px rgba(0,0,0,.28));border-left:1px solid var(--border-subtle,#e2e8f0)}
.drill-head{display:flex;justify-content:space-between;align-items:center;padding:16px 20px;border-bottom:1px solid var(--border-subtle,#e2e8f0);background:var(--surface-topbar,var(--surface-panel,#fff))}
.drill-head h3{margin:0;font-size:17px;color:var(--text-strong,#0f172a)}
.drill-sub{margin:4px 0 0;font-size:12px;color:var(--text-muted,#64748b)}
.drill-head-actions{display:flex;gap:8px}
.drill-toolbar{display:flex;gap:8px;padding:12px 20px;border-bottom:1px solid var(--border-subtle,#e2e8f0);align-items:center;flex-wrap:wrap;background:var(--surface-panel,#fff)}
.drill-search{flex:1;min-width:200px;padding:7px 10px;border:1px solid var(--border-strong,#cbd5e1);border-radius:6px;background:var(--surface-raised,#f8fafc);color:var(--text-strong,#0f172a);font-size:13px;outline:none;transition:border-color .15s}
.drill-search::placeholder{color:var(--text-muted,#64748b)}
.drill-search:focus{border-color:var(--accent-finance,#1d4ed8)}
.drill-body{flex:1;overflow:auto;padding:16px 20px;display:flex;flex-direction:column;gap:14px}
.drill-kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:10px}
.kpi{padding:10px 12px;border-radius:8px;border:1px solid var(--border-subtle,#e2e8f0);background:var(--surface-raised,#f8fafc);display:flex;flex-direction:column;gap:4px}
.kpi span{font-size:12px;color:var(--text-muted,#64748b)}
.kpi b{font-size:15px;color:var(--text-strong,#0f172a)}
.source-chips{display:flex;gap:8px;flex-wrap:wrap}
.chip{padding:5px 10px;border-radius:999px;border:1px solid var(--border-strong,#cbd5e1);background:var(--surface-raised,transparent);color:var(--text-body,#334155);font-size:12px;cursor:pointer;transition:background .15s,border-color .15s,color .15s}
.chip:hover{background:var(--surface-hover,#f1f5f9);color:var(--text-strong,#0f172a);border-color:var(--accent-finance,#1d4ed8)}
.chip.active{background:var(--accent-finance,#1d4ed8);color:var(--accent-on,#fff);border-color:transparent}
.drill-table-wrap{overflow:auto;border:1px solid var(--border-subtle,#e2e8f0);border-radius:8px;background:var(--surface-panel,#fff)}
.drill-table{width:100%;border-collapse:collapse;font-size:12.5px;color:var(--text-body,#334155)}
.drill-table th,.drill-table td{padding:8px 10px;border-bottom:1px solid var(--border-subtle,#e2e8f0);text-align:left;vertical-align:top}
.drill-table th{background:var(--surface-raised,#f8fafc);color:var(--text-muted,#64748b);font-weight:600;position:sticky;top:0;z-index:1;white-space:nowrap}
.drill-table tbody tr:hover{background:var(--surface-hover,#f1f5f9)}
.drill-table td b{color:var(--text-strong,#0f172a)}
.drill-table .num{text-align:right;white-space:nowrap;font-variant-numeric:tabular-nums}
.main-cell{font-weight:500;line-height:1.35;color:var(--text-strong,#0f172a)}
.sub-cell{font-size:11.5px;color:var(--text-muted,#64748b);margin-top:2px;line-height:1.35}
.tag{display:inline-block;padding:1px 6px;border-radius:4px;font-size:11px;background:var(--surface-raised,rgba(100,116,139,.14));color:var(--text-body,#475569);border:1px solid var(--border-subtle,#e2e8f0)}
.tag.std{background:var(--state-positive-soft,rgba(16,185,129,.16));color:var(--state-positive,#059669);border-color:transparent}
.pos{color:var(--state-positive,#059669)}
.neg{color:var(--state-negative,#dc2626)}
.warn{color:var(--state-attention,#d97706)}
.muted{color:var(--text-muted,#64748b)}
.drill-state,.drill-err{padding:28px 20px;text-align:center;color:var(--text-muted,#64748b)}
.drill-err{color:var(--state-negative,#dc2626)}
.empty-row{text-align:center;color:var(--text-muted,#64748b);padding:20px}
.no-detail-box{padding:12px;border-radius:8px;border:1px dashed var(--border-strong,#cbd5e1);background:var(--surface-raised,#f8fafc);display:flex;flex-direction:column;gap:10px;color:var(--text-body,#334155)}
.no-detail-box p{margin:0;font-size:13px;line-height:1.5}
.no-detail-box code{padding:1px 5px;border-radius:4px;background:var(--surface-panel,#fff);border:1px solid var(--border-subtle,#e2e8f0);font-size:12px}
.payroll-ref{border:1px solid var(--border-subtle,#e2e8f0);border-radius:8px;padding:10px 12px;background:var(--surface-raised,#f8fafc)}
.payroll-ref summary{cursor:pointer;font-size:13px;font-weight:600;margin-bottom:8px;color:var(--text-strong,#0f172a)}
.btn.active{background:var(--accent-finance,#1d4ed8);color:var(--accent-on,#fff);border-color:transparent}
</style>
