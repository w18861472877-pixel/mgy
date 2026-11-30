import assert from 'node:assert/strict'
import { buildCostResultView, buildLaborGroups } from '../../frontend/src/bomCostView.js'

const bom = [
  { sourceRow: 1, partNo: 'ROOT', name: '主件', level: 0, parent: null, attribute: '自制件', quantity: 1 },
  { sourceRow: 2, partNo: 'SKU', name: '零件', level: 1, parent: 0, attribute: '自制件', quantity: 2 },
  { sourceRow: 3, partNo: 'SKU', name: '重复零件', level: 1, parent: 0, attribute: '自制件', quantity: 1 },
  { sourceRow: 4, partNo: 'M', name: '采购件', level: 1, parent: 0, attribute: '采购件', quantity: 1 }
]
const cost = { categories: [], lines: [
  { sourceRow: 2, partNo: 'SKU', category: '机加人工', process: '切割', hours: 0.025, amount: 2 },
  { sourceRow: 2, partNo: 'SKU', category: '包装人工', process: '包装', hours: 0.006667, amount: 0.56 },
  { sourceRow: 2, partNo: 'SKU', category: '委外加工', amount: 50 },
  { sourceRow: 3, partNo: 'SKU', category: '人工待分类', hours: 0.1, amount: null },
  { sourceRow: 3, partNo: 'SKU', category: '机加人工', hours: null, amount: null }
], issues: [
  { row: 1, partNo: 'ROOT', category: '全部', code: 'ROUTE_MISSING' },
  { row: 3, partNo: 'SKU', category: '人工待分类', code: 'LABOR_CATEGORY' }
] }
const before = JSON.stringify({ cost, bom })
const groups = buildLaborGroups(buildCostResultView(cost, bom).rows)
assert.equal(groups.length, 3, 'include self-made rows without hours, omit unrelated purchased rows')
assert.notEqual(groups[1].key, groups[2].key, 'repeated SKUs remain separate BOM occurrences')
assert.equal(groups[1].lines.length, 2, 'labor combines machine and packaging, excluding outsourcing')
assert.equal(groups[1].hours, 0.031667, 'unit hours sum without multiplying composition quantity')
assert.equal(groups[1].laborCost, 1.28, 'single labor cost removes ancestor and composition quantities')
assert.equal(groups[1].laborCompositionCost, 2.56, 'composition cost is separate')
assert.equal(groups[1].laborComplete, true)
assert.equal(groups[0].hours, null, 'no hours must not become zero or include child hours')
assert.equal(groups[0].laborCost, null, 'no labor must not become zero or include child labor')
assert.equal(groups[0].laborComplete, false)
assert.equal(groups[2].hours, 0.1, 'partial hours retain their known subtotal')
assert.equal(groups[2].laborCost, null, 'missing rates must not fabricate a zero cost')
assert.equal(groups[2].laborComplete, false)
const zero = buildLaborGroups([{ ...groups[1], lines: [{ category: '机加人工', hours: 0, singleAmount: 0, compositionCost: 0 }], issues: [] }])[0]
assert.equal(zero.hours, 0, 'explicit zero hours are valid')
assert.equal(zero.laborCost, 0, 'explicit zero price is valid')
assert.equal(zero.laborComplete, true)
assert.equal(JSON.stringify({ cost, bom }), before, 'summary does not mutate API data or BOM rows')
console.log('Labor summary checks passed: unit/composition totals, repeated SKUs, missing values, and explicit zeros.')
