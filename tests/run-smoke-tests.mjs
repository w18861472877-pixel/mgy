import { readFileSync } from 'node:fs'
import { createHash } from 'node:crypto'

const apiBase = (process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api').replace(/\/$/, '')
const frontendBase = (process.env.FINANCE_FRONTEND_URL || 'http://127.0.0.1:5173').replace(/\/$/, '')
const testMode = (process.env.FINANCE_TEST_MODE || 'read-only').trim().toLowerCase()
const integrationMode = testMode === 'integration'
const liveModelMode = integrationMode && process.env.FINANCE_TEST_LIVE_MODEL === 'YES'
const mutationConfirmed = process.env.FINANCE_TEST_CONFIRM_MUTATIONS === 'YES'
const allowRemoteIntegration = process.env.FINANCE_TEST_ALLOW_REMOTE === 'YES'
const username = process.env.FINANCE_TEST_USER || 'wang'
const password = process.env.FINANCE_TEST_PASSWORD || '123456'
const summaryUsername = process.env.FINANCE_SUMMARY_TEST_USER || 'chen'
const summaryPassword = process.env.FINANCE_SUMMARY_TEST_PASSWORD || password
const companyUsername = process.env.FINANCE_COMPANY_TEST_USER || 'li'
const companyPassword = process.env.FINANCE_COMPANY_TEST_PASSWORD || '1234567890'
const siteUsername = process.env.FINANCE_SITE_TEST_USER || 'zhao'
const sitePassword = process.env.FINANCE_SITE_TEST_PASSWORD || password
const testRunId = `finance-smoke-${Date.now()}-${Math.random().toString(16).slice(2)}`
const cleanupTasks = []
let cleanupStarted = false

if (!['read-only', 'integration'].includes(testMode))
  throw new Error('FINANCE_TEST_MODE 只能是 read-only 或 integration')
if (integrationMode && !mutationConfirmed)
  throw new Error('集成测试会创建会话和临时数据；请同时设置 FINANCE_TEST_CONFIRM_MUTATIONS=YES')
if (integrationMode) {
  const apiHost = new URL(apiBase).hostname.toLowerCase()
  const localTarget = apiHost === '127.0.0.1' || apiHost === 'localhost' || apiHost === '::1'
  if (!localTarget && !allowRemoteIntegration)
    throw new Error('默认禁止对远程环境执行集成测试；确认使用隔离环境后设置 FINANCE_TEST_ALLOW_REMOTE=YES')
}
const skillVersion = relativePath => createHash('sha256')
  .update(readFileSync(new URL(relativePath, import.meta.url)))
  .digest('hex')
  .slice(0, 16)
const expectedAnalysisSkillVersion = skillVersion('../skills/mfg-cost-data/SKILL.md')
const expectedDesignSkillVersion = skillVersion('../skills/slide-design/SKILL.md')

const results = []
let adminSession = null

function deferCleanup(label, fn) {
  const task = { label, fn, active: true }
  cleanupTasks.push(task)
  return async () => {
    if (!task.active) return
    task.active = false
    return await fn()
  }
}

async function runDeferredCleanups() {
  if (cleanupStarted) return
  cleanupStarted = true
  for (const task of cleanupTasks.reverse()) {
    if (!task.active) continue
    task.active = false
    try {
      await task.fn()
    } catch (error) {
      results.push({
        group: '测试清理',
        name: task.label,
        ok: false,
        ms: 0,
        error: `清理失败：${error.message}`
      })
    }
  }
}

async function cleanupMarkedArtifacts() {
  if (!adminSession?.cookie) return

  const reports = await request('/reports')
  if (reports.response.ok && Array.isArray(reports.body)) {
    for (const report of reports.body.filter(item => String(item.title || '').includes(testRunId))) {
      const deleted = await request(`/reports/${report.id}`, { method: 'DELETE' })
      if (!deleted.response.ok) throw new Error(`无法删除临时报告 #${report.id}`)
    }
  }

  const conversations = await request('/ai/conversations')
  if (conversations.response.ok && Array.isArray(conversations.body)) {
    for (const conversation of conversations.body.filter(item => String(item.title || '').includes(testRunId))) {
      const deleted = await request(`/ai/conversations/${conversation.id}`, { method: 'DELETE' })
      if (!deleted.response.ok) throw new Error(`无法删除临时对话 #${conversation.id}`)
    }
  }

  const models = await request('/llm')
  if (models.response.ok && Array.isArray(models.body)) {
    for (const model of models.body.filter(item => String(item.model || '').includes(testRunId))) {
      const deleted = await request(`/llm/${model.id}`, { method: 'DELETE' })
      if (!deleted.response.ok) throw new Error(`无法删除临时模型配置 #${model.id}`)
    }
  }
}

async function cleanupAndExit(signal) {
  await runDeferredCleanups()
  console.error(`\n收到 ${signal}，已尝试清理本次集成测试创建的临时资源。`)
  process.exit(signal === 'SIGINT' ? 130 : 143)
}

process.once('SIGINT', () => { void cleanupAndExit('SIGINT') })
process.once('SIGTERM', () => { void cleanupAndExit('SIGTERM') })

function readSession(response) {
  const setCookies = typeof response.headers.getSetCookie === 'function'
    ? response.headers.getSetCookie()
    : [response.headers.get('set-cookie')].filter(Boolean)
  const pairs = setCookies.map(value => value.split(';', 1)[0])
  const csrfPair = pairs.find(value => value.startsWith('finance_csrf=')) || ''
  return {
    cookie: pairs.join('; '),
    csrf: decodeURIComponent(csrfPair.slice('finance_csrf='.length)),
    setCookies
  }
}

async function request(path, options = {}) {
  const { noAuth = false, session, omitCsrf = false, ...fetchOptions } = options
  const activeSession = noAuth ? null : (session === undefined ? adminSession : session)
  const method = String(fetchOptions.method || 'GET').toUpperCase()
  if (!integrationMode && !['GET', 'HEAD', 'OPTIONS'].includes(method))
    throw new Error(`只读测试模式拒绝发送 ${method} ${path}；请使用 integrationTest 并显式确认写入`)
  const sessionHeaders = {}
  if (activeSession?.cookie) sessionHeaders.Cookie = activeSession.cookie
  if (activeSession?.csrf && !omitCsrf && ['POST', 'PUT', 'PATCH', 'DELETE'].includes(method))
    sessionHeaders['X-CSRF-Token'] = activeSession.csrf
  const response = await fetch(`${apiBase}${path}`, {
    ...fetchOptions,
    headers: { ...sessionHeaders, ...(fetchOptions.headers || {}) }
  })
  const text = await response.text()
  let body = null
  try { body = text ? JSON.parse(text) : null } catch { body = text }
  if (integrationMode && path === '/auth/login' && response.ok) {
    const createdSession = readSession(response)
    deferCleanup(`注销测试会话 ${body?.user?.username || 'unknown'}`, async () => {
      if (!createdSession.cookie) return
      await fetch(`${apiBase}/auth/logout`, {
        method: 'POST',
        headers: {
          Cookie: createdSession.cookie,
          'X-CSRF-Token': createdSession.csrf
        }
      }).catch(() => {})
    })
  }
  return { response, body, text }
}

function assert(condition, message) {
  if (!condition) throw new Error(message)
}

function near(a, b, tolerance = 0.01) {
  return Math.abs(Number(a || 0) - Number(b || 0)) <= tolerance
}

function assertLaborPoolReconciliation(summary, label) {
  assert(summary && Array.isArray(summary.pools), `${label}缺少逐池勾稽明细`)
  const pools = summary.pools
  for (const pool of pools) {
    const expected = Boolean(pool.hasPayroll && pool.configured)
      && Number(pool.attendanceHours || 0) > 0
      && Math.abs(Number(pool.gapHours || 0)) <= Number(pool.toleranceHours || 0) + 0.000001
    assert(pool.reconciled === expected,
      `${label}${pool.month}/${pool.employmentType}逐池勾稽判定错误`)
  }
  const reconciledPools = pools.filter(pool => pool.reconciled).length
  const configuredPools = pools.filter(pool => pool.configured).length
  const pendingPools = pools.length - reconciledPools
  const expectedComplete = Number(summary.configuredPools || 0) > 0
    && pools.length > 0
    && pendingPools === 0
  const expectedFallbackMonths = new Set(
    pools.filter(pool => pool.hasPayroll && !pool.reconciled).map(pool => pool.month)
  ).size
  const payrollHours = pools
    .filter(pool => pool.hasPayroll)
    .reduce((sum, pool) => sum + Number(pool.attendanceHours || 0), 0)
  const configuredHours = pools
    .filter(pool => pool.configured)
    .reduce((sum, pool) => sum + Number(pool.allocatedHours || 0), 0)
  assert(summary.configuredPools === configuredPools, `${label}已配置池数量错误`)
  assert(summary.reconciledPools === reconciledPools, `${label}已勾稽池数量错误`)
  assert(summary.pendingPools === pendingPools, `${label}待核对池数量错误`)
  assert(summary.applied === (reconciledPools > 0), `${label}生效状态未按逐池勾稽决定`)
  assert(summary.complete === expectedComplete, `${label}完整状态存在跨池抵消`)
  assert(summary.fallbackMonths === expectedFallbackMonths, `${label}回退月份数未包含不完整池`)
  assert(near(summary.coveredAttendanceHours, payrollHours), `${label}薪资出勤池工时汇总错误`)
  assert(near(summary.allocatedHours, configuredHours), `${label}已配置分摊工时汇总错误`)
  assert(near(summary.gapHours, configuredHours - payrollHours), `${label}总勾稽差异错误`)
}

function csvCell(value) {
  const text = String(value ?? '')
  return /[",\n\r]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text
}

async function test(group, name, fn) {
  const started = performance.now()
  try {
    await fn()
    results.push({ group, name, ok: true, ms: Math.round(performance.now() - started) })
  } catch (error) {
    results.push({ group, name, ok: false, ms: Math.round(performance.now() - started), error: error.message })
  }
}

function skippedTest(group, name, reason) {
  results.push({ group, name, skipped: true, reason, ms: 0 })
}

async function integrationTest(group, name, fn) {
  if (!integrationMode) {
    skippedTest(group, name, '默认只读模式未执行集成写入或登录测试')
    return
  }
  await test(group, name, fn)
}

async function liveModelTest(group, name, fn) {
  if (!integrationMode) {
    skippedTest(group, name, '默认只读模式不会调用真实模型')
    return
  }
  if (!liveModelMode) {
    skippedTest(group, name, '集成模式未显式设置 FINANCE_TEST_LIVE_MODEL=YES')
    return
  }
  await test(group, name, fn)
}

await test('前端关键流程', '前端入口可加载', async () => {
  const response = await fetch(`${frontendBase}/`)
  assert(response.ok, `HTTP ${response.status}`)
  const html = await response.text()
  assert(html.includes('<div id="app">'), '未找到 Vue 应用挂载节点')
})

await test('前端关键流程', '系统设置提供统一的数据取值逻辑说明', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const guideViewSource = readFileSync(new URL('../frontend/src/views/DataLogicGuide.vue', import.meta.url), 'utf8')
  const guideSource = readFileSync(new URL('../系统数据取值逻辑说明.md', import.meta.url), 'utf8')
  assert(appSource.includes("key: 'data-logic'")
    && appSource.includes("permission: 'acct'")
    && appSource.includes("name: '取值逻辑说明'"),
  '系统设置菜单缺少取值逻辑说明入口或权限配置错误')
  assert(guideViewSource.includes("系统数据取值逻辑说明.md?raw")
    && guideViewSource.includes('renderMd(activeEntry.value?.markdown')
    && guideViewSource.includes('搜索指标、字段、数据表或计算公式'),
  '取值逻辑页面没有复用统一文档、分模块渲染或提供全文搜索')
  assert(guideSource.includes('## 19. 取值逻辑说明')
    && guideSource.includes('材料成本 + 人工成本 + 委外成本 + 制造费用 + 管理费用'),
  '统一口径文档没有登记新模块或半成品成本勾稽规则')
})

await test('后端接口', '数据库健康检查', async () => {
  const { response, body } = await request('/health')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body?.db === 'ok', '数据库状态不是 ok')
})

await integrationTest('前端关键流程', '错误密码被拒绝', async () => {
  const { response } = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password: `${password}-wrong` })
  })
  assert(response.status === 401, `预期 401，实际 ${response.status}`)
})

await test('权限与安全', '伪造用户与角色请求头不能访问业务接口', async () => {
  const { response } = await request('/ai/insights?period=2026-04&company=all', {
    headers: { 'X-User': encodeURIComponent(username), 'X-Role': encodeURIComponent('财务总监') }
  })
  assert(response.status === 401, `预期 401，实际 ${response.status}`)
})

await integrationTest('前端关键流程', '财务总监登录成功', async () => {
  const { response, body } = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password })
  })
  assert(response.ok && body?.ok, `登录失败 HTTP ${response.status}`)
  assert(body.user?.username === username, '返回用户与测试账号不一致')
  assert(body.token === undefined, '响应体不应暴露会话令牌')
  adminSession = readSession(response)
  assert(adminSession.cookie.includes('finance_session='), '登录未设置会话 Cookie')
  assert(adminSession.csrf.length >= 32, '登录未设置 CSRF Cookie')
  assert(adminSession.setCookies.some(value => value.startsWith('finance_session=') && /;\s*httponly/i.test(value)), '会话 Cookie 缺少 HttpOnly')
  deferCleanup('删除带本次运行标记的报告、对话和模型配置', cleanupMarkedArtifacts)
})

await integrationTest('后端接口', '期间和公司筛选器有数据', async () => {
  const periods = await request('/overview/periods')
  const inventoryPeriods = await request('/inventory/periods')
  const companies = await request('/overview/companies')
  assert(periods.response.ok && Array.isArray(periods.body) && periods.body.length > 0, '期间列表为空')
  assert(inventoryPeriods.response.ok && Array.isArray(inventoryPeriods.body) && inventoryPeriods.body.length > 0,
    '库存快照期间列表为空')
  assert(inventoryPeriods.body.every(period => /^\d{4}-\d{2}$/.test(period)),
    '库存快照期间格式异常')
  assert(inventoryPeriods.body.every((period, index, items) => index === 0 || items[index - 1] > period),
    '库存快照期间未按倒序返回')
  assert(companies.response.ok && Array.isArray(companies.body) && companies.body.length > 0, '公司列表为空')
})

await integrationTest('后端接口', '经营概览利润恒等式', async () => {
  const { response, body } = await request('/overview?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(near(body.grossProfit, body.revenue - body.cost.total), '毛利不等于收入减营业成本')
  const operatingExpense = ['营业税金及附加', '管理费用', '销售费用', '财务费用']
    .reduce((sum, name) => sum + Number(body.expense[name] || 0), 0)
  assert(near(body.expense.total, operatingExpense), '营业利润前费用未包含税金及附加、管理、销售和财务费用')
  assert(near(body.operatingProfit, body.grossProfit - body.expense.total), '营业利润不等于毛利减营业利润前费用')
  assert(near(body.netProfit, body.operatingProfit - body.expense.资产减值损失 + body.expense.营业外收入 - body.expense.营业外支出), '净利润未按营业利润后的项目计算')
  assert(JSON.stringify(body.belowOperating.map((item) => item.label)) === JSON.stringify(['资产减值损失', '营业外收入', '营业外支出', '净利润']), '营业利润后的项目顺序不正确')
  assert(near(body.outsourcingRatio, body.cost.outsourcing / body.revenue), '委外占比未按委外加工除以营业收入计算')
})

await integrationTest('后端接口', '管理利润表机加人工使用原始口径', async () => {
  const machining = await request(`/overview?period=2026-06&company=${encodeURIComponent('机加生产部')}`)
  const tooling = await request(`/overview?period=2026-06&company=${encodeURIComponent('工装组')}`)
  const all = await request('/overview?period=2026-06&company=all')
  assert(machining.response.ok && tooling.response.ok && all.response.ok, '机加人工原始口径请求失败')
  assert(near(machining.body.cost.machining, 151934.016639822), `机加生产部机加人工未恢复原始值：${machining.body.cost.machining}`)
  assert(near(tooling.body.cost.machining, 19351.5), `工装组机加人工原始值不正确：${tooling.body.cost.machining}`)
  assert(near(all.body.cost.machining, Number(machining.body.cost.machining) + Number(tooling.body.cost.machining)), '全部公司机加人工汇总不正确')
  assert(near(machining.body.grossProfit, machining.body.revenue - machining.body.cost.total), '恢复原始机加人工后毛利未同步重算')
})

await integrationTest('日期切片', '多选月份按所选期间并集汇总', async () => {
  const company = encodeURIComponent('机加生产部')
  const may = await request(`/overview?period=2026-05&company=${company}`)
  const june = await request(`/overview?period=2026-06&company=${company}`)
  const multi = await request(`/overview?period=${encodeURIComponent('2026-05,2026-06')}&company=${company}`)
  assert(may.response.ok && june.response.ok && multi.response.ok, '多选期间经营概览请求失败')
  assert(multi.body.period === '2026-05,2026-06', `多选期间未被后端保留：${multi.body.period}`)
  assert(near(multi.body.revenue, Number(may.body.revenue) + Number(june.body.revenue)), '多选期间收入不等于各月收入之和')
  assert(near(multi.body.cost.total, Number(may.body.cost.total) + Number(june.body.cost.total)), '多选期间营业成本不等于各月之和')
  assert(near(multi.body.expense.total, Number(may.body.expense.total) + Number(june.body.expense.total)), '多选期间费用不等于各月之和')
  assert(near(multi.body.operatingProfit, Number(may.body.operatingProfit) + Number(june.body.operatingProfit)), '多选期间营业利润不等于各月之和')
})

await integrationTest('日期切片', '取消全部月份后返回空数据', async () => {
  const overview = await request('/overview?period=none&company=all')
  const cashflow = await request('/cashflow?period=none&company=all')
  const inventory = await request('/inventory2?period=none&wh=all')
  assert(overview.response.ok && cashflow.response.ok && inventory.response.ok, '空期间请求失败')
  assert(overview.body.period === 'none', `经营概览未保留空期间状态：${overview.body.period}`)
  assert(near(overview.body.revenue, 0) && near(overview.body.cost?.total, 0) && near(overview.body.expense?.total, 0), '取消全部月份后经营概览仍返回数据')
  assert(cashflow.body.period === 'none' && near(cashflow.body.summary?.income, 0) && near(cashflow.body.ytd?.summary?.income, 0), '取消全部月份后现金流仍返回数据')
  assert(inventory.body.period === 'none' && near(inventory.body.total, 0), '取消全部月份后库存仍回退到最近期间')
})

await test('日期切片', '非法期间与预算比率分母保留回归防护', async () => {
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const budgetSource = readFileSync(new URL('../backend/BudgetEndpoints.cs', import.meta.url), 'utf8')
  assert(programSource.includes('TryNormalizePeriod(queryPeriod.ToString()')
    && programSource.includes('code = "INVALID_PERIOD"')
    && programSource.includes('月份必须为 01-12')
    && programSource.includes('TryNormalizePeriod(p, out var normalized, out _) ? normalized : "none"'),
  '非法期间仍可能静默扩大为全部历史')
  assert(budgetSource.includes('budget = bRev != 0 ? Pct(bGP, bRev)')
    && budgetSource.includes('budget = bRev != 0 ? Pct(bOP, bRev)')
    && budgetSource.includes('budget = bRev != 0 ? Pct(bExp, bRev)')
    && budgetSource.includes('prevActual = aRev != 0 ? Pct(aGP, aRev)')
    && budgetSource.includes('prevActual = aRev != 0 ? Pct(aOP, aRev)')
    && budgetSource.includes('prevActual = aRev != 0 ? Pct(aExp, aRev)'),
  '预算比率仍按成本或费用是否为零判断')
})

await test('销售分析', '标准售价差额口径、页面和权限接入完整', async () => {
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const securitySource = readFileSync(new URL('../backend/SecurityGuard.cs', import.meta.url), 'utf8')
  const scopeSource = readFileSync(new URL('../backend/DataScopeGuard.cs', import.meta.url), 'utf8')
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const apiSource = readFileSync(new URL('../frontend/src/api.js', import.meta.url), 'utf8')
  const pageSource = readFileSync(new URL('../frontend/src/views/SalesAnalysis.vue', import.meta.url), 'utf8')

  assert(programSource.includes('app.MapGet("/api/sales-analysis"')
    && programSource.includes('app.MapGet("/api/sales-analysis/variance-export"'),
  '销售分析汇总或差额导出接口缺失')
  assert(programSource.includes("baseline_source='成品销售价格历史'")
    && programSource.includes('标准售价差额=可比销售金额-标准售价金额'),
  '销售明细原单价仍可能被误当成匹配标准售价')
  assert(programSource.includes('revenue-current_price*qty AS ""标准售价差额""')
    && programSource.includes('ABS(revenue-current_price*qty)>0.000001'),
  '差额导出缺少逐笔金额或非零差额过滤')
  assert(securitySource.includes('path.StartsWithSegments("/api/sales-analysis")')
    && scopeSource.includes('path.StartsWithSegments("/api/sales-analysis")'),
  '销售分析接口没有接入模块权限与数据范围防护')
  assert(appSource.includes("key: 'sales-analysis'")
    && appSource.includes("import('./views/SalesAnalysis.vue')"),
  '销售分析页面没有接入经营分析导航')
  assert(apiSource.includes("api.get('/sales-analysis'")
    && apiSource.includes("api.get('/sales-analysis/variance-export'"),
  '销售分析前端 API 未完整接入')
  assert(pageSource.includes('成品品类销售趋势')
    && pageSource.includes('成品品类月度销售排行')
    && pageSource.includes('销售金额与标准售价差额')
    && pageSource.includes('exportVarianceDetails'),
  '销售分析页面缺少趋势图、差额表或导出动作')
})

await test('前端关键流程', 'SKU 指定可视化已移除且盈利亏损明细仍可导出', async () => {
  const source = readFileSync(new URL('../frontend/src/views/SkuProfitability.vue', import.meta.url), 'utf8')
  assert(source.includes('const profitContributionRows = computed')
    && source.includes('const lossSkuRows = computed')
    && source.includes('const profitLossExportRows = computed'),
  'SKU 盈利亏损导出未覆盖盈利与亏损两组数据')
  assert(!source.includes('月度收入与经营利润')
    && !source.includes('利润贡献与亏损 SKU')
    && !source.includes('SKU 收入—利润率矩阵')
    && !source.includes('trendEl')
    && !source.includes('rankEl')
    && !source.includes('scatterEl')
    && !source.includes('scatterChart')
    && !source.includes('sku-selected')
    && !source.includes('selectedSku')
    && !source.includes('costWidth('),
  '已删除的月度收入、利润贡献、收入利润率矩阵或单个 SKU 成本结构仍有残留')
  assert(source.includes('function exportProfitLossDetails()')
    && source.includes('SKU利润贡献与亏损明细_')
    && source.includes('导出盈利亏损明细')
    && source.includes('@click="exportProfitLossDetails"'),
  'SKU 利润贡献与亏损明细导出功能缺失')
  for (const header of ['销售收入', '直接材料', '委外加工', '机加人工', '包装人工', '直接贡献', '分摊制造费用', '分摊营业利润前费用', '经营利润', '经营利润率']) {
    assert(source.includes(header), `SKU 利润贡献与亏损导出缺少字段：${header}`)
  }
})

await test('前端关键流程', '模块切换统一保留页面状态且后台任务会暂停', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  assert(appSource.includes('<keep-alive :max="32">')
    && !appSource.includes('include="Ai,ReportCenter"'),
  '动态模块仍只保活 AI 与报告中心，其他页面切换后会重新创建')
  assert(appSource.includes('const moduleViewStates = new Map()')
    && appSource.includes('function rememberActiveView()')
    && appSource.includes('function activateItem(item, overrides = {})')
    && appSource.includes('selectedYears: [...selectedYears.value]')
    && appSource.includes('scrollTop: window.scrollY')
    && appSource.includes('top: saved?.scrollTop || 0'),
  '模块级期间、公司、仓库或滚动位置未完整保存恢复')

  for (const file of ['SkuProfitability.vue', 'SalesAnalysis.vue', 'Inventory.vue', 'Production.vue', 'Cvp.vue', 'OverviewMetrics.vue']) {
    const source = readFileSync(new URL(`../frontend/src/views/${file}`, import.meta.url), 'utf8')
    assert(source.includes('onActivated(') && source.includes('onDeactivated('),
      `${file} 缺少缓存返回后的图表恢复或隐藏时监听清理`)
  }

  for (const file of ['Monitoring.vue', 'DatabaseBackup.vue']) {
    const source = readFileSync(new URL(`../frontend/src/views/${file}`, import.meta.url), 'utf8')
    assert(source.includes('onActivated(')
      && source.includes('onDeactivated(() => clearInterval(timer))'),
    `${file} 缓存后仍可能在隐藏页面持续轮询`)
  }
})

await integrationTest('日期切片', '非法期间返回 400 而不是全部历史', async () => {
  for (const invalidPeriod of ['2026-13', '2026-1', '2026-06,all']) {
    const { response, body } = await request(`/overview?period=${encodeURIComponent(invalidPeriod)}&company=all`)
    assert(response.status === 400, `${invalidPeriod} 预期 400，实际 ${response.status}`)
    assert(body?.code === 'INVALID_PERIOD', `${invalidPeriod} 缺少稳定错误码`)
  }
})

await integrationTest('后端接口', '现金流收付恒等式', async () => {
  const { response, body } = await request('/cashflow?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(near(body.summary.net, body.summary.income - body.summary.payment), '净现金流不等于流入减流出')
  assert(body.ytd?.start === '2026-01' && body.ytd?.end === '2026-04', '本年累计期间不正确')
  assert(Number(body.ytd?.summary?.rows || 0) >= Number(body.summary?.rows || 0), '单月切片的本年累计明细少于本期明细')
  assert(near(body.ytd.summary.net, body.ytd.summary.income - body.ytd.summary.payment), '本年累计净额不等于累计流入减累计流出')
  assert(near(body.summary.net, body.categories.reduce((sum, row) => sum + Number(row.net || 0), 0)), '本期类别发生额汇总不等于本期净现金流')
  assert(near(body.ytd.summary.net, body.ytd.categories.reduce((sum, row) => sum + Number(row.net || 0), 0)), '累计类别发生额汇总不等于本年累计净现金流')
  const categoryNames = new Set(body.categories.map(item => item.name))
  assert(body.items.every(item => categoryNames.has(item.category)), '现金流量明细未正确归入现金流量大类')
  const standardLevel1 = new Set(['经营活动现金流入', '经营活动现金流出', '投资活动现金流入', '投资活动现金流出', '筹资活动现金流入', '筹资活动现金流出'])
  assert(body.categories.every(item => standardLevel1.has(item.name) || item.name === '未分类'), '二级项目或历史倒置值仍混入现金流量一级项目')
  assert(body.items.every(item => !standardLevel1.has(item.name)), '现金流量一级项目仍被错误展示为二级项目')
  assert(near(body.summary.operatingNet, body.categories.filter(item => item.name.startsWith('经营活动现金流')).reduce((sum, row) => sum + Number(row.net || 0), 0)), '经营净现金流未按归位后的一级项目汇总')
})

await test('后端接口', '现金流单月切片按标准化月份计算本年累计', async () => {
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const skillSource = readFileSync(new URL('../skills/mfg-cost-data/SKILL.md', import.meta.url), 'utf8')
  assert(programSource.includes("WHEN {q} ~ '^\\d{{4}}-\\d{{1,2}}([ T-].*)?$'")
    && programSource.includes("lpad(substring({q} from '^\\d{{4}}-(\\d{{1,2}})'),2,'0')")
    && programSource.includes('var cashMonth = YmExpr("月");')
    && programSource.includes('SELECT MAX({cashMonth})')
    && programSource.includes('$"{cashMonth} BETWEEN \'{ytdStart}\' AND \'{ytdEnd}\'"')
    && programSource.includes('GROUP BY {cashMonth}'),
  '现金流累计或趋势仍可能漏掉非标准补零或带时间的月份文本')
  assert(skillSource.includes('现金流本年累计（强制口径）')
    && skillSource.includes('只选 `2026-07` 时，本年累计必须汇总 `2026-01` 至 `2026-07`')
    && skillSource.includes('带时间后缀的日期值')
    && skillSource.includes('禁止直接用 `substring("月",1,7)` 计算累计'),
  '现金流本年累计口径尚未固化到 mfg-cost-data SKILL')
})

await test('前端关键流程', '现金流量大类固定为一级目录且明细为二级目录', async () => {
  const source = readFileSync(new URL('../frontend/src/views/CashFlow.vue', import.meta.url), 'utf8')
  assert(source.includes('现金流量大类为一级项目，现金流量明细为二级项目')
    && source.includes('一级项目（现金流量大类）/ 二级项目（现金流量明细）')
    && source.includes('data-tree-level="1"')
    && source.includes('data-tree-level="2"')
    && source.includes('...currentItems.map((item) => item.category')
    && source.includes('items: (itemNamesByCategory.get(name) || []).map((itemName) =>'),
  '现金流量大类与明细的父子层级可能被再次交换')
})

await test('后端接口', '现金流历史倒置记录按标准一级项目自动归位', async () => {
  const source = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const skillSource = readFileSync(new URL('../skills/mfg-cost-data/SKILL.md', import.meta.url), 'utf8')
  assert(source.includes('var cashFlowLevel1Values =')
    && source.includes('var cashCategory = $@"CASE')
    && source.includes('var cashItem = $@"CASE')
    && source.includes('WHEN TRIM(COALESCE(""现金流量明细"",\'\')) IN {cashFlowLevel1Values}')
    && source.includes('GROUP BY {cashItem}, {cashCategory}')
    && source.includes("WHEN {cashCategory} LIKE '经营活动现金流%'"),
  '后端未完整兼容现金流量大类与明细的历史倒置记录')
  assert(skillSource.includes('现金流项目层级（强制口径）')
    && skillSource.includes('`fact_cash_flow."现金流量大类"` 是一级项目')
    && skillSource.includes('`"现金流量明细"` 是二级具体收付款项目'),
  '现金流一级/二级项目口径尚未同步到 mfg-cost-data SKILL')
})

await test('前端关键流程', '各类存货库龄图展示当前口径的总库龄成本', async () => {
  const source = readFileSync(new URL('../frontend/src/views/Inventory.vue', import.meta.url), 'utf8')
  assert(source.includes('总库龄成本 {{ money(agingTotal(agingForType(type))) }}{{ unitLabel() }}')
    && source.includes('class="aging-total-cost"')
    && source.includes('.aging-coverage-line{display:flex;align-items:center;justify-content:space-between'),
  '原材料、半成品或成品库龄图缺少与当前金额口径同步的总库龄成本')
})

await integrationTest('后端接口', '销售分析差额与趋势可勾稽且明细可导出', async () => {
  const { response, body } = await request('/sales-analysis?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.rows) && Array.isArray(body.trend) && Array.isArray(body.revenueSources), '销售分析返回结构不完整')
  assert(near(body.summary.revenue, body.rows.reduce((sum, row) => sum + Number(row.revenue || 0), 0)), '销售收入汇总不等于 SKU 明细')
  assert(near(body.summary.comparableRevenue, body.rows.reduce((sum, row) => sum + Number(row.comparableRevenue || 0), 0)), '可比销售金额汇总不等于 SKU 明细')
  assert(near(body.summary.standardAmount, body.rows.reduce((sum, row) => sum + Number(row.standardAmount || 0), 0)), '标准售价金额汇总不等于 SKU 明细')
  assert(near(body.summary.varianceAmount, body.rows.reduce((sum, row) => sum + Number(row.varianceAmount || 0), 0)), '标准售价差额汇总不等于 SKU 明细')
  assert(near(body.summary.varianceAmount, Number(body.summary.comparableRevenue) - Number(body.summary.standardAmount)), '差额不等于可比销售金额减标准售价金额')
  assert(near(body.summary.varianceAmount, Number(body.summary.premiumAmount) - Number(body.summary.discountAmount)), '净差额不等于溢价减折让')
  assert(near(body.summary.revenue, Number(body.summary.comparableRevenue) + Number(body.summary.unmatchedRevenue)), '销售总收入未拆分为可比与未匹配金额')
  assert(Number(body.summary.baselineCoverage) >= 0 && Number(body.summary.baselineCoverage) <= 1, '标准价覆盖率超出 0-100%')
  assert(body.rows.every(row => Number(row.matchedRows || 0) <= Number(row.rowCount || 0)), 'SKU 标准价匹配行数超过销售行数')
  assert(near(body.summary.revenue, body.trend.reduce((sum, row) => sum + Number(row.revenue || 0), 0)), '月度收入趋势不能回算总额')
  assert(near(body.summary.varianceAmount, body.trend.reduce((sum, row) => sum + Number(row.varianceAmount || 0), 0)), '月度差额趋势不能回算总额')
  assert(body.revenueSources.reduce((sum, row) => sum + Number(row.rowCount || 0), 0) === Number(body.summary.rowCount), '收入来源拆分行数不等于销售总行数')

  const exported = await request('/sales-analysis/variance-export?period=2026-04&company=all')
  assert(exported.response.ok && exported.response.headers.get('content-type')?.includes('text/csv'), '销售标准售价差额明细不可导出')
  const header = exported.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  assert(header.includes('销售明细金额') && header.includes('匹配标准单价')
    && header.includes('标准售价金额') && header.includes('标准售价差额')
    && header.includes('差额率') && header.includes('价格版本'),
  '销售标准售价差额导出缺少关键计算字段')
})

await integrationTest('后端接口', 'SKU 盈利汇总等于明细', async () => {
  const { response, body } = await request('/sku-profitability?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.rows) && body.rows.length > 0, 'SKU 明细为空')
  const revenue = body.rows.reduce((sum, row) => sum + Number(row.revenue || 0), 0)
  const directCost = body.rows.reduce((sum, row) => sum + Number(row.directCost || 0), 0)
  const profit = body.rows.reduce((sum, row) => sum + Number(row.operatingProfit || 0), 0)
  assert(near(body.summary.revenue, revenue), 'SKU 收入汇总不等于明细')
  assert(near(body.summary.directCost, directCost), 'SKU 直接成本汇总不等于明细')
  assert(near(body.summary.operatingProfit, profit), 'SKU 经营利润汇总不等于明细')
  assert(Number(body.productMatch?.unmatchedRowCount || 0) >= Number(body.productMatch?.unmatchedSkuCount || 0), '销售 SKU2 未匹配汇总异常')

  const priceSummary = body.priceImpact?.summary
  assert(priceSummary && Array.isArray(body.priceImpact?.trend), 'SKU 盈利缺少销售价格影响分析')
  const priceChangeImpact = body.rows.reduce((sum, row) => sum + Number(row.priceChangeImpact || 0), 0)
  const discountRevenueImpact = body.rows.reduce((sum, row) => sum + Number(row.discountRevenueImpact || 0), 0)
  const netPriceImpact = body.rows.reduce((sum, row) => sum + Number(row.netPriceImpact || 0), 0)
  assert(near(priceSummary.priceChangeImpact, priceChangeImpact), '调价影响汇总不等于 SKU 明细')
  assert(near(priceSummary.discountRevenueImpact, discountRevenueImpact), '折扣/溢价影响汇总不等于 SKU 明细')
  assert(near(priceSummary.netPriceImpact, netPriceImpact), '净价格影响汇总不等于 SKU 明细')
  assert(near(priceSummary.netPriceImpact, Number(priceSummary.priceChangeImpact) + Number(priceSummary.discountRevenueImpact)), '净价格影响不等于调价与折扣/溢价影响之和')
  assert(near(priceSummary.discountRevenueImpact, Number(priceSummary.salesDetailRevenue) - Number(priceSummary.currentBaselineRevenue)), '折扣/溢价影响不等于销售明细收入减本期基准收入')
  assert(near(priceSummary.priceChangeImpact, Number(priceSummary.currentBaselineRevenue) - Number(priceSummary.previousBaselineRevenue)), '调价影响不等于本期基准收入减上一版基准收入')
  assert(near(priceSummary.netPriceImpact, Number(priceSummary.salesDetailRevenue) - Number(priceSummary.previousBaselineRevenue)), '净价格影响不等于销售明细收入减上一版基准收入')
  assert(near(body.summary.revenue, Number(priceSummary.salesDetailRevenue) + Number(priceSummary.unmatchedSalesDetailRevenue)), '销售总收入没有拆分为参与与未参与价格影响的收入')
  assert(Number(priceSummary.baselineCoverage) >= 0 && Number(priceSummary.baselineCoverage) <= 1, '价格基准覆盖率超出 0-100%')
  assert(body.rows.every(row => near(row.netPriceImpact, Number(row.priceChangeImpact) + Number(row.discountRevenueImpact))), 'SKU 价格影响恒等式异常')
  assert(Number(priceSummary.priceHistoryBaselineRows) + Number(priceSummary.originalPriceFallbackRows) === Number(priceSummary.matchedRows), '价格基准来源行数与已匹配行数不一致')
  assert(Array.isArray(body.priceImpact.revenueSources)
    && body.priceImpact.revenueSources.reduce((sum, row) => sum + Number(row.rowCount || 0), 0) === Number(priceSummary.rowCount), '销售明细收入来源拆分行数错误')
  assert(body.priceImpact.calculation?.includes('销售明细收入') && body.priceImpact.calculation?.includes('收入来源') && body.priceImpact.calculation?.includes('上一版基准收入'), '销售价格影响缺少可追溯计算口径')

  const priceImpactExport = await request('/sku-profitability/price-impact-export?period=2026-04&company=all')
  assert(priceImpactExport.response.ok && priceImpactExport.response.headers.get('content-type')?.includes('text/csv'), '销售价格影响逐笔明细不可导出')
  const priceImpactHeader = priceImpactExport.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  assert(priceImpactHeader.includes('销售明细收入来源') && priceImpactHeader.includes('本期基准收入') && priceImpactHeader.includes('折扣溢价影响') && priceImpactHeader.includes('基准价来源'), '销售价格影响逐笔明细缺少来源或计算字段')
  for (const item of [
    { type: 'price-change', suffix: 'price_change', label: '调价影响' },
    { type: 'price_change', suffix: 'price_change', label: '调价影响兼容格式' },
    { type: 'discount', suffix: 'discount_premium', label: '折扣/溢价影响' },
    { type: 'net', suffix: 'net_price', label: '净价格影响' },
    { type: 'unmatched', suffix: 'unmatched_baseline', label: '价格基准未匹配' }
  ]) {
    const detail = await request(`/sku-profitability/price-impact-export?period=2026-06&company=all&type=${item.type}`)
    assert(detail.response.ok && detail.response.headers.get('content-type')?.includes('text/csv'), `${item.label}明细不可导出`)
    assert(detail.response.headers.get('content-disposition')?.includes(item.suffix), `${item.label}导出文件名无法区分类型`)
    const detailHeader = detail.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
    assert(detailHeader.includes('订单时间') && detailHeader.includes('SKU') && detailHeader.includes('净价格影响'), `${item.label}导出缺少逐笔计算字段`)
  }
  const invalidImpactExport = await request('/sku-profitability/price-impact-export?period=2026-06&company=all&type=unknown')
  assert(invalidImpactExport.response.status === 400, '未知价格影响导出类型未被拒绝')
  const skuProfitabilitySource = readFileSync(new URL('../frontend/src/views/SkuProfitability.vue', import.meta.url), 'utf8')
  assert(skuProfitabilitySource.includes("@click=\"exportPriceImpactDetails('all', '销售价格影响逐笔明细')\""), '逐笔明细按钮没有显式传递 all 导出类型')
  assert(skuProfitabilitySource.includes("typeof type === 'string' ? type : 'all'"), '价格影响导出缺少点击事件参数防护')

  const exported = await request('/sku-profitability/unmatched-product-export?period=2026-04&company=all')
  assert(exported.response.ok, `销售 SKU2 未匹配明细导出 HTTP ${exported.response.status}`)
  assert(exported.response.headers.get('content-type')?.includes('text/csv'), '销售 SKU2 未匹配明细导出类型不是 CSV')
  const csvRows = exported.text.replace(/^\uFEFF/, '').trim().split(/\r?\n/)
  assert(csvRows[0]?.includes('SKU2') && csvRows[0]?.includes('未匹配原因'), '销售 SKU2 未匹配明细缺少必要表头')
  assert(csvRows.length - 1 === Number(body.productMatch?.unmatchedRowCount || 0), '销售 SKU2 未匹配导出行数与汇总不一致')
})

await integrationTest('后端接口', '经营页面共用统一销售盈利底表', async () => {
  const company = encodeURIComponent('机加生产部')
  const [overview, cvp, sku] = await Promise.all([
    request(`/overview?period=2026-06&company=${company}`),
    request(`/cvp?period=2026-06&company=${company}`),
    request(`/sku-profitability?period=2026-06&company=${company}`)
  ])
  assert(overview.response.ok && cvp.response.ok && sku.response.ok, '统一销售盈利口径接口请求失败')
  assert(near(overview.body.revenue, cvp.body.revenue) && near(overview.body.revenue, sku.body.summary.revenue), '三个经营页面销售收入不一致')
  assert(near(overview.body.cost.directTotal, cvp.body.salesVariableCost) && near(overview.body.cost.directTotal, sku.body.summary.directCost), '三个经营页面销售四项成本不一致')
  for (const quality of [overview.body.salesQuality, cvp.body.salesQuality, sku.body.salesQuality]) {
    assert(quality?.rowCount === 720, '统一销售盈利底表行数不正确')
    assert(quality.revenueComplete === true && quality.costComplete === true, '2026-06 机加生产部收入或成本不完整')
    assert(quality.revenueInvalidRows === 0 && quality.costInvalidRows === 0, '完整期间仍存在未定价或成本快照缺失')
  }
  assert(cvp.body.dataSources?.includes('vw_sales_profit_base'), 'CVP 未披露统一销售盈利底表来源')
  assert(sku.body.priceImpact?.dataSources?.some(source => source.includes('vw_sales_profit_base')), 'SKU 价格影响未切换到统一销售盈利底表')
})

await integrationTest('后端接口', 'SKU 无销售月份仍计入未分摊费用', async () => {
  const { response, body } = await request(`/sku-profitability?period=2026-07&company=${encodeURIComponent('机加生产部')}`)
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.rows) && body.rows.length === 0, '无销售月份不应生成虚拟 SKU')
  assert(near(body.summary.revenue, 0), '无销售月份收入不为零')
  assert(near(body.summary.unallocatedManufacturing, body.summary.sourceManufacturing), '无销售月份制造费用未完整列为未分摊')
  assert(near(body.summary.unallocatedPeriodExpense, body.summary.sourcePeriodExpense), '无销售月份期间费用未完整列为未分摊')
  assert(near(body.summary.operatingProfit, -Number(body.summary.sourceManufacturing) - Number(body.summary.sourcePeriodExpense)), '无销售月份经营利润遗漏期间费用')
  assert(Array.isArray(body.trend) && body.trend.some(row => row.ym === '2026-07' && Number(row.operatingProfit) < 0), '无销售月份费用未进入月度趋势')
})

await integrationTest('后端接口', '销售标准成本支持按月预检且不自动改写历史', async () => {
  const { response, body } = await request('/sales-cost/recalculation-preview?period=2026-04&company=all')
  assert(response.ok, `销售成本重算预检 HTTP ${response.status}`)
  const summary = body.summary
  assert(summary?.rowCount > 0 && summary.matchedRows === summary.rowCount, '2026-04 销售成本没有全部匹配标准版本')
  assert(summary.unmatchedRows === 0 && near(summary.matchRate, 1), '销售成本预检匹配率不正确')
  const previous = summary.components.reduce((sum, row) => sum + Number(row.previous || 0), 0)
  const recalculated = summary.components.reduce((sum, row) => sum + Number(row.recalculated || 0), 0)
  assert(near(previous, summary.previousMatchedCost), '重算前四项成本汇总不正确')
  assert(near(recalculated, summary.recalculatedCost), '重算后四项成本汇总不正确')
  assert(near(summary.delta, recalculated - previous), '销售标准成本重算差额不正确')
  assert(body.calculation?.includes('指定月份') && body.calculation?.includes('未匹配时整批停止'), '销售成本重算缺少受控口径说明')

  const exported = await request('/sales-cost/unmatched-standard-export?period=2026-04&company=all')
  assert(exported.response.ok && exported.response.headers.get('content-type')?.includes('text/csv'), '未匹配标准成本明细导出不可用')
  assert(exported.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0].includes('未匹配原因'), '未匹配标准成本导出缺少原因字段')

  const invalidRecalculation = await request('/sales-cost/recalculate', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ period: 'all', company: 'all' })
  })
  assert(invalidRecalculation.response.status === 400, '销售成本重算不应允许全部期间')
})

await integrationTest('后端接口', 'CVP 仅取销售四项成本并区分公司', async () => {
  const cases = [
    { period: '2026-05', company: 'all' },
    { period: '2026-06', company: 'all' },
    { period: '2026-08', company: 'all' },
    { period: '2026-05', company: '机加生产部' },
    { period: '2026-06', company: '机加生产部' }
  ]
  const ratios = new Map()
  for (const item of cases) {
    const { response, body } = await request(`/cvp?period=${item.period}&company=${encodeURIComponent(item.company)}`)
    assert(response.ok, `${item.period}/${item.company} HTTP ${response.status}`)
    assert(body.company === item.company, `${item.period} 返回公司范围错误：${body.company}`)
    assert(near(body.varCost, body.salesVariableCost), `${item.period}/${item.company} 变动成本应仅含销售四项成本`)
    assert(!('variableExpense' in body), 'CVP 不应再返回变动费用字段')
    assert(near(body.varCost, body.skus.reduce((sum, row) => sum + row.varCost, 0)), 'SKU 变动成本合计不等于总额')
    for (const row of body.skus) {
      assert(near(row.cm, row.rev - row.varCost), `${row.sku2} 边际贡献错误`)
      assert(near(row.cmRatio, row.rev === 0 ? 0 : row.cm / row.rev, 0.000001), `${row.sku2} 边际贡献率错误`)
    }
    assert(near(body.contribution, Number(body.revenue) - Number(body.varCost)), `${item.period}/${item.company} 边际贡献恒等式错误`)
    assert(near(body.cmRatio, Number(body.contribution) / Number(body.revenue), 0.000001), `${item.period}/${item.company} 边际贡献率公式错误`)
    assert(body.calculation?.includes('变动成本=销售四项成本'), `${item.period}/${item.company} 缺少权威计算口径`)
    ratios.set(`${item.period}/${item.company}`, Number(body.cmRatio))
  }
  for (const period of ['2026-05', '2026-06'])
    assert(!near(ratios.get(`${period}/all`), ratios.get(`${period}/机加生产部`), 0.000001), `${period} 全部公司与机加生产部未按公司范围区分`)
})

await integrationTest('后端接口', 'CVP 模型利润只扣固定成本且无收入不生成保本点', async () => {
  for (const company of ['all', '机加生产部']) {
    const encodedCompany = encodeURIComponent(company)
    const cvp = await request(`/cvp?period=2026-04&company=${encodedCompany}`)
    assert(cvp.response.ok, `2026-04/${company} CVP 请求失败`)
    assert(near(cvp.body.operatingProfit, cvp.body.contribution - cvp.body.fixedCost),
      `2026-04/${company} CVP 模型利润公式错误`)
  }

  const tooling = await request('/cvp?period=none&company=all')
  assert(tooling.response.ok, `无收入 CVP HTTP ${tooling.response.status}`)
  assert(tooling.body.revenue === 0 && tooling.body.varCost === 0 && tooling.body.qty === 0, '空期间返回了销售数据')
  assert(tooling.body.breakevenRev === null && tooling.body.breakevenQty === null && tooling.body.safetyMargin === null,
    '无收入仍返回了虚假保本点或安全边际')
  assert(tooling.body.calculation?.includes('不存在可达到的保本点'), 'CVP 未披露负边际贡献场景的计算口径')
})

await test('前端关键流程', '概览筛选刷新与 CVP 无法保本展示保留回归防护', async () => {
  const overviewSource = readFileSync(new URL('../frontend/src/views/OverviewMetrics.vue', import.meta.url), 'utf8')
  const cvpSource = readFileSync(new URL('../frontend/src/views/Cvp.vue', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  assert(!overviewSource.includes('aiRequestController?.abort()'), '概览筛选 watcher 仍引用已删除的 AI 状态')
  assert(overviewSource.includes('requestId !== loadRequestId'), '概览异步加载缺少旧请求防反写')
  assert(cvpSource.includes("'无法保本'"), 'CVP 页面缺少负边际贡献状态')
  assert(cvpSource.includes('breakevenRev == null'), 'CVP 页面仍会把空保本收入格式化为零')
  assert(cvpSource.includes('<h2>本量利分析</h2>'), '本量利分析页面缺少页面内标题')
  assert(cvpSource.includes("const skuRankMetric = ref('cm')")
    && cvpSource.includes('const skuTopN = ref(10)')
    && cvpSource.includes('const skuRankRows = computed')
    && cvpSource.includes('<option value="cm">边际贡献</option>')
    && cvpSource.includes('<option value="cmRatio">边际贡献率</option>')
    && cvpSource.includes('<option value="rev">收入</option>')
    && cvpSource.includes('<option value="qty">数量</option>')
    && cvpSource.includes('<option :value="10">Top10</option>')
    && cvpSource.includes('<option :value="20">Top20</option>')
    && cvpSource.includes('<option :value="30">Top30</option>'),
  'CVP SKU 表缺少排序指标或 Top10/20/30 筛选')
  assert(!backendSource.includes('GROUP BY ""SKU2"" ORDER BY Rev DESC LIMIT 12'),
    'CVP 后端仍固定只返回收入前 12 个 SKU，Top20/30 无法完整筛选')
  assert(!backendSource.includes('WHEN e.""一级科目"" = \'营业税金及附加\''), 'CVP 后端仍硬编码税金及附加分类')
  assert(!backendSource.includes('WHEN e.""一级科目"" = \'财务费用\''), 'CVP 后端仍硬编码财务费用分类')
  assert(backendSource.includes('固定成本按 dim_expense_structure 归集固定成本、固定费用及原变动费用池（变动成本、变动费用），费用只计入一次'), 'CVP 未披露固定成本口径')
})

await test('前端关键流程', '高显示缩放按内容区响应且数据表保持单行', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const styleSource = readFileSync(new URL('../frontend/src/style.css', import.meta.url), 'utf8')
  const overviewSource = readFileSync(new URL('../frontend/src/views/OverviewMetrics.vue', import.meta.url), 'utf8')
  const aiSource = readFileSync(new URL('../frontend/src/views/Ai.vue', import.meta.url), 'utf8')
  assert(appSource.includes('<strong>经营管理驾驶舱</strong>')
    && !appSource.includes('真实案例数据')
    && !appSource.includes('<span class="top-section">{{ cur.name }}</span>')
    && appSource.includes('const mobileNavOpen = ref(false)')
    && appSource.includes('const mobileFiltersOpen = ref(false)')
    && appSource.includes('class="mobile-header-btn"')
    && appSource.includes("'mobile-open': mobileNavOpen")
    && appSource.indexOf('<header class="top top-light">') < appSource.indexOf('<div class="shell-body">')
    && styleSource.includes('.app-shell{display:grid;grid-template-rows:auto minmax(0,1fr)')
    && styleSource.includes('.shell-body{display:flex;min-height:0;overflow:hidden}')
    && styleSource.includes('.brand-copy strong{display:block;font-size:17px;color:var(--text-strong)')
    && styleSource.includes('.top-brand .brand-copy{transform:translateX(8px)}')
    && styleSource.includes('font-size:11px;color:var(--text-faint);cursor:pointer;user-select:none;letter-spacing:.08em;font-weight:500')
    && styleSource.includes('.side.mobile-open{transform:translateX(0)}')
    && styleSource.includes('.toolbar-shell.mobile-open{display:grid}'),
  '顶部品牌、目录层级或手机端菜单/筛选布局缺少回归防护')
  assert(styleSource.includes('container-name:shell-content')
    && styleSource.includes('container-name:page-content')
    && styleSource.includes('@container shell-content (max-width: 980px)')
    && styleSource.includes('@container page-content (max-width: 900px)'),
  '页面仍按物理屏幕宽度响应，Windows 高缩放会绕过内容区断点')
  assert(styleSource.includes('white-space:nowrap;word-break:keep-all')
    && styleSource.includes('.card:has(> table)'),
  '数据表仍可能在窄内容区折行，或缺少横向滚动承载')
  assert(overviewSource.includes('@container page-content (max-width: 860px)')
    && aiSource.includes('@container page-content (max-width: 900px)'),
  '经营概览或 AI 三栏页尚未适配高缩放内容区')
})

await test('前端关键流程', '库存月份单选且切片请求防止旧结果反写', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const inventorySource = readFileSync(new URL('../frontend/src/views/Inventory.vue', import.meta.url), 'utf8')
  const apiSource = readFileSync(new URL('../frontend/src/api.js', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')

  assert(appSource.includes("getInventoryPeriods") && appSource.includes("selectedMonths.value = [month]"),
    '库存页面没有使用专用期间或月份仍为叠加多选')
  assert(appSource.includes(":disabled=\"cur.key === 'inv' && !inventoryMonthAvailable(month)\""),
    '库存页面仍允许选择不存在快照的月份')
  assert(inventorySource.includes('loadController?.abort()') && inventorySource.includes('requestId !== loadRequestId'),
    '库存切片请求缺少取消或旧结果防反写')
  assert(inventorySource.includes('<h2>库存分析</h2>'), '库存分析页面缺少页面内标题')
  assert(apiSource.includes("api.get('/inventory2', { params: { period, wh }, signal })"),
    '库存请求没有传递取消信号')
  assert(backendSource.includes('app.MapGet("/api/inventory/periods"'),
    '后端缺少库存专用期间接口')
  assert(backendSource.includes('SELECT {YmExpr("日期")} ym FROM fact_raw_material_inventory')
    && backendSource.includes('WHERE {YmExpr("日期")}=@ym AND {warehousePredicate}')
    && !backendSource.includes('substring(""日期"",1,7)'),
  '库存期间解析仍不兼容 2026-7-31 这类未补零月份，或库存明细筛选未同步兼容')
})

await test('前端关键流程', '数据导入后失效分析页缓存并规范化 SKU 匹配键', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const detailSource = readFileSync(new URL('../frontend/src/views/DetailQuery.vue', import.meta.url), 'utf8')
  const purchaseSource = readFileSync(new URL('../frontend/src/views/PurchaseAnalysis.vue', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const qualitySource = readFileSync(new URL('../backend/DataQualityEndpoints.cs', import.meta.url), 'utf8')

  assert(appSource.includes('const moduleDataVersions = ref({})')
    && appSource.includes(':key="`${cur.key}:${moduleDataVersions[cur.key] || 0}`"')
    && appSource.includes('@data-changed="invalidateCachedDataViews"'),
  '导入成功后仍会复用分析页 KeepAlive 旧数据')
  assert(detailSource.includes("emit('data-changed', { table: result.table, action: 'import' })")
    && detailSource.includes("action: 'sales-cost-recalculation'")
    && purchaseSource.includes("action: 'import'"),
  '明细导入、采购导入或销售成本重算没有通知其他分析页刷新')
  assert(backendSource.includes('SET ""订单时间""=btrim(""订单时间"")')
    && backendSource.includes('SET ""SKU""=btrim(""SKU"")')
    && backendSource.includes('SET ""SKU2""=btrim(""SKU2"")'),
  '导入时未对 SKU/SKU2/订单时间做首尾空格规范化，匹配键可能残留空格')
  assert(!backendSource.includes('upper(btrim(p.""SKU""))')
    && !backendSource.includes('upper(btrim(p.""SKU2""))')
    && !backendSource.includes('upper(btrim(c.""SKU2""))')
    && !qualitySource.includes('upper(btrim(p.""SKU2""))'),
  '关联匹配查询把列包进 upper(btrim())，会绕过索引导致销售/SKU 盈利接口性能回归')
})

await test('前端关键流程', '明细只读与数据写入权限按账号独立配置', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const accountsSource = readFileSync(new URL('../frontend/src/views/Accounts.vue', import.meta.url), 'utf8')
  const detailSource = readFileSync(new URL('../frontend/src/views/DetailQuery.vue', import.meta.url), 'utf8')
  const securitySource = readFileSync(new URL('../backend/SecurityGuard.cs', import.meta.url), 'utf8')
  assert(appSource.includes("title: '数据导入导出'"), '侧边栏缺少数据导入导出一级目录')
  assert(appSource.includes("{ key: 'detail-query', permission: 'detailview'"), '明细查询未使用独立 detailview 权限')
  assert(accountsSource.includes("['detailview', '明细查询（只读）']")
    && accountsSource.includes("['dataio', '数据导入/成本重算']"),
  '账号设置未拆分只读明细与数据写入权限')
  assert(accountsSource.includes('toggleDetailAccess') && accountsSource.includes('已授权·范围受限'),
    '账号列表缺少逐账号明细权限开关或数据范围提示')
  assert(detailSource.includes('v-if="!canManageData"') && detailSource.includes('v-if="canManageData" class="detail-import-box"'),
    '只读明细账号仍会看到数据导入操作')
  assert(securitySource.includes('path.StartsWithSegments("/api/detail")) return "detailview"')
    && /path == "\/api\/detail\/import"[^\n]+path == "\/api\/detail\/import-template"[^\n]+return "dataio"/.test(securitySource)
    && securitySource.includes('HttpMethods.IsPost(request.Method) ? "dataio" : "detailview"'),
  '后端未按请求类型拆分只读明细与写入权限')
})

await test('前端关键流程', '生产成本、委外付款与采购分析权限完整且提示数据范围冲突', async () => {
  const appSource = readFileSync(new URL('../frontend/src/App.vue', import.meta.url), 'utf8')
  const accountsSource = readFileSync(new URL('../frontend/src/views/Accounts.vue', import.meta.url), 'utf8')
  const productionSource = readFileSync(new URL('../frontend/src/views/Production.vue', import.meta.url), 'utf8')
  const outsourcingSource = readFileSync(new URL('../frontend/src/views/OutsourcingPayment.vue', import.meta.url), 'utf8')
  const purchaseSource = readFileSync(new URL('../frontend/src/views/PurchaseAnalysis.vue', import.meta.url), 'utf8')
  const securitySource = readFileSync(new URL('../backend/SecurityGuard.cs', import.meta.url), 'utf8')
  const scopeSource = readFileSync(new URL('../backend/DataScopeGuard.cs', import.meta.url), 'utf8')
  const aiScopeSource = readFileSync(new URL('../backend/AiScopedDataTools.cs', import.meta.url), 'utf8')
  assert(productionSource.includes('<h2>生产成本分析</h2>')
    && outsourcingSource.includes('<h2>委外付款分析</h2>')
    && purchaseSource.includes('<h2>采购分析</h2>'),
  '生产成本、委外付款或采购分析页面缺少页面内标题')
  assert(appSource.includes("{ key: 'prod', permission: 'prod'"), '生产成本未使用独立 prod 权限')
  assert(appSource.includes("{ key: 'outsourcing-payment', permission: 'outsourcing'"), '委外付款未使用独立 outsourcing 权限')
  assert(appSource.includes("{ key: 'purchase-analysis', permission: 'outsourcing'"), '采购分析未复用 outsourcing 权限')
  assert(purchaseSource.includes('priceSupplierSearch')
    && purchaseSource.includes('价格环比：降序')
    && purchaseSource.includes('价格环比：升序')
    && purchaseSource.includes('priceDirection')
    && purchaseSource.includes('priceMinChange'),
  '采购价格变化表缺少供应商搜索、涨跌方向、波动幅度或价格环比排序')
  assert(accountsSource.includes("['prod', '生产成本']") && accountsSource.includes("['outsourcing', '委外付款/采购分析']"),
    '账号设置没有正确标记生产成本与采购分析权限')
  assert(accountsSource.includes('数据权限还会二次限制菜单和接口'), '账号设置缺少数据范围冲突说明')
  assert(securitySource.includes('StartsWithSegments("/api/production")) return "prod"')
    && securitySource.includes('StartsWithSegments("/api/outsourcing-payment")) return "outsourcing"')
    && securitySource.includes('StartsWithSegments("/api/purchase-analysis")) return "outsourcing"'),
  '后端接口没有完整保护生产成本、委外付款与采购分析权限')
  assert(scopeSource.includes('path.StartsWithSegments("/api/purchase-analysis")')
    && aiScopeSource.includes('HasDeliveryWarehouse')
    && aiScopeSource.includes('\\"交货仓库\\" LIKE current_setting'),
  '采购分析未完整接入厂区数据范围和 AI 临时视图隔离')
})

await test('权限与安全', '采购供应商图表提示框拦截存储型 XSS', async () => {
  const purchaseSource = readFileSync(new URL('../frontend/src/views/PurchaseAnalysis.vue', import.meta.url), 'utf8')
  const { escapeHtml } = await import('../frontend/src/html.js')
  const payload = `<img src=x onerror="globalThis.xss=true">&'`
  const escaped = escapeHtml(payload)

  assert(escaped === '&lt;img src=x onerror=&quot;globalThis.xss=true&quot;&gt;&amp;&#39;',
    `HTML 转义结果不完整：${escaped}`)
  assert(!escaped.includes('<img') && !escaped.includes('onerror="'),
    '恶意供应商名仍可能被浏览器解析为标签')
  assert(purchaseSource.includes("import { escapeHtml } from '../html'")
    && purchaseSource.includes('`${escapeHtml(p.name)}<br>'),
  '采购分析 tooltip 未对供应商名执行 HTML 转义')
})

await test('权限与安全', 'AI SQL 使用专用非超级用户角色并拒绝管理函数', async () => {
  const scopedToolsSource = readFileSync(new URL('../backend/AiScopedDataTools.cs', import.meta.url), 'utf8')
  const roleMigration = readFileSync(new URL('../database/migrations/20260723_create_ai_reader_role.sql', import.meta.url), 'utf8')
  assert(scopedToolsSource.includes('SET LOCAL ROLE {RestrictedRole}'),
    'AI SQL 执行前没有强制降级为专用数据库角色')
  assert(scopedToolsSource.includes("pg_has_role(current_user, @role, 'MEMBER')"),
    'AI SQL 启动检查没有验证应用账号可切换到专用数据库角色')
  assert(scopedToolsSource.includes('GRANT SELECT ON TABLE pg_temp.'),
    '按数据范围创建的临时视图没有单独授权给 AI 角色')
  assert(scopedToolsSource.includes('pg_read_\\w*') && scopedToolsSource.includes('set_config'),
    'AI SQL 缺少数据库文件读取或会话配置函数拦截')
  assert(roleMigration.includes('NOLOGIN NOSUPERUSER') && roleMigration.includes('NOBYPASSRLS'),
    'AI 数据库角色迁移缺少非登录、非超级用户或 RLS 约束')
  assert(roleMigration.includes('GRANT finance_ai_reader TO financeapp'),
    'AI 数据库角色迁移没有授权云端应用账号主动降权')
})

await test('权限与安全', '受限账号的 AI 异常扫描返回真实覆盖范围而不是伪造空结果', async () => {
  const insightSource = readFileSync(new URL('../backend/AiInsights.cs', import.meta.url), 'utf8')
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const aiViewSource = readFileSync(new URL('../frontend/src/views/Ai.vue', import.meta.url), 'utf8')
  assert(insightSource.includes('canScanCompanyData') && insightSource.includes('canScanSiteOutsourcing'),
    'AI 异常扫描没有按公司或厂区选择可可靠隔离的数据源')
  assert(insightSource.includes('ScanStatus = scanStatus')
    && insightSource.includes('CoveredCategories = coveredCategories')
    && insightSource.includes('不得表述为全局无异常'),
  'AI 异常扫描缺少覆盖状态，仍可能把部分扫描表述成全局无异常')
  assert(insightSource.includes('(@sitePrefix IS NULL OR o.""仓库名称"" LIKE @sitePrefix)'),
    '厂区级委外异常扫描没有按仓库名称强制过滤')
  assert(programSource.includes('aiInsightService.GenerateAsync(period, company, scope, cancellationToken)'),
    'AI 分析主流程没有把账号数据范围传给异常扫描服务')
  assert(aiViewSource.includes("visibleInsightReport.value?.scanStatus === 'partial'")
    && aiViewSource.includes('在上述已覆盖的数据范围内，未发现达到阈值的异常'),
  'AI 页面仍会把部分扫描的空结果显示成全局无异常')
})

await test('AI分析', '委外报废统一为应扣测算额且不冒充已追回', async () => {
  const insightSource = readFileSync(new URL('../backend/AiInsights.cs', import.meta.url), 'utf8')
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const outsourcingSource = readFileSync(new URL('../frontend/src/views/OutsourcingPayment.vue', import.meta.url), 'utf8')
  const skillSource = readFileSync(new URL('../skills/mfg-cost-data/SKILL.md', import.meta.url), 'utf8')
  const factsSource = readFileSync(new URL('../skills/mfg-cost-data/reference/facts.md', import.meta.url), 'utf8')
  assert(insightSource.includes('FROM vw_outsourcing_payment_base o')
    && insightSource.includes('AS ShouldDeduct')
    && insightSource.includes('按半成品成本测算应扣供应商货款')
    && insightSource.includes('该金额不代表已扣或已追回')
    && !insightSource.includes('已记录扣款')
    && !insightSource.includes('COALESCE(SUM(""扣款金额""),0)::float8 AS Deduct'),
  'AI 固定异常扫描仍可能把单据扣款或应扣测算额表述为已追回')
  assert(insightSource.includes("lpad(substring({name} from '^\\d{{4}}-(\\d{{1,2}})'),2,'0')"),
    'AI 异常扫描月份过滤仍无法兼容 YYYY-M-D 文本日期')
  assert(skillSource.includes('不得写成“已扣”“已追回”')
    && skillSource.includes('缺少实际扣款/追回台账时不得评价追偿力度')
    && skillSource.includes('只能建议核对执行情况，不能断言追回金额或追偿率'),
  'mfg-cost-data SKILL 尚未固化应扣与已追回的语义边界')
  assert(factsSource.includes('与“报废数量 × 半成品单位成本”的应扣测算额分开')
    && programSource.includes('属于应扣测算额，不代表已经扣款或追回')
    && outsourcingSource.includes('测算应扣，非实际已追回'),
  '字段字典、委外付款接口或页面没有同步披露应扣测算口径')
})

await test('权限与安全', '停用的 AI 模型不会被选择或发起测试请求', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const llmViewSource = readFileSync(new URL('../frontend/src/views/LlmConfig.vue', import.meta.url), 'utf8')
  assert(backendSource.includes('{col}=true AND enabled=true AND btrim(api_key)')
    && backendSource.includes('is_default=true AND enabled=true AND btrim(api_key)'),
  '角色模型或默认模型选择仍未强制过滤 enabled=true')
  assert(backendSource.includes('code = "LLM_DISABLED"')
    && backendSource.includes('模型已停用，不会向供应商发起测试请求'),
  '停用模型仍可通过连接测试接口联系供应商')
  assert(backendSource.includes('没有已启用且已配置 Key 的分析模型，未向任何模型供应商发送数据')
    && backendSource.includes('没有已启用且已配置 Key 的设计模型，未向任何模型供应商发送数据'),
  '无启用模型时分析或设计接口没有明确安全停止')
  assert(llmViewSource.includes('已停用·不会调用')
    && llmViewSource.includes('testing === m.id || !m.enabled')
    && llmViewSource.includes('原指派已停用'),
  '模型配置页没有准确显示停用后的运行状态，或仍允许测试停用模型')
})

await test('权限与安全', '数据库运行账号最小权限且内部 AI 日额度明确关闭', async () => {
  const programSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const appStateSource = readFileSync(new URL('../backend/AppState.cs', import.meta.url), 'utf8')
  const databaseGuardSource = readFileSync(new URL('../backend/DatabasePrivilegeGuard.cs', import.meta.url), 'utf8')
  const connectionResolverSource = readFileSync(
    new URL('../backend/DatabaseConnectionResolver.cs', import.meta.url),
    'utf8')
  const roleMigration = readFileSync(
    new URL('../database/migrations/20260728_create_runtime_role.sql', import.meta.url),
    'utf8')
  const backupLoginMigration = readFileSync(
    new URL('../database/migrations/20260728_create_backup_login.sql', import.meta.url),
    'utf8')
  const backupSource = readFileSync(new URL('../backend/DatabaseBackup.cs', import.meta.url), 'utf8')
  const abuseGuardSource = readFileSync(new URL('../backend/AiAbuseGuard.cs', import.meta.url), 'utf8')
  const settings = JSON.parse(readFileSync(new URL('../backend/appsettings.json', import.meta.url), 'utf8'))
  assert(programSource.includes('DatabaseConnectionResolver.Resolve(')
    && programSource.includes('DatabasePrivilegeGuard.EnsureLeastPrivilegeAsync(connStr)')
    && programSource.includes('AppState.Build(app, connStr)')
    && !programSource.includes('Username=postgres;Password=postgres'),
  '系统仍可能使用内置 postgres 超级管理员默认连接')
  assert(appStateSource.includes('Build(WebApplication app, string connectionString)')
    && appStateSource.includes('ConnStr = connectionString')
    && !appStateSource.includes('Username=postgres;Password=postgres'),
  '预算模块没有复用已解密和已验证的最小权限连接')
  assert(connectionResolverSource.includes('CryptUnprotectData')
    && connectionResolverSource.includes('CryptProtectLocalMachine')
    && connectionResolverSource.includes('CryptographicOperations.ZeroMemory'),
  '数据库运行密码没有使用 Windows DPAPI 保护，或解密后没有及时清理明文缓冲区')
  assert(databaseGuardSource.includes('CanAssumeDangerousRole')
    && databaseGuardSource.includes('CanCreateSchemaObjects')
    && databaseGuardSource.includes('OwnsDatabase')
    && databaseGuardSource.includes('OwnedBusinessObjects'),
  '数据库启动检查没有覆盖高权限角色、DDL、数据库所有权或业务对象所有权')
  assert(roleMigration.includes('NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS')
    && roleMigration.includes('GRANT SELECT,INSERT,UPDATE,DELETE,TRUNCATE')
    && roleMigration.includes('REVOKE finance_backup_operator FROM financeapp')
    && roleMigration.includes('GRANT finance_ai_reader TO financeapp'),
  '运行角色迁移缺少最小权限属性、业务 DML、AI 降权角色或高权限备份角色隔离')
  assert(settings.ConnectionStrings.Pg.includes('Username=financeapp')
    && !settings.ConnectionStrings.Pg.includes('Password=')
    && settings.Database?.RunStartupMigrations === false,
  '本地运行配置尚未切换到无明文密码的最小权限账号，或仍允许运行账号执行 DDL 迁移')
  assert(backupLoginMigration.includes('CREATE ROLE financebackup')
    && backupLoginMigration.includes('GRANT finance_backup_operator TO financebackup')
    && backupLoginMigration.includes('REVOKE finance_backup_operator FROM financeapp')
    && backupSource.includes('Backup:AdminConnectionString must use a dedicated login')
    && backupSource.includes('must not reuse the daily application database login')
    && backupSource.includes('AdminConnectionString = _adminConnection == null ? "" : "<configured>"'),
  '恢复演练没有使用独立备份登录，或可能把高权限连接串暴露给状态接口')
  assert(settings.Security?.AiDailyBudget?.Mode === 'disabled'
    && settings.Security?.AiDailyBudget?.Enabled === false
    && abuseGuardSource.includes('"disabled" => false')
    && abuseGuardSource.includes('budget = new'),
  '内部系统 AI 日额度没有被明确关闭，或安全汇总无法显示实际模式')
})

await test('权限与安全', '每个账号最多同时运行 2 个 AI 请求且超限会被审计', async () => {
  const abuseGuardSource = readFileSync(new URL('../backend/AiAbuseGuard.cs', import.meta.url), 'utf8')
  const settings = JSON.parse(readFileSync(new URL('../backend/appsettings.json', import.meta.url), 'utf8'))
  assert(settings.Security?.AiConcurrencyLimit?.PerUser === 2,
    '每账号 AI 并发上限不是 2')
  assert(abuseGuardSource.includes('ConcurrentDictionary<int, int>')
    && abuseGuardSource.includes('_activeRequests.AddOrUpdate')
    && abuseGuardSource.includes('CONCURRENCY_LIMIT_EXCEEDED')
    && abuseGuardSource.includes('"block_concurrency"')
    && abuseGuardSource.includes('"AI_CONCURRENCY_LIMITED"')
    && abuseGuardSource.includes('finally')
    && abuseGuardSource.includes('Math.Max(0, current - 1)'),
  'AI 并发保护缺少原子计数、429 返回、安全审计或可靠释放')
})

await test('权限与安全', '测试默认只读且集成副作用必须显式授权和清理', async () => {
  const smokeSource = readFileSync(new URL('./run-smoke-tests.mjs', import.meta.url), 'utf8')
  const runnerSource = readFileSync(new URL('./run-tests.ps1', import.meta.url), 'utf8')
  const testReadme = readFileSync(new URL('./README.md', import.meta.url), 'utf8')
  assert(smokeSource.includes("process.env.FINANCE_TEST_MODE || 'read-only'")
    && smokeSource.includes('FINANCE_TEST_CONFIRM_MUTATIONS')
    && smokeSource.includes('FINANCE_TEST_ALLOW_REMOTE'),
  '测试脚本未默认只读，或缺少集成写入/远程目标确认')
  assert(smokeSource.includes("!['GET', 'HEAD', 'OPTIONS'].includes(method)")
    && smokeSource.includes('只读测试模式拒绝发送'),
  '只读模式没有在统一请求层阻止 POST/PUT/PATCH/DELETE')
  assert(smokeSource.includes("await integrationTest('前端关键流程', '错误密码被拒绝'"),
    '错误登录 POST 仍在默认只读模式执行')
  assert(smokeSource.includes('liveModelTest') && smokeSource.includes('FINANCE_TEST_LIVE_MODEL'),
    '真实模型调用没有独立显式开关')
  assert(smokeSource.includes('deferCleanup') && smokeSource.includes('runDeferredCleanups')
    && smokeSource.includes('cleanupMarkedArtifacts'),
  '集成测试缺少统一资源登记或失败清理')
  assert(runnerSource.includes('[switch]$Integration')
    && runnerSource.includes('[switch]$ConfirmMutations')
    && runnerSource.includes('[switch]$LiveModel'),
  'PowerShell 测试入口未区分只读、集成写入和真实模型模式')
  assert(testReadme.includes('默认：应用数据只读')
    && testReadme.includes('需要登录的接口测试会显示为 `SKIP`')
    && testReadme.includes('不会覆盖或删除已有的 `frontend/dist`')
    && testReadme.includes('已撤销的会话行和审计记录')
    && !testReadme.includes('测试全程只读，不会新增、修改或删除业务数据'),
  '测试说明仍把集成测试错误描述为全程只读')
})

await test('前端关键流程', '熊猫助手会话实时同步到 AI 分析历史', async () => {
  const pandaSource = readFileSync(new URL('../frontend/src/components/PandaAssistant.vue', import.meta.url), 'utf8')
  const aiSource = readFileSync(new URL('../frontend/src/views/Ai.vue', import.meta.url), 'utf8')
  const apiSource = readFileSync(new URL('../frontend/src/api.js', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  assert(pandaSource.includes('conversationId.value') && pandaSource.includes('finance-ai-conversations-changed'),
    '熊猫助手未复用服务端会话或未通知 AI 历史刷新')
  assert(pandaSource.includes('sourcePage: props.pageName') && !pandaSource.includes('const scopedQuestion ='),
    '熊猫助手仍把页面上下文污染到历史问题正文')
  assert(aiSource.includes("addEventListener('finance-ai-conversations-changed'") && aiSource.includes('openConv(conversation, true)'),
    'AI 分析页未监听熊猫会话变更或未刷新当前会话')
  assert(aiSource.includes('onActivated(async () =>') && aiSource.includes('await loadConvs()'),
    'AI 分析页重新激活时未刷新历史列表')
  assert(/JSON\.stringify\(\{ question, period, company, convId, sourcePage(?:, images)? \}\)/.test(apiSource)
    && backendSource.includes('string? SourcePage'),
  '页面上下文没有通过独立字段传给后端')
})

await test('前端关键流程', '熊猫助手对话框可拖动并保存位置', async () => {
  const pandaSource = readFileSync(new URL('../frontend/src/components/PandaAssistant.vue', import.meta.url), 'utf8')
  assert(pandaSource.includes("PANEL_STORAGE_KEY = 'finance-panda-assistant-panel-position-v1'"),
    '熊猫对话框缺少独立的位置持久化键')
  assert(pandaSource.includes('@pointerdown="startPanelDrag"')
    && pandaSource.includes('@pointermove="movePanelDrag"')
    && pandaSource.includes('@pointerup="finishPanelDrag"'),
  '熊猫对话框标题栏没有完整的拖动交互')
  assert(pandaSource.includes(':style="panelStyle"') && pandaSource.includes('clampPanelPosition'),
    '熊猫对话框位置未绑定或缺少可视区域边界约束')
  assert(pandaSource.includes('savePanelPosition()') && pandaSource.includes('restorePanelPosition()'),
    '熊猫对话框位置未保存或恢复')
  assert(pandaSource.includes("event.target.closest('button, input, textarea, select, a')"),
  '熊猫对话框拖动会干扰关闭按钮或表单控件')
})

await test('前端关键流程', '熊猫助手保留点击反馈且不再包含眨眼特效', async () => {
  const pandaSource = readFileSync(new URL('../frontend/src/components/PandaAssistant.vue', import.meta.url), 'utf8')
  assert(!pandaSource.includes('panda-pose-blink')
    && !pandaSource.includes('panda-native-blink')
    && !pandaSource.includes('panda-blink-eyes')
    && !pandaSource.includes('Blink from'),
  '熊猫助手仍包含眨眼图片或眨眼覆盖层')
  assert(pandaSource.includes('playPetReaction()')
    && pandaSource.includes('class="panda-heart"')
    && pandaSource.includes('@keyframes panda-react')
    && pandaSource.includes('@keyframes panda-sparkle'),
  '熊猫点击、爱心或星光反馈微动效不完整')
  assert(pandaSource.includes('@media(prefers-reduced-motion:reduce)')
    && pandaSource.includes('.panda-motion,.panda-ground{animation-duration:6.4s!important}')
    && !pandaSource.includes('.panda-motion,.panda-ground,.panda-thinking i,.panda-sparkles i,.panda-heart{animation:none!important}')
    && !pandaSource.includes('.panda-sparkles i,.panda-heart{display:none}'),
  '减少动态效果偏好不应把熊猫的全部动态反馈直接关闭')
})

await test('前端关键流程', '熊猫助手页面定位随当前模块实时更新', async () => {
  const pandaSource = readFileSync(new URL('../frontend/src/components/PandaAssistant.vue', import.meta.url), 'utf8')
  assert(pandaSource.includes('const currentPageGreeting = computed(') && pandaSource.includes('text: currentPageGreeting.value'),
    '熊猫欢迎语没有绑定当前页面')
  assert(pandaSource.includes('watch(() => props.pageName') && pandaSource.includes('greeting.text = currentPageGreeting.value'),
    '切换模块后熊猫欢迎语不会实时更新')
  assert(pandaSource.includes('sourcePage: props.pageName'),
    'AI 请求没有携带发送时的当前页面')
})

await test('生产成本', '半成品产值与成本项统一使用同一有效标准成本', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const productionSource = readFileSync(new URL('../frontend/src/views/Production.vue', import.meta.url), 'utf8')
  const logicSource = readFileSync(new URL('../系统数据取值逻辑说明.md', import.meta.url), 'utf8')
  const skillSource = readFileSync(new URL('../skills/mfg-cost-data/SKILL.md', import.meta.url), 'utf8')
  const factsSource = readFileSync(new URL('../skills/mfg-cost-data/reference/facts.md', import.meta.url), 'utf8')
  assert(backendSource.includes('ProductionSemiCostMatchCtes')
    && backendSource.includes('standard_unit_cost * @semiOutputMarkup')
    && backendSource.includes('""生产入库"",0) * standard_material_cost')
    && backendSource.includes('""生产入库"",0) * standard_labor_cost')
    && backendSource.includes('machiningLabor = semiFinished.MachiningLabor')
    && backendSource.includes('::float8 SemiMachiningLabor')
    && backendSource.includes('const double semiOutputMarkup = 1.2')
    && backendSource.includes('btrim(c.""元件品号"")=btrim(r.""产品品号"")')
    && backendSource.includes('c.""生效日期""<=r.receipt_date')
    && !backendSource.includes('COALESCE(""单位生产成本"",0))::float8 SemiOutputValue'),
  '后端半成品产值、直接材料或机加人工未统一使用同一有效标准成本版本')
  assert(productionSource.includes('生产入库产值（半成品标准成本 × 1.2）')
    && productionSource.includes('标准直接材料')
    && productionSource.includes('标准机加人工')
    && productionSource.includes('标准成本匹配率')
    && productionSource.includes('semi.costUnmatchedQty'),
  '生产成本页面没有披露新公式或标准成本覆盖情况')
  for (const [source, label] of [[logicSource, '取值逻辑说明'], [skillSource, 'AI Skill'], [factsSource, '字段字典']]) {
    assert(source.includes('生产入库') && source.includes('合计') && source.includes('1.2'),
      `${label}没有同步半成品生产入库产值新口径`)
  }
})

await test('生产成本', '成品三项成本统一使用入库日期有效的成品标准成本', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const productionSource = readFileSync(new URL('../frontend/src/views/Production.vue', import.meta.url), 'utf8')
  const logicSource = readFileSync(new URL('../系统数据取值逻辑说明.md', import.meta.url), 'utf8')
  const skillSource = readFileSync(new URL('../skills/mfg-cost-data/SKILL.md', import.meta.url), 'utf8')
  const factsSource = readFileSync(new URL('../skills/mfg-cost-data/reference/facts.md', import.meta.url), 'utf8')
  assert(backendSource.includes('finished_cost_candidates')
    && backendSource.includes('btrim(c.""SKU2"")=btrim(r.""SKU2"")')
    && backendSource.includes('standard_material_cost')
    && backendSource.includes('standard_outsourcing_cost')
    && backendSource.includes('MAX(machining_cost+packaging_cost)')
    && backendSource.includes('standardLabor = finished.StandardLabor')
    && backendSource.includes('costSource = "fact_standard_cost"'),
  '后端成品三项成本没有统一匹配有效标准成本')
  assert(productionSource.includes('标准委外加工')
    && productionSource.includes('标准人工（机加＋包装）')
    && productionSource.includes('finished.standardLabor')
    && productionSource.includes('finished.costMatchRate'),
  '生产页面没有展示成品标准成本新口径及匹配率')
  for (const [source, label] of [[logicSource, '取值逻辑说明'], [skillSource, 'AI Skill'], [factsSource, '字段字典']]) {
    assert(source.includes('成品标准人工') && source.includes('机加人工') && source.includes('包装人工'),
      `${label}没有同步成品标准人工口径`)
  }
})

await integrationTest('后端接口', '生产成本只返回两组生产入库产值与指定成本项', async () => {
  const { response, body } = await request('/production?period=2026-06')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.finishedGoods && body.semiFinished, '缺少成品或半成品生产入库数据')
  assert(body.finishedGoods.outputValue > 0 && body.finishedGoods.receiptQty > 0, '成品生产入库产值或数量为空')
  assert(body.semiFinished.outputValue > 0 && body.semiFinished.receiptQty > 0, '半成品生产入库产值或数量为空')
  assert(near(body.semiFinished.receiptQty, 63941), `2026-06 半成品生产入库数量错误：${body.semiFinished.receiptQty}`)
  assert(body.finishedGoods.directMaterial > 0 && body.finishedGoods.outsourcing > 0 && body.finishedGoods.standardLabor > 0, '成品标准成本项不完整')
  assert(body.semiFinished.directMaterial > 0 && body.semiFinished.machiningLabor > 0, '半成品指定成本项不完整')
  assert(body.laborAllocation && typeof body.laborAllocation.applied === 'boolean', '生产成本缺少人工工时分摊状态')
  assert(body.packagingAllocation && body.packagingAllocation.addedAgainToFinishedStandardLabor === false, '实际包装人工不应重复进入成品标准人工')
  assertLaborPoolReconciliation(body.laborAllocation, '机加人工分摊')
  assertLaborPoolReconciliation(body.packagingAllocation, '包装人工分摊')
  assert(Number(body.laborAllocation.actualMachiningLabor) + 0.01 >= Number(body.laborAllocation.fallbackPayrollCost || 0),
    '未完整机加池的薪资成本没有整池回退')
  const machinePoolsExactlyBalanced = body.laborAllocation.pools
    .every(pool => !pool.reconciled || Math.abs(Number(pool.gapHours || 0)) <= 0.01)
  if (machinePoolsExactlyBalanced) {
    const redistributedMachiningCost = Number(body.laborAllocation.actualMachiningLabor || 0)
      + Number(body.laborAllocation.packagingSupportCost || 0)
      + Number(body.laborAllocation.sampleCost || 0)
      + Number(body.laborAllocation.otherCost || 0)
    assert(near(redistributedMachiningCost, body.laborAllocation.sourcePayrollCost),
      '机加薪资在分摊与整池回退后未保持成本守恒')
  }
  if (body.packagingAllocation.applied) {
    assert(body.packagingAllocation.normalProductionHours > 0, '包装正常生产分摊缺少工时')
    assert(body.packagingAllocation.breakdown?.every(row => row.activityCode === 'PACKAGING_NORMAL' && row.costDestination === '成品包装人工'), '包装正常生产分摊口径错误')
  }
  const packagingPoolsExactlyBalanced = body.packagingAllocation.pools
    .every(pool => !pool.reconciled || Math.abs(Number(pool.gapHours || 0)) <= 0.01)
  if (body.packagingAllocation.complete && packagingPoolsExactlyBalanced) {
    assert(near(body.packagingAllocation.coverageRate, 1), '包装组正常生产工时未与薪资工时完整勾稽')
    assert(near(
      body.packagingAllocation.normalProductionCost,
      body.packagingAllocation.actualPackagingLabor - body.laborAllocation.packagingSupportCost
    ), '包装组正常生产成本应等于实际包装薪资基础额，且不得进入成品标准人工')
  }
  if (!body.laborAllocation.applied)
    assert(near(body.laborAllocation.actualMachiningLabor, 222308.41), `2026-06 未分摊回退口径的实际机加人工错误：${body.laborAllocation.actualMachiningLabor}`)
  assert(body.finishedGoods.priceMatchRate === 1 && body.finishedGoods.priceUnmatchedQty === 0, '2026-06 成品价格历史应全部匹配')
  assert(body.finishedGoods.priceSource === 'dim_product_price' && body.finishedGoods.priceScope?.includes('按入库日期'), '生产入库产值没有明确使用价格历史及入库日期')
  assert(body.finishedGoods.costSource === 'fact_standard_cost'
    && body.finishedGoods.costScope?.includes('SKU2匹配')
    && body.finishedGoods.costScope?.includes('机加人工+包装人工'),
  '成品生产入库成本没有披露标准成本来源、关联键或人工公式')
  assert(near(Number(body.finishedGoods.costMatchedQty) + Number(body.finishedGoods.costUnmatchedQty), body.finishedGoods.receiptQty),
    '成品标准成本匹配与未匹配数量不等于生产入库数量')
  assert(near(body.finishedGoods.costMatchRate, body.finishedGoods.costMatchedQty / body.finishedGoods.receiptQty, 0.000001),
    '成品标准成本匹配率计算错误')
  assert(body.semiFinished.costSource === 'fact_semi_finished_cost'
    && body.semiFinished.costScope?.includes('产品品号=元件品号')
    && body.semiFinished.costScope?.includes('直接材料取材料成本')
    && body.semiFinished.costScope?.includes('机加人工取人工成本')
    && body.semiFinished.markupRate === 1.2,
  '半成品生产入库产值没有披露标准成本来源、关联键或1.2系数')
  assert(near(Number(body.semiFinished.costMatchedQty) + Number(body.semiFinished.costUnmatchedQty), body.semiFinished.receiptQty),
    '半成品标准成本匹配与未匹配数量不等于生产入库数量')
  assert(near(body.semiFinished.costMatchRate, body.semiFinished.costMatchedQty / body.semiFinished.receiptQty, 0.000001),
    '半成品标准成本匹配率计算错误')
  assert(body.finishedGoods.outputValue > 0, '按价格历史计算的 2026-06 成品入库产值为空')
  assert(Array.isArray(body.trend) && body.trend.length === 1 && body.trend[0].ym === '2026-06', '生产入库月度趋势口径错误')
  assert(near(body.finishedGoods.outputValue, body.trend[0].finishedOutputValue), '成品汇总产值不等于月度趋势')
  assert(near(body.finishedGoods.directMaterial, body.trend[0].finishedDirectMaterial), '成品标准直接材料汇总不等于月度趋势')
  assert(near(body.finishedGoods.outsourcing, body.trend[0].finishedOutsourcing), '成品标准委外加工汇总不等于月度趋势')
  assert(near(body.finishedGoods.standardLabor, body.trend[0].finishedStandardLabor), '成品标准人工汇总不等于月度趋势')
  assert(near(body.semiFinished.outputValue, body.trend[0].semiOutputValue), '半成品汇总产值不等于月度趋势')
  assert(near(body.semiFinished.directMaterial, body.trend[0].semiDirectMaterial), '半成品标准直接材料汇总不等于月度趋势')
  assert(near(body.semiFinished.machiningLabor, body.trend[0].semiMachiningLabor), '半成品机加人工汇总不等于月度趋势')
  assert(body.calculation?.includes('只取生产入库列') && body.calculation?.includes('委外进货不计入'), '缺少生产入库数量口径')
  assert(body.calculation?.includes('成品销售价格历史') && body.calculation?.includes('公司=全部/all'), '缺少生产入库价格历史匹配口径')
  assert(body.calculation?.includes('半成品标准成本合计×1.2')
    && body.calculation?.includes('半成品直接材料=生产入库数量×同一有效标准成本的材料成本')
    && body.calculation?.includes('半成品机加人工=生产入库数量×同一有效标准成本的人工成本')
    && body.calculation?.includes('成本分项不乘1.2')
    && body.calculation?.includes('产品品号匹配元件品号')
    && body.calculation?.includes('成本歧义'),
  '缺少半成品标准成本乘1.2、有效版本或成本歧义口径')
  assert(body.calculation?.includes('人工工时分摊') && body.calculation?.includes('包装支援') && body.calculation?.includes('整池回退'), '缺少人工分摊及历史回退口径')
  assert(body.efficiency?.standardHours > 0, '缺少半成品入库折算的标准应耗工时')
  assert(near(body.efficiency.standardHours, body.efficiency.trend.reduce((sum, row) => sum + Number(row.standardHours || 0), 0)),
    `标准应耗工时汇总与月度明细不一致：${body.efficiency.standardHours}`)
  assert(near(Number(body.efficiency.matchedReceiptQty) + Number(body.efficiency.unmatchedReceiptQty), body.semiFinished.receiptQty), '生产效率入库数量未严格等于半成品生产入库列合计')
  assert(Array.isArray(body.efficiency.unmatchedSkus) && body.efficiency.unmatchedSkus.length > 0, '缺少未匹配标准工时 SKU 导出明细')
  assert(near(body.efficiency.unmatchedSkus.reduce((sum, row) => sum + Number(row.unmatchedReceiptQty || 0), 0), body.efficiency.unmatchedReceiptQty), '未匹配 SKU 明细数量与汇总不一致')
  assert(body.efficiency.unmatchedSkus.every(row => row.productCode && row.reason === '标准工时表缺少元件品号'), '未匹配 SKU 明细字段或原因异常')
  assert(near(body.efficiency.attendanceHours, 5519), `2026-06 机加组生产直接人工出勤总工时错误：${body.efficiency.attendanceHours}`)
  assert(near(body.efficiency.efficiencyRate, body.efficiency.standardHours / body.efficiency.productionHours, 0.000001), '2026-06 分摊后生产效率公式错误')

  const may = await request('/production?period=2026-05')
  assert(may.response.ok, `2026-05 生产效率 HTTP ${may.response.status}`)
  const efficiency = may.body.efficiency
  assert(efficiency.standardHours > 0 && efficiency.attendanceHours > 0, '生产效率缺少标准工时或机加组出勤总工时')
  assert(near(efficiency.attendanceHours, 4772.5), `2026-05 机加组生产直接人工出勤总工时错误：${efficiency.attendanceHours}`)
  assert(near(efficiency.efficiencyRate, efficiency.standardHours / efficiency.productionHours, 0.000001), '生产效率未按标准应耗工时除以有效机加作业工时计算')
  assert(near(efficiency.hoursGap, efficiency.standardHours - efficiency.productionHours), '标准与机加作业工时差计算错误')
  assert(near(efficiency.standardMatchRate, efficiency.matchedReceiptQty / may.body.semiFinished.receiptQty, 0.000001), '标准工时匹配率计算错误')
  assert(Array.isArray(efficiency.trend) && efficiency.trend[0]?.ym === '2026-05', '生产效率趋势期间错误')
  assert(may.body.calculation?.includes('逐池勾稽')
    && may.body.calculation?.includes('未勾稽完整')
    && may.body.calculation?.includes('不允许跨月份或用工性质抵消'), '缺少逐池勾稽与整池回退计算口径')
})

await integrationTest('后端接口', '委外付款提供完整的未匹配重量明细', async () => {
  const summary = await request('/outsourcing-payment?period=2026-06')
  assert(summary.response.ok, `委外付款汇总 HTTP ${summary.response.status}`)
  assert(Number(summary.body.missingWeightSummary?.rowCount || 0) > 0, '测试期间缺少未匹配重量数据')
  assert(Array.isArray(summary.body.unmatchedWeightDetails) && summary.body.unmatchedWeightDetails.length === 0,
    '普通委外付款请求不应提前加载缺重量原始明细')

  const full = await request('/outsourcing-payment?period=2026-06&includeDetails=true')
  assert(full.response.ok, `委外付款缺重量明细 HTTP ${full.response.status}`)
  assert(full.body.calculation?.includes('按件应付') && full.body.calculation?.includes('按重量应付') && full.body.calculation?.includes('品名专用价优先'),
    '委外付款没有披露按件/按重量及品名价格优先级')
  assert((full.body.supplierSkuDetails || []).every(row => near(Number(row.payable || 0), Number(row.chargeQuantity || 0) * Number(row.effectivePrice || 0))),
    '委外付款逐笔金额不等于计费基数乘计价单价')
  const details = full.body.unmatchedWeightDetails || []
  const weightSummary = full.body.missingWeightSummary || {}
  assert(details.length === Number(weightSummary.rowCount || 0), '缺重量导出明细行数与汇总不一致')
  assert(details.every(row => row.ym === '2026-06' && row.skuCode && row.skuName && row.reason?.includes('重量表')),
    '缺重量导出明细字段、期间或原因异常')
  const signedReceiptQty = details.reduce((sum, row) => sum + (row.movementType === '退货' ? -1 : 1) * Number(row.receiptQty || 0), 0)
  assert(near(signedReceiptQty, weightSummary.receiptQty), '缺重量导出明细验收数量与汇总不一致')
})

await integrationTest('数据导入', '委外计价模板支持按件、品名专用价和品号重量', async () => {
  const pricePreview = await request('/detail/preview?table=dim_outsourcing_price&page=1&pageSize=1')
  const weightPreview = await request('/detail/preview?table=dim_outsourcing_weight&page=1&pageSize=1')
  const priceColumns = pricePreview.body?.columns?.map(column => column.name) || []
  const weightColumns = weightPreview.body?.columns?.map(column => column.name) || []
  assert(['品名', '计价方式', '失效日期', '价格版本', '状态'].every(column => priceColumns.includes(column)), '委外工艺单价表缺少新版计价字段')
  assert(!priceColumns.includes('品号'), '委外工艺单价表仍保留旧的品号字段')
  assert(['品号', '状态'].every(column => weightColumns.includes(column)), '委外子件重量表缺少品号或状态字段')

  const priceTemplate = await request('/detail/import-template?table=dim_outsourcing_price')
  const weightTemplate = await request('/detail/import-template?table=dim_outsourcing_weight')
  const priceHeader = priceTemplate.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  const weightHeader = weightTemplate.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  assert(priceTemplate.response.ok && priceHeader === '工艺编号,项目名称,委外供应商,品名,计价方式,单位,单价,生效日期,失效日期', '委外工艺单价新版模板错误')
  assert(weightTemplate.response.ok && weightHeader === '品号,品名,重量,单位', '委外子件重量新版模板错误')

  const pieceCsv = `${priceHeader}\r\n99991,测试按件,TEST-SUPPLIER,测试按件品名,按件,件,1.25,2026-01-01,`
  const pieceForm = new FormData()
  pieceForm.append('table', 'dim_outsourcing_price')
  pieceForm.append('mode', 'append')
  pieceForm.append('confirm', 'false')
  pieceForm.append('file', new Blob([pieceCsv], { type: 'text/csv;charset=utf-8' }), 'outsourcing-piece.csv')
  const pieceValidation = await request('/detail/import', { method: 'POST', body: pieceForm })
  assert(pieceValidation.response.ok && pieceValidation.body?.validated, '按件及品名专用委外价格无法通过导入预检')

  const oldCodeHeader = priceHeader.replace('品名', '品号')
  const oldCodeCsv = `${oldCodeHeader}\r\n99993,测试旧品号字段,TEST-SUPPLIER,兼容品名值,按件,件,1.5,2026-01-01,`
  const oldCodeForm = new FormData()
  oldCodeForm.append('table', 'dim_outsourcing_price')
  oldCodeForm.append('mode', 'append')
  oldCodeForm.append('confirm', 'false')
  oldCodeForm.append('file', new Blob([oldCodeCsv], { type: 'text/csv;charset=utf-8' }), 'outsourcing-old-code-header.csv')
  const oldCodeValidation = await request('/detail/import', { method: 'POST', body: oldCodeForm })
  assert(oldCodeValidation.response.ok && oldCodeValidation.body?.validated && oldCodeValidation.body?.csvNormalized,
    '上一版委外价格模板的品号字段没有兼容转换为品名')

  const legacyCsv = '工艺编号,项目名称,单位,单价,生效日期,委外供应商\r\n99992,测试旧重量,KG,2.5,2026-01-01,TEST-SUPPLIER'
  const legacyForm = new FormData()
  legacyForm.append('table', 'dim_outsourcing_price')
  legacyForm.append('mode', 'append')
  legacyForm.append('confirm', 'false')
  legacyForm.append('file', new Blob([legacyCsv], { type: 'text/csv;charset=utf-8' }), 'outsourcing-legacy-weight.csv')
  const legacyValidation = await request('/detail/import', { method: 'POST', body: legacyForm })
  assert(legacyValidation.response.ok && legacyValidation.body?.validated && legacyValidation.body?.csvNormalized,
    '旧版委外重量价格模板没有自动补充按重量计价方式')

  const weightCsv = `${weightHeader}\r\nTEST-WEIGHT-SKU,测试重量子件,1.5,KG`
  const weightForm = new FormData()
  weightForm.append('table', 'dim_outsourcing_weight')
  weightForm.append('mode', 'append')
  weightForm.append('confirm', 'false')
  weightForm.append('file', new Blob([weightCsv], { type: 'text/csv;charset=utf-8' }), 'outsourcing-weight.csv')
  const weightValidation = await request('/detail/import', { method: 'POST', body: weightForm })
  assert(weightValidation.response.ok && weightValidation.body?.validated,
    `带品号的委外重量模板无法通过导入预检：HTTP ${weightValidation.response.status} ${JSON.stringify(weightValidation.body)}`)
})

await integrationTest('数据导入', '库存成本映射允许先导入后补标准成本', async () => {
  const before = await request('/detail/preview?table=dim_inventory_cost_mapping&page=1&pageSize=1')
  assert(before.response.ok, `读取库存成本映射失败 HTTP ${before.response.status}`)

  const suffix = Date.now()
  const inventoryNo = `TEST-INV-${suffix}`
  const missingCostCode = `TEST-COST-${suffix}`
  const header = '库存类别,库存品号,库存品名,标准成本编码,生效日期,失效日期,状态,备注'
  const csv = `${header}\r\n成品,${inventoryNo},映射软校验测试,${missingCostCode},2099-01-01,,启用,成本后补`
  const form = new FormData()
  form.append('table', 'dim_inventory_cost_mapping')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'inventory-mapping-cost-later.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok && validation.body?.validated,
    `目标成本暂缺的映射未通过导入预检：HTTP ${validation.response.status} ${JSON.stringify(validation.body)}`)
  assert(Number(validation.body?.inventoryCostMappingQuality?.finishedCostMissing || 0) >= 1,
    '映射预检未返回待补成品成本编码数量')

  const after = await request('/detail/preview?table=dim_inventory_cost_mapping&page=1&pageSize=1')
  assert(after.body.total === before.body.total, '库存映射模拟导入不应修改正式表')

  const overlapInventoryNo = `TEST-OVERLAP-${suffix}`
  const overlapCsv = [
    header,
    `成品,${overlapInventoryNo},期间重叠测试,${missingCostCode},2099-01-01,,启用,第一版`,
    `成品,${overlapInventoryNo},期间重叠测试,${missingCostCode},2099-02-01,,启用,第二版`
  ].join('\r\n')
  const overlapForm = new FormData()
  overlapForm.append('table', 'dim_inventory_cost_mapping')
  overlapForm.append('mode', 'append')
  overlapForm.append('confirm', 'false')
  overlapForm.append('file', new Blob([overlapCsv], { type: 'text/csv;charset=utf-8' }), 'inventory-mapping-overlap.csv')
  const overlap = await request('/detail/import', { method: 'POST', body: overlapForm })
  assert(overlap.response.status === 400 && overlap.body?.message?.includes('生效期间重叠'),
    '库存映射放开成本引用后仍应拦截启用期间重叠')
})

await integrationTest('后端接口', '库龄可视化返回独立的期间口径', async () => {
  const { response, body } = await request('/inventory2?period=2026-05&wh=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Object.hasOwn(body, 'agingPeriod'), '库龄接口缺少实际快照期间')
  assert(typeof body.agingLegacy === 'boolean', '库龄接口缺少历史数据兼容标记')
  if (!body.agingLegacy) {
    assert(/^\d{4}-\d{2}$/.test(body.agingPeriod || ''), '库龄快照期间格式不正确')
    assert(body.agingPeriod <= '2026-05', '库龄快照不应晚于所选期间')
  }
  assert(Array.isArray(body.aging) && Array.isArray(body.agingDetails), '库龄图或明细数据格式异常')
})

await integrationTest('后端接口', '进销存与库龄标准成本只比较已覆盖记录', async () => {
  const { response, body } = await request('/inventory2?period=2026-06&wh=all')
  assert(response.ok, `HTTP ${response.status}`)

  const snapshot = body.comparison?.current
  const cost = snapshot?.costComparison
  assert(cost && Array.isArray(cost.categories) && cost.categories.length === 3, '进销存缺少标准成本对比结构')
  assert(near(cost.sourceTotal, snapshot.total), '进销存来源总额与原接口总额不一致')
  assert(near(cost.standardCoveredAmount - cost.comparableSourceAmount, cost.difference), '进销存可比差额恒等式不成立')
  assert(near(cost.sourceTotal - cost.comparableSourceAmount, cost.unpricedSourceAmount), '进销存未覆盖来源金额不正确')
  assert(cost.fullCoverage ? cost.standardTotal != null : cost.standardTotal == null,
    '进销存覆盖不完整时仍返回了完整标准成本总额')

  const raw = cost.categories.find(item => item.type === '原材料')
  assert(raw && raw.fullCoverage && near(raw.sourceAmount, raw.standardAmount) && near(raw.difference, 0),
    '原材料未沿用来源成本')
  for (const row of cost.categories.filter(item => item.type !== '原材料')) {
    assert(near(row.standardAmount == null ? 0 : row.standardAmount - row.comparableSourceAmount, row.difference || 0),
      `${row.type}可比差额不正确`)
    assert(row.fullCoverage ? row.standardAmount != null : row.totalRows === 0 || row.standardAmount == null || row.matchedRows > 0,
      `${row.type}标准成本覆盖状态异常`)
  }

  const agingCost = body.agingCostComparison
  assert(agingCost && Array.isArray(body.agingStandard) && Array.isArray(body.agingDetails),
    '库龄缺少标准成本对比结构')
  assert(near(agingCost.standardCoveredAmount - agingCost.comparableSourceAmount, agingCost.difference),
    '库龄可比差额恒等式不成立')
  assert(agingCost.fullCoverage ? agingCost.standardTotal != null : agingCost.standardTotal == null,
    '库龄覆盖不完整时仍返回了完整标准成本总额')

  for (const row of body.agingDetails) {
    if (row.costStatus === '原材料沿用来源成本' || row.costStatus === '其他类别沿用来源成本') {
      assert(near(row.standardAmt, row.amt) && near(row.difference, 0), `来源成本库龄未沿用来源金额：${row.code}`)
    } else if (row.costStatus === '已匹配') {
      assert(row.standardUnitCost != null && near(row.standardAmt, Number(row.qty || 0) * Number(row.standardUnitCost)),
        `库龄标准成本未按数量×单位成本计算：${row.code}`)
      assert(near(row.difference, Number(row.standardAmt) - Number(row.amt)), `库龄差额不正确：${row.code}`)
    } else {
      assert(row.standardAmt == null, `未匹配库龄记录被当作零成本或错误计价：${row.code}`)
    }
  }
})

await integrationTest('Backend API', 'inventory uncovered-detail export matches coverage statistics', async () => {
  const inventoryResult = await request('/inventory2?period=2026-06&wh=all')
  assert(inventoryResult.response.ok, `inventory HTTP ${inventoryResult.response.status}`)
  const cost = inventoryResult.body?.comparison?.current?.costComparison
  assert(cost, 'inventory response is missing cost-comparison statistics')

  const exportResult = await request('/inventory/uncovered-export?period=2026-06&wh=all')
  assert(exportResult.response.ok, `export HTTP ${exportResult.response.status}`)
  assert((exportResult.response.headers.get('content-type') || '').includes('text/csv'),
    'uncovered-detail export is not CSV')
  assert((exportResult.response.headers.get('content-disposition') || '').includes('inventory_uncovered_2026-06'),
    'uncovered-detail export filename is invalid')

  const csvText = exportResult.text.replace(/^\uFEFF/, '')
  const lines = csvText.trim() ? csvText.trim().split(/\r?\n/) : []
  assert(lines.length > 0, 'uncovered-detail export is empty')
  for (const header of ['未覆盖原因', '待维护数据表', '建议处理', '标准成本编码', '候选标准单位成本'])
    assert(lines[0].includes(header), `uncovered-detail export is missing header: ${header}`)

  const expectedRows = Number(cost.missingMappingRows || 0)
    + Number(cost.missingCostRows || 0)
    + Number(cost.ambiguousCostRows || 0)
  assert(lines.length - 1 === expectedRows,
    `uncovered-detail row count ${lines.length - 1} does not match coverage statistics ${expectedRows}`)
})

await test('权限与安全', '匿名用户不能查看数据质量', async () => {
  const { response } = await request('/data-quality', { noAuth: true })
  assert(response.status === 401, `预期 401，实际 ${response.status}`)
})

await integrationTest('后端接口', '管理员可执行数据质量检查', async () => {
  const { response, body } = await request('/data-quality')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.summary?.totalRules >= 30, '数据质量规则数量异常')
  assert(body.rules?.every(rule => rule.status !== 'failed'), '存在执行失败的数据质量规则')
  for (const code of ['payroll_date_invalid', 'payroll_month_invalid', 'payroll_month_date_mismatch']) {
    const rule = body.rules?.find(item => item.code === code)
    assert(rule && rule.issueCount === 0 && rule.status === 'passed', `薪资质量规则 ${code} 仍存在误报`)
  }
  for (const code of ['sales_zero_revenue', 'sales_price_baseline_missing', 'sales_cost_snapshot_missing', 'sales_standard_cost_missing'])
    assert(body.rules?.some(item => item.code === code), `缺少统一销售盈利质量规则 ${code}`)
  for (const code of ['outsourcing_pricing_method_invalid', 'outsourcing_price_version_missing', 'outsourcing_weight_key_missing', 'outsourcing_weight_nonpositive'])
    assert(body.rules?.some(item => item.code === code), `缺少委外计价质量规则 ${code}`)
  for (const code of [
    'item_master_category_unknown',
    'aging_item_master_missing',
    'inventory_mapping_finished_cost_missing',
    'inventory_mapping_semi_cost_missing',
    'inventory_mapping_product_sku2_missing',
    'finished_inventory_mapping_missing',
    'semi_inventory_mapping_missing'
  ])
    assert(body.rules?.some(item => item.code === code), `缺少库存标准成本映射质量规则 ${code}`)
})

await integrationTest('权限与安全', '敏感表不能通过明细接口预览', async () => {
  for (const table of ['app_user', 'llm_config']) {
    const { response } = await request(`/detail/preview?table=${table}`)
    assert(response.status === 404, `${table} 预期 404，实际 ${response.status}`)
    const exported = await request(`/detail/export?table=${table}`)
    assert(exported.response.status === 404, `${table} 导出预期 404，实际 ${exported.response.status}`)
  }
})

await integrationTest('后端接口', '明细查询可导出完整 CSV', async () => {
  const { response, text } = await request('/detail/export?table=dim_company')
  assert(response.ok, `HTTP ${response.status}`)
  assert(response.headers.get('content-type')?.includes('text/csv'), '明细导出类型不是 CSV')
  assert(response.headers.get('content-disposition')?.includes('dim_company_'), '明细导出缺少下载文件名')
  assert(text.split(/\r?\n/, 1)[0].includes('公司'), '明细导出缺少 CSV 表头')
})

await test('数据导入', '新版 5 列成品 SKU 不会误入旧版价格尾列解析', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  assert(backendSource.includes('var isCurrentHeader = actualHeader.SequenceEqual')
    && backendSource.includes('ParseLooseCurrentDimProductRecords')
    && backendSource.includes('新版 5/6 列成品 SKU CSV')
    && backendSource.includes('ParseLooseLegacyDimProductRecords'),
  '成品 SKU 导入没有先按 5/7 列表头锁定解析模式')
})

await integrationTest('数据导入', '新版 5 列成品 SKU 可修复逗号、裸英寸引号和多行字段', async () => {
  const csv = [
    'SKU,SKU2,品号,中文名,产品类别',
    'WPS-NEW-BARE,WPS-NEW-BARE,3TEST10001,Ford 2" 拖车钩,测试类别',
    'WPS-NEW-COMMA,WPS-NEW-COMMA,3TEST10002,"Chevy, GMC 2"" 拖车钩",测试类别',
    'WPS-NEW-NO-CODE,WPS-NEW-NO-CODE,,历史成品暂无品号,测试类别',
    'WPS-NEW-MULTILINE,WPS-NEW-MULTILINE,3TEST10003,"第一行商品名',
    '',
    'second line",测试类别',
    'WPS-NEW-CATEGORY,WPS-NEW-CATEGORY,3TEST10004,胎压监测传感器,"',
    '胎压传感器"'
  ].join('\r\n')
  const form = new FormData()
  form.append('table', 'dim_product')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=gb18030' }), 'dim_product-new-5-column-wps.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok,
    `新版 5 列成品 SKU CSV 校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation && validation.body.importedRows === 5,
    `新版 5 列成品 SKU CSV 模拟导入行数不正确：${validation.body?.importedRows}`)
  assert(validation.body.csvNormalized === true && !validation.body.message?.includes('价格尾列'),
    '新版 5 列成品 SKU 被误判为旧版价格尾列异常')
})

await integrationTest('数据导入', '成品 SKU 自动规范化 WPS 未转义的逗号和双引号', async () => {
  const productPreview = await request('/detail/preview?table=dim_product&page=1&pageSize=1')
  const productColumns = productPreview.body?.columns?.map(column => column.name) || []
  assert(productPreview.response.ok && JSON.stringify(productColumns) === JSON.stringify(['SKU', 'SKU2', '品号', '中文名', '产品类别', '品类']),
    `成品 SKU 主数据仍包含价格字段：${productColumns.join(',')}`)
  const productTemplate = await request('/detail/import-template?table=dim_product')
  assert(productTemplate.response.ok && productTemplate.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0] === 'SKU,SKU2,品号,中文名,产品类别,品类',
    '成品 SKU 主数据模板没有包含 6 个身份与分类字段')
  const csv = [
    'SKU,SKU2,品号,中文名,未税单价,易飞含税价,产品类别',
    'WPS-CSV-TEST,WPS-CSV-TEST,3TEST00001,兼容 Ford, GMC 2" 挂钩,10.5,11.87,测试类别',
    'WPS-CSV-MULTILINE,WPS-CSV-MULTILINE,3TEST00002,"多行商品名',
    '',
    'second line",12,13.56,测试类别',
    'WPS-CSV-CATEGORY,WPS-CSV-CATEGORY,3TEST00003,胎压监测传感器,20,22.6,"',
    '胎压传感器"'
  ].join('\r\n')
  const form = new FormData()
  form.append('table', 'dim_product')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=gb18030' }), 'dim_product-wps.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `WPS 成品 SKU CSV 校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation && validation.body.importedRows === 3, 'WPS 成品 SKU CSV 模拟导入行数不正确')
  assert(validation.body.csvNormalized === true && validation.body.message?.includes('已自动规范化 WPS CSV'), '未报告 WPS CSV 自动规范化结果')
})

await integrationTest('数据导入', '销售收入按真实收入、成交单价和生效价格表依次处理', async () => {
  const pricePreview = await request('/detail/preview?table=dim_product_price&page=1&pageSize=20')
  assert(pricePreview.response.ok && pricePreview.body.total > 0, '成品销售价格历史未初始化')
  const salesPreview = await request('/detail/preview?table=fact_sales&page=1&pageSize=20')
  const seed = salesPreview.body.rows.find(row => row.SKU === 'C102') || salesPreview.body.rows[0]
  assert(seed?.SKU && seed?.SKU2, '没有可用于销售自动定价和标准成本测试的 SKU')
  const testDate = String(seed.订单时间).slice(0, 10)

  const columns = ['产品类别', '订单时间', 'SKU', 'SKU2', '销售单价', '数量', '销售价格', '公司']
  const rows = [
    ['自动测试', testDate, seed.SKU, seed.SKU2, '', 2, 50, seed.公司],
    ['自动测试', testDate, seed.SKU, seed.SKU2, 21, 3, '', seed.公司],
    ['自动测试', testDate, seed.SKU, seed.SKU2, '', 4, '', seed.公司]
  ]
  const csv = [columns, ...rows].map(row => row.map(csvCell).join(',')).join('\r\n')
  const form = new FormData()
  form.append('table', 'fact_sales')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'fact_sales-auto-pricing.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `销售自动定价校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation && validation.body.importedRows === 3, '销售自动定价模拟导入行数不正确')
  assert(validation.body.salesPricing?.actualRevenueRows === 1, '真实收入优先级未生效')
  assert(validation.body.salesPricing?.transactionPriceRows === 1, '成交单价计算收入未生效')
  assert(validation.body.salesPricing?.priceTableRows === 1, '生效价格表估算收入未生效')
  assert(validation.body.salesPricing?.matchedRows === 3, '销售价格基准没有全部匹配')
  assert(validation.body.salesPricing?.costMatchedRows === 3 && validation.body.salesPricing?.costUnmatchedRows === 0, '销售四项成本没有全部自动匹配')
  assert(validation.body.columns >= 19, '销售自动补充成本版本和匹配状态字段失败')

  const actualOnlyColumns = ['产品类别', '订单时间', 'SKU', 'SKU2', '数量', '销售价格', '公司']
  const actualOnlyCsv = [actualOnlyColumns, ['自动测试', '2026-01-01', '1月工装加工收入', '1月工装加工收入', 1, 99, '机加生产部']]
    .map(row => row.map(csvCell).join(',')).join('\r\n')
  const actualOnlyForm = new FormData()
  actualOnlyForm.append('table', 'fact_sales')
  actualOnlyForm.append('mode', 'append')
  actualOnlyForm.append('confirm', 'false')
  actualOnlyForm.append('file', new Blob([actualOnlyCsv], { type: 'text/csv;charset=utf-8' }), 'fact_sales-actual-without-baseline.csv')
  const actualOnly = await request('/detail/import', { method: 'POST', body: actualOnlyForm })
  assert(actualOnly.response.ok && actualOnly.body.salesPricing?.unmatchedBaselineRows === 1 && actualOnly.body.salesPricing?.costMatchedRows === 1, '真实收入缺少价格基准但已匹配标准成本时不应阻止导入预检')

  const missingPriceCsv = [actualOnlyColumns, ['自动测试', '2099-01-01', 'NO-PRICE-ESTIMATE', 'NO-PRICE-ESTIMATE', 1, '', '机加生产部']]
    .map(row => row.map(csvCell).join(',')).join('\r\n')
  const missingPriceForm = new FormData()
  missingPriceForm.append('table', 'fact_sales')
  missingPriceForm.append('mode', 'append')
  missingPriceForm.append('confirm', 'false')
  missingPriceForm.append('file', new Blob([missingPriceCsv], { type: 'text/csv;charset=utf-8' }), 'fact_sales-missing-price.csv')
  const missingPrice = await request('/detail/import', { method: 'POST', body: missingPriceForm })
  assert(missingPrice.response.status === 400, `无收入、无单价且无生效价格应返回 400，实际 ${missingPrice.response.status}`)

  const missingCostCsv = [actualOnlyColumns, ['自动测试', '2099-01-01', 'NO-COST-ACTUAL', 'NO-COST-ACTUAL', 1, 99, '机加生产部']]
    .map(row => row.map(csvCell).join(',')).join('\r\n')
  const missingCostForm = new FormData()
  missingCostForm.append('table', 'fact_sales')
  missingCostForm.append('mode', 'append')
  missingCostForm.append('confirm', 'false')
  missingCostForm.append('file', new Blob([missingCostCsv], { type: 'text/csv;charset=utf-8' }), 'fact_sales-missing-cost.csv')
  const missingCost = await request('/detail/import', { method: 'POST', body: missingCostForm })
  assert(missingCost.response.status === 422 && missingCost.body?.code === 'STANDARD_COST_UNMATCHED', '未匹配标准成本的销售导入未被预检拦截')
  assert(missingCost.body?.unmatchedCosts?.length === 1 && missingCost.body.unmatchedCosts[0].sku2 === 'NO-COST-ACTUAL', '销售导入未返回可导出的标准成本未匹配明细')

  const salesTemplate = await request('/detail/import-template?table=fact_sales')
  const priceTemplate = await request('/detail/import-template?table=dim_product_price')
  const costTemplate = await request('/detail/import-template?table=fact_standard_cost')
  const semiCostTemplate = await request('/detail/import-template?table=fact_semi_finished_cost')
  assert(salesTemplate.response.ok && salesTemplate.text.includes('销售价格'), '销售明细导入模板不可用')
  assert(!salesTemplate.text.split(/\r?\n/, 1)[0].includes('直接材料'), '销售明细模板不应再要求手工维护四项成本')
  assert(priceTemplate.response.ok && priceTemplate.text.includes('生效日期'), '成品销售价格历史模板不可用')
  assert(costTemplate.response.ok && costTemplate.text.includes('成本版本') && costTemplate.text.includes('失效日期'), '标准成本历史模板不可用')
  assert(semiCostTemplate.response.ok && semiCostTemplate.text.includes('生效日期') && semiCostTemplate.text.includes('失效日期'), '半成品成本历史模板不可用')

  const overlapColumns = ['SKU', '未税单价', '生效日期', '失效日期', '价格版本']
  const overlapCsv = [
    overlapColumns,
    ['AUTO-PRICE-OVERLAP', 10, '2098-01-01', '', 'TEST-A'],
    ['AUTO-PRICE-OVERLAP', 12, '2099-01-01', '', 'TEST-B']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const overlapForm = new FormData()
  overlapForm.append('table', 'dim_product_price')
  overlapForm.append('mode', 'append')
  overlapForm.append('confirm', 'false')
  overlapForm.append('file', new Blob([overlapCsv], { type: 'text/csv;charset=utf-8' }), 'dim_product_price-overlap.csv')
  const overlap = await request('/detail/import', { method: 'POST', body: overlapForm })
  assert(overlap.response.status === 400 && overlap.body?.message?.includes('期间重叠'), '重叠的启用价格期间未被导入预检拦截')

  const legacyCostCsv = 'SKU2,直接材料,委外加工,机加人工,包装人工,人工,单位成本\r\nAUTO-COST-LEGACY,1,2,3,4,7,10'
  const legacyCostForm = new FormData()
  legacyCostForm.append('table', 'fact_standard_cost')
  legacyCostForm.append('mode', 'append')
  legacyCostForm.append('confirm', 'false')
  legacyCostForm.append('file', new Blob([legacyCostCsv], { type: 'text/csv;charset=utf-8' }), 'fact_standard_cost-legacy.csv')
  const legacyCost = await request('/detail/import', { method: 'POST', body: legacyCostForm })
  assert(legacyCost.response.ok && legacyCost.body.requiresConfirmation, '旧版标准成本模板未按初始版本兼容')

  const costOverlapCsv = [
    ['SKU2', '直接材料', '委外加工', '机加人工', '包装人工', '单位成本', '生效日期', '失效日期', '成本版本', '状态'],
    ['AUTO-COST-OVERLAP', 1, 2, 3, 4, 10, '2098-01-01', '', 'TEST-A', '启用'],
    ['AUTO-COST-OVERLAP', 2, 2, 3, 4, 11, '2099-01-01', '', 'TEST-B', '启用']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const costOverlapForm = new FormData()
  costOverlapForm.append('table', 'fact_standard_cost')
  costOverlapForm.append('mode', 'append')
  costOverlapForm.append('confirm', 'false')
  costOverlapForm.append('file', new Blob([costOverlapCsv], { type: 'text/csv;charset=utf-8' }), 'fact_standard_cost-overlap.csv')
  const costOverlap = await request('/detail/import', { method: 'POST', body: costOverlapForm })
  assert(costOverlap.response.status === 400 && costOverlap.body?.message?.includes('标准成本期间重叠'), '重叠的标准成本版本未被导入预检拦截')

  const semiCostOverlapCsv = [
    ['产品', '阶次', '元件品号', '品名', '材料成本', '人工成本', '委外成本', '制造费用', '管理费用', '合计', '总工时(h)', '生效日期', '失效日期'],
    ['AUTO-SEMI-A', '.1', 'AUTO-SEMI-OVERLAP', '测试半成品', 1, 2, 3, 4, 5, 15, 0.25, '2098-01-01', ''],
    ['AUTO-SEMI-A', '.1', 'AUTO-SEMI-OVERLAP', '测试半成品', 2, 2, 3, 4, 5, 16, 0.25, '2099-01-01', '']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const semiCostOverlapForm = new FormData()
  semiCostOverlapForm.append('table', 'fact_semi_finished_cost')
  semiCostOverlapForm.append('mode', 'replace')
  semiCostOverlapForm.append('confirm', 'false')
  semiCostOverlapForm.append('file', new Blob([semiCostOverlapCsv], { type: 'text/csv;charset=utf-8' }), 'fact_semi_finished_cost-overlap.csv')
  const semiCostOverlap = await request('/detail/import', { method: 'POST', body: semiCostOverlapForm })
  assert(semiCostOverlap.response.status === 400 && semiCostOverlap.body?.message?.includes('半成品成本期间重叠'), '重叠的半成品成本版本未被导入预检拦截')

  const semiCostImbalanceCsv = [
    ['产品', '阶次', '元件品号', '品名', '材料成本', '人工成本', '委外成本', '制造费用', '管理费用', '合计', '总工时(h)', '生效日期', '失效日期'],
    ['AUTO-SEMI-BALANCE', '.1', 'AUTO-SEMI-IMBALANCE', '合计错误测试件', 1, 2, 3, 4, 5, 14, 0.25, '2099-01-01', '']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const semiCostImbalanceForm = new FormData()
  semiCostImbalanceForm.append('table', 'fact_semi_finished_cost')
  semiCostImbalanceForm.append('mode', 'replace')
  semiCostImbalanceForm.append('confirm', 'false')
  semiCostImbalanceForm.append('file', new Blob([semiCostImbalanceCsv], { type: 'text/csv;charset=utf-8' }), 'fact_semi_finished_cost-imbalance.csv')
  const semiCostImbalance = await request('/detail/import', { method: 'POST', body: semiCostImbalanceForm })
  assert(semiCostImbalance.response.status === 400
    && semiCostImbalance.body?.message?.includes('半成品成本校验失败')
    && semiCostImbalance.body?.message?.includes('五项成本合计 15.0000')
    && semiCostImbalance.body?.message?.includes('差额 -1.0000'),
  '半成品成本合计不等于五项分项时未被导入预检拦截，或错误提示不完整')
})

await test('前端关键流程', '半成品成本支持生效与失效日期版本', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const detailSource = readFileSync(new URL('../frontend/src/views/DetailQuery.vue', import.meta.url), 'utf8')
  const migrationSource = readFileSync(new URL('../database/migrations/20260811_version_semi_finished_cost.sql', import.meta.url), 'utf8')
  assert(migrationSource.includes('fact_semi_finished_cost')
    && migrationSource.includes('"生效日期" date NOT NULL DEFAULT DATE \'1900-01-01\'')
    && migrationSource.includes('"失效日期" date'), '半成品成本迁移缺少有效期字段或历史默认值')
  assert(backendSource.includes('半成品成本BOM历史导入模板.csv')
    && backendSource.includes('"fact_semi_finished_cost" => new HashSet<string>(["生效日期", "失效日期"]')
    && backendSource.includes('半成品成本期间重叠')
    && backendSource.includes('半成品成本校验失败')
    && backendSource.includes('五项成本合计')
    && backendSource.includes('GREATEST(0.02,ABS(COALESCE(""合计"",0))*0.001)')
    && detailSource.includes('合计＝材料成本＋人工成本＋委外成本＋制造费用＋管理费用'),
  '半成品成本模板、旧版兼容、期间重叠或合计勾稽校验不完整')
  assert(backendSource.includes('c.""生效日期""<=@businessDate')
    && backendSource.includes('c.""生效日期""<=@agingBusinessDate')
    && backendSource.includes('c.""生效日期""<=o.receipt_date'), '库存、库龄或委外报废未按业务日期匹配半成品成本')
  assert(backendSource.match(/MAX\(c\.""生效日期""\) OVER \(/g)?.length >= 3
    && backendSource.match(/FROM eligible_semi_cost/g)?.length >= 3,
  '库存、库龄或未覆盖导出没有复用一次性半成品成本版本窗口')
  assert(!backendSource.includes('WHERE btrim(x.""元件品号"")=btrim(c.""元件品号"")'),
    '半成品有效成本仍按每一行执行相关全表扫描')
  assert(detailSource.includes("selectedTable.value === 'fact_semi_finished_cost'")
    && detailSource.includes('isSemiFinishedCost.value'), '明细查询未开放半成品成本历史模板')
})

await integrationTest('数据导入', '工时数据源表头允许附带小时单位', async () => {
  const cases = [
    {
      table: 'dim_standard_hours',
      csv: '元件品号,工序, 单位工时（h） ,品名\r\nTEST-HOURS-001,自动化测试,0.25,测试件'
    },
    {
      table: 'fact_semi_finished_cost',
      csv: '产品,阶次,元件品号,品名,材料成本,人工成本,委外成本,制造费用,管理费用,合计,总工时(h)\r\nTEST-PRODUCT,.1,TEST-HOURS-001,测试件,1,2,3,4,5,15,0.25'
    }
  ]
  for (const item of cases) {
    const form = new FormData()
    form.append('table', item.table)
    form.append('mode', item.table === 'fact_semi_finished_cost' ? 'replace' : 'append')
    form.append('confirm', 'false')
    form.append('file', new Blob([item.csv], { type: 'text/csv;charset=gb18030' }), `${item.table}-unit-header.csv`)
    const validation = await request('/detail/import', { method: 'POST', body: form })
    assert(validation.response.ok, `${item.table} 单位表头校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
    assert(validation.body.requiresConfirmation && validation.body.importedRows === 1, `${item.table} 单位表头模拟导入行数不正确`)
  }
})

await integrationTest('数据导入', 'WPS 保存产生的末尾空白列可安全清理', async () => {
  const csv = [
    '元件品号,工序,单位工时,品名,',
    'TEST-HOURS-TRAILING,自动化测试,0.25,测试件,'
  ].join('\r\n')
  const form = new FormData()
  form.append('table', 'dim_standard_hours')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'dim_standard_hours-wps.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `末尾空白列未被兼容 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation && validation.body.importedRows === 1,
    '清理末尾空白列后的模拟导入行数不正确')
  assert(validation.body.csvNormalized === true && validation.body.columns === 4,
    '末尾空白列没有被标记为已规范化，或实际导入列数不正确')

  const unsafeCsv = [
    '元件品号,工序,单位工时,品名,',
    'TEST-HOURS-TRAILING,自动化测试,0.25,测试件,不应丢弃'
  ].join('\r\n')
  const unsafeForm = new FormData()
  unsafeForm.append('table', 'dim_standard_hours')
  unsafeForm.append('mode', 'append')
  unsafeForm.append('confirm', 'false')
  unsafeForm.append('file', new Blob([unsafeCsv], { type: 'text/csv;charset=utf-8' }), 'dim_standard_hours-extra-data.csv')
  const rejected = await request('/detail/import', { method: 'POST', body: unsafeForm })
  assert(rejected.response.status === 400 && rejected.body?.message?.includes('文件表头和目标表字段不一致'),
    '附加列含实际数据时不应被静默删除')
})

await integrationTest('数据导入', '人工工时分摊表支持系统 XLSX 模板和 CSV 安全校验', async () => {
  const tables = await request('/detail/tables')
  const meta = tables.body.find(item => item.name === 'fact_labor_allocation')
  assert(meta?.cnName === '人工工时分摊', '明细查询未展示人工工时分摊表')
  const preview = await request('/detail/preview?table=fact_labor_allocation&page=1&pageSize=20')
  assert(preview.response.ok, `读取分摊表失败 HTTP ${preview.response.status}`)
  const columns = preview.body.columns.map(column => column.name)
  for (const required of ['月份', '来源分组', '来源岗位', '用工性质', '来源归集', '工时去向编码', '去向班组/项目', '分摊工时'])
    assert(columns.includes(required), `人工工时分摊表缺少字段：${required}`)
  assert(preview.body.rows.every(row => row.用工性质), '历史人工工时分摊未自动补充用工性质')
  const activityPreview = await request('/detail/preview?table=dim_labor_activity&page=1&pageSize=30')
  assert(activityPreview.response.ok, `读取工时去向字典失败 HTTP ${activityPreview.response.status}`)
  const packagingNormal = activityPreview.body.rows.find(row => row.工时去向编码 === 'PACKAGING_NORMAL')
  assert(packagingNormal?.工时去向 === '包装组本组正常生产', '工时去向字典缺少包装组本组正常生产')
  assert(packagingNormal?.成本归属 === '成品包装人工', '包装组本组正常生产未归入成品包装人工')
  assert(packagingNormal?.计入机加作业效率分母 === false && packagingNormal?.直接产出 === true, '包装正常生产效率或产出属性错误')

  const templateDownload = await request('/detail/import-template?table=fact_labor_allocation')
  assert(templateDownload.response.ok, `分摊模板下载失败 HTTP ${templateDownload.response.status}`)
  assert(templateDownload.response.headers.get('content-type')?.includes('spreadsheetml'), '分摊模板下载类型错误')

  const workbook = readFileSync(new URL('../templates/人工工时分摊导入模板.xlsx', import.meta.url))
  const xlsxForm = new FormData()
  xlsxForm.append('table', 'fact_labor_allocation')
  xlsxForm.append('mode', 'append')
  xlsxForm.append('confirm', 'false')
  xlsxForm.append('file', new Blob([workbook], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' }), '人工工时分摊导入模板.xlsx')
  const xlsxValidation = await request('/detail/import', { method: 'POST', body: xlsxForm })
  assert(xlsxValidation.response.ok, `XLSX 模板校验失败 HTTP ${xlsxValidation.response.status}: ${xlsxValidation.body?.message || ''}`)
  assert(xlsxValidation.body.requiresConfirmation && xlsxValidation.body.importedRows >= 0, 'XLSX 模板应通过校验并返回预检行数')

  const worksheetCsv = [
    ['月度人工工时分摊维护'],
    ['只填写黄色可见列，其余字段由模板自动处理'],
    [],
    ['月份*', '来源分组*', '来源岗位*', '用工性质*', '来源归集*', '工时去向编码*', '工时去向*', '去向班组/项目*', 'SKU/工单/样品项目', '分摊工时*', '备注', '来源单据', '录入人', '更新时间', '小时人工成本（自动）', '分摊人工金额（自动）', '校验提示（自动）', '成本归属（自动）', '计入机加作业效率分母（自动）'],
    ['Jun-26', '包装组', '', '正式员工', '', 'MACHINING_NORMAL', '本组正常生产', '包装组', '', 1.25, '旧版包装正常生产编码兼容测试', '', '', '', 0, 0, '正常', '成品包装人工', '否']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const worksheetCsvForm = new FormData()
  worksheetCsvForm.append('table', 'fact_labor_allocation')
  worksheetCsvForm.append('mode', 'append')
  worksheetCsvForm.append('confirm', 'false')
  worksheetCsvForm.append('file', new Blob(['\ufeff' + worksheetCsv], { type: 'text/csv;charset=utf-8' }), 'fact_labor_allocation.csv')
  const worksheetCsvValidation = await request('/detail/import', { method: 'POST', body: worksheetCsvForm })
  assert(worksheetCsvValidation.response.ok, `整表另存 CSV 校验失败 HTTP ${worksheetCsvValidation.response.status}: ${worksheetCsvValidation.body?.message || ''}`)
  assert(worksheetCsvValidation.body.requiresConfirmation && worksheetCsvValidation.body.importedRows === 1, '整表另存 CSV 应忽略标题及自动列并识别英文月份')

  const requiredColumns = ['月份', '来源分组', '来源岗位', '来源归集', '工时去向编码', '去向班组/项目', '分摊工时']
  const csv = [requiredColumns, ['2099-01', '机加组', '全部岗位', '生产-直接人工', 'SAMPLE_TRIAL', '自动化测试样品', 1.5]]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const csvForm = new FormData()
  csvForm.append('table', 'fact_labor_allocation')
  csvForm.append('mode', 'append')
  csvForm.append('confirm', 'false')
  csvForm.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'fact_labor_allocation.csv')
  const csvValidation = await request('/detail/import', { method: 'POST', body: csvForm })
  assert(csvValidation.response.ok, `分摊 CSV 校验失败 HTTP ${csvValidation.response.status}: ${csvValidation.body?.message || ''}`)
  assert(csvValidation.body.requiresConfirmation && csvValidation.body.importedRows === 1, '分摊 CSV 模拟导入行数不正确')
  assert(csvValidation.body.columns === 13 && !csvValidation.body.omittedColumns?.length, '旧版分摊 CSV 未补齐正式员工等兼容字段')

  const typedColumns = ['月份', '来源分组', '来源岗位', '用工性质', '来源归集', '工时去向编码', '去向班组/项目', '分摊工时']
  const typedCsv = [typedColumns, ['2099-01', '机加组', '全部岗位', '劳务派遣', '生产-直接人工', 'SAMPLE_TRIAL', '派遣测试样品', 2.5]]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const typedForm = new FormData()
  typedForm.append('table', 'fact_labor_allocation')
  typedForm.append('mode', 'append')
  typedForm.append('confirm', 'false')
  typedForm.append('file', new Blob([typedCsv], { type: 'text/csv;charset=utf-8' }), 'fact_labor_allocation-employment-type.csv')
  const typedValidation = await request('/detail/import', { method: 'POST', body: typedForm })
  assert(typedValidation.response.ok, `用工性质分摊 CSV 校验失败 HTTP ${typedValidation.response.status}: ${typedValidation.body?.message || ''}`)
  assert(typedValidation.body.requiresConfirmation && typedValidation.body.importedRows === 1, '用工性质分摊 CSV 模拟导入行数不正确')
  const after = await request('/detail/preview?table=fact_labor_allocation&page=1&pageSize=20')
  assert(after.body.total === preview.body.total, '模拟导入不应修改人工工时分摊表')
})

await integrationTest('数据导入', '薪资模板支持用工性质并兼容旧模板', async () => {
  const before = await request('/detail/preview?table=fact_payroll&page=1&pageSize=20')
  assert(before.response.ok && before.body.rows.length > 0, '薪资明细测试数据为空')
  const dbColumns = before.body.columns.map(column => column.name)
  assert(dbColumns.includes('用工性质'), '薪资明细缺少用工性质字段')
  assert(before.body.rows.every(row => row.用工性质), '历史薪资数据未自动补充用工性质')

  const templateDownload = await request('/detail/import-template?table=fact_payroll')
  assert(templateDownload.response.ok, `薪资模板下载失败 HTTP ${templateDownload.response.status}`)
  assert(templateDownload.response.headers.get('content-type')?.includes('text/csv'), '薪资模板下载类型错误')

  const screenshotOrder = ['日期', '月份', '岗位', '用工性质', ...dbColumns.filter(column => !['日期', '月份', '岗位', '用工性质'].includes(column))]
  const newTemplateRow = screenshotOrder.map(column => column === '用工性质' ? '劳务派遣' : before.body.rows[0][column])
  const newCsv = [screenshotOrder, newTemplateRow].map(row => row.map(csvCell).join(',')).join('\r\n')
  const newForm = new FormData()
  newForm.append('table', 'fact_payroll')
  newForm.append('mode', 'append')
  newForm.append('confirm', 'false')
  newForm.append('file', new Blob([newCsv], { type: 'text/csv;charset=utf-8' }), 'fact_payroll-with-employment-type.csv')
  const newValidation = await request('/detail/import', { method: 'POST', body: newForm })
  assert(newValidation.response.ok, `新版薪资模板校验失败 HTTP ${newValidation.response.status}: ${newValidation.body?.message || ''}`)
  assert(newValidation.body.requiresConfirmation && newValidation.body.importedRows === 1, '新版薪资模板模拟导入行数不正确')

  const oldColumns = dbColumns.filter(column => column !== '用工性质')
  const oldCsv = [oldColumns, oldColumns.map(column => before.body.rows[0][column])]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const oldForm = new FormData()
  oldForm.append('table', 'fact_payroll')
  oldForm.append('mode', 'append')
  oldForm.append('confirm', 'false')
  oldForm.append('file', new Blob([oldCsv], { type: 'text/csv;charset=utf-8' }), 'fact_payroll-legacy.csv')
  const oldValidation = await request('/detail/import', { method: 'POST', body: oldForm })
  assert(oldValidation.response.ok, `旧版薪资模板兼容失败 HTTP ${oldValidation.response.status}: ${oldValidation.body?.message || ''}`)
  assert(oldValidation.body.omittedColumns?.includes('用工性质'), '旧模板未正确报告省略的用工性质字段')

  const after = await request('/detail/preview?table=fact_payroll&page=1&pageSize=20')
  assert(after.body.total === before.body.total, '薪资模拟导入不应修改原表')
})

await integrationTest('数据导入', '覆盖导入校验会完整回滚且不修改原表', async () => {
  const tableListBefore = await request('/detail/tables')
  const tableMetaBefore = tableListBefore.body.find(item => item.name === 'dim_company')
  assert(tableMetaBefore && Object.hasOwn(tableMetaBefore, 'latestImportAt'), '数据表列表缺少最新导入时间字段')
  const before = await request('/detail/preview?table=dim_company&page=1&pageSize=100')
  assert(before.response.ok, `读取测试表失败 HTTP ${before.response.status}`)
  const columns = before.body.columns.map(column => column.name)
  const csv = [columns, ...before.body.rows.map(row => columns.map(column => row[column]))]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const form = new FormData()
  form.append('table', 'dim_company')
  form.append('mode', 'replace')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'dim_company.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `导入校验失败 HTTP ${validation.response.status}`)
  assert(validation.body.validated && validation.body.requiresConfirmation, '校验阶段未要求二次确认')
  assert(validation.body.existingRows === before.body.total, '校验返回的原表行数不正确')
  assert(validation.body.importedRows === before.body.total, '校验返回的导入行数不正确')
  const after = await request('/detail/preview?table=dim_company&page=1&pageSize=100')
  assert(after.body.total === before.body.total, '校验回滚后原表行数发生变化')
  assert(JSON.stringify(after.body.rows) === JSON.stringify(before.body.rows), '校验回滚后原表内容发生变化')
  const tableListAfter = await request('/detail/tables')
  const tableMetaAfter = tableListAfter.body.find(item => item.name === 'dim_company')
  assert(tableMetaAfter.latestImportAt === tableMetaBefore.latestImportAt, '仅校验操作不应更新最新导入时间')
})

await integrationTest('数据导入', '资金流水允许省略可选的来源文件列', async () => {
  const before = await request('/detail/preview?table=fact_cash_flow&page=1&pageSize=20')
  assert(before.response.ok && before.body.rows.length > 0, '资金流水测试数据为空')
  const columns = before.body.columns.map(column => column.name)
  const importColumns = columns.filter(column => column !== '来源文件')
  assert(importColumns.length === columns.length - 1, '资金流水表缺少来源文件字段')
  const csv = [importColumns, ...before.body.rows.map(row => importColumns.map(column => row[column]))]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const form = new FormData()
  form.append('table', 'fact_cash_flow')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'fact_cash_flow-without-source.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `省略来源文件后校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation, '资金流水校验阶段未要求二次确认')
  assert(validation.body.omittedColumns?.length === 1 && validation.body.omittedColumns[0] === '来源文件', '未正确报告省略的可选字段')

  const missingRequired = importColumns.filter(column => column !== '付款账户')
  const invalidCsv = [missingRequired, before.body.rows.map(row => missingRequired.map(column => row[column]))[0]]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const invalidForm = new FormData()
  invalidForm.append('table', 'fact_cash_flow')
  invalidForm.append('mode', 'append')
  invalidForm.append('confirm', 'false')
  invalidForm.append('file', new Blob([invalidCsv], { type: 'text/csv;charset=utf-8' }), 'fact_cash_flow-missing-required.csv')
  const invalid = await request('/detail/import', { method: 'POST', body: invalidForm })
  assert(invalid.response.status === 400, `缺少必需字段应返回 400，实际 ${invalid.response.status}`)

  const after = await request('/detail/preview?table=fact_cash_flow&page=1&pageSize=20')
  assert(after.body.total === before.body.total, '仅校验操作不应修改资金流水行数')
})

await integrationTest('数据导入', '库龄模板支持首列日期并按表头映射', async () => {
  const before = await request('/detail/preview?table=fact_inventory_aging&page=1&pageSize=20')
  assert(before.response.ok && before.body.rows.length > 0, '库龄测试数据为空')
  const columns = before.body.columns.map(column => column.name)
  assert(columns.includes('日期'), '库龄表尚未新增日期字段')
  assert(columns[0] === '日期', '库龄模板的日期字段应显示在第一列')
  const importColumns = ['日期', ...columns.filter(column => column !== '日期')]
  const csv = [importColumns, ...before.body.rows.map(row => importColumns.map(column => column === '日期' ? '2026-05-31' : row[column]))]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const form = new FormData()
  form.append('table', 'fact_inventory_aging')
  form.append('mode', 'append')
  form.append('confirm', 'false')
  form.append('file', new Blob([csv], { type: 'text/csv;charset=utf-8' }), 'fact_inventory_aging-with-date.csv')
  const validation = await request('/detail/import', { method: 'POST', body: form })
  assert(validation.response.ok, `库龄日期模板校验失败 HTTP ${validation.response.status}: ${validation.body?.message || ''}`)
  assert(validation.body.requiresConfirmation, '库龄模板校验阶段未要求二次确认')
  assert(validation.body.columns === importColumns.length, '库龄模板导入字段数量不正确')
  assert(validation.body.omittedColumns?.length === 0, '包含日期的新模板不应省略字段')

  const missingRequired = importColumns.filter(column => column !== '品号')
  const invalidCsv = [missingRequired, missingRequired.map(column => column === '日期' ? '2026-05-31' : before.body.rows[0][column])]
    .map(row => row.map(csvCell).join(','))
    .join('\r\n')
  const invalidForm = new FormData()
  invalidForm.append('table', 'fact_inventory_aging')
  invalidForm.append('mode', 'append')
  invalidForm.append('confirm', 'false')
  invalidForm.append('file', new Blob([invalidCsv], { type: 'text/csv;charset=utf-8' }), 'fact_inventory_aging-missing-sku.csv')
  const invalid = await request('/detail/import', { method: 'POST', body: invalidForm })
  assert(invalid.response.status === 400, `库龄模板缺少品号应返回 400，实际 ${invalid.response.status}`)

  const after = await request('/detail/preview?table=fact_inventory_aging&page=1&pageSize=20')
  assert(after.body.total === before.body.total, '仅校验操作不应修改库龄表行数')
})

await integrationTest('数据导入', '品号信息与无仓库库龄模板按品号类别衔接', async () => {
  const itemTemplate = await request('/detail/import-template?table=dim_item_master')
  assert(itemTemplate.response.ok, `品号信息模板下载失败 HTTP ${itemTemplate.response.status}`)
  const itemHeader = itemTemplate.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  assert(itemHeader === '品号,品名,工时底数,规格,固定前置天数,主要仓库,品号类别编码,品号属性',
    `品号信息模板字段不正确：${itemHeader}`)

  const testItem = `AUTO-ITEM-${Date.now()}`
  const itemCsv = [
    ['品号', '品名', '工时底数', '规格', '固定前置天数', '主要仓库', '会计', '品号属性'],
    [testItem, '自动化品号旧名称', 0, 'TEST', 0, 'D201', 'S201', 'M'],
    [testItem, '自动化品号', 0, 'TEST', 0, 'D201', 'S201', 'M']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const itemForm = new FormData()
  itemForm.append('table', 'dim_item_master')
  itemForm.append('mode', 'append')
  itemForm.append('confirm', 'false')
  itemForm.append('file', new Blob([itemCsv], { type: 'text/csv;charset=utf-8' }), '品号信息.csv')
  const itemValidation = await request('/detail/import', { method: 'POST', body: itemForm })
  assert(itemValidation.response.ok,
    `品号信息原始“会计”字段兼容失败 HTTP ${itemValidation.response.status}: ${itemValidation.body?.message || ''}`)
  assert(itemValidation.body.requiresConfirmation && itemValidation.body.importedRows === 1,
    '品号信息同类别重复品号没有合并为文件中最后一条')

  const blankNameItem = `AUTO-ITEM-BLANK-${Date.now()}`
  const blankNameCsv = [
    ['品号', '品名', '工时底数', '规格', '固定前置天数', '主要仓库', '品号类别编码', '品号属性'],
    [blankNameItem, '', 0, 'TEST', 0, 'D201', '20', 'M']
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const blankNameForm = new FormData()
  blankNameForm.append('table', 'dim_item_master')
  blankNameForm.append('mode', 'append')
  blankNameForm.append('confirm', 'false')
  blankNameForm.append('file', new Blob([blankNameCsv], { type: 'text/csv;charset=utf-8' }), '品号信息-空品名.csv')
  const blankNameValidation = await request('/detail/import', { method: 'POST', body: blankNameForm })
  assert(blankNameValidation.response.ok,
    `品号信息空品名兼容失败 HTTP ${blankNameValidation.response.status}: ${blankNameValidation.body?.message || ''}`)
  assert(blankNameValidation.body.requiresConfirmation && blankNameValidation.body.importedRows === 1,
    '品号信息空品名没有按品号回填并进入校验')

  const agingTemplate = await request('/detail/import-template?table=fact_inventory_aging')
  assert(agingTemplate.response.ok, `无仓库库龄模板下载失败 HTTP ${agingTemplate.response.status}`)
  const agingHeader = agingTemplate.text.replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0]
  assert(agingHeader.startsWith('日期,品号,品名,规格,单位,小单位,包装单位'),
    '无仓库库龄模板没有以日期和物料字段开头')
  assert(!agingHeader.includes('仓库'), '无仓库库龄模板不应包含仓库字段')

  const itemMasterState = await request('/detail/preview?table=dim_item_master&page=1&pageSize=1')
  assert(itemMasterState.response.ok, '无法读取品号信息当前行数')
  const before = await request('/detail/preview?table=fact_inventory_aging&page=1&pageSize=20')
  const columns = before.body.columns.map(column => column.name)
  const importColumns = columns.filter(column => !['仓库', '仓库名称'].includes(column))
  const source = before.body.rows[0]
  const agingCsv = [
    importColumns,
    importColumns.map(column => column === '日期' ? '2099-08-31' : source[column])
  ].map(row => row.map(csvCell).join(',')).join('\r\n')
  const agingForm = new FormData()
  agingForm.append('table', 'fact_inventory_aging')
  agingForm.append('mode', 'append')
  agingForm.append('confirm', 'false')
  agingForm.append('file', new Blob([agingCsv], { type: 'text/csv;charset=utf-8' }), '存货库龄无仓库.csv')
  const agingValidation = await request('/detail/import', { method: 'POST', body: agingForm })
  if (itemMasterState.body.total === 0) {
    assert(agingValidation.response.status === 409 && agingValidation.body.code === 'ITEM_MASTER_REQUIRED',
      `品号信息为空时无仓库库龄应被拦截，实际 HTTP ${agingValidation.response.status}: ${agingValidation.body?.message || ''}`)
  } else {
    assert(agingValidation.response.ok,
      `已有品号信息时无仓库库龄模板校验失败 HTTP ${agingValidation.response.status}: ${agingValidation.body?.message || ''}`)
    assert(agingValidation.body.omittedColumns?.includes('仓库')
      && agingValidation.body.omittedColumns?.includes('仓库名称'),
    '无仓库库龄模板没有正确报告省略的仓库字段')
  }

  const after = await request('/detail/preview?table=fact_inventory_aging&page=1&pageSize=20')
  assert(after.body.total === before.body.total, '无仓库库龄模拟导入不应修改正式表')
})

await test('库存分类口径', '库龄优先按品号信息分类并兼容旧仓库数据', async () => {
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const detailSource = readFileSync(new URL('../frontend/src/views/DetailQuery.vue', import.meta.url), 'utf8')
  assert(backendSource.includes('LEFT JOIN dim_item_master i ON i.""品号""=btrim(a.""品号"")')
    && backendSource.includes('COALESCE(i.""存货分类""'),
  '库龄查询没有优先使用品号信息的存货分类')
  assert(backendSource.includes('"会计" or "品号类别" or "品号类别编号" => "品号类别编码"')
    && backendSource.includes('"S101" => ("三井原材料", "原材料")')
    && backendSource.includes('"S201" => ("三井半成品", "半成品")')
    && backendSource.includes('"S301" => ("三井成品", "成品")'),
  'ERP 品号类别编码映射或“会计”来源列兼容不完整')
  assert(detailSource.includes("selectedTable.value === 'dim_item_master'")
    && detailSource.includes("selectedTable.value === 'fact_inventory_aging'"),
  '明细查询未开放品号信息或无仓库库龄模板')
  assert(backendSource.includes('code = "ITEM_MASTER_REQUIRED"')
    && backendSource.includes('LOCK TABLE dim_item_master IN ACCESS SHARE MODE')
    && backendSource.includes('无仓库库龄必须先导入品号信息')
    && backendSource.includes('GetWarehouseFreeAgingItemMasterGapAsync')
    && backendSource.includes('未在品号信息中找到'),
  '后端没有在预检和最终写入阶段硬性校验无仓库库龄的品号信息前置条件')
})

await test('登录安全', '登录接口具备 IP 限频和账号临时锁定', async () => {
  const securitySource = readFileSync(new URL('../backend/SecurityGuard.cs', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  assert(securitySource.includes('GetSlidingWindowLimiter("login-ip:" + loginNetwork')
    && securitySource.includes('LOGIN_RATE_LIMITED'),
  '登录接口没有配置基于真实客户端 IP 的滑动窗口限频')
  assert(backendSource.includes('ACCOUNT_TEMPORARILY_LOCKED')
    && backendSource.includes('INSERT INTO app_login_security')
    && backendSource.includes('DELETE FROM app_login_security WHERE user_id=@userId'),
  '登录接口没有持久化失败计数、临时锁定或成功后清零')
  assert(backendSource.includes('app.UseForwardedHeaders()')
    && backendSource.includes('options.KnownProxies.Add(IPAddress.Loopback)'),
  '反向代理后的真实客户端 IP 没有受信任代理边界保护')
})

await test('AI研报', '生成页可截图并按用户明确指令连续修改当前页', async () => {
  const slideDeckSource = readFileSync(new URL('../frontend/src/views/SlideDeck.vue', import.meta.url), 'utf8')
  const aiSource = readFileSync(new URL('../frontend/src/views/Ai.vue', import.meta.url), 'utf8')
  const apiSource = readFileSync(new URL('../frontend/src/api.js', import.meta.url), 'utf8')
  const backendSource = readFileSync(new URL('../backend/Program.cs', import.meta.url), 'utf8')
  const completenessSource = readFileSync(new URL('../backend/DesignDeckCompleteness.cs', import.meta.url), 'utf8')

  assert(slideDeckSource.includes('截图问 AI 改本页')
    && slideDeckSource.includes('captureSlideImages([node])')
    && slideDeckSource.includes('@paste="onRepairPaste"')
    && slideDeckSource.includes('image/png,image/jpeg,image/webp')
    && slideDeckSource.includes("const repairInstruction = ref('')")
    && slideDeckSource.includes('请先告诉 AI 这一页具体应该怎么调整')
    && slideDeckSource.includes('instructionHistory')
    && slideDeckSource.includes('AI 不会自行决定修改内容')
    && slideDeckSource.includes("emit('repair-slide'"),
  '研报生成页缺少截图、明确指令、连续修改记录或修复事件')
  assert(aiSource.includes('refine: true')
    && aiSource.includes('screenshotDataUrl')
    && aiSource.includes('repairHistory:')
    && aiSource.includes('explicitInstruction')
    && aiSource.includes('pages[index] = repairedPages[0]')
    && aiSource.includes("deckHtml.value = pages.join('\\n')"),
  '截图修复没有只替换选中页，或未将图片传给设计模型')
  assert(apiSource.includes("await resp.json())?.message")
    && backendSource.includes('TryParseDesignScreenshot')
    && backendSource.includes('image/(?:png|jpeg|webp)')
    && backendSource.includes('bytes.Length > 8 * 1024 * 1024')
    && backendSource.includes('用户本轮明确修改要求')
    && backendSource.includes('RepairHistory')
    && backendSource.includes('AI 不会自行决定修改内容')
    && backendSource.includes('["type"] = "image_url"')
    && backendSource.includes('new Microsoft.Extensions.AI.DataContent(imageDataUrl'),
  '图片类型/大小校验、OpenAI 或 Anthropic 多模态输入链路不完整')
  assert(backendSource.includes('expectedSectionCount: 1')
    && backendSource.includes('sourceHtml: d.CurrentHtml')
    && completenessSource.includes('丢失原页数字')
    && completenessSource.includes('新增或改写数字')
    && completenessSource.includes('丢失来源编号'),
  '单页修复缺少页数、数字或 data-source-ids 完整性防护')
})

await integrationTest('后端接口', '管理员可读取运行监控', async () => {
  const { response, body } = await request('/monitoring')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.database?.connections >= 1, '数据库连接统计异常')
  assert(body.requests?.summary, '缺少请求监控摘要')
})

await integrationTest('AI分析', '异常 Top10 均有来源、口径和明细入口', async () => {
  const { response, body } = await request('/ai/insights?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.items) && body.items.length > 0 && body.items.length <= 10, `异常清单应返回不超过 10 条有效结论，实际 ${body.items?.length || 0}`)
  const modules = new Set(['overview', 'cashflow', 'inv', 'sku-profitability', 'prod', 'outsourcing-payment'])
  assert(body.items.every((item, index) => item.rank === index + 1), '异常排名不连续')
  assert(body.items.every(item => item.dataSources?.length && item.calculation), '存在缺少数据来源或计算口径的结论')
  assert(body.items.every(item => modules.has(item.targetModule) && item.targetLabel), '存在无效的明细跳转入口')
})

await liveModelTest('AI分析', '流式分析可以返回模型元信息', async () => {
  const controller = new AbortController()
  const timeout = setTimeout(() => controller.abort(), 10000)
  let reader
  let conversationId = 0
  try {
    const response = await fetch(`${apiBase}/ai/stream`, {
      method: 'POST',
      headers: {
        Cookie: adminSession.cookie,
        'X-CSRF-Token': adminSession.csrf,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify({ question: `[${testRunId}] 请分析为什么机加生产部2026年6月的边际贡献率比2026年5月低`, period: '2026-06', company: 'all', convId: 0 }),
      signal: controller.signal
    })
    assert(response.ok, `流式分析 HTTP ${response.status}`)
    reader = response.body.getReader()
    const decoder = new TextDecoder()
    let buffer = ''
    let meta = null
    while (!meta) {
      const { value, done } = await reader.read()
      if (done) break
      buffer += decoder.decode(value, { stream: true })
      for (const line of buffer.split(/\r?\n/)) {
        if (!line.startsWith('data:')) continue
        const event = JSON.parse(line.slice(5).trim())
        if (event.meta) { meta = event.meta; break }
      }
    }
    assert(meta?.model && meta.model.includes('/'), '流式接口未返回服务商/模型信息')
    assert(meta.company === '机加生产部', `AI 未优先识别问题中的公司范围：${meta.company}`)
    assert(meta.skill?.loaded === true, 'AI 请求未由宿主强制加载 SKILL.md')
    assert(meta.skill?.version === expectedAnalysisSkillVersion, `AI 加载的不是磁盘当前 SKILL 版本：${meta.skill?.version}`)
    conversationId = Number(meta.conversationId || 0)
  } finally {
    clearTimeout(timeout)
    if (reader) await reader.cancel().catch(() => {})
    controller.abort()
    if (conversationId) await request(`/ai/conversations/${conversationId}`, { method: 'DELETE' }).catch(() => {})
  }
})

await liveModelTest('AI分析', '设计模型每次请求由宿主加载项目内设计 SKILL', async () => {
  const controller = new AbortController()
  const timeout = setTimeout(() => controller.abort(), 15000)
  let reader = null
  try {
    const response = await fetch(`${apiBase}/ai/design`, {
      method: 'POST',
      headers: {
        Cookie: adminSession.cookie,
        'X-CSRF-Token': adminSession.csrf,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify({ question: `[${testRunId}] SKILL加载验证`, analysis: '仅用于验证技能元数据。', refine: false }),
      signal: controller.signal
    })
    assert(response.ok, `设计流式接口 HTTP ${response.status}`)
    reader = response.body.getReader()
    const decoder = new TextDecoder()
    let buffer = ''
    let meta = null
    while (!meta) {
      const { value, done } = await reader.read()
      if (done) break
      buffer += decoder.decode(value, { stream: true })
      for (const line of buffer.split(/\r?\n/)) {
        if (!line.startsWith('data:')) continue
        const event = JSON.parse(line.slice(5).trim())
        if (event.meta) { meta = event.meta; break }
      }
    }
    assert(meta?.skill?.loaded === true, '设计请求未由宿主强制加载设计 SKILL.md')
    assert(meta.skill.version === expectedDesignSkillVersion, `设计模型加载的不是磁盘当前 SKILL 版本：${meta.skill.version}`)
  } finally {
    clearTimeout(timeout)
    if (reader) await reader.cancel().catch(() => {})
    controller.abort()
  }
})

await integrationTest('后端接口', '管理员可读取数据库备份状态', async () => {
  const { response, body } = await request('/database-backups')
  assert(response.ok, `HTTP ${response.status}`)
  assert(typeof body.enabled === 'boolean', '缺少自动备份开关状态')
  assert(Array.isArray(body.backups), '备份记录格式异常')
  assert(body.retentionDays >= 1 && body.maxFiles >= 1, '备份保留策略异常')
})

await test('权限与安全', '恢复演练与备份时快照清单比较而非实时数据库', async () => {
  const backupSource = readFileSync(new URL('../backend/DatabaseBackup.cs', import.meta.url), 'utf8')
  const backupRoleMigration = readFileSync(
    new URL('../database/migrations/20260723_create_backup_restore_role.sql', import.meta.url),
    'utf8')
  assert(backupSource.includes('SELECT pg_export_snapshot()')
    && backupSource.includes('"--snapshot", snapshotId'),
  '数据库备份没有和行数清单共享同一个 PostgreSQL 快照')
  assert(backupSource.includes('metadata.SnapshotManifest')
    && backupSource.includes('manifest.TableRowCounts'),
  '恢复演练没有使用备份生成时保存的行数清单')
  assert(!backupSource.includes('ReadTableCountsAsync(_sourceDatabase'),
    '恢复演练仍在和持续变化的实时数据库比较')
  assert(backupRoleMigration.includes('CREATE ROLE finance_backup_operator')
    && backupRoleMigration.includes('NOLOGIN NOSUPERUSER CREATEDB'),
  '云端恢复演练缺少最小权限的数据库管理角色')
  assert(backupRoleMigration.includes('CREATE DATABASE finance_restore_template TEMPLATE template0')
    && backupRoleMigration.includes('ALTER SCHEMA public OWNER TO pg_database_owner'),
  '恢复演练缺少兼容旧 PostgreSQL 集群的安全空白模板库')
})

await integrationTest('权限与安全', '只读账号不能访问系统监控', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: summaryUsername, password: summaryPassword })
  })
  assert(login.response.ok, '只读测试账号登录失败')
  const session = readSession(login.response)
  const { response } = await request('/monitoring', { session })
  assert(response.status === 403, `预期 403，实际 ${response.status}`)
  const backup = await request('/database-backups', { session })
  assert(backup.response.status === 403, `备份接口预期 403，实际 ${backup.response.status}`)
})

await integrationTest('权限与安全', '退出登录后原会话令牌立即失效', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: summaryUsername, password: summaryPassword })
  })
  assert(login.response.ok, '会话注销测试登录失败')
  const session = readSession(login.response)
  const logout = await request('/auth/logout', { method: 'POST', session })
  assert(logout.response.ok, `注销失败 HTTP ${logout.response.status}`)
  const after = await request('/overview/periods', { session })
  assert(after.response.status === 401, `注销后预期 401，实际 ${after.response.status}`)
})

await integrationTest('Security', 'Cookie session rejects unsafe request without CSRF token', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: summaryUsername, password: summaryPassword })
  })
  assert(login.response.ok, 'CSRF test login failed')
  const session = readSession(login.response)
  const rejected = await request('/auth/logout', { method: 'POST', session, omitCsrf: true })
  assert(rejected.response.status === 403, `Expected 403 without CSRF, got ${rejected.response.status}`)
  assert(rejected.body?.code === 'CSRF_INVALID', 'Missing stable CSRF error code')
  const logout = await request('/auth/logout', { method: 'POST', session })
  assert(logout.response.ok, 'CSRF test cleanup logout failed')
})

await integrationTest('Security', 'Backend enforces module permissions for every request', async () => {
  const chenLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: summaryUsername, password: summaryPassword })
  })
  const chenSession = readSession(chenLogin.response)
  const chenAi = await request('/ai/insights?period=2026-04&company=all', { session: chenSession })
  assert(chenAi.response.status === 403, `Overview-only account reached AI: ${chenAi.response.status}`)
  const chenInventory = await request('/inventory2?period=2026-04&wh=all', { session: chenSession })
  assert(chenInventory.response.status === 403, `Overview-only account reached inventory2: ${chenInventory.response.status}`)
  const chenDetail = await request('/detail/tables', { session: chenSession })
  assert(chenDetail.response.status === 403 && chenDetail.body?.code === 'MODULE_FORBIDDEN',
    `Overview-only account reached data import/export: ${chenDetail.response.status}`)
  const chenSalesCost = await request('/sales-cost/recalculation-preview?period=2026-04&company=all', { session: chenSession })
  assert(chenSalesCost.response.status === 403 && chenSalesCost.body?.code === 'MODULE_FORBIDDEN',
    `Overview-only account reached sales cost recalculation: ${chenSalesCost.response.status}`)
  const chenOutsourcing = await request('/outsourcing-payment?period=2026-04', { session: chenSession })
  assert(chenOutsourcing.response.status === 403 && chenOutsourcing.body?.code === 'MODULE_FORBIDDEN',
    `Account without outsourcing permission reached outsourcing payment: ${chenOutsourcing.response.status}`)
  await request('/auth/logout', { method: 'POST', session: chenSession })

  const zhaoLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: siteUsername, password: sitePassword })
  })
  assert(zhaoLogin.response.ok, 'AI-module account login failed')
  const zhaoSession = readSession(zhaoLogin.response)
  const zhaoOverview = await request('/overview/periods', { session: zhaoSession })
  assert(zhaoOverview.response.status === 403, `AI-module account reached overview: ${zhaoOverview.response.status}`)
  const zhaoAi = await request('/ai/insights?period=2026-04&company=all', { session: zhaoSession })
  assert(zhaoAi.response.ok, `Site-scoped AI request was denied: ${zhaoAi.response.status}`)
  assert(zhaoAi.body?.company === '丹阳厂区', `Site-scoped AI response returned the wrong scope: ${zhaoAi.body?.company}`)
  assert(zhaoAi.body?.scanStatus === 'partial'
    && JSON.stringify(zhaoAi.body?.coveredCategories) === JSON.stringify(['委外']),
  'Site-scoped AI response did not disclose its partial outsourcing-only coverage')
  assert(Array.isArray(zhaoAi.body?.items)
    && zhaoAi.body.items.every(item => item.category === '委外'
      && item.dataSources?.every(source => source.startsWith('fact_outsourcing_receipt.')
        || source.startsWith('fact_semi_finished_cost.'))),
  'Site-scoped AI insights included a category outside the warehouse-filterable outsourcing source')
  const zhaoOutsourcing = await request('/outsourcing-payment?period=2026-04', { session: zhaoSession })
  assert(zhaoOutsourcing.response.ok, `Site-scoped outsourcing permission was denied: ${zhaoOutsourcing.response.status}`)
  const zhaoProduction = await request('/production?period=2026-04', { session: zhaoSession })
  assert(zhaoProduction.response.status === 403 && zhaoProduction.body?.code === 'DATA_SCOPE_UNSUPPORTED',
    `Site-scoped account reached unscopable production costs: ${zhaoProduction.response.status}`)
  await request('/auth/logout', { method: 'POST', session: zhaoSession })
})

await integrationTest('Security', 'Server enforces summary, company, and site data scopes', async () => {
  const chenLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: summaryUsername, password: summaryPassword })
  })
  assert(chenLogin.response.ok, 'Summary-only account login failed')
  const chenSession = readSession(chenLogin.response)
  const chenSummary = await request('/overview?period=2026-04&company=all', { session: chenSession })
  assert(chenSummary.response.ok, `Summary-only account lost aggregate access: ${chenSummary.response.status}`)
  const chenDetail = await request('/detail/preview?table=fact_sales', { session: chenSession })
  assert(chenDetail.response.status === 403 && chenDetail.body?.code === 'MODULE_FORBIDDEN',
    `Summary-only account reached detail data: ${chenDetail.response.status}`)
  const chenSalesAnalysis = await request('/sales-analysis?period=2026-04&company=all', { session: chenSession })
  assert(chenSalesAnalysis.response.status === 403 && chenSalesAnalysis.body?.code === 'DATA_SCOPE_DETAIL_FORBIDDEN',
    `Summary-only account reached sales variance details: ${chenSalesAnalysis.response.status}`)
  const chenSalesCost = await request('/sales-cost/recalculation-preview?period=2026-04&company=all', { session: chenSession })
  assert(chenSalesCost.response.status === 403 && chenSalesCost.body?.code === 'MODULE_FORBIDDEN',
    `Summary-only account reached sales cost detail: ${chenSalesCost.response.status}`)
  await request('/auth/logout', { method: 'POST', session: chenSession })

  const liLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: companyUsername, password: companyPassword })
  })
  assert(liLogin.response.ok, 'Company-scoped account login failed')
  const liSession = readSession(liLogin.response)
  const scopedCompanies = await request('/overview/companies', { session: liSession })
  assert(scopedCompanies.response.ok && JSON.stringify(scopedCompanies.body) === JSON.stringify(['机加生产部']),
    'Company selector exposed values outside the assigned scope')
  const adminScoped = await request('/overview?period=2026-04&company=机加生产部')
  const liAll = await request('/overview?period=2026-04&company=all', { session: liSession })
  assert(liAll.response.ok && near(liAll.body?.revenue, adminScoped.body?.revenue),
    'company=all was not safely narrowed to the assigned company')
  const liOther = await request('/overview?period=2026-04&company=工装组', { session: liSession })
  assert(liOther.response.status === 403 && liOther.body?.code === 'DATA_SCOPE_FORBIDDEN',
    `Company-scoped account reached another company: ${liOther.response.status}`)
  const adminSales = await request('/sales-analysis?period=2026-04&company=机加生产部')
  const liSales = await request('/sales-analysis?period=2026-04&company=all', { session: liSession })
  assert(liSales.response.ok && near(liSales.body?.summary?.revenue, adminSales.body?.summary?.revenue),
    '销售分析 company=all 未安全收窄到账号公司')
  const liOtherSales = await request(`/sales-analysis?period=2026-04&company=${encodeURIComponent('工装组')}`, { session: liSession })
  assert(liOtherSales.response.status === 403 && liOtherSales.body?.code === 'DATA_SCOPE_FORBIDDEN',
    `Company-scoped account reached another company's sales analysis: ${liOtherSales.response.status}`)
  const liSkuExport = await request('/sku-profitability/unmatched-product-export?period=2026-04&company=all', { session: liSession })
  assert(liSkuExport.response.ok, `Company-scoped account could not export assigned SKU match details: ${liSkuExport.response.status}`)
  const liOtherSkuExport = await request(`/sku-profitability/unmatched-product-export?period=2026-04&company=${encodeURIComponent('工装组')}`, { session: liSession })
  assert(liOtherSkuExport.response.status === 403 && liOtherSkuExport.body?.code === 'DATA_SCOPE_FORBIDDEN',
    `Company-scoped account exported another company's SKU match details: ${liOtherSkuExport.response.status}`)
  const liCompanyCost = await request('/sales-cost/recalculation-preview?period=2026-04&company=all', { session: liSession })
  assert(liCompanyCost.response.status === 403 && liCompanyCost.body?.code === 'MODULE_FORBIDDEN',
    'Company-scoped overview account reached the independent data import/export module')
  const liOtherCost = await request(`/sales-cost/recalculation-preview?period=2026-04&company=${encodeURIComponent('工装组')}`, { session: liSession })
  assert(liOtherCost.response.status === 403 && liOtherCost.body?.code === 'MODULE_FORBIDDEN',
    `Company-scoped account reached another company's sales costs: ${liOtherCost.response.status}`)
  const liProduction = await request('/production?period=2026-04', { session: liSession })
  assert(liProduction.response.status === 403 && liProduction.body?.code === 'DATA_SCOPE_UNSUPPORTED',
    'Company-scoped account reached an unscopable production data source')
  const liAi = await request(`/ai/insights?period=2026-04&company=${encodeURIComponent('工装组')}`, { session: liSession })
  assert(liAi.response.ok, `Company-scoped AI request was denied: ${liAi.response.status}`)
  assert(liAi.body?.company === '机加生产部', `Company-scoped AI response was not pinned to the account scope: ${liAi.body?.company}`)
  assert(liAi.body?.scanStatus === 'partial'
    && JSON.stringify(liAi.body?.coveredCategories) === JSON.stringify(['经营', '现金流', 'SKU盈利']),
  'Company-scoped AI response did not disclose its reliable company-level coverage')
  assert(Array.isArray(liAi.body?.items)
    && liAi.body.items.every(item => ['经营利润', '毛利', '营业利润前费用', '成本结构', '现金流', 'SKU盈利'].includes(item.category))
    && liAi.body.items.every(item => item.targetParams?.company === '机加生产部'),
  'Company-scoped AI insights included a global-only category or wrong company target')
  await request('/auth/logout', { method: 'POST', session: liSession })

  const zhaoLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: siteUsername, password: sitePassword })
  })
  assert(zhaoLogin.response.ok, 'Site-scoped account login failed')
  const zhaoSession = readSession(zhaoLogin.response)
  const allOutsourcing = await request('/outsourcing-payment?period=2026-04')
  const siteOutsourcing = await request('/outsourcing-payment?period=2026-04', { session: zhaoSession })
  assert(siteOutsourcing.response.ok, `Site-filterable endpoint was denied: ${siteOutsourcing.response.status}`)
  const allRows = (allOutsourcing.body?.rows || []).reduce((sum, row) => sum + Number(row.rowCount || 0), 0)
  const siteRows = (siteOutsourcing.body?.rows || []).reduce((sum, row) => sum + Number(row.rowCount || 0), 0)
  assert(siteRows > 0 && siteRows < allRows, `Site filter did not reduce outsourcing rows: ${siteRows}/${allRows}`)
  const siteProduction = await request('/production?period=2026-04', { session: zhaoSession })
  assert(siteProduction.response.status === 403 && siteProduction.body?.code === 'DATA_SCOPE_UNSUPPORTED',
    'Site-scoped account reached production data without a site dimension')
  await request('/auth/logout', { method: 'POST', session: zhaoSession })
})

await integrationTest('Security', 'Saved AI reports are isolated by owner', async () => {
  const created = await request('/reports', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ title: `${testRunId}-ownership`, question: testRunId, content: 'test', kind: 'test' })
  })
  assert(created.response.ok && created.body?.id, `Report creation failed: ${created.response.status}`)
  const reportId = created.body.id
  const cleanupReport = deferCleanup(`删除临时 AI 报告 #${reportId}`, async () =>
    await request(`/reports/${reportId}`, { method: 'DELETE' }))

  try {
    const login = await request('/auth/login', {
      noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: siteUsername, password: sitePassword })
    })
    assert(login.response.ok, 'Report isolation account login failed')
    const session = readSession(login.response)
    const list = await request('/reports', { session })
    assert(list.response.ok && !list.body.some(row => row.id === reportId), 'Another user can see the report')
    const forbiddenDelete = await request(`/reports/${reportId}`, { method: 'DELETE', session })
    assert(forbiddenDelete.response.status === 404, `Another user can address report: ${forbiddenDelete.response.status}`)
    await request('/auth/logout', { method: 'POST', session })
  } finally {
    const cleanup = await cleanupReport()
    assert(cleanup?.response.ok, `Report cleanup failed: ${cleanup?.response.status}`)
  }
})

await integrationTest('Security', 'Administrator can inspect AI abuse audit summary', async () => {
  const { response, body } = await request('/security/ai-summary')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body?.window === '24h', 'Unexpected audit summary window')
  assert(Number(body?.totals?.requests || 0) >= 1, 'AI security audit has no request events')
  assert(Array.isArray(body?.reasons) && Array.isArray(body?.scopeDenials) && Array.isArray(body?.today),
    'Audit summary collections are missing')
  assert(body.scopeDenials.some(row => Number(row.count || 0) >= 1), 'Data-scope denials were not audited')
})

await integrationTest('Security', 'Model provider keys are encrypted and never returned by APIs', async () => {
  const fakeKey = `sk-${testRunId}`
  const model = `${testRunId}-security-key`
  let createdId = null
  let cleanupModel = null
  try {
    const saved = await request('/llm', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        id: 0, provider: 'SecurityTest', model, baseUrl: 'http://127.0.0.1:9', apiKey: fakeKey,
        temperature: null, maxTokens: null, topP: null, thinking: 'auto'
      })
    })
    assert(saved.response.ok && saved.body?.ok, `Temporary model config save failed: ${saved.response.status}`)
    assert(!saved.text.includes(fakeKey), 'Model key appeared in save response')

    const list = await request('/llm')
    assert(list.response.ok && !list.text.includes(fakeKey), 'Model key appeared in list response')
    const created = list.body.find(row => row.model === model)
    assert(created?.id && created.api_key_masked === '****', 'Saved key is not reported as protected')
    createdId = created.id
    cleanupModel = deferCleanup(`删除临时模型配置 #${createdId}`, async () =>
      await request(`/llm/${createdId}`, { method: 'DELETE' }))

    const readiness = await request('/security/readiness')
    assert(readiness.response.ok, `Security readiness failed: ${readiness.response.status}`)
    assert(readiness.body?.modelKeys?.plaintext === 0 && readiness.body?.modelKeys?.protectedAtRest === true,
      'Database still contains plaintext model keys')
    assert(readiness.body?.keyProtection?.persistentKeyRing === true, 'Persistent data-protection key ring is missing')
  } finally {
    if (cleanupModel) await cleanupModel()
    else if (createdId) await request(`/llm/${createdId}`, { method: 'DELETE' })
  }
})

await integrationTest('Security', 'Password policy uses an 8-character minimum and rejects known defaults', async () => {
  const tooShort = await request('/auth/change-password', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ currentPassword: password, newPassword: 'Abc1234' })
  })
  assert(tooShort.response.status === 400 && tooShort.body?.code === 'PASSWORD_POLICY',
    `7-character password was accepted: ${tooShort.response.status}`)
  const rejected = await request('/auth/change-password', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ currentPassword: password, newPassword: '123456' })
  })
  assert(rejected.response.status === 400 && rejected.body?.code === 'PASSWORD_POLICY',
    `Known default password was accepted: ${rejected.response.status}`)
  const readiness = await request('/security/readiness')
  const knownDefaultAccounts = readiness.body?.passwords?.knownDefaultAccounts
  assert(readiness.response.ok && Number.isInteger(knownDefaultAccounts) && knownDefaultAccounts >= 0,
    'Readiness report did not return a valid default-password account count')
  assert(readiness.body?.passwords?.minimumLength === 8,
    `Password minimum length is not 8: ${readiness.body?.passwords?.minimumLength}`)
  if (knownDefaultAccounts > 0)
    assert(readiness.body?.readyForUntrustedUsers === false,
      'Readiness incorrectly passed while default-password accounts still exist')
})

await runDeferredCleanups()

const passed = results.filter(result => result.ok).length
const skipped = results.filter(result => result.skipped).length
const failed = results.filter(result => !result.ok && !result.skipped).length
console.log(`\n财务经营分析系统自动化冒烟测试`)
console.log(`模式: ${testMode}${liveModelMode ? ' + live-model' : ''}`)
console.log(`API: ${apiBase}`)
console.log(`Frontend: ${frontendBase}\n`)
for (const result of results) {
  const mark = result.skipped ? 'SKIP' : result.ok ? 'PASS' : 'FAIL'
  const detail = result.error ? `\n      ${result.error}` : result.reason ? `\n      ${result.reason}` : ''
  console.log(`${mark.padEnd(4)}  [${result.group}] ${result.name} (${result.ms} ms)${detail}`)
}
console.log(`\n结果：${passed} 通过，${skipped} 跳过，${failed} 失败`)
if (failed) process.exitCode = 1
