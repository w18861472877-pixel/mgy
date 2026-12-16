import axios from 'axios'

export const api = axios.create({ baseURL: '/api', timeout: 30000, withCredentials: true })
localStorage.removeItem('sessionToken') // 清理第一阶段遗留的 JS 可读会话令牌

export function getStoredUser() {
  try {
    const raw = localStorage.getItem('user')
    if (!raw) return null
    const user = JSON.parse(raw)
    return user && typeof user === 'object' ? user : null
  } catch {
    localStorage.removeItem('user')
    return null
  }
}

export function storeSession(user) {
  localStorage.setItem('user', JSON.stringify(user))
}

export function clearStoredSession() {
  localStorage.removeItem('user')
}

function readCookie(name) {
  const prefix = `${encodeURIComponent(name)}=`
  const item = document.cookie.split(';').map(v => v.trim()).find(v => v.startsWith(prefix))
  return item ? decodeURIComponent(item.slice(prefix.length)) : ''
}

function csrfHeaders(method = 'GET') {
  if (!['POST', 'PUT', 'PATCH', 'DELETE'].includes(String(method).toUpperCase())) return {}
  const token = readCookie('finance_csrf')
  return token ? { 'X-CSRF-Token': token } : {}
}

// 会话令牌仅存在 HttpOnly Cookie；JavaScript 只回送非认证用途的 CSRF 令牌。
api.interceptors.request.use(config => {
  Object.assign(config.headers, csrfHeaders(config.method))
  return config
})

api.interceptors.response.use(response => response, error => {
  if (error?.response?.status === 401 && !String(error?.config?.url || '').includes('/auth/login')) {
    clearStoredSession()
    window.dispatchEvent(new Event('auth-expired'))
  }
  return Promise.reject(error)
})

export const getPeriods = () => api.get('/overview/periods').then(r => r.data)
export const getCompanies = () => api.get('/overview/companies').then(r => r.data)
export const getOverview = (period, company) => api.get('/overview', { params: { period, company } }).then(r => r.data)
export const getOverviewDrilldown = (params) => api.get('/overview/drilldown', { params }).then(r => r.data)
export const getExpenseDetailMappings = () => api.get('/expense-detail/mappings').then(r => r.data)
export const importExpenseDetails = ({ period, company, refreshMode = 'subjects', allowCostFallback = false, confirm = false, previewToken = '', files = [] }) => {
  const form = new FormData()
  form.append('period', period)
  form.append('company', company)
  form.append('refreshMode', refreshMode)
  if (confirm) form.append('previewToken', previewToken)
  form.append('allowCostFallback', String(allowCostFallback))
  form.append('confirm', String(confirm))
  for (const file of files) form.append('files', file)
  return api.post('/expense-detail/import', form, { timeout: 180000 }).then(r => r.data)
}
export const getDetailTables = () => api.get('/detail/tables').then(r => r.data)
export const clearDetailTable = (table) => {
  const form = new FormData()
  form.set('table', table)
  form.set('confirm', table)
  return api.post('/detail/clear', form, { timeout: 180000 }).then(r => r.data)
}
export const getDetailPreview = (table, page = 1, pageSize = 100) =>
  api.get('/detail/preview', { params: { table, page, pageSize } }).then(r => r.data)
export const exportDetailTable = table =>
  api.get('/detail/export', { params: { table }, responseType: 'blob', timeout: 180000 })
export const exportBasicData = () => api.get('/detail/batch-export', { responseType: 'blob', timeout: 180000 })
export const exportFactData = () => api.get('/detail/fact-batch-export', { responseType: 'blob', timeout: 180000 })
export const importBasicData = (files, mode, confirm = false, tableType = 'dim') => {
  const form = new FormData()
  form.append('tableType', tableType)
  form.append('mode', mode)
  form.append('confirm', String(confirm))
  files.forEach(file => form.append('files', file))
  return api.post('/detail/batch-import', form, { timeout: 300000 }).then(r => r.data)
}
export const importDetailTable = (table, file, mode = 'replace', confirm = false) => {
  const form = new FormData()
  form.append('table', table)
  form.append('mode', mode)
  form.append('confirm', String(confirm))
  form.append('file', file)
  return api.post('/detail/import', form, { timeout: 180000 }).then(r => r.data)
}
export const getWarehouses = () => api.get('/inventory/warehouses').then(r => r.data)
export const getInventoryPeriods = () => api.get('/inventory/periods').then(r => r.data)
export const getInventory = (period, wh, signal) =>
  api.get('/inventory2', { params: { period, wh }, signal }).then(r => r.data)
export const exportInventoryUncoveredDetails = (period, wh) =>
  api.get('/inventory/uncovered-export', { params: { period, wh }, responseType: 'blob', timeout: 180000 })
export const getCvp = (period, company) => api.get('/cvp', { params: { period, company } }).then(r => r.data)
export const getSalesAnalysis = (period, company) => api.get('/sales-analysis', { params: { period, company } }).then(r => r.data)
export const exportSalesPriceVarianceDetails = (period, company) =>
  api.get('/sales-analysis/variance-export', { params: { period, company }, responseType: 'blob', timeout: 180000 })
export const getSkuProfitability = (period, company) => api.get('/sku-profitability', { params: { period, company } }).then(r => r.data)
export const exportSkuPriceImpactDetails = (period, company, type = 'all') =>
  api.get('/sku-profitability/price-impact-export', { params: { period, company, type }, responseType: 'blob', timeout: 180000 })
export const exportSkuUnmatchedProductDetails = (period, company) =>
  api.get('/sku-profitability/unmatched-product-export', { params: { period, company }, responseType: 'blob', timeout: 180000 })
export const getSalesCostRecalculationPreview = (period, company) =>
  api.get('/sales-cost/recalculation-preview', { params: { period, company } }).then(r => r.data)
export const exportUnmatchedStandardCosts = (period, company) =>
  api.get('/sales-cost/unmatched-standard-export', { params: { period, company }, responseType: 'blob', timeout: 180000 })
export const recalculateSalesCosts = (period, company) =>
  api.post('/sales-cost/recalculate', { period, company }, { params: { company }, timeout: 180000 }).then(r => r.data)
export const getDataQuality = () => api.get('/data-quality', { timeout: 120000 }).then(r => r.data)
export const getMonitoring = () => api.get('/monitoring').then(r => r.data)
export const getDatabaseBackups = () => api.get('/database-backups').then(r => r.data)
export const createDatabaseBackup = () => api.post('/database-backups', null, { timeout: 900000 }).then(r => r.data)
export const runRestoreDrill = fileName => api.post(`/database-backups/${encodeURIComponent(fileName)}/restore-drill`, null, { timeout: 900000 }).then(r => r.data)
export const getProduction = (period) => api.get('/production', { params: { period } }).then(r => r.data)
export const getOutsourcingPayment = (period, includeDetails = false) =>
  api.get('/outsourcing-payment', { params: { period, includeDetails } }).then(r => r.data)
export const getPurchaseAnalysis = period =>
  api.get('/purchase-analysis', { params: { period } }).then(r => r.data)
export const exportPurchasePriceChanges = period =>
  api.get('/purchase-analysis/price-change-export', { params: { period }, responseType: 'blob', timeout: 180000 })
export const getCashFlow = (period, company) => api.get('/cashflow', { params: { period, company } }).then(r => r.data)

export const aiAnalyze = (question, period, company) => api.post('/ai/analyze', { question, period, company }).then(r => r.data)
export const getConversations = () => api.get('/ai/conversations').then(r => r.data)
export const getConversation = (id) => api.get('/ai/conversations/' + id).then(r => r.data)
export const delConversation = (id) => api.delete('/ai/conversations/' + id).then(r => r.data)

export const getReports = () => api.get('/reports').then(r => r.data)
export const saveReport = (d) => api.post('/reports', d).then(r => r.data)
export const delReport = (id) => api.delete('/reports/' + id).then(r => r.data)

export const getBudget = (period) => api.get('/budget', { params: { period } }).then(r => r.data)
export const saveBudget = (d) => api.post('/budget', d).then(r => r.data)
export const setBudgetStatus = (id, status) => api.post(`/budget/${id}/status`, { status }).then(r => r.data)

// ── 新预算引擎 API ──
// 模板
export const getTemplates = () => api.get('/budget/templates').then(r => r.data)
export const getTemplate = (id) => api.get(`/budget/template/${id}`).then(r => r.data)
export const createTemplate = (d) => api.post('/budget/templates', d).then(r => r.data)
export const updateTemplate = (id, d) => api.put(`/budget/templates/${id}`, d).then(r => r.data)
export const deleteTemplate = (id) => api.delete(`/budget/templates/${id}`).then(r => r.data)

// 网格
export const getGrid = (templateId, year, version, offset, limit, slice) =>
  api.get('/budget/grid', { params: { templateId, year, version, offset, limit, slice } }).then(r => r.data)
export const saveGrid = (d) => api.put('/budget/grid', d).then(r => r.data)
export const copyBudget = (d) => api.post('/budget/copy', d).then(r => r.data)

// 工作流
export const submitBudget = (d) => api.post('/budget/submit', d).then(r => r.data)
export const reopenBudget = (d) => api.post('/budget/reopen', d).then(r => r.data)
export const approveBudget = (d) => api.post('/budget/approve', d).then(r => r.data)
export const rejectBudget = (d) => api.post('/budget/reject', d).then(r => r.data)

// 任务
export const getBudgetTasks = () => api.get('/budget/tasks').then(r => r.data)
export const openTask = (d) => api.post('/budget/open', d).then(r => r.data)
export const unopenTask = (d) => api.post('/budget/unopen', d).then(r => r.data)
export const getBatches = (templateId) => api.get('/budget/batches', { params: { templateId } }).then(r => r.data)

// 分发
export const getAssignments = (templateId) => api.get('/budget/assignments', { params: { templateId } }).then(r => r.data)
export const saveAssignments = (d) => api.post('/budget/assignments', d).then(r => r.data)
export const getBudgetUsers = () => api.get('/budget/users').then(r => r.data)

// 审批
export const getApprovalDashboard = (year, version) => api.get('/budget/approval', { params: { year, version } }).then(r => r.data)

export const getUsers = () => api.get('/users').then(r => r.data)
export const saveUser = (d) => api.post('/users', d).then(r => r.data)

export const getAccounts = () => api.get('/auth/accounts').then(r => r.data)
export const login = (username, password) => api.post('/auth/login', { username, password }).then(r => r.data)
export const logout = () => api.post('/auth/logout').then(r => r.data)
export const changePassword = (currentPassword, newPassword) =>
  api.post('/auth/change-password', { currentPassword, newPassword }).then(r => r.data)

export const getLlms = () => api.get('/llm').then(r => r.data)
export const setLlmDefault = (id) => api.post(`/llm/${id}/default`).then(r => r.data)
export const saveLlm = (d) => api.post('/llm', d).then(r => r.data)
export const delLlm = (id) => api.delete('/llm/' + id).then(r => r.data)
export const testLlm = (id) => api.post(`/llm/${id}/test`).then(r => r.data)
export const toggleLlmEnabled = (id, value) => api.post(`/llm/${id}/enabled`, { value }).then(r => r.data)
export const setLlmRole = (id, role) => api.post(`/llm/${id}/role`, { role }).then(r => r.data) // role: 'analyst' | 'designer'

// 流式 AI 分析（SSE）：回调 onMeta({period,model,context}) 与 onDelta(textPiece)
export const getAiInsights = (period, company) => api.get('/ai/insights', { params: { period, company } }).then(r => r.data)

export async function aiStream(question, period, company, convId, { sourcePage, images, onMeta, onInsights, onDelta, onTool, onSubagents, onSubDone, signal } = {}) {
  const resp = await fetch('/api/ai/stream', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...csrfHeaders('POST') },
    credentials: 'same-origin',
    body: JSON.stringify({ question, period, company, convId, sourcePage, images }),
    signal
  })
  if (resp.status === 401) {
    clearStoredSession()
    window.dispatchEvent(new Event('auth-expired'))
  }
  if (!resp.ok || !resp.body) {
    let message = ''
    try { message = (await resp.json())?.message || '' } catch { /* ignore */ }
    throw new Error(message || ('HTTP ' + resp.status))
  }
  const reader = resp.body.getReader()
  const dec = new TextDecoder()
  let buf = ''
  for (;;) {
    const { value, done } = await reader.read()
    if (done) break
    buf += dec.decode(value, { stream: true })
    let idx
    while ((idx = buf.indexOf('\n\n')) >= 0) {
      const block = buf.slice(0, idx); buf = buf.slice(idx + 2)
      const line = block.split('\n').find(l => l.startsWith('data:'))
      if (!line) continue
      const payload = line.slice(5).trim()
      if (!payload) continue
      let obj; try { obj = JSON.parse(payload) } catch { continue }
      if (obj.meta && onMeta) onMeta(obj.meta)
      if (obj.insights && onInsights) onInsights(obj.insights)
      if (obj.subagents && onSubagents) onSubagents(obj.subagents)
      if (obj.subDone !== undefined && onSubDone) onSubDone(obj.subDone)
      if (obj.tool && onTool) onTool(obj.tool)
      if (obj.delta && onDelta) onDelta(obj.delta)
      if (obj.done) return
    }
  }
}

function readSseChunk(reader, signal) {
  if (!signal) return reader.read()
  if (signal.aborted) {
    reader.cancel().catch(() => {})
    return Promise.reject(new DOMException('Aborted', 'AbortError'))
  }
  return new Promise((resolve, reject) => {
    const onAbort = () => {
      reader.cancel().catch(() => {})
      reject(new DOMException('Aborted', 'AbortError'))
    }
    signal.addEventListener('abort', onAbort, { once: true })
    reader.read().then(
      (chunk) => {
        signal.removeEventListener('abort', onAbort)
        resolve(chunk)
      },
      (error) => {
        signal.removeEventListener('abort', onAbort)
        reject(error)
      }
    )
  })
}

// 设计(B)角色分批流式：每批完整性校验通过后才追加 HTML；只有服务端明确 complete=true 才允许保存。
export async function aiDesign(payload, {
  onMeta,
  onPlan,
  onResume,
  onProgress,
  onBatchDone,
  onDelta,
  onError,
  onDone,
  signal
} = {}) {
  const resp = await fetch('/api/ai/design', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...csrfHeaders('POST') },
    credentials: 'same-origin',
    body: JSON.stringify(payload),
    signal
  })
  if (resp.status === 401) {
    clearStoredSession()
    window.dispatchEvent(new Event('auth-expired'))
  }
  if (!resp.ok || !resp.body) throw new Error('HTTP ' + resp.status)
  const reader = resp.body.getReader()
  const dec = new TextDecoder()
  let buf = ''
  for (;;) {
    const { value, done } = await readSseChunk(reader, signal)
    if (done) break
    buf += dec.decode(value, { stream: true })
    let idx
    while ((idx = buf.indexOf('\n\n')) >= 0) {
      const block = buf.slice(0, idx); buf = buf.slice(idx + 2)
      const line = block.split('\n').find(l => l.startsWith('data:'))
      if (!line) continue
      const p = line.slice(5).trim(); if (!p) continue
      let obj; try { obj = JSON.parse(p) } catch { continue }
      if (obj.meta && onMeta) onMeta(obj.meta)
      if (obj.plan && onPlan) onPlan(obj.plan)
      if (obj.resume && onResume) onResume(obj.resume)
      if (obj.progress && onProgress) onProgress(obj.progress)
      if (obj.batchDone && onBatchDone) onBatchDone(obj.batchDone)
      if (obj.error && onError) onError(obj.error)
      if (obj.delta && onDelta) onDelta(obj.delta)
      if (obj.done) {
        if (onDone) onDone(obj)
        return obj
      }
    }
  }
  throw new Error('设计连接提前结束，系统未确认报告完整')
}

// 格式化
export const wan = (v) => (Number(v || 0) / 10000)
export const fmtWan = (v) => wan(v).toLocaleString('zh-CN', { maximumFractionDigits: 1 })
export const moneyScale = (unit = 'wan') => unit === 'yuan' ? 1 : 10000
export const moneyUnit = (unit = 'wan') => unit === 'yuan' ? '元' : '万'
export const fmtMoney = (v, unit = 'wan', digits = unit === 'yuan' ? 0 : 1) =>
  (Number(v || 0) / moneyScale(unit)).toLocaleString('zh-CN', { maximumFractionDigits: digits })
export const fmtPct = (v) => (Number(v || 0) * 100).toFixed(1) + '%'
export const fmtNum = (v, d = 0) => Number(v || 0).toLocaleString('zh-CN', { maximumFractionDigits: d })


export const getBomVersions = (search = '', page = 1) => api.get('/bom/versions', { params: { search, page } }).then(r => r.data)
export const getBomLines = id => api.get(`/bom/versions/${id}`).then(r => r.data)
export const getBomCost = (id, date) => api.get(`/bom/versions/${id}/cost`, { params: { date }, timeout: 120000 }).then(r => r.data)
export const setBomStatus = (id, status) => api.post(`/bom/versions/${id}/status`, { status }).then(r => r.data)
export function importBom(file, confirm = false) {
  const form = new FormData()
  form.append('file', file)
  form.append('confirm', String(confirm))
  return api.post('/bom/import', form, { timeout: 120000 }).then(r => r.data)
}

export const getMaterialPurchasePrices = (search = '', page = 1, history = false) =>
  api.get('/bom/material-prices', { params: { search, page, history } }).then(r => r.data)
export function importMaterialPurchases(file, confirm = false, mode = 'append') {
  const form = new FormData()
  form.append('file', file)
  form.append('confirm', String(confirm))
  form.append('mode', mode)
  return api.post('/bom/material-purchases/import', form, { timeout: 180000 }).then(r => r.data)
}
