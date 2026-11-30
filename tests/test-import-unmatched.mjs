import assert from 'node:assert/strict'
import fs from 'node:fs'
import vm from 'node:vm'
import path from 'node:path'
const root = process.argv[2] || path.resolve(import.meta.dirname, '..')
const source = fs.readFileSync(path.join(root, 'frontend/src/views/DetailQuery.vue'), 'utf8')
const script = source.match(/<script setup>([\s\S]*?)<\/script>/)[1].replace(/^import .*$/gm, '')
let blob, filename, response, failed = false
const watches = []
const context = vm.createContext({
  ref: value => ({ value }), computed: getter => ({ get value() { return getter() } }),
  defineProps: () => ({ period: 'all', company: 'all', user: {} }), defineEmits: () => () => {},
  watch: (source, callback) => watches.push(callback), onMounted: () => {},
  Blob, URL: { createObjectURL: value => { blob = value; return 'blob:test' }, revokeObjectURL() {} },
  document: { createElement: () => ({ click() { filename = this.download }, remove() {} }), body: { appendChild() {} } },
  setTimeout: fn => fn(), window: { confirm: () => true },
  importDetailTable: async () => { if (failed) throw { response: { data: response } }; return response },
  getDetailTables: async () => [], getDetailPreview: async () => ({})
})
vm.runInContext(script, context)
const run = code => vm.runInContext(code, context)
run(`selectedTable.value = 'fact_inventory_aging'; importFile.value = { name: 'aging.csv' }`)
failed = true
response = { message: '未匹配', unmatchedRows: Array.from({ length: 12 }, (_, i) => ({ 品号: `00${i}`, 品名: '含逗号,和"引号"\n换行', 未匹配原因: '缺少品号' })) }
await run('importCsv()')
assert.equal(run('importUnmatchedRows.value.length'), 12)
run('exportImportUnmatched()')
const csv = await blob.text()
assert.equal(new Uint8Array(await blob.arrayBuffer())[0], 239, 'UTF-8 BOM')
assert.ok(csv.includes('0011'), 'all twelve rows, no sample truncation')
assert.ok(csv.includes('"含逗号,和""引号""\n换行"'))
assert.ok(filename.includes('未匹配数据清单'))
response = { message: '其他校验错误' }
await run('importCsv()')
assert.equal(run('importUnmatchedRows.value.length'), 0, 'clear stale report on retry')
failed = false
response = { requiresConfirmation: true, unmatchedRows: [{ SKU: 'A', 未匹配原因: '未匹配基准价' }] }
await run('importCsv()')
assert.equal(run('importUnmatchedRows.value.length'), 1, 'nonblocking preview report')
run(`onImportFileChange({ target: { files: [{ name: 'new.csv' }] } })`)
assert.equal(run('importUnmatchedRows.value.length'), 0)
await run('importCsv()')
run(`selectTable('dim_item_master')`)
assert.equal(run('importUnmatchedRows.value.length'), 0)
console.log('PASS: full CSV export, BOM/quoting, failed retry, preview and reset states')
