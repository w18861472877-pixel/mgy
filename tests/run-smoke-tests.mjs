const apiBase = (process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api').replace(/\/$/, '')
const frontendBase = (process.env.FINANCE_FRONTEND_URL || 'http://127.0.0.1:5173').replace(/\/$/, '')
const username = process.env.FINANCE_TEST_USER || 'wang'
const password = process.env.FINANCE_TEST_PASSWORD || '123456'
const companyPassword = process.env.FINANCE_COMPANY_TEST_PASSWORD || '1234567890'

const results = []
let adminSession = null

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
  return { response, body, text }
}

function assert(condition, message) {
  if (!condition) throw new Error(message)
}

function near(a, b, tolerance = 0.01) {
  return Math.abs(Number(a || 0) - Number(b || 0)) <= tolerance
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

await test('前端关键流程', '前端入口可加载', async () => {
  const response = await fetch(`${frontendBase}/`)
  assert(response.ok, `HTTP ${response.status}`)
  const html = await response.text()
  assert(html.includes('<div id="app">'), '未找到 Vue 应用挂载节点')
})

await test('后端接口', '数据库健康检查', async () => {
  const { response, body } = await request('/health')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body?.db === 'ok', '数据库状态不是 ok')
})

await test('前端关键流程', '错误密码被拒绝', async () => {
  const { response } = await request('/auth/login', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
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

await test('前端关键流程', '财务总监登录成功', async () => {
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
})

await test('后端接口', '期间和公司筛选器有数据', async () => {
  const periods = await request('/overview/periods')
  const companies = await request('/overview/companies')
  assert(periods.response.ok && Array.isArray(periods.body) && periods.body.length > 0, '期间列表为空')
  assert(companies.response.ok && Array.isArray(companies.body) && companies.body.length > 0, '公司列表为空')
})

await test('后端接口', '经营概览利润恒等式', async () => {
  const { response, body } = await request('/overview?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(near(body.grossProfit, body.revenue - body.cost.total), '毛利不等于收入减营业成本')
  assert(near(body.operatingProfit, body.grossProfit - body.expense.total), '营业利润不等于毛利减期间费用')
})

await test('后端接口', '现金流收付恒等式', async () => {
  const { response, body } = await request('/cashflow?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(near(body.summary.net, body.summary.income - body.summary.payment), '净现金流不等于流入减流出')
  assert(body.ytd?.start === '2026-01' && body.ytd?.end === '2026-04', '本年累计期间不正确')
  assert(near(body.ytd.summary.net, body.ytd.summary.income - body.ytd.summary.payment), '本年累计净额不等于累计流入减累计流出')
  assert(near(body.summary.net, body.categories.reduce((sum, row) => sum + Number(row.net || 0), 0)), '本期类别发生额汇总不等于本期净现金流')
  assert(near(body.ytd.summary.net, body.ytd.categories.reduce((sum, row) => sum + Number(row.net || 0), 0)), '累计类别发生额汇总不等于本年累计净现金流')
})

await test('后端接口', 'SKU 盈利汇总等于明细', async () => {
  const { response, body } = await request('/sku-profitability?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.rows) && body.rows.length > 0, 'SKU 明细为空')
  const revenue = body.rows.reduce((sum, row) => sum + Number(row.revenue || 0), 0)
  const directCost = body.rows.reduce((sum, row) => sum + Number(row.directCost || 0), 0)
  const profit = body.rows.reduce((sum, row) => sum + Number(row.operatingProfit || 0), 0)
  assert(near(body.summary.revenue, revenue), 'SKU 收入汇总不等于明细')
  assert(near(body.summary.directCost, directCost), 'SKU 直接成本汇总不等于明细')
  assert(near(body.summary.operatingProfit, profit), 'SKU 经营利润汇总不等于明细')
})

await test('权限与安全', '匿名用户不能查看数据质量', async () => {
  const { response } = await request('/data-quality', { noAuth: true })
  assert(response.status === 401, `预期 401，实际 ${response.status}`)
})

await test('后端接口', '管理员可执行数据质量检查', async () => {
  const { response, body } = await request('/data-quality')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.summary?.totalRules >= 30, '数据质量规则数量异常')
  assert(body.rules?.every(rule => rule.status !== 'failed'), '存在执行失败的数据质量规则')
})

await test('权限与安全', '敏感表不能通过明细接口预览', async () => {
  for (const table of ['app_user', 'llm_config']) {
    const { response } = await request(`/detail/preview?table=${table}`)
    assert(response.status === 404, `${table} 预期 404，实际 ${response.status}`)
  }
})

await test('数据导入', '覆盖导入校验会完整回滚且不修改原表', async () => {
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

await test('后端接口', '管理员可读取运行监控', async () => {
  const { response, body } = await request('/monitoring')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.database?.connections >= 1, '数据库连接统计异常')
  assert(body.requests?.summary, '缺少请求监控摘要')
})

await test('AI分析', '异常 Top10 均有来源、口径和明细入口', async () => {
  const { response, body } = await request('/ai/insights?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.items) && body.items.length === 10, `异常清单应为 10 条，实际 ${body.items?.length || 0}`)
  const modules = new Set(['overview', 'cashflow', 'inv', 'sku-profitability', 'prod', 'outsourcing-payment'])
  assert(body.items.every((item, index) => item.rank === index + 1), '异常排名不连续')
  assert(body.items.every(item => item.dataSources?.length && item.calculation), '存在缺少数据来源或计算口径的结论')
  assert(body.items.every(item => modules.has(item.targetModule) && item.targetLabel), '存在无效的明细跳转入口')
})

await test('后端接口', '管理员可读取数据库备份状态', async () => {
  const { response, body } = await request('/database-backups')
  assert(response.ok, `HTTP ${response.status}`)
  assert(typeof body.enabled === 'boolean', '缺少自动备份开关状态')
  assert(Array.isArray(body.backups), '备份记录格式异常')
  assert(body.retentionDays >= 1 && body.maxFiles >= 1, '备份保留策略异常')
})

await test('权限与安全', '只读账号不能访问系统监控', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  assert(login.response.ok, '只读测试账号登录失败')
  const session = readSession(login.response)
  const { response } = await request('/monitoring', { session })
  assert(response.status === 403, `预期 403，实际 ${response.status}`)
  const backup = await request('/database-backups', { session })
  assert(backup.response.status === 403, `备份接口预期 403，实际 ${backup.response.status}`)
})

await test('权限与安全', '退出登录后原会话令牌立即失效', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  assert(login.response.ok, '会话注销测试登录失败')
  const session = readSession(login.response)
  const logout = await request('/auth/logout', { method: 'POST', session })
  assert(logout.response.ok, `注销失败 HTTP ${logout.response.status}`)
  const after = await request('/overview/periods', { session })
  assert(after.response.status === 401, `注销后预期 401，实际 ${after.response.status}`)
})

await test('Security', 'Cookie session rejects unsafe request without CSRF token', async () => {
  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  assert(login.response.ok, 'CSRF test login failed')
  const session = readSession(login.response)
  const rejected = await request('/auth/logout', { method: 'POST', session, omitCsrf: true })
  assert(rejected.response.status === 403, `Expected 403 without CSRF, got ${rejected.response.status}`)
  assert(rejected.body?.code === 'CSRF_INVALID', 'Missing stable CSRF error code')
  const logout = await request('/auth/logout', { method: 'POST', session })
  assert(logout.response.ok, 'CSRF test cleanup logout failed')
})

await test('Security', 'Backend enforces module permissions for every request', async () => {
  const chenLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  const chenSession = readSession(chenLogin.response)
  const chenAi = await request('/ai/insights?period=2026-04&company=all', { session: chenSession })
  assert(chenAi.response.status === 403, `Overview-only account reached AI: ${chenAi.response.status}`)
  const chenInventory = await request('/inventory2?period=2026-04&wh=all', { session: chenSession })
  assert(chenInventory.response.status === 403, `Overview-only account reached inventory2: ${chenInventory.response.status}`)
  await request('/auth/logout', { method: 'POST', session: chenSession })

  const zhaoLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'zhao', password })
  })
  assert(zhaoLogin.response.ok, 'AI-module account login failed')
  const zhaoSession = readSession(zhaoLogin.response)
  const zhaoOverview = await request('/overview/periods', { session: zhaoSession })
  assert(zhaoOverview.response.status === 403, `AI-module account reached overview: ${zhaoOverview.response.status}`)
  const zhaoAi = await request('/ai/insights?period=2026-04&company=all', { session: zhaoSession })
  assert(zhaoAi.response.status === 403 && zhaoAi.body?.code === 'DATA_SCOPE_UNSUPPORTED',
    `Site-scoped AI request did not fail closed: ${zhaoAi.response.status}`)
  await request('/auth/logout', { method: 'POST', session: zhaoSession })
})

await test('Security', 'Server enforces summary, company, and site data scopes', async () => {
  const chenLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  assert(chenLogin.response.ok, 'Summary-only account login failed')
  const chenSession = readSession(chenLogin.response)
  const chenSummary = await request('/overview?period=2026-04&company=all', { session: chenSession })
  assert(chenSummary.response.ok, `Summary-only account lost aggregate access: ${chenSummary.response.status}`)
  const chenDetail = await request('/detail/preview?table=fact_sales', { session: chenSession })
  assert(chenDetail.response.status === 403 && chenDetail.body?.code === 'DATA_SCOPE_DETAIL_FORBIDDEN',
    `Summary-only account reached detail data: ${chenDetail.response.status}`)
  await request('/auth/logout', { method: 'POST', session: chenSession })

  const liLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'li', password: companyPassword })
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
  const liProduction = await request('/production?period=2026-04', { session: liSession })
  assert(liProduction.response.status === 403 && liProduction.body?.code === 'DATA_SCOPE_UNSUPPORTED',
    'Company-scoped account reached an unscopable production data source')
  await request('/auth/logout', { method: 'POST', session: liSession })

  const zhaoLogin = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'zhao', password })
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

await test('Security', 'Saved AI reports are isolated by owner', async () => {
  const created = await request('/reports', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ title: 'ownership-smoke-test', question: 'test', content: 'test', kind: 'test' })
  })
  assert(created.response.ok && created.body?.id, `Report creation failed: ${created.response.status}`)
  const reportId = created.body.id

  const login = await request('/auth/login', {
    noAuth: true, method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'zhao', password })
  })
  assert(login.response.ok, 'Report isolation account login failed')
  const session = readSession(login.response)
  const list = await request('/reports', { session })
  assert(list.response.ok && !list.body.some(row => row.id === reportId), 'Another user can see the report')
  const forbiddenDelete = await request(`/reports/${reportId}`, { method: 'DELETE', session })
  assert(forbiddenDelete.response.status === 404, `Another user can address report: ${forbiddenDelete.response.status}`)
  await request('/auth/logout', { method: 'POST', session })

  const cleanup = await request(`/reports/${reportId}`, { method: 'DELETE' })
  assert(cleanup.response.ok, `Report cleanup failed: ${cleanup.response.status}`)
})

await test('Security', 'Administrator can inspect AI abuse audit summary', async () => {
  const { response, body } = await request('/security/ai-summary')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body?.window === '24h', 'Unexpected audit summary window')
  assert(Number(body?.totals?.requests || 0) >= 1, 'AI security audit has no request events')
  assert(Array.isArray(body?.reasons) && Array.isArray(body?.scopeDenials) && Array.isArray(body?.today),
    'Audit summary collections are missing')
  assert(body.scopeDenials.some(row => Number(row.count || 0) >= 1), 'Data-scope denials were not audited')
})

await test('Security', 'Model provider keys are encrypted and never returned by APIs', async () => {
  const fakeKey = `sk-smoke-${Date.now()}-${Math.random().toString(16).slice(2)}`
  const model = `security-key-test-${Date.now()}`
  let createdId = null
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

    const readiness = await request('/security/readiness')
    assert(readiness.response.ok, `Security readiness failed: ${readiness.response.status}`)
    assert(readiness.body?.modelKeys?.plaintext === 0 && readiness.body?.modelKeys?.protectedAtRest === true,
      'Database still contains plaintext model keys')
    assert(readiness.body?.keyProtection?.persistentKeyRing === true, 'Persistent data-protection key ring is missing')
  } finally {
    if (createdId) await request(`/llm/${createdId}`, { method: 'DELETE' })
  }
})

await test('Security', 'Password policy rejects known default passwords', async () => {
  const rejected = await request('/auth/change-password', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ currentPassword: password, newPassword: '123456' })
  })
  assert(rejected.response.status === 400 && rejected.body?.code === 'PASSWORD_POLICY',
    `Known default password was accepted: ${rejected.response.status}`)
  const readiness = await request('/security/readiness')
  assert(readiness.response.ok && readiness.body?.passwords?.knownDefaultAccounts >= 1,
    'Readiness report did not identify remaining default-password accounts')
  assert(readiness.body?.readyForUntrustedUsers === false, 'Local development configuration was incorrectly marked production-ready')
})

const passed = results.filter(result => result.ok).length
const failed = results.length - passed
console.log(`\n财务经营分析系统自动化冒烟测试`)
console.log(`API: ${apiBase}`)
console.log(`Frontend: ${frontendBase}\n`)
for (const result of results) {
  const mark = result.ok ? 'PASS' : 'FAIL'
  console.log(`${mark.padEnd(4)}  [${result.group}] ${result.name} (${result.ms} ms)${result.error ? `\n      ${result.error}` : ''}`)
}
console.log(`\n结果：${passed}/${results.length} 通过，${failed} 失败`)
if (failed) process.exitCode = 1
