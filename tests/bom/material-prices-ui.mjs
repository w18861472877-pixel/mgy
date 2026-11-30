import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const project = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const outputRoot = path.resolve(project, '..', 'outputs/material-price-library')
const artifacts = path.join(outputRoot, 'output/playwright')
const frontend = 'http://127.0.0.1:5173'
if (!process.env.FINANCE_BROWSER_STATE) throw new Error('Missing FINANCE_BROWSER_STATE')
fs.mkdirSync(artifacts, { recursive: true })
const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'material-purchase-browser-'))
const session = 'material-purchase-' + Date.now()
const shell = path.join(process.env.SystemRoot || 'C:/Windows', 'System32/WindowsPowerShell/v1.0/powershell.exe')
const npx = 'D:/mgy/.tools/node-v22.18.0-win-x64/npx.cmd'
const checked = []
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
try {
  const initial=snapshot(cli('open', frontend+'/?m=bom'))
  opened=true
  check(initial.includes('heading "登录"'),'isolated browser starts without session')
  cli('state-load',process.env.FINANCE_BROWSER_STATE)
  snapshot(cli('goto',frontend+'/?m=bom'))
  runCode("await page.getByRole('heading',{name:'基础数据维护',exact:true}).waitFor({timeout:30000});")
  let loaded=snapshot()
  check(!loaded.includes('heading "材料进货价格"'),'BOM does not contain material import panel')
  check(loaded.includes('button "材料进货单价'),'BOM basic maintenance has material shortcut')
  check(loaded.includes('数据导入导出'),'data import/export navigation group visible')
  cli('click',refFor(loaded,/button "材料进货单价[^\n]*\[ref=([a-zA-Z0-9]+)\]/))
  runCode("await page.getByRole('heading',{name:'维度表库',exact:true}).waitFor({timeout:30000});")
  loaded=snapshot()
  check(loaded.includes('heading "材料进货价格"') && loaded.includes('combobox "材料单价导入方式"'),'shortcut opens material manager inside dimension library')
  runCode("if(await page.locator('.navtxt').filter({hasText:'材料进货单价'}).count())throw new Error('Standalone navigation still present');if(!(await page.locator('.detail-table-item.on').innerText()).includes('材料进货单价'))throw new Error('Dimension material not selected');")
  check(true,'material lives under dimension library without standalone navigation')
  check(loaded.includes('导出查询结果') && loaded.includes('搜索材料价格'),'search and export controls visible')
  check(loaded.includes('追加（保留历史）') && loaded.includes('覆盖文件内材料的全部模板版本'),'append and replace options available')
  const queryRef=refFor(loaded,/textbox "搜索材料价格" \[ref=([a-zA-Z0-9]+)\]/)
  cli('fill',queryRef,'DEPLOY-UI-NO-MATCH')
  loaded=snapshot()
  cli('click',refFor(loaded,/button "查询材料价格" \[ref=([a-zA-Z0-9]+)\]/))
  runCode("await page.getByText('暂无匹配的进货价格。',{exact:true}).waitFor();if(!(await page.getByRole('link',{name:'导出查询结果'}).getAttribute('href')).includes('DEPLOY-UI-NO-MATCH'))throw new Error('Export filter missing');")
  check(true,'material search updates result and export filter')
  cli('resize','1440','1000')
  runCode("await page.locator('.detail-page').screenshot({path:"+JSON.stringify(path.join(artifacts,'material-desktop.png'))+"});")
  cli('resize','390','844')
  snapshot()
  runCode("const size=await page.evaluate(()=>({width:document.documentElement.scrollWidth,viewport:window.innerWidth}));if(size.width>size.viewport+1)throw new Error('Mobile overflow '+JSON.stringify(size));await page.locator('.detail-page').screenshot({path:"+JSON.stringify(path.join(artifacts,'material-mobile.png'))+"});")
  check(true,'material page fits 390px viewport')
  fs.writeFileSync(path.join(artifacts,'browser-checks.json'),JSON.stringify({checked,committed:false},null,2))
} finally {
  if(opened){try{cli('close')}finally{cli('delete-data')}}
}
console.log(checked.length+' material library browser checks passed')
