import fs from 'node:fs'
import assert from 'node:assert/strict'
const base = process.env.FINANCE_API_URL || 'http://127.0.0.1:5080/api'
if (!['127.0.0.1', 'localhost'].includes(new URL(base).hostname) || process.env.FINANCE_TEST_CONFIRM_MUTATIONS !== 'YES') throw new Error('Requires local API and FINANCE_TEST_CONFIRM_MUTATIONS=YES')
for (const key of ['FINANCE_TEST_USER','FINANCE_TEST_PASSWORD','FINANCE_SUMMARY_TEST_USER','FINANCE_SUMMARY_TEST_PASSWORD']) { if (!process.env[key]) throw new Error(`Missing ${key}`) }
const marker = `BOM_TEST_${Date.now()}`
const sessions = []
async function login(username, password) {
  const response = await fetch(base + '/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username, password }) })
  assert.equal(response.status, 200, `login ${username}`)
  const pairs = response.headers.getSetCookie().map(x => x.split(';')[0])
  const session = { Cookie: pairs.join('; '), 'X-CSRF-Token': decodeURIComponent(pairs.find(x => x.startsWith('finance_csrf=')).slice(13)) }
  sessions.push(session); return session
}
async function call(path, headers, body, method = body ? 'POST' : 'GET') {
  const r = await fetch(base + path, { headers, method, body })
  const text = await r.text()
  let data; try { data = JSON.parse(text) } catch { data = text }
  return { status: r.status, data }
}
function form(csv, confirm = false, table = '') {
  const f = new FormData();f.set('file', new Blob([csv]), 'test.csv');f.set('confirm', String(confirm))
  if (table) { f.set('table', table);f.set('mode', 'append') }
  return f
}
const header = '阶次,主件品号,元件品号,品名,属性,规格,单位,组成用量,底数,损耗率%\n'
const csv = header + `0,${marker},,测试主件,自制件,,个,0,0,0\n.1,${marker},TEST_C,测试子件,采购件,,KG,2,1,5\n`
const checked = []
function check(value, name) { assert.ok(value, name);checked.push(name);console.log('PASS', name) }
try {
  const admin = await login(process.env.FINANCE_TEST_USER, process.env.FINANCE_TEST_PASSWORD)
  check((await call('/bom/versions', {})).status === 401, 'authentication required')
  check((await call('/bom/import', { Cookie: admin.Cookie }, form(csv))).status === 403, 'CSRF required')
  const preview = await call('/bom/import', admin, form(csv))
  check(preview.status === 200 && preview.data.pending === 1 && preview.data.requiresConfirmation, 'BOM preview')
  const empty = await call('/bom/versions?search=' + marker, admin)
  assert.equal(empty.status,200,JSON.stringify(empty.data))
  check(empty.data.total === 0, 'preview writes no versions')
  const imports = await Promise.all([call('/bom/import', admin, form(csv,true)),call('/bom/import', admin, form(csv,true))])
  check(imports.every(r => r.status === 200) && imports.reduce((n,r) => n+r.data.imported,0) === 1, 'concurrent identical upload inserts once')
  const listed = (await call('/bom/versions?search=' + marker, admin)).data
  check(listed.total === 1 && listed.rows[0].version === 1, 'version allocation')
  const id = listed.rows[0].id
  const lines = (await call(`/bom/versions/${id}`, admin)).data
  check(lines[1].parent === 0 && lines[1].quantity === 2, 'tree readback')
  const exported = (await call(`/bom/versions/${id}/export`, admin)).data
  const repeat = await call('/bom/import', admin, form(exported,true))
  check(repeat.data.imported === 0 && repeat.data.skipped === 1, 'export reimport is idempotent')
  const revised = await call('/bom/import', admin, form(csv.replace(',2,1,5',',3,1,5'),true))
  check(revised.data.imported === 1 && (await call('/bom/versions?search=' + marker, admin)).data.total === 2, 'changed content keeps prior version')
  for (const status of ['已归档','草稿']) {
    const changed = await call(`/bom/versions/${id}/status`, { ...admin, 'Content-Type': 'application/json' }, JSON.stringify({status}))
    check(changed.status === 200 && (await call('/bom/versions?search='+marker,admin)).data.rows.find(x=>x.id===id).status === status, status)
  }
  const invalid = await call('/bom/import', admin, form(csv.replace(',2,1,5',',2,0,5'),true))
  check(invalid.data.ok === false && invalid.data.errors[0].row === 3, 'invalid BOM blocked on confirmation')
  const summary = await login(process.env.FINANCE_SUMMARY_TEST_USER, process.env.FINANCE_SUMMARY_TEST_PASSWORD)
  check((await call('/bom/versions', summary)).status === 403, 'restricted data scope denied')
  const labor = '工艺编号,项目名称,人工类别,单位,单价,生效日期,失效日期\nTEST_API,测试,机加人工,元/小时,18,,\n'
  const duplicate = await call('/detail/import', admin, form(labor + labor.split('\n')[1]+'\n',false,'dim_labor_rate'))
  assert.equal(duplicate.status,200,JSON.stringify(duplicate.data))
  check(duplicate.status === 200 && duplicate.data.importedRows === 1 && duplicate.data.exactDuplicatesRemoved === 1, 'base exact duplicates preview')
  const conflict = await call('/detail/import', admin, form(labor + labor.split('\n')[1].replace(',18,',',20,')+'\n',false,'dim_labor_rate'))
  check(conflict.status === 400 && conflict.data.message.includes('内容不同'), 'base conflicts blocked')
  const invalidRate = await call('/detail/import', admin, form(labor.replace(',18,',',-1,'),false,'dim_labor_rate'))
  check(invalidRate.status === 400, 'base price constraint enforced by generic import')

} finally {
  fs.writeFileSync(process.env.BOM_TEST_CLEANUP_SQL || '../outputs/bom-integration/cleanup-test.sql',`DELETE FROM app_bom_version WHERE part_no='${marker}';\n`)
  for (const session of sessions) await call('/auth/logout',session,null,'POST')
}
console.log(`${checked.length} API checks passed; remove only ${marker} using generated cleanup SQL`)
