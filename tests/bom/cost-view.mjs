import assert from 'node:assert/strict'
import { buildCostView } from '../../frontend/src/bomCostView.js'

const bom = [
  { sourceRow: 1, partNo: 'ROOT', name: '主件', level: 0 },
  { sourceRow: 2, partNo: 'REPEAT', name: '重复品号', level: 1 },
  { sourceRow: 3, partNo: 'REPEAT', name: '重复品号', level: 2 },
  { sourceRow: 4, partNo: 'ZERO', name: '零数量', level: 1 }
]
const data = {
  categories: [
    { name: '材料成本', amount: null, knownAmount: 0 },
    { name: '机加人工', amount: null, knownAmount: 0.1 },
    { name: '包装人工', amount: null, knownAmount: 0.2 },
    { name: '委外加工', amount: null, knownAmount: 8 }
  ],
  lines: [
    { sourceRow: 2, partNo: 'REPEAT', category: '材料成本', amount: 0 },
    { sourceRow: 2, partNo: 'REPEAT', category: '机加人工', amount: 0.1 },
    { sourceRow: 2, partNo: 'REPEAT', category: '包装人工', amount: 0.2 },
    { sourceRow: 2, partNo: 'REPEAT', category: '委外加工', amount: 8 },
    { sourceRow: 3, partNo: 'REPEAT', category: '材料成本', amount: null },
    { sourceRow: 3, partNo: 'REPEAT', category: '人工待分类', amount: null }
  ],
  issues: [
    { row: 1, partNo: 'ROOT', category: '全部', code: 'ROUTE_MISSING' },
    { row: 3, partNo: 'REPEAT', category: '材料成本', code: 'MATERIAL_PRICE_MISSING' },
    { row: 3, partNo: 'REPEAT', category: '人工待分类', code: 'LABOR_CATEGORY' }
  ]
}
const view = buildCostView(data, bom)
assert.deepEqual(view.groups.map(g => g.name), ['材料', '人工', '委外'])
assert.equal(view.groups[1].knownAmount, 0.3, 'labor merges machine and packaging without floating-point noise')
assert.equal(view.groups[1].amount, null, 'known labor subtotal must not become a complete amount')
assert.equal(view.groups[1].pendingCount, 2, 'shared and unclassified issues counted once each')
assert.equal(view.rows.length, 4, 'repeated parts and rows with no cost entries retain their BOM positions')
const first = view.rows[1]
assert.deepEqual(first.cells.map(c => c.amount), [0, 0.3, 8])
assert.equal(first.knownAmount, 8.3)
assert.equal(first.complete, true)
assert.equal(first.cells[0].active, true, 'an explicit zero price is still a priced material')
const second = view.rows[2]
assert.equal(second.cells[0].amount, null)
assert.equal(second.cells[1].amount, null)
assert.equal(second.cells[2].active, false, 'unclassified labor must not mark outsourcing pending')
assert.equal(second.complete, false)
assert.notEqual(first.key, second.key)
assert.deepEqual(view.rows[0].cells.map(c => c.amount), [null, null, null], 'route issue applies to all three columns')
assert.equal(view.rows[0].hasDetails, true, 'issue-only root row can be expanded')
assert.equal(view.rows[3].hasDetails, false)
assert.ok(view.rows[3].cells.every(c => !c.active), 'no cost entry is distinguishable from a priced zero')
assert.equal(data.lines.length, 6, 'presentation does not mutate API data')
assert.deepEqual(buildCostView(null), { groups: [], rows: [] })
const complete = buildCostView({ categories: data.categories.map(c => ({ ...c, amount: c.knownAmount })), lines: data.lines.slice(0, 4), issues: [] })
assert.equal(complete.groups[1].amount, 0.3)
assert.equal(complete.rows.length, 1, 'cost lines remain readable while structure loads')
assert.equal(complete.rows[0].knownAmount, 8.3)
console.log('BOM three-column view checks passed: labor merging, repeated rows, zero/missing amounts, and issue-only rows.')
