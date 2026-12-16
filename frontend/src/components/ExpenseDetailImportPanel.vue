<script setup>
import { computed, ref, watch } from 'vue'
import { fmtNum, importExpenseDetails } from '../api'

const props = defineProps({
  period: { type: String, default: '' },
  company: { type: String, default: '机加生产部' },
  canManage: { type: Boolean, default: false }
})
const emit = defineEmits(['imported'])

const defaultMonth = () => {
  if (/^\d{4}-\d{2}$/.test(props.period)) return props.period
  const now = new Date()
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}`
}

const targetPeriod = ref(defaultMonth())
const targetCompany = ref(['机加生产部', '工装组', '时氪'].includes(props.company) ? props.company : '机加生产部')
const refreshMode = ref('subjects')
const allowCostFallback = ref(false)
const files = ref([])
const fileInput = ref(null)
const busy = ref(false)
const error = ref('')
const preview = ref(null)
const committed = ref(null)

const hasBlockers = computed(() => !preview.value?.canCommit || !preview.value?.previewToken)

watch([targetPeriod, targetCompany, refreshMode, allowCostFallback], () => {
  preview.value = null
  committed.value = null
  error.value = ''
})

function onFileChange(e) {
  allowCostFallback.value = false
  files.value = Array.from(e.target.files || [])
  preview.value = null
  committed.value = null
  error.value = ''
}

function removeFile(idx) {
  allowCostFallback.value = false
  files.value.splice(idx, 1)
  preview.value = null
  committed.value = null
}

async function runImport(confirm) {
  if (!files.value.length) {
    error.value = '请先选择至少一个易飞总账或存货单据文件。'
    return
  }
  if (!/^\d{4}-\d{2}$/.test(targetPeriod.value)) {
    error.value = '归属月份格式应为 YYYY-MM（例如 2026-11）。'
    return
  }
  if (!confirm) preview.value = null
  busy.value = true
  error.value = ''
  try {
    const res = await importExpenseDetails({
      period: targetPeriod.value,
      company: targetCompany.value,
      refreshMode: refreshMode.value,
      allowCostFallback: allowCostFallback.value,
      confirm,
      previewToken: preview.value?.previewToken,
      files: files.value
    })
    if (confirm) {
      committed.value = res
      preview.value = null
      emit('imported', res)
    } else {
      preview.value = res
      committed.value = null
    }
  } catch (e) {
    preview.value = null
    error.value = e?.response?.data?.message || e?.response?.data?.detail || e?.message || '操作失败'
  } finally {
    busy.value = false
  }
}

function fmtYuan(v) {
  return Number(v || 0).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
}

const unmatchedBuckets = computed(() => {
  const list = preview.value?.unmatchedCostItems || []
  const dedup = (items, keyFn) => {
    const map = new Map()
    for (const item of items) {
      const k = keyFn(item)
      if (k && !map.has(k)) map.set(k, item)
    }
    return [...map.values()]
  }
  return {
    itemMaster: dedup(list.filter(x => x.status === '品号未入主数据'), x => x.partNo),
    semiCost: dedup(list.filter(x => x.status === '缺少半成品标准成本' || x.status === '半成品标准成本歧义'), x => x.standardCostCode || x.partNo),
    finishedCost: dedup(list.filter(x => x.status === '缺少成品标准成本'), x => x.standardCostCode || x.partNo),
    finishedMap: dedup(list.filter(x => x.status === '缺少成品SKU2映射'), x => x.partNo)
  }
})

function downloadCsv(filename, headers, rows) {
  const esc = (v) => {
    const s = String(v ?? '')
    return /[",\r\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s
  }
  const csv = '\uFEFF' + [headers, ...rows].map(line => line.map(esc).join(',')).join('\r\n')
  const blob = new Blob([csv], { type: 'text/csv;charset=utf-8;' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = filename
  a.click()
  URL.revokeObjectURL(url)
}

function exportMissingTemplate(kind) {
  const ym = preview.value?.period || targetPeriod.value || ''
  const effDate = /^\d{4}-\d{2}$/.test(ym) ? `${ym}-01` : ''
  if (kind === 'itemMaster') {
    downloadCsv(
      `待补品号信息_${ym}.csv`,
      ['品号', '品名', '工时底数', '规格', '固定前置天数', '主要仓库', '品号类别编码', '品号属性'],
      unmatchedBuckets.value.itemMaster.map(x => [x.partNo, x.partName || '', '', '', '', '', '', ''])
    )
  } else if (kind === 'semiCost') {
    downloadCsv(
      `待补半成品成本BOM_${ym}.csv`,
      ['产品', '阶次', '元件品号', '品名', '材料成本', '人工成本', '委外成本', '制造费用', '管理费用', '合计', '总工时(h)', '生效日期', '失效日期'],
      unmatchedBuckets.value.semiCost.map(x => ['', '1', x.standardCostCode || x.partNo, x.partName || '', '', '', '', '0', '0', '', '', effDate, ''])
    )
  } else if (kind === 'finishedCost') {
    downloadCsv(
      `待补成品标准成本_${ym}.csv`,
      ['SKU2', '直接材料', '委外加工', '机加人工', '包装人工', '人工', '单位成本', '生效日期', '失效日期', '成本版本', '状态', '备注'],
      unmatchedBuckets.value.finishedCost.map(x => [x.standardCostCode || x.partNo, '', '', '', '', '', '', effDate, '', ym, '启用', ''])
    )
  } else if (kind === 'finishedMap') {
    downloadCsv(
      `待补库存标准成本映射_${ym}.csv`,
      ['库存类别*', '库存品号*', '库存品名', '标准成本编码*', '生效日期*', '失效日期', '状态*', '备注'],
      unmatchedBuckets.value.finishedMap.map(x => ['成品', x.partNo, x.partName || '', '', '2024-01-01', '', '启用', ''])
    )
  }
}
</script>

<template>
  <section v-if="canManage" class="exp-import-card">
    <div class="exp-head">
      <div>
        <h4>易飞费用凭证与存货单据一键联导</h4>
        <p class="hint">
          支持同时拖入：总账科目明细（5101/6602/工装制费等）、1101/1102/1103/1190/1191 库存交易表、生产辅材验收表、报废单明细、工艺转移明细。
          系统自动匹配成品/半成品标准成本并聚合刷新管理利润表。
        </p>
      </div>
    </div>

    <div class="exp-controls">
      <label>
        <span>归属月份</span>
        <input v-model="targetPeriod" :disabled="busy" type="month" class="ctrl" />
      </label>
      <label>
        <span>默认事业部</span>
        <select v-model="targetCompany" :disabled="busy" class="ctrl">
          <option value="机加生产部">机加生产部</option>
          <option value="工装组">工装组</option>
          <option value="时氪">时氪</option>
        </select>
      </label>
      <label>
        <span>利润表刷新范围</span>
        <select v-model="refreshMode" :disabled="busy" class="ctrl">
          <option value="subjects">按来源和二级科目替换（需上传该科目完整明细）</option>
          <option value="replace_month">整月全量覆盖所涉事业部全部费用</option>
        </select>
      </label>
      <label class="file-pick">
        <span>选择易飞原表（可多选）</span>
        <input ref="fileInput" :disabled="busy" type="file" multiple accept=".xls,.xlsx,.csv" @change="onFileChange" />
      </label>
    </div>

    <div v-if="files.length" class="file-list">
      <span v-for="(f, i) in files" :key="f.name + i" class="file-pill">
        {{ f.name }} ({{ (f.size / 1024).toFixed(1) }} KB)
        <button type="button" :disabled="busy" @click="removeFile(i)">×</button>
      </span>
    </div>

    <div class="exp-actions">
      <button class="btn" :disabled="busy || !files.length" @click="runImport(false)">
        {{ busy ? '正在解析与对账...' : '第一步：事务预检与标准成本试算' }}
      </button>
      <button
        v-if="preview"
        class="btn primary"
        :disabled="busy || hasBlockers"
        @click="runImport(true)"
      >
        第二步：确认正式入库并刷新管理利润表
      </button>
      <label v-if="allowCostFallback || preview?.unmatchedCostItems?.length" class="fallback-check">
        <input v-model="allowCostFallback" :disabled="busy" type="checkbox" />
        <span>未匹配标准成本的半成品/成品暂沿用来源成本入库（标记“待核对”）</span>
      </label>
    </div>

    <div v-if="error" class="exp-err">{{ error }}</div>
    <div v-if="committed" class="exp-ok">
      <b>✓ {{ committed.message }}</b>
      <span>（批次号：{{ committed.batchId }}，已自动备份原表快照）</span>
    </div>

    <div v-if="preview" class="preview-box">
      <div class="preview-banner" :class="{ warn: !preview.canCommit }">
        <b>{{ preview.message }}</b>
        <span>标准成本自动重算 {{ preview.stdMatchedRows }} 行（较易飞原额差额 {{ preview.stdRecalcDiffTotal >= 0 ? '+' : '' }}{{ fmtYuan(preview.stdRecalcDiffTotal) }} 元）</span>
      </div>

      <div class="sub-block">
        <h5>1. 已识别文件及工作表</h5>
        <table class="mini-table">
          <thead><tr><th>文件名</th><th>自动识别类型</th><th class="num">读取行</th><th class="num">提取有效行</th><th class="num">跳过行</th><th>说明</th></tr></thead>
          <tbody>
            <tr v-for="f in preview.files" :key="f.fileName">
              <td>{{ f.fileName }}</td>
              <td>{{ f.detectedType }}</td>
              <td class="num">{{ fmtNum(f.totalReadRows) }}</td>
              <td class="num"><b>{{ fmtNum(f.extractedRows) }}</b></td>
              <td class="num">{{ fmtNum(f.skippedRows) }}</td>
              <td>{{ (f.warnings || []).join('；') || '正常' }}</td>
            </tr>
          </tbody>
        </table>
      </div>

      <div v-if="preview.replacedManualRows" class="sub-block info">
        将用子账明细替换库内 {{ preview.replacedManualRows }} 条无凭证号的手工汇总。
      </div>
      <div v-if="preview.skippedDuplicateSummaries?.length" class="sub-block info">
        <h5>已自动跳过 {{ preview.skippedDuplicateSummaries.length }} 行总账底部重复汇总行（同批次或库内已有对应单据明细）</h5>
        <ul>
          <li v-for="(d, i) in preview.skippedDuplicateSummaries" :key="i">
            {{ d.file }} 第 {{ d.row }} 行 [{{ d.sourceCode }} {{ d.summary }}] {{ fmtYuan(d.amount) }} 元 — {{ d.reason }}
          </li>
        </ul>
      </div>

      <div v-if="preview.unmappedCodes?.length" class="sub-block danger">
        <h5>阻断项：发现 {{ preview.unmappedCodes.length }} 个未配置映射的科目/单别编码（请先在 dim_expense_mapping 维护）</h5>
        <table class="mini-table">
          <thead><tr><th>来源类型</th><th>编码</th><th>原名称</th><th>样例文件</th><th class="num">笔数</th><th class="num">合计金额</th></tr></thead>
          <tbody>
            <tr v-for="(u, i) in preview.unmappedCodes" :key="i">
              <td>{{ u.sourceType }}</td><td><b>{{ u.sourceCode }}</b></td><td>{{ u.sourceName }}</td><td>{{ u.sampleFile }}</td>
              <td class="num">{{ u.rowCount }}</td><td class="num">{{ fmtYuan(u.sampleAmount) }}</td>
            </tr>
          </tbody>
        </table>
      </div>

      <div v-if="preview.unmatchedCostItems?.length" class="sub-block warn-box">
        <div class="warn-head">
          <h5>注意：{{ preview.unmatchedCostItems.length }} 行未匹配到系统标准成本或品号主数据</h5>
          <div class="export-btns">
            <button v-if="unmatchedBuckets.itemMaster.length" type="button" class="btn o sm" @click="exportMissingTemplate('itemMaster')">
              导出「品号信息」待补模板 ({{ unmatchedBuckets.itemMaster.length }}个)
            </button>
            <button v-if="unmatchedBuckets.semiCost.length" type="button" class="btn o sm" @click="exportMissingTemplate('semiCost')">
              导出「半成品成本BOM」待补模板 ({{ unmatchedBuckets.semiCost.length }}个)
            </button>
            <button v-if="unmatchedBuckets.finishedCost.length" type="button" class="btn o sm" @click="exportMissingTemplate('finishedCost')">
              导出「成品标准成本」待补模板 ({{ unmatchedBuckets.finishedCost.length }}个)
            </button>
            <button v-if="unmatchedBuckets.finishedMap.length" type="button" class="btn o sm" @click="exportMissingTemplate('finishedMap')">
              导出「库存成本映射」待补模板 ({{ unmatchedBuckets.finishedMap.length }}个)
            </button>
          </div>
        </div>
        <p v-if="unmatchedBuckets.itemMaster.length" class="warn-tip">
          提示：「品号未入主数据」的物料（如纸箱、包材、五金、纸板）在导出的模板中补填「品号类别编码」（<code>10</code>=原材料、<code>20</code>=半成品、<code>30</code>=成品、<code>40</code>=辅材/其他）后，去【品号信息】追加导入即可（原材料/其他将自动沿用易飞原价，无需另补标准成本）。
        </p>
        <table class="mini-table">
          <thead><tr><th>来源文件</th><th>单据</th><th>品号</th><th>品名</th><th>分类</th><th>原因</th><th class="num">数量</th><th class="num">来源金额</th></tr></thead>
          <tbody>
            <tr v-for="(u, i) in preview.unmatchedCostItems" :key="i">
              <td>{{ u.file }} #{{ u.row }}</td><td>{{ u.docNo }}</td><td><b>{{ u.partNo }}</b></td><td>{{ u.partName }}</td>
              <td>{{ u.category }}</td><td>{{ u.status }}</td><td class="num">{{ fmtNum(u.quantity) }}</td><td class="num">{{ fmtYuan(u.sourceAmount) }}</td>
            </tr>
          </tbody>
        </table>
      </div>

      <div v-if="preview.bomAuxWarnings?.length" class="sub-block warn-box">
        <h5>BOM 重复预警：生产辅材中有 {{ preview.bomAuxWarnings.length }} 行品号存在于系统 BOM 中，请确认未与直接材料重复</h5>
        <ul>
          <li v-for="(w, i) in preview.bomAuxWarnings" :key="i">
            {{ w.file }} #{{ w.row }} · <b>{{ w.partNo }}</b> {{ w.partName }}（{{ fmtYuan(w.amount) }} 元）
          </li>
        </ul>
      </div>

      <div class="sub-block">
        <h5>2. 管理利润表科目汇总预览（{{ preview.period }}）</h5>
        <table class="mini-table">
          <thead>
            <tr>
              <th>事业部</th><th>一级科目</th><th>二级科目</th><th class="num">明细笔数</th><th class="num">标准重算笔数</th>
              <th class="num">现利润表原额</th><th class="num">易飞原额</th><th class="num">核算新额(元)</th><th class="num">与原表差额</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="(s, i) in preview.subjectPreview" :key="i">
              <td>{{ s.company }}</td><td>{{ s.level1 }}</td><td><b>{{ s.level2 }}</b></td>
              <td class="num">{{ s.rowCount }}</td><td class="num">{{ s.stdRecalcRows }}</td>
              <td class="num muted">{{ fmtYuan(s.existingAmount) }}</td>
              <td class="num muted">{{ fmtYuan(s.sourceAmount) }}</td>
              <td class="num"><b>{{ fmtYuan(s.newAmount) }}</b></td>
              <td class="num" :class="s.diffFromExisting === 0 ? 'muted' : (s.diffFromExisting > 0 ? 'neg' : 'pos')">
                {{ s.diffFromExisting >= 0 ? '+' : '' }}{{ fmtYuan(s.diffFromExisting) }}
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </div>
  </section>
</template>

<style scoped>
.exp-import-card{border:1px solid var(--border-subtle,#cbd5e1);border-radius:10px;padding:14px 16px;margin-bottom:14px;background:var(--surface-panel,#fff);color:var(--text-strong,#0f172a);display:flex;flex-direction:column;gap:12px}
.exp-head h4{margin:0 0 4px;font-size:15px}
.exp-head .hint{margin:0;font-size:12.5px;color:var(--text-muted,#64748b);line-height:1.45}
.exp-controls{display:flex;gap:12px;flex-wrap:wrap;align-items:flex-end}
.exp-controls label{display:flex;flex-direction:column;gap:4px;font-size:12px;color:var(--text-muted,#64748b)}
.ctrl{padding:6px 10px;border:1px solid var(--border-strong,#cbd5e1);border-radius:6px;background:var(--surface-raised,#f8fafc);color:var(--text-strong,#0f172a);font-size:13px}
.file-list{display:flex;gap:8px;flex-wrap:wrap}
.file-pill{display:inline-flex;align-items:center;gap:6px;padding:4px 9px;border-radius:999px;background:var(--accent-finance-soft,rgba(37,99,235,.1));color:var(--text-strong,#0f172a);font-size:12px}
.file-pill button{border:none;background:none;cursor:pointer;color:inherit;font-size:14px;line-height:1}
.exp-actions{display:flex;gap:10px;align-items:center;flex-wrap:wrap}
.fallback-check{display:inline-flex;align-items:center;gap:6px;font-size:12.5px;color:var(--state-attention,#b45309)}
.exp-err{padding:10px 12px;border-radius:6px;background:var(--state-negative-soft,rgba(220,38,38,.1));color:var(--state-negative,#dc2626);font-size:13px}
.exp-ok{padding:10px 12px;border-radius:6px;background:var(--state-positive-soft,rgba(16,185,129,.12));color:var(--state-positive,#059669);font-size:13px}
.preview-box{display:flex;flex-direction:column;gap:12px;border-top:1px solid var(--border-subtle,#e2e8f0);padding-top:12px}
.preview-banner{padding:10px 12px;border-radius:6px;background:var(--state-positive-soft,rgba(16,185,129,.1));display:flex;justify-content:space-between;flex-wrap:wrap;gap:8px;font-size:13px}
.preview-banner.warn{background:var(--state-attention-soft,rgba(217,119,6,.12))}
.sub-block h5{margin:0 0 6px;font-size:13px}
.sub-block.danger{padding:10px;border-radius:6px;background:var(--state-negative-soft,rgba(220,38,38,.08))}
.sub-block.warn-box{padding:10px;border-radius:6px;background:var(--state-attention-soft,rgba(217,119,6,.08))}
.warn-head{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:8px;margin-bottom:6px}
.warn-head h5{margin:0}
.export-btns{display:flex;gap:6px;flex-wrap:wrap}
.warn-tip{margin:0 0 8px;font-size:12px;color:var(--text-muted,#475569);line-height:1.45}
.sub-block.info{padding:10px;border-radius:6px;background:var(--state-info-soft,rgba(37,99,235,.07));font-size:12.5px}
.sub-block ul{margin:4px 0 0;padding-left:18px;font-size:12.5px}
.mini-table{width:100%;border-collapse:collapse;font-size:12px;color:var(--text-body,#334155)}
.mini-table th,.mini-table td{padding:6px 8px;border-bottom:1px solid var(--border-subtle,#e2e8f0);text-align:left}
.mini-table th{background:var(--surface-raised,#f8fafc);color:var(--text-muted,#64748b)}
.mini-table .num{text-align:right;white-space:nowrap}
.pos{color:var(--state-positive,#059669)}
.neg{color:var(--state-negative,#dc2626)}
.muted{color:var(--text-muted,#64748b)}
.btn.primary{background:var(--accent-finance,#1d4ed8);color:var(--accent-on,#fff);border-color:transparent}
</style>
