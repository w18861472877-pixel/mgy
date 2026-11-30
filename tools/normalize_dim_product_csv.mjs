import { readFileSync, writeFileSync } from 'node:fs'

const [inputPath, outputPath] = process.argv.slice(2)
if (!inputPath || !outputPath) {
  throw new Error('用法：node normalize_dim_product_csv.mjs <输入CSV> <输出CSV>')
}

const bytes = readFileSync(inputPath)
let sourceEncoding = 'UTF-8'
let text
try {
  text = new TextDecoder('utf-8', { fatal: true }).decode(bytes)
} catch {
  sourceEncoding = 'GB18030'
  text = new TextDecoder('gb18030').decode(bytes)
}

const outputColumns = ['SKU', 'SKU2', '品号', '中文名', '产品类别', '品类']
const legacyColumns = ['SKU', 'SKU2', '品号', '中文名', '未税单价', '易飞含税价', '产品类别']
function decodeLooseCell(value) {
  const cell = String(value ?? '')
  return cell.length >= 2 && cell.startsWith('"') && cell.endsWith('"')
    ? cell.slice(1, -1).replace(/""/g, '"')
    : cell
}

function csvCell(value) {
  const cell = String(value ?? '')
  return /[",\r\n]/.test(cell) ? `"${cell.replace(/"/g, '""')}"` : cell
}

function isPriceCell(value) {
  const cell = decodeLooseCell(value).trim()
  return !cell || /^[-+]?(?:\d+(?:\.\d*)?|\.\d+)$/.test(cell)
}

function isLooseFieldComplete(value) {
  const cell = String(value ?? '').trim()
  return !cell.startsWith('"') || (cell.length >= 2 && cell.endsWith('"'))
}

function isRecordStart(line) {
  const parts = line.split(',')
  return parts.length >= 4 && parts.slice(0, 2).every(value => {
    const cell = decodeLooseCell(value).trim()
    return cell && !/[\s"]/u.test(cell)
  })
}

// WPS may leave inch marks as bare quotes, while legitimate product names may
// contain quoted line breaks. Record boundaries are therefore detected from the
// fixed schema: three identifiers at the front and two prices + category at the end.
function parseLooseRecords(source) {
  const lines = source.replace(/\r\n?/g, '\n').split('\n')
  const firstContentLine = lines.findIndex(line => line.trim())
  if (firstContentLine < 0) return []
  const records = [{ line: firstContentLine + 1, cells: lines[firstContentLine].split(',') }]
  let buffer = ''
  let rowStart = firstContentLine + 2

  for (let index = firstContentLine + 1; index < lines.length; index++) {
    const physicalLine = lines[index]
    if (!buffer && !physicalLine.trim()) continue
    if (buffer && physicalLine.trim() && isRecordStart(physicalLine)) {
      throw new Error(`第 ${rowStart} 行记录缺少有效的价格尾列，无法在第 ${index + 1} 行新 SKU 前闭合`)
    }
    if (!buffer) rowStart = index + 1
    buffer += (buffer ? '\n' : '') + physicalLine
    const parts = buffer.split(',')
    if (parts.length >= legacyColumns.length
      && parts.slice(0, 2).every(value => decodeLooseCell(value).trim())
      && isPriceCell(parts.at(-3))
      && isPriceCell(parts.at(-2))
      && isLooseFieldComplete(parts.at(-1))) {
      records.push({ line: rowStart, cells: parts })
      buffer = ''
    }
  }
  if (buffer.trim()) throw new Error(`第 ${rowStart} 行记录缺少有效的价格尾列，文件末尾无法闭合`)
  return records
}

const records = parseLooseRecords(text)
if (!records.length) throw new Error('CSV 内容为空')
const header = records[0].cells.map(decodeLooseCell)
header[0] = header[0].replace(/^\uFEFF/, '')
if (JSON.stringify(header) !== JSON.stringify(legacyColumns)) {
  throw new Error(`该修复工具用于旧版 7 列 WPS 文件，表头应为：${legacyColumns.join('、')}`)
}

const output = [outputColumns.map(csvCell).join(',')]
let rows = 0
let repairedRows = 0
for (const record of records.slice(1)) {
  const parts = record.cells
  if (parts.length < legacyColumns.length) {
    throw new Error(`第 ${record.line} 行只有 ${parts.length} 列，无法恢复为旧版 ${legacyColumns.length} 列`)
  }
  if (parts.length > legacyColumns.length || parts.some(value => value.includes('"') || value.includes('\n'))) repairedRows++
  const row = [
    decodeLooseCell(parts[0]),
    decodeLooseCell(parts[1]),
    decodeLooseCell(parts[2]),
    decodeLooseCell(parts.slice(3, parts.length - 3).join(',')),
    decodeLooseCell(parts.at(-1)),
    ''
  ]
  output.push(row.map(csvCell).join(','))
  rows++
}
if (!rows) throw new Error('CSV 没有数据行')

writeFileSync(outputPath, '\uFEFF' + output.join('\r\n') + '\r\n', 'utf8')
console.log(JSON.stringify({ inputPath, outputPath, sourceEncoding, rows, repairedRows, ignoredLegacyPriceColumns: true }, null, 2))
