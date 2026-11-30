import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const project = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const outputRoot = path.resolve(project, '..', 'outputs/material-purchase-import')
const artifacts = path.join(outputRoot, 'output/playwright')
const frontend = 'http://127.0.0.1:5173'
const backend = 'http://127.0.0.1:5080/api'
for (const key of ['FINANCE_TEST_USER', 'FINANCE_TEST_PASSWORD']) if (!process.env[key]) throw new Error(`Missing ${key}`)
fs.mkdirSync(artifacts, { recursive: true })
const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'material-purchase-browser-'))
const session = 'material-purchase-' + Date.now()
const shell = path.join(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe')
const npx = 'D:/mgy/.tools/node-v22.18.0-win-x64/npx.cmd'
const checked = []
let loginHeaders
let opened = false
function check(value, name) { assert.ok(value, name); checked.push(name); console.log('PASS', name) }
function quote(value) { return "'" + String(value).replaceAll("'", "''") + "'" }
function cli(...args) {
  const command = '& ' + [npx, '--yes', '--package', '@playwright/cli', 'playwright-cli', '-s=' + session, ...args].map(quote).join(' ')
  // A CLI daemon can inherit pipe handles on Windows; files let its parent exit normally.
  const logFile = path.join(temporary, 'cli-output.txt')
  const descriptor = fs.openSync(logFile, 'w')
  try {
    execFileSync(shell, ['-NoProfile', '-NonInteractive', '-Command', command], { cwd: outputRoot, timeout: 45000, windowsHide: true, env: process.env, stdio: ['ignore', descriptor, descriptor] })
  } finally { fs.closeSync(descriptor) }
  const result = fs.readFileSync(logFile, 'utf8')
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

  check(loaded.includes('heading "材料进货价格"'), 'purchase import section visible')
  check(!loaded.includes('材料核价单 →'), 'quotation shortcut removed from BOM')
  runCode("await page.getByLabel('材料进货明细文件').setInputFiles(" + JSON.stringify(process.env.MATERIAL_PURCHASE_FILE) + ");")
  const chosen = snapshot()
  cli('click', refFor(chosen, /button "预检材料进货" \[ref=([a-zA-Z0-9]+)\]/))
  runCode("await page.locator('.import-result').waitFor({timeout:120000}); if (!(await page.locator('.import-result').innerText()).includes('预检通过')) throw new Error(await page.locator('.import-result').innerText());")
  const preview = snapshot()
  check(preview.includes('确认导入材料价格') && preview.includes('3218') && preview.includes('2553'), 'preview displays row and price-version counts with explicit confirm control')
  check(preview.includes('3087') && preview.includes('131'), 'invoice counts visible before committing')
  cli('resize','1440','1000')
  runCode("await page.locator('#material-purchases').screenshot({path:" + JSON.stringify(path.join(artifacts,'purchase-desktop.png')) + "});")
  cli('resize','390','844')
  snapshot()
  runCode("const layout=await page.evaluate(()=>({width:document.documentElement.scrollWidth,viewport:window.innerWidth})); if(layout.width>layout.viewport+1)throw new Error('Mobile overflow: '+JSON.stringify(layout));await page.locator('#material-purchases').screenshot({path:" + JSON.stringify(path.join(artifacts,'purchase-mobile.png')) + "});")
  check(true,'390px material import layout fits viewport')
  const selectedSnapshot=snapshot()
  cli('click',refFor(selectedSnapshot,/button "查看 \/ 试算" \[ref=([a-zA-Z0-9]+)\]/))
  const selected=snapshot()
  check(!selected.includes('combobox "材料价格口径"'),'manual tax selector removed')
  cli('click',refFor(selected,/button "开始试算" \[ref=([a-zA-Z0-9]+)\]/))
  const calculated=waitForCost()
  check(calculated.includes('材料采购成本（专票扣税、普票全额）'),'cost panel discloses purchase cost basis')
  fs.writeFileSync(path.join(artifacts,'purchase-browser-checks.json'),JSON.stringify({checked,committed:false},null,2))
} finally {
  if (loginHeaders) await fetch(backend+'/auth/logout',{method:'POST',headers:loginHeaders})
  if (opened) {try{cli('close')}finally{cli('delete-data')}}
  if(!path.resolve(temporary).startsWith(path.resolve(os.tmpdir())+path.sep)||!path.basename(temporary).startsWith('material-purchase-browser-'))throw new Error('Unexpected cleanup path')
  fs.rmSync(temporary,{recursive:true,force:true})
}
console.log(checked.length+' purchase browser checks passed; no purchase data committed')
