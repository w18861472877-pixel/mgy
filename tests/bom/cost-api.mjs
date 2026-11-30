import assert from 'node:assert/strict'

// These checks only read existing BOM data; POST is limited to login and logout.
const base = (process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api').replace(/\/$/, '')
const target = new URL(base)
if (!['http:', 'https:'].includes(target.protocol) || !['127.0.0.1', 'localhost'].includes(target.hostname) || target.username || target.password) throw new Error('Requires a local API URL without credentials')
for (const key of ['FINANCE_TEST_USER', 'FINANCE_TEST_PASSWORD', 'FINANCE_SUMMARY_TEST_USER', 'FINANCE_SUMMARY_TEST_PASSWORD']) {
  if (!process.env[key]) throw new Error(`Missing ${key}`)
}
const sessions = []
const checked = []
function check(value, name) { assert.ok(value, name); checked.push(name); console.log('PASS', name) }
async function login(username, password) {
  const response = await fetch(base + '/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username, password }), signal: AbortSignal.timeout(30000) })
  assert.equal(response.status, 200, 'test account login')
  const pairs = response.headers.getSetCookie().map(value => value.split(';')[0])
  const csrf = pairs.find(value => value.startsWith('finance_csrf='))
  assert.ok(csrf, 'login issues CSRF cookie')
  const session = { Cookie: pairs.join('; '), 'X-CSRF-Token': decodeURIComponent(csrf.slice(13)) }
  sessions.push(session)
  return session
}
async function call(path, headers = {}, method = 'GET') {
  assert.ok(method === 'GET' || (method === 'POST' && path === '/auth/logout'), 'read-only API check')
  const response = await fetch(base + path, { headers, method, signal: AbortSignal.timeout(120000) })
  const body = await response.text()
  let data
  try { data = JSON.parse(body) } catch { data = body }
  return { status: response.status, data }
}
function costPath(id, date = '2026-10-16', taxBasis = 'purchase') {
  return `/bom/versions/${id}/cost?${new URLSearchParams({ date, taxBasis })}`
}
try {
  check((await call(costPath(1))).status === 401, 'cost requires authentication')
  const admin = await login(process.env.FINANCE_TEST_USER, process.env.FINANCE_TEST_PASSWORD)
  const restricted = await login(process.env.FINANCE_SUMMARY_TEST_USER, process.env.FINANCE_SUMMARY_TEST_PASSWORD)
  check((await call(costPath(1), restricted)).status === 403, 'restricted data scope cannot calculate cost')

  const beforeList = await call('/bom/versions?page=1', admin)
  assert.equal(beforeList.status, 200, 'read existing BOM versions')
  assert.ok(beforeList.data.rows.length > 0, 'at least one existing BOM is required')
  const version = beforeList.data.rows[0]
  const beforeLines = await call(`/bom/versions/${version.id}`, admin)
  assert.equal(beforeLines.status, 200, 'read existing BOM lines')

  for (const date of ['invalid', '2026-02-30', '1899-12-31']) {
    check((await call(costPath(version.id, date), admin)).status === 400, `invalid date rejected: ${date}`)
  }
  check((await call(`/bom/versions/${version.id}/cost?taxBasis=purchase`, admin)).status === 400, 'missing date rejected')
  check((await call(`/bom/versions/${version.id}/cost?date=2026-10-16`, admin)).status === 200, 'purchase cost basis is the default')
  check((await call(costPath(version.id, '2026-10-16', 'unknown'), admin)).status === 400, 'invalid tax basis rejected')
  check((await call(costPath('9223372036854775807'), admin)).status === 404, 'missing BOM version returns 404')

  const calculated = await call(costPath(version.id), admin)
  check(calculated.status === 200, 'existing BOM cost succeeds')
  const cost = calculated.data
  check(cost.versionId === version.id && cost.partNo === version.partNo && cost.version === version.version && cost.date === '2026-10-16' && cost.taxBasis === 'purchase', 'result identifies source BOM and parameters')
  assert.deepEqual(cost.categories.map(category => category.name), ['材料成本', '委外加工', '机加人工', '包装人工'])
  check(cost.categories.every(category => typeof category.knownAmount === 'number' && Number.isFinite(category.knownAmount) && category.knownAmount >= 0 && Number.isInteger(category.pendingCount) && category.pendingCount >= 0 && (category.amount === null || (typeof category.amount === 'number' && Number.isFinite(category.amount)))), 'four cost categories include amounts and pending counts')
  check(Array.isArray(cost.lines) && cost.lines.length > 0 && cost.lines.every(line => typeof line.sourceRow === 'number' && typeof line.partNo === 'string' && typeof line.category === 'string' && (line.amount === null || (typeof line.amount === 'number' && Number.isFinite(line.amount)))), 'cost details have traceable rows and nullable amounts')
  check(Array.isArray(cost.issues) && cost.issues.length > 0 && cost.issues.every(issue => typeof issue.row === 'number' && typeof issue.partNo === 'string' && typeof issue.code === 'string' && typeof issue.message === 'string'), 'missing current data produces actionable issues')
  check(cost.complete === false && cost.total === null, 'current incomplete data does not become zero total cost')
  check(cost.categories.some(category => category.pendingCount > 0 && category.amount === null), 'pending category keeps unknown amount null')
  check(Array.isArray(cost.notes), 'calculation notes are returned')

  const exclusive = await call(costPath(version.id, '2026-10-16', 'exclusive'), admin)
  check(exclusive.status === 400, 'old tax selection is rejected rather than silently changing purchase costing')
  const dated = await call(costPath(version.id, '2026-10-15', 'purchase'), admin)
  check(dated.status === 200 && dated.data.date === '2026-10-15' && dated.data.taxBasis === 'purchase', 'date change returns requested date')

  const afterList = await call('/bom/versions?page=1', admin)
  const afterLines = await call(`/bom/versions/${version.id}`, admin)
  assert.equal(afterList.status, 200)
  assert.equal(afterLines.status, 200)
  assert.deepEqual(afterList.data, beforeList.data, 'BOM versions remain unchanged')
  assert.deepEqual(afterLines.data, beforeLines.data, 'BOM source lines remain unchanged')
  check(true, 'cost GET requests preserve BOM versions and source lines')
} finally {
  const logouts = await Promise.allSettled(sessions.map(session => call('/auth/logout', session, 'POST')))
  assert.ok(logouts.every(result => result.status === 'fulfilled' && result.value.status === 200), 'all test sessions logged out')
}
console.log(`${checked.length} cost API checks passed; no BOM or price data was written`)
