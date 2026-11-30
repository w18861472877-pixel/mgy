import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const project = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const outputRoot = path.resolve(project, '..', 'outputs/bom-cost-integration')
const artifacts = path.join(outputRoot, 'output/playwright')
const frontend = 'http://127.0.0.1:5173'
const backend = 'http://127.0.0.1:5080/api'
for (const key of ['FINANCE_TEST_USER', 'FINANCE_TEST_PASSWORD']) if (!process.env[key]) throw new Error(`Missing ${key}`)
fs.mkdirSync(artifacts, { recursive: true })
const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'bom-cost-browser-'))
const session = 'bom-cost-' + Date.now()
const shell = path.join(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe')
const npx = path.join(path.dirname(process.execPath), 'npx.cmd')
const checked = []
let loginHeaders
let opened = false
function check(value, name) { assert.ok(value, name); checked.push(name); console.log('PASS', name) }
function quote(value) { return "'" + String(value).replaceAll("'", "''") + "'" }
function cli(...args) {
  const command = '& ' + [npx, '--yes', '--prefer-offline', '--package', '@playwright/cli', 'playwright-cli', '-s=' + session, ...args].map(quote).join(' ')
  // A CLI daemon can inherit pipe handles on Windows; files let its parent exit normally.
  const logFile = path.join(temporary, 'cli-output.txt')
  const descriptor = fs.openSync(logFile, 'w')
  let failure
  try {
    execFileSync(shell, ['-NoProfile', '-NonInteractive', '-Command', command], { cwd: outputRoot, timeout: 45000, windowsHide: true, env: process.env, stdio: ['ignore', descriptor, descriptor] })
  } catch (error) {
    failure = error
  } finally { fs.closeSync(descriptor) }
  const result = fs.readFileSync(logFile, 'utf8')
  if (failure) throw new Error(`${failure.message}\n${result}`)
  if (/^### Error\b/m.test(result)) throw new Error(result)
  return result
}
function snapshot(result = cli('snapshot')) {
  const inline = result.match(/```yaml\r?\n([\s\S]*?)```/)?.[1]
  if (inline) return inline
  const filename = result.match(/\[Snapshot\]\(([^)]+)\)/)?.[1]
  assert.ok(filename, 'CLI returned a snapshot path or YAML: ' + result)
  return fs.readFileSync(path.resolve(outputRoot, filename), 'utf8')
}
function refFor(text, pattern) {
  const ref = text.match(pattern)?.[1]
  assert.ok(ref, 'Expected control in current browser snapshot: ' + pattern)
  return ref
}
let scriptNumber = 0
function runCode(body) {
  const filename = path.join(temporary, `step-${++scriptNumber}.js`)
  fs.writeFileSync(filename, 'async page => {\n' + body + '\n}\n')
  return cli('run-code', '--filename', filename)
}
function waitForCost() {
  runCode(`await page.getByText('数据待补全', { exact: true }).waitFor({ timeout: 30000 });
    if (await page.locator('.cost-card').count() !== 3) throw new Error('Expected material, labor and outsource cards');
    if (!(await page.locator('.cost-total').innerText()).includes('已知部分合计')) throw new Error('Incomplete total must label known subtotal');
    if (await page.getByRole('button', { name: '导出待补全清单', exact: true }).count() !== 1) throw new Error('Expected issue export');`)
  return snapshot()
}
try {
  const openedPage = cli('open', frontend + '/?m=bom')
  opened = true
  const initial = snapshot(openedPage)
  check(initial.includes('heading "登录"'), 'isolated browser opens login page')

  const response = await fetch(backend + '/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: process.env.FINANCE_TEST_USER, password: process.env.FINANCE_TEST_PASSWORD }), signal: AbortSignal.timeout(30000) })
  assert.equal(response.status, 200, 'temporary test account login')
  const payload = await response.json()
  const cookies = response.headers.getSetCookie().map(header => {
    const [pair, ...attributes] = header.split(';').map(value => value.trim())
    const separator = pair.indexOf('=')
    return { name: pair.slice(0, separator), value: pair.slice(separator + 1), domain: '127.0.0.1', path: '/', expires: -1, httpOnly: attributes.some(value => value.toLowerCase() === 'httponly'), secure: false, sameSite: 'Lax' }
  })
  const csrf = cookies.find(cookie => cookie.name === 'finance_csrf')
  assert.ok(csrf, 'login issues CSRF cookie')
  loginHeaders = { Cookie: cookies.map(cookie => `${cookie.name}=${cookie.value}`).join('; '), 'X-CSRF-Token': decodeURIComponent(csrf.value) }
  const state = path.join(temporary, 'auth-state.json')
  fs.writeFileSync(state, JSON.stringify({ cookies, origins: [{ origin: frontend, localStorage: [{ name: 'user', value: JSON.stringify(payload.user) }] }] }), { mode: 0o600 })
  cli('state-load', state)
  fs.rmSync(state)
  snapshot(cli('goto', frontend + '/?m=bom'))
  runCode(`await page.getByText('正在初始化...', { exact: true }).waitFor({ state: 'hidden', timeout: 30000 });`);
  const loaded = snapshot()
  const firstBom = refFor(loaded, /button "查看 \/ 试算" \[ref=([a-zA-Z0-9]+)\]/)
  cli('click', firstBom)
  const selected = snapshot()
  const start = refFor(selected, /button "开始试算" \[ref=([a-zA-Z0-9]+)\]/)
  check(selected.includes('heading "单位成本试算"'), 'existing first BOM opens cost controls')
  cli('resize', '1440', '1000')
  cli('click', start)
  let calculated = waitForCost()
  check(calculated.includes('数据待补全') && calculated.includes('材料（元）') && calculated.includes('人工（元）') && calculated.includes('委外（元）'), 'real BOM shows three cost columns and incomplete total')
  runCode(`const matrix = page.getByRole('table', { name: 'BOM 材料人工委外成本对照', exact: true });
    for (const name of ['材料（元）', '人工（元）', '委外（元）']) await matrix.getByRole('columnheader', { name, exact: true }).waitFor();
    const rows = await matrix.locator('tr.cost-item').count();
    if (rows < 1) throw new Error('Expected per-BOM-row comparison');`)
  check(true, 'per-BOM-row comparison has material, labor and outsource columns')

  check(!calculated.includes('combobox "材料价格口径"') && calculated.includes('材料采购成本（专票扣税、普票全额）'), 'material purchase cost basis is fixed');

  cli('fill', refFor(calculated, /textbox "核价日期" \[ref=([a-zA-Z0-9]+)\]/), '2026-10-15')
  runCode(`if (await page.locator('.cost-result').count() !== 0) throw new Error('Date change retained old result');`)
  check(true, 'date change immediately clears prior result')
  const afterDate = snapshot()
  cli('click', refFor(afterDate, /button "开始试算" \[ref=([a-zA-Z0-9]+)\]/))
  calculated = waitForCost()
  check(calculated.includes('核价日期 2026-10-15'), 'new calculation uses requested date')

  const csvFile = path.join(artifacts, 'bom-cost-issues.csv')
  runCode(`const downloadPromise = page.waitForEvent('download');
    await page.getByRole('button', { name: '导出待补全清单', exact: true }).click();
    const download = await downloadPromise;
    await download.saveAs(${JSON.stringify(csvFile)});`)
  const csv = fs.readFileSync(csvFile, 'utf8')
  check(csv.includes('待补全事项') && csv.includes('2026-10-15') && csv.includes('采购成本') && csv.split('\n').length > 1, 'CSV download contains current issue rows and parameters')

  runCode(`await page.locator('.cost-panel').screenshot({ path: ${JSON.stringify(path.join(artifacts, 'bom-cost-desktop.png'))} });`)
  cli('resize', '390', '844')
  snapshot()
  runCode(`await page.getByRole('heading', { name: '单位成本试算', exact: true }).scrollIntoViewIfNeeded();
    const layout = await page.evaluate(() => ({ viewport: window.innerWidth, width: document.documentElement.scrollWidth }));
    if (layout.width > layout.viewport + 1) throw new Error('Mobile page overflows: ' + JSON.stringify(layout));
    await page.locator('.cost-panel').screenshot({ path: ${JSON.stringify(path.join(artifacts, 'bom-cost-mobile.png'))} });`)
  check(true, '390px mobile layout fits viewport')
  const finalSnapshot = snapshot()
  const detailsRef = refFor(finalSnapshot, /button "展开 [^\n]*行成本明细" \[ref=([a-zA-Z0-9]+)\]/)
  cli('click', detailsRef)
  const detailed = snapshot()
  check(detailed.includes('费用明细') && detailed.includes('收起 '), 'per-row cost details open on mobile')
  runCode(`const detailRow = page.locator('.cost-item').filter({ has: page.getByRole('button', { name: /展开 .*行成本明细/ }) });
    const count = await detailRow.count();
    for (let i = 0; i < count; i++) {
      const button = detailRow.nth(i).getByRole('button');
      await button.click();
      if (await page.getByRole('table', { name: '本行工序和取价明细', exact: true }).count()) break;
      await page.locator('.cost-item button[aria-expanded="true"]').last().click();
    }
    const table = page.getByRole('table', { name: '本行工序和取价明细', exact: true }).first();
    await table.getByRole('columnheader', { name: '单位工时（小时）', exact: true }).waitFor();
    await table.getByRole('columnheader', { name: '依据', exact: true }).waitFor();
    if (await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth + 1)) throw new Error('Expanded mobile row overflows page');`)
  check(true, 'expanded row retains hours, prices and sources without mobile page overflow')

  const consoleResult = cli('console', 'error')
  const logPath = consoleResult.match(/\(([^)]+\.log)\)/)?.[1]
  const log = logPath ? fs.readFileSync(path.resolve(outputRoot, logPath), 'utf8') : consoleResult
  const errors = log.split(/\r?\n/).filter(line => line.includes('[ERROR]') && !line.includes('/favicon.ico'))
  const expectedScopeUrls = ['overview/periods', 'overview/companies', 'inventory/warehouses', 'inventory/periods'].map(endpoint => `${frontend}/api/${endpoint}:0`)
  const expectedScopeErrors = errors.filter(line => line.includes('status of 403 (Forbidden) @ ') && expectedScopeUrls.some(url => line.endsWith(' @ ' + url)))
  const unexpectedErrors = errors.filter(line => !expectedScopeErrors.includes(line))
  fs.writeFileSync(path.join(artifacts, 'bom-cost-browser-checks.json'), JSON.stringify({ checked, consoleInspection: { passed: unexpectedErrors.length === 0, expectedScopeUrls }, consoleErrors: errors, expectedScopeErrors, unexpectedErrors, existingFavicon404: log.includes('/favicon.ico'), screenshots: ['bom-cost-desktop.png', 'bom-cost-mobile.png'] }, null, 2))
  assert.deepEqual(unexpectedErrors, [], 'no unexpected BOM or UI console errors')
  check(true, 'no BOM or UI console errors; restricted account app-shell 403 responses recorded')
  if (expectedScopeErrors.length) console.log(`NOTE ${expectedScopeErrors.length} app-shell filter requests returned 403 for the detailview-only account; recorded in browser report`)
} finally {
  if (loginHeaders) {
    const response = await fetch(backend + '/auth/logout', { method: 'POST', headers: loginHeaders, signal: AbortSignal.timeout(30000) })
    if (response.status !== 200) console.error('Temporary test session logout failed; runner must remove it')
  }
  if (opened) {
    try { cli('close') } finally { cli('delete-data') }
  }
  if (!path.resolve(temporary).startsWith(path.resolve(os.tmpdir()) + path.sep) || !path.basename(temporary).startsWith('bom-cost-browser-')) throw new Error('Unexpected cleanup path')
  fs.rmSync(temporary, { recursive: true, force: true })
}
console.log(`${checked.length} browser checks passed; screenshots and CSV saved under ${artifacts}`)
