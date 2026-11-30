import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const project = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const outputRoot = path.resolve(project, '..', 'outputs/bom-cost-results')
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
  snapshot(cli('open',frontend+'/?m=bom'));opened=true
  cli('state-load',process.env.FINANCE_BROWSER_STATE)
  snapshot(cli('goto',frontend+'/?m=bom'))
  runCode("await page.getByRole('heading',{name:'BOM 版本库',exact:false}).waitFor({timeout:30000});")
  let loaded=snapshot()
  cli('click',refFor(loaded,/button "查看 \/ 试算" \[ref=([a-zA-Z0-9]+)\]/))
  loaded=snapshot()
  cli('click',refFor(loaded,/button "开始试算" \[ref=([a-zA-Z0-9]+)\]/))
  runCode("await page.getByRole('tab',{name:'成本计算结果',exact:true}).waitFor({timeout:60000});const total=await page.locator('.result-summary strong').innerText();if(!/[0-9]/.test(total))throw new Error('Partial costs must display a numeric total');")
  check(true,'calculation displays a numeric known or complete total')
  loaded=snapshot()
  check(loaded.includes('BOM层级成本计算结果'),'hierarchical cost result table visible')
  check(loaded.includes('阶次')&&loaded.includes('组成用量')&&loaded.includes('委外加工成本'),'requested result columns visible')
  check(loaded.includes('单个合计')&&loaded.includes('组成成本'),'single and composition costs have separate columns')
  runCode("const rows=await page.locator('.result-table tbody tr').all();let found=false;for(const row of rows){const cells=await row.locator(':scope > td').allTextContents();if(cells.length!==13||Number(cells[6])!==2)continue;const unit=Number(cells[10].split('已知金额')[0].replaceAll(',','').trim()),composition=Number(cells[11].replaceAll(',','').trim());if(!Number.isFinite(unit)||!Number.isFinite(composition))continue;if(Math.abs(unit*2-composition)>0.00001)throw new Error('Unit and composition amount mismatch');found=true;break;}if(!found)throw new Error('No quantity-two row checked');")
  check(true,'quantity-two row displays single cost separately from composition cost')
  check(!loaded.includes('制造费用')&&!loaded.includes('管理费用'),'manufacturing and management columns omitted')
  const named=['人工成本明细','委外加工成本明细','半成品成本明细','计算追溯明细']
  for(const name of named){
    loaded=snapshot()
    cli('click',refFor(loaded,new RegExp('tab "'+name+'" \\[ref=([a-zA-Z0-9]+)\\]')))
    const active=snapshot();check(new RegExp('tab "'+name+'"[^\\n]*\\[selected\\]').test(active),'tab '+name+' opens')
  }
  loaded=snapshot()
  cli('click',refFor(loaded,/tab "成本计算结果" \[ref=([a-zA-Z0-9]+)\]/))
  cli('resize','1600','1000')
  runCode("await page.locator('.cost-result').screenshot({path:"+JSON.stringify(path.join(artifacts,'cost-result-desktop.png'))+"});")
  cli('resize','390','844');snapshot()
  runCode("const size=await page.evaluate(()=>({width:document.documentElement.scrollWidth,viewport:window.innerWidth}));if(size.width>size.viewport+1)throw new Error('Mobile overflow '+JSON.stringify(size));await page.locator('.cost-result').screenshot({path:"+JSON.stringify(path.join(artifacts,'cost-result-mobile.png'))+"});")
  check(true,'cost results fit mobile viewport with table scrolling')
  fs.writeFileSync(path.join(artifacts,'browser-checks.json'),JSON.stringify({checked,committed:false},null,2))
} finally {if(opened){try{cli('close')}finally{cli('delete-data')}}}
console.log(checked.length+' cost-result browser checks passed')
