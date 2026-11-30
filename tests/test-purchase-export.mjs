import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import vm from 'node:vm'
const source = readFileSync(new URL('../frontend/src/views/PurchaseAnalysis.vue', import.meta.url), 'utf8')
let blob, name, clicks = 0
const row = { itemCode: '00123', itemName: '零件,"测试"', specification: '=1+1', unit: '个', currentMonth: '2026-08', previousMonth: '2026-07', currentQuantity: 10, previousQuantity: 20, currentPrice: 8, previousPrice: 10, changeRate: -0.2, priceImpact: -20, previousSupplierCount: 1, currentSupplierCount: 2, supplierCode: 'S01', supplierName: '供应商' }
const c = { computed: fn => ({ get value() { return fn() } }), loading: { value: false }, priceView: { value: 'item' }, data: { value: { itemPriceChanges: Array.from({ length: 25 }, (_, i) => ({ ...row, currentPrice: i, itemName: i === 24 ? '排除项' : row.itemName })), supplierItemPriceChanges: [row] } }, search: { value: '' }, priceItemSearch: { value: '零件' }, priceSupplierSearch: { value: '' }, priceDirection: { value: 'down' }, priceMinChange: { value: '0.1' }, priceSort: { value: 'currentPriceDesc' }, props: { period: '2026-06,2026-07,2026-08', unit: 'yuan' }, amountUnit: () => c.props.unit === 'yuan' ? '元' : '万元', moneyScale: unit => unit === 'yuan' ? 1 : 10000, safePart: String, Blob, URL: { createObjectURL(v) { blob = v; return 'blob:test' }, revokeObjectURL() {} }, document: { body: { appendChild() {} }, createElement() { return { click() { clicks++; name = this.download }, remove() {} } } }, setTimeout: fn => fn() }
vm.createContext(c)
vm.runInContext(source.match(/const priceRows = computed\([\s\S]*?\nconst filteredSuppliers/)[0].replace(/\nconst filteredSuppliers$/, '') + '\n' + source.match(/const filteredPriceRows = computed\([\s\S]*?\n\}\)/)[0] + '\n' + source.match(/function exportCurrentPrices\(\) \{[\s\S]*?\n\}/)[0], c)
const run = async () => { vm.runInContext('exportCurrentPrices()', c); return blob.text() }
let csv = await run()
assert.equal(csv.split('\r\n').length, 25, '筛选后全部24条，包含所有分页')
assert.ok(csv.split('\r\n')[1].includes('"23"'), '按当前价格降序导出')
assert.ok(csv.includes('"00123","零件,""测试""","\'=1+1"'))
assert.ok(csv.includes('"-20%","-20","1","2"'))
assert.ok(name.includes('品号整体'))
assert.deepEqual(Array.from(new Uint8Array(await blob.arrayBuffer()).slice(0, 3)), [239, 187, 191])
c.priceView.value = 'supplier'
c.props.unit = 'wan'
csv = await run()
assert.ok(csv.includes('供应商编号') && csv.includes('"S01","供应商"'))
assert.ok(csv.includes('价格影响额(万元)') && csv.includes('"-0"') === false)
assert.ok(!csv.includes('上期供应商数'))
assert.ok(name.includes('同供应商'))
c.priceSupplierSearch.value = '不存在'
await run()
assert.equal(clicks, 2, '无筛选结果时不下载')
c.priceSupplierSearch.value = ''
c.loading.value = true
await run()
assert.equal(clicks, 2, '加载期间不下载旧数据')
console.log('采购当前明细导出测试通过：两种视图、筛选排序、跨页、单位、CSV转义、空结果和加载状态')
