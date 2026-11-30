const costGroups = [
  { key: 'material', name: '材料', categories: ['材料成本'] },
  { key: 'labor', name: '人工', categories: ['机加人工', '包装人工', '人工待分类'] },
  { key: 'outsource', name: '委外', categories: ['委外加工'] }
]

const sum = values => Number(values.reduce((total, value) => total + (value ?? 0), 0).toFixed(6))
const applies = (issue, group) => issue.category === '全部' || group.categories.includes(issue.category)

export function buildCostView(cost, bomLines = []) {
  if (!cost) return { groups: [], rows: [] }
  const groups = costGroups.map(group => {
    const categories = cost.categories.filter(category => group.categories.includes(category.name))
    return { ...group, categories, knownAmount: sum(categories.map(category => category.knownAmount)),
      amount: categories.some(category => category.amount == null) ? null : sum(categories.map(category => category.amount)),
      pendingCount: cost.issues.filter(issue => applies(issue, group)).length }
  })
  // Keep repeated part numbers separate: each source BOM row has its own usage and costs.
  const rows = new Map()
  function rowFor(sourceRow, partNo, info = {}) {
    const key = `${sourceRow}:${partNo}`
    if (!rows.has(key)) rows.set(key, { key, sourceRow, partNo, name: '', level: 0, ...info, lines: [], issues: [] })
    return rows.get(key)
  }
  for (const line of bomLines) rowFor(line.sourceRow, line.partNo, { name: line.name, level: line.level })
  for (const line of cost.lines) rowFor(line.sourceRow, line.partNo, { name: line.name, level: line.level }).lines.push(line)
  for (const issue of cost.issues) rowFor(issue.row, issue.partNo).issues.push(issue)
  return { groups, rows: [...rows.values()].sort((a, b) => a.sourceRow - b.sourceRow).map(row => {
    const cells = costGroups.map(group => {
      const details = row.lines.filter(line => group.categories.includes(line.category))
      const pending = row.issues.filter(issue => applies(issue, group))
      const knownAmount = sum(details.map(line => line.amount))
      const incomplete = pending.length > 0 || details.some(line => line.amount == null)
      return { ...group, active: details.length > 0 || pending.length > 0, knownAmount,
        amount: incomplete ? null : knownAmount, pendingCount: pending.length }
    })
    const incomplete = row.issues.length > 0 || cells.some(cell => cell.amount == null)
    return { ...row, cells, knownAmount: sum(cells.map(cell => cell.knownAmount)),
      complete: !incomplete, hasDetails: row.lines.length > 0 || row.issues.length > 0 }
  }) }
}


export function buildCostResultView(cost, bomLines = []) {
  const view = buildCostView(cost, bomLines)
  const quantities = [], outsourceQuantities = []
  for (let i = 0; i < bomLines.length; i++) {
    const line = bomLines[i]
    quantities[i] = i === 0 ? 1 : (quantities[line.parent] ?? 0) * (line.quantity ?? 0)
    outsourceQuantities[i] = i === 0 ? 1 : (outsourceQuantities[line.parent] ?? 0) * (line.quantity ?? 0) * (1 + (line.lossPercent ?? 0) / 100)
  }
  const metadata = new Map(bomLines.map((line, index) => [`${line.sourceRow}:${line.partNo}`, { ...line, index }]))
  const rows = view.rows.map(row => {
    const info = metadata.get(row.key) || {}
    const parent = info.parent == null ? null : bomLines[info.parent]
    const raw = {}
    for (const line of row.lines) raw[line.category] = (raw[line.category] || 0) + (line.amount ?? 0)
    return { ...row, attribute: info.attribute || '', specification: info.specification || '', unit: info.unit || '',
      quantity: info.quantity, parentKey: parent ? `${parent.sourceRow}:${parent.partNo}` : null,
      raw, pendingCount: row.issues.length || row.lines.filter(line => line.amount == null).length, subtreeLines: row.lines.length, childCount: 0 }
  })
  const byKey = new Map(rows.map(row => [row.key, row]))
  for (let i = rows.length - 1; i >= 0; i--) {
    const row = rows[i], parent = byKey.get(row.parentKey)
    if (parent) {
      for (const [category, value] of Object.entries(row.raw)) parent.raw[category] = (parent.raw[category] || 0) + value
      parent.pendingCount += row.pendingCount
      parent.subtreeLines += row.subtreeLines
      parent.childCount++
    }
  }
  for (const row of rows) {
    row.aggregateCells = costGroups.map(group => ({ ...group,
      knownAmount: sum(group.categories.map(category => Number((row.raw[category] || 0).toFixed(6)))) }))
    row.aggregateTotal = sum(row.aggregateCells.map(cell => cell.knownAmount))
    const info = metadata.get(row.key)
    const normalQuantity = info ? quantities[info.index] : null
    const outsourceQuantity = info ? outsourceQuantities[info.index] : null
    row.compositionQuantity = row.level === 0 ? 1 : row.quantity
    const denominator = category => category === '委外加工' ? outsourceQuantity : normalQuantity
    const unitAmount = (amount, category) => amount == null || !(denominator(category) > 0) || !Number.isFinite(denominator(category)) ? null : amount / denominator(category)
    row.unitCells = costGroups.map(group => ({ ...group, knownAmount: normalQuantity > 0 && outsourceQuantity > 0
      ? sum(group.categories.map(category => Number(((unitAmount(row.raw[category] || 0, category)) ?? 0).toFixed(6)))) : null }))
    row.unitTotal = row.unitCells.some(cell => cell.knownAmount == null) ? null : sum(row.unitCells.map(cell => cell.knownAmount))
    const rawUnitTotal = row.unitTotal == null ? null : Object.entries(row.raw).reduce((total, [category, value]) => total + (unitAmount(value, category) ?? 0), 0)
    row.compositionCost = row.compositionQuantity === 0 ? 0 : rawUnitTotal == null ? null : Number((rawUnitTotal * row.compositionQuantity).toFixed(6))
    row.lines = row.lines.map(line => {
      const singleAmount = unitAmount(line.amount, line.category)
      return { ...line, compositionQuantity: row.compositionQuantity,
        singleQuantity: unitAmount(line.quantity, line.category), singleAmount,
        compositionCost: row.compositionQuantity === 0 ? 0 : singleAmount == null ? null : Number((singleAmount * row.compositionQuantity).toFixed(6)) }
    })
    row.subtreeComplete = row.pendingCount === 0 && row.unitTotal != null
  }
  return { ...view, rows }
}

export function buildLaborGroups(rows) {
  const labor = costGroups.find(group => group.key === 'labor')
  return rows.flatMap(row => {
    const lines = row.lines.filter(line => labor.categories.includes(line.category))
    const issues = row.issues.filter(issue => applies(issue, labor))
    if (!lines.length && !issues.length && !row.attribute.includes('自制')) return []
    const knownSum = key => lines.some(line => line[key] != null) ? sum(lines.map(line => line[key])) : null
    return [{ ...row, lines, issues, hours: knownSum('hours'), laborCost: knownSum('singleAmount'),
      laborCompositionCost: knownSum('compositionCost'),
      laborComplete: issues.length === 0 && lines.every(line => line.hours != null && line.singleAmount != null) }]
  })
}
