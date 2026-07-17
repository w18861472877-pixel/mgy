import { readFileSync } from 'node:fs'
import { createHash } from 'node:crypto'

const apiBase = (process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api').replace(/\/$/, '')
const frontendBase = (process.env.FINANCE_FRONTEND_URL || 'http://127.0.0.1:5173').replace(/\/$/, '')
const username = process.env.FINANCE_TEST_USER || 'wang'
const password = process.env.FINANCE_TEST_PASSWORD || '123456'
const companyPassword = process.env.FINANCE_COMPANY_TEST_PASSWORD || '1234567890'
const skillVersion = relativePath => createHash('sha256')
  .update(readFileSync(new URL(relativePath, import.meta.url)))
  .digest('hex')
  .slice(0, 16)
const expectedAnalysisSkillVersion = skillVersion('../skills/mfg-cost-data/SKILL.md')
const expectedDesignSkillVersion = skillVersion('../skills/slide-design/SKILL.md')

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
  const operatingExpense = ['营业税金及附加', '管理费用', '销售费用', '财务费用']
    .reduce((sum, name) => sum + Number(body.expense[name] || 0), 0)
  assert(near(body.expense.total, operatingExpense), '营业利润前费用未包含税金及附加、管理、销售和财务费用')
  assert(near(body.operatingProfit, body.grossProfit - body.expense.total), '营业利润不等于毛利减营业利润前费用')
  assert(near(body.netProfit, body.operatingProfit - body.expense.资产减值损失 + body.expense.营业外收入 - body.expense.营业外支出), '净利润未按营业利润后的项目计算')
  assert(JSON.stringify(body.belowOperating.map((item) => item.label)) === JSON.stringify(['资产减值损失', '营业外收入', '营业外支出', '净利润']), '营业利润后的项目顺序不正确')
  assert(near(body.outsourcingRatio, body.cost.outsourcing / body.revenue), '委外占比未按委外加工除以营业收入计算')
})

await test('后端接口', '管理利润表机加人工使用原始口径', async () => {
  const machining = await request(`/overview?period=2026-06&company=${encodeURIComponent('机加生产部')}`)
  const tooling = await request(`/overview?period=2026-06&company=${encodeURIComponent('工装组')}`)
  const all = await request('/overview?period=2026-06&company=all')
  assert(machining.response.ok && tooling.response.ok && all.response.ok, '机加人工原始口径请求失败')
  assert(near(machining.body.cost.machining, 151934.016639822), `机加生产部机加人工未恢复原始值：${machining.body.cost.machining}`)
  assert(near(tooling.body.cost.machining, 19351.5), `工装组机加人工原始值不正确：${tooling.body.cost.machining}`)
  assert(near(all.body.cost.machining, Number(machining.body.cost.machining) + Number(tooling.body.cost.machining)), '全部公司机加人工汇总不正确')
  assert(near(machining.body.grossProfit, machining.body.revenue - machining.body.cost.total), '恢复原始机加人工后毛利未同步重算')
})

await test('日期切片', '多选月份按所选期间并集汇总', async () => {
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

await test('日期切片', '取消全部月份后返回空数据', async () => {
  const overview = await request('/overview?period=none&company=all')
  const cashflow = await request('/cashflow?period=none&company=all')
  const inventory = await request('/inventory2?period=none&wh=all')
  assert(overview.response.ok && cashflow.response.ok && inventory.response.ok, '空期间请求失败')
  assert(overview.body.period === 'none', `经营概览未保留空期间状态：${overview.body.period}`)
  assert(near(overview.body.revenue, 0) && near(overview.body.cost?.total, 0) && near(overview.body.expense?.total, 0), '取消全部月份后经营概览仍返回数据')
  assert(cashflow.body.period === 'none' && near(cashflow.body.summary?.income, 0) && near(cashflow.body.ytd?.summary?.income, 0), '取消全部月份后现金流仍返回数据')
  assert(inventory.body.period === 'none' && near(inventory.body.total, 0), '取消全部月份后库存仍回退到最近期间')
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

await test('后端接口', 'CVP 边际贡献率包含变动费用池并区分公司', async () => {
  const cases = [
    { period: '2026-05', company: 'all' },
    { period: '2026-06', company: 'all' },
    { period: '2026-05', company: '机加生产部' },
    { period: '2026-06', company: '机加生产部' }
  ]
  const ratios = new Map()
  for (const item of cases) {
    const { response, body } = await request(`/cvp?period=${item.period}&company=${encodeURIComponent(item.company)}`)
    assert(response.ok, `${item.period}/${item.company} HTTP ${response.status}`)
    assert(body.company === item.company, `${item.period} 返回公司范围错误：${body.company}`)
    assert(near(body.varCost, Number(body.salesVariableCost) + Number(body.variableExpense)), `${item.period}/${item.company} 总变动成本未包含变动费用池`)
    assert(near(body.contribution, Number(body.revenue) - Number(body.varCost)), `${item.period}/${item.company} 边际贡献恒等式错误`)
    assert(near(body.cmRatio, Number(body.contribution) / Number(body.revenue), 0.000001), `${item.period}/${item.company} 边际贡献率公式错误`)
    assert(body.calculation?.includes('变动费用池'), `${item.period}/${item.company} 缺少权威计算口径`)
    ratios.set(`${item.period}/${item.company}`, Number(body.cmRatio))
  }
  for (const period of ['2026-05', '2026-06'])
    assert(!near(ratios.get(`${period}/all`), ratios.get(`${period}/机加生产部`), 0.000001), `${period} 全部公司与机加生产部未按公司范围区分`)
})

await test('后端接口', '生产成本只返回两组生产入库产值与指定成本项', async () => {
  const { response, body } = await request('/production?period=2026-06')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.finishedGoods && body.semiFinished, '缺少成品或半成品生产入库数据')
  assert(body.finishedGoods.outputValue > 0 && body.finishedGoods.receiptQty > 0, '成品生产入库产值或数量为空')
  assert(body.semiFinished.outputValue > 0 && body.semiFinished.receiptQty > 0, '半成品生产入库产值或数量为空')
  assert(near(body.semiFinished.receiptQty, 63941), `2026-06 半成品生产入库数量错误：${body.semiFinished.receiptQty}`)
  assert(body.finishedGoods.directMaterial > 0 && body.finishedGoods.outsourcing > 0 && body.finishedGoods.packagingLabor > 0, '成品指定成本项不完整')
  assert(body.semiFinished.directMaterial > 0 && body.semiFinished.machiningLabor > 0, '半成品指定成本项不完整')
  assert(body.laborAllocation && typeof body.laborAllocation.applied === 'boolean', '生产成本缺少人工工时分摊状态')
  assert(body.packagingAllocation && body.packagingAllocation.addedAgainToPackagingLabor === false, '包装正常生产成本不应重复增加包装人工')
  assertLaborPoolReconciliation(body.laborAllocation, '机加人工分摊')
  assertLaborPoolReconciliation(body.packagingAllocation, '包装人工分摊')
  assert(Number(body.semiFinished.machiningLabor) + 0.01 >= Number(body.laborAllocation.fallbackPayrollCost || 0),
    '未完整机加池的薪资成本没有整池回退')
  const machinePoolsExactlyBalanced = body.laborAllocation.pools
    .every(pool => !pool.reconciled || Math.abs(Number(pool.gapHours || 0)) <= 0.01)
  if (machinePoolsExactlyBalanced) {
    const redistributedMachiningCost = Number(body.semiFinished.machiningLabor || 0)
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
      body.finishedGoods.packagingLabor - body.laborAllocation.packagingSupportCost
    ), '包装组正常生产成本应等于包装薪资基础额，且不得重复加入包装人工')
  }
  if (!body.laborAllocation.applied)
    assert(near(body.semiFinished.machiningLabor, 222308.41), `2026-06 未分摊回退口径的机加人工错误：${body.semiFinished.machiningLabor}`)
  assert(body.finishedGoods.priceMatchRate === 1 && body.finishedGoods.priceUnmatchedQty === 0, '2026-06 成品未税单价应全部匹配')
  assert(Array.isArray(body.trend) && body.trend.length === 1 && body.trend[0].ym === '2026-06', '生产入库月度趋势口径错误')
  assert(near(body.finishedGoods.outputValue, body.trend[0].finishedOutputValue), '成品汇总产值不等于月度趋势')
  assert(near(body.finishedGoods.packagingLabor, body.trend[0].finishedPackagingLabor), '成品包装人工汇总不等于月度趋势')
  assert(near(body.semiFinished.outputValue, body.trend[0].semiOutputValue), '半成品汇总产值不等于月度趋势')
  assert(near(body.semiFinished.machiningLabor, body.trend[0].semiMachiningLabor), '半成品机加人工汇总不等于月度趋势')
  assert(body.calculation?.includes('只取生产入库列') && body.calculation?.includes('委外进货不计入'), '缺少生产入库数量口径')
  assert(body.calculation?.includes('人工工时分摊') && body.calculation?.includes('包装支援') && body.calculation?.includes('旧口径'), '缺少人工分摊及历史回退口径')
  assert(body.efficiency?.standardHours > 0, '缺少半成品入库折算的标准应耗工时')
  assert(near(body.efficiency.standardHours, 3414.04), `2026-06 标准应耗工时错误：${body.efficiency.standardHours}`)
  assert(near(Number(body.efficiency.matchedReceiptQty) + Number(body.efficiency.unmatchedReceiptQty), body.semiFinished.receiptQty), '生产效率入库数量未严格等于半成品生产入库列合计')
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

await test('后端接口', '库龄可视化返回独立的期间口径', async () => {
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

await test('数据导入', '人工工时分摊表支持系统 XLSX 模板和 CSV 安全校验', async () => {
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

await test('数据导入', '薪资模板支持用工性质并兼容旧模板', async () => {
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

await test('数据导入', '资金流水允许省略可选的来源文件列', async () => {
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

await test('数据导入', '库龄模板支持首列日期并按表头映射', async () => {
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

await test('后端接口', '管理员可读取运行监控', async () => {
  const { response, body } = await request('/monitoring')
  assert(response.ok, `HTTP ${response.status}`)
  assert(body.database?.connections >= 1, '数据库连接统计异常')
  assert(body.requests?.summary, '缺少请求监控摘要')
})

await test('AI分析', '异常 Top10 均有来源、口径和明细入口', async () => {
  const { response, body } = await request('/ai/insights?period=2026-04&company=all')
  assert(response.ok, `HTTP ${response.status}`)
  assert(Array.isArray(body.items) && body.items.length > 0 && body.items.length <= 10, `异常清单应返回不超过 10 条有效结论，实际 ${body.items?.length || 0}`)
  const modules = new Set(['overview', 'cashflow', 'inv', 'sku-profitability', 'prod', 'outsourcing-payment'])
  assert(body.items.every((item, index) => item.rank === index + 1), '异常排名不连续')
  assert(body.items.every(item => item.dataSources?.length && item.calculation), '存在缺少数据来源或计算口径的结论')
  assert(body.items.every(item => modules.has(item.targetModule) && item.targetLabel), '存在无效的明细跳转入口')
})

await test('AI分析', '流式分析可以返回模型元信息', async () => {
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
      body: JSON.stringify({ question: '请分析为什么机加生产部2026年6月的边际贡献率比2026年5月低', period: '2026-06', company: 'all', convId: 0 }),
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

await test('AI分析', '设计模型每次请求由宿主加载项目内设计 SKILL', async () => {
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
      body: JSON.stringify({ question: 'SKILL加载验证', analysis: '仅用于验证技能元数据。', refine: false }),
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
