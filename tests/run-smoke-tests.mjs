const apiBase = (process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api').replace(/\/$/, '')
const frontendBase = (process.env.FINANCE_FRONTEND_URL || 'http://127.0.0.1:5173').replace(/\/$/, '')
const username = process.env.FINANCE_TEST_USER || 'wang'
const password = process.env.FINANCE_TEST_PASSWORD || '123456'

const results = []
let adminHeaders = {}

async function request(path, options = {}) {
  const response = await fetch(`${apiBase}${path}`, options)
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

await test('前端关键流程', '财务总监登录成功', async () => {
  const { response, body } = await request('/auth/login', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password })
  })
  assert(response.ok && body?.ok, `登录失败 HTTP ${response.status}`)
  assert(body.user?.username === username, '返回用户与测试账号不一致')
  adminHeaders = {
    'X-User': encodeURIComponent(body.user.username),
    'X-Role': encodeURIComponent(body.user.role)
  }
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
  const { response } = await request('/data-quality')
  assert(response.status === 403, `预期 403，实际 ${response.status}`)
})

await test('后端接口', '管理员可执行数据质量检查', async () => {
  const { response, body } = await request('/data-quality', { headers: adminHeaders })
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

await test('后端接口', '管理员可读取运行监控', async () => {
  const { response, body } = await request('/monitoring', { headers: adminHeaders })
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.database?.connections >= 1, '数据库连接统计异常')
  assert(body.requests?.summary, '缺少请求监控摘要')
})

await test('AI分析', '异常 Top10 均有来源、口径和明细入口', async () => {
  const { response, body } = await request('/ai/insights?period=2026-04&company=all', { headers: adminHeaders })
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.items) && body.items.length === 10, `异常清单应为 10 条，实际 ${body.items?.length || 0}`)
  const modules = new Set(['overview', 'cashflow', 'inv', 'sku-profitability', 'prod', 'outsourcing-payment'])
  assert(body.items.every((item, index) => item.rank === index + 1), '异常排名不连续')
  assert(body.items.every(item => item.dataSources?.length && item.calculation), '存在缺少数据来源或计算口径的结论')
  assert(body.items.every(item => modules.has(item.targetModule) && item.targetLabel), '存在无效的明细跳转入口')
})

await test('后端接口', '管理员可读取数据库备份状态', async () => {
  const { response, body } = await request('/database-backups', { headers: adminHeaders })
  assert(response.ok, `HTTP ${response.status}`)
  assert(typeof body.enabled === 'boolean', '缺少自动备份开关状态')
  assert(Array.isArray(body.backups), '备份记录格式异常')
  assert(body.retentionDays >= 1 && body.maxFiles >= 1, '备份保留策略异常')
})

await test('权限与安全', '只读账号不能访问系统监控', async () => {
  const login = await request('/auth/login', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: 'chen', password })
  })
  assert(login.response.ok, '只读测试账号登录失败')
  const headers = {
    'X-User': encodeURIComponent(login.body.user.username),
    'X-Role': encodeURIComponent(login.body.user.role)
  }
  const { response } = await request('/monitoring', { headers })
  assert(response.status === 403, `预期 403，实际 ${response.status}`)
  const backup = await request('/database-backups', { headers })
  assert(backup.response.status === 403, `备份接口预期 403，实际 ${backup.response.status}`)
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
