import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import vm from 'node:vm'

const source = readFileSync(new URL('../frontend/src/views/Inventory.vue', import.meta.url), 'utf8')
const row = { code: '00123', name: '零件,"测试"', type: '原材料', wh: '汇总', displayAge: '360日以上', displayQty: 2, displayAmt: 100, displayStandardAmt: null, displayDifference: null, costStatus: '缺少成本' }
let blob, download, clicks = 0
const context = {
  loading: { value: false }, staleRows: { value: Array.from({ length: 25 }, () => ({ ...row })) },
  unitLabel: () => '元', money: String, Blob,
  data: { value: { period: '2026-08' } }, props: { warehouse: 'all' },
  staleTypeFilter: { value: '原材料' }, staleWarehouseFilter: { value: 'all' }, staleAgeFilter: { value: '360+' },
  safeFilePart: (v, fallback) => v === 'all' ? fallback : v,
  URL: { createObjectURL: (value) => { blob = value; return 'blob:test' }, revokeObjectURL() {} },
  document: { body: { appendChild() {} }, createElement: () => ({ click() { clicks++; download = this.download }, remove() {} }) },
  setTimeout: (fn) => fn()
}
vm.createContext(context)
vm.runInContext(source.match(/function exportAgingDetails\(\) \{[\s\S]*?\n\}/)[0], context)
vm.runInContext('exportAgingDetails()', context)
const csv = await blob.text()
assert.equal(csv.split('\r\n').length, 26, '导出应包含全部 25 条，不能只取当前页')
assert.ok(csv.includes('"00123","零件,""测试"""'))
assert.ok(csv.includes('"100","","","缺少成本"'), '缺少成本必须留空')
assert.ok(download.includes('2026-08_原材料_全部仓库_360+'))
context.staleRows.value = [{ ...row, name: '=1+1', displayStandardAmt: 80, displayDifference: -20 }]
vm.runInContext('exportAgingDetails()', context)
assert.ok((await blob.text()).includes('"\'=1+1"'))
assert.ok((await blob.text()).includes('"-20"'), '负差额保持数值')
context.loading.value = true
vm.runInContext('exportAgingDetails()', context)
assert.equal(clicks, 2)
console.log('库龄导出检查通过')
