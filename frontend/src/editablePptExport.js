const PPT_WIDTH = 13.333
const PPT_HEIGHT = 7.5
const DEFAULT_FONT = 'Microsoft YaHei'

function clamp(value, min, max) {
  return Math.min(Math.max(value, min), max)
}

function cssColor(value) {
  if (!value || value === 'transparent' || value === 'none') return null
  const hex = value.match(/^#([\da-f]{3}|[\da-f]{6}|[\da-f]{8})$/i)
  if (hex) {
    let raw = hex[1]
    if (raw.length === 3) raw = raw.split('').map(char => char + char).join('')
    const alpha = raw.length === 8 ? parseInt(raw.slice(6), 16) / 255 : 1
    return { color: raw.slice(0, 6).toUpperCase(), transparency: Math.round((1 - alpha) * 100) }
  }
  const channels = value.match(/rgba?\(([^)]+)\)/i)?.[1]?.split(/[\s,/]+/).filter(Boolean).map(Number)
  if (!channels || channels.length < 3) return null
  const color = channels.slice(0, 3)
    .map(channel => clamp(Math.round(channel), 0, 255).toString(16).padStart(2, '0'))
    .join('')
    .toUpperCase()
  const alpha = channels.length > 3 ? clamp(channels[3], 0, 1) : 1
  return { color, transparency: Math.round((1 - alpha) * 100) }
}

function effectiveColor(element, property, stopElement) {
  let current = element
  while (current && current !== stopElement?.parentElement) {
    const color = cssColor(getComputedStyle(current)[property])
    if (color && color.transparency < 100) return color
    if (current === stopElement) break
    current = current.parentElement
  }
  return null
}

function fontFace(style) {
  const first = String(style.fontFamily || '').split(',')[0].replace(/["']/g, '').trim()
  return first && !['system-ui', 'sans-serif'].includes(first.toLowerCase()) ? first : DEFAULT_FONT
}

function fontWeight(style) {
  const weight = parseInt(style.fontWeight, 10)
  return Number.isFinite(weight) ? weight >= 600 : ['bold', 'bolder'].includes(style.fontWeight)
}

function boxOf(element, context, contentBox = false) {
  const rect = element.getBoundingClientRect()
  const root = context.rootRect
  const scaleX = PPT_WIDTH / root.width
  const scaleY = PPT_HEIGHT / root.height
  let left = rect.left
  let top = rect.top
  let width = rect.width
  let height = rect.height
  if (contentBox) {
    const style = getComputedStyle(element)
    const paddingLeft = parseFloat(style.paddingLeft) || 0
    const paddingRight = parseFloat(style.paddingRight) || 0
    const paddingTop = parseFloat(style.paddingTop) || 0
    const paddingBottom = parseFloat(style.paddingBottom) || 0
    left += paddingLeft * context.transformScale
    top += paddingTop * context.transformScale
    width -= (paddingLeft + paddingRight) * context.transformScale
    height -= (paddingTop + paddingBottom) * context.transformScale
  }
  const x = clamp((left - root.left) * scaleX, 0, PPT_WIDTH)
  const y = clamp((top - root.top) * scaleY, 0, PPT_HEIGHT)
  return {
    x,
    y,
    w: clamp(width * scaleX, 0, PPT_WIDTH - x),
    h: clamp(height * scaleY, 0, PPT_HEIGHT - y)
  }
}

function pointSize(pixelValue, context) {
  return pixelValue * context.transformScale * (PPT_WIDTH / context.rootRect.width) * 72
}

function isVisible(element, context) {
  const style = getComputedStyle(element)
  if (style.display === 'none' || style.visibility === 'hidden' || Number(style.opacity) === 0) return false
  const box = boxOf(element, context)
  return box.w > 0.002 && box.h > 0.002 && box.x < PPT_WIDTH && box.y < PPT_HEIGHT
}

function textTransform(text, transform) {
  if (transform === 'uppercase') return text.toUpperCase()
  if (transform === 'lowercase') return text.toLowerCase()
  if (transform === 'capitalize') return text.replace(/\b\p{L}/gu, char => char.toUpperCase())
  return text
}

function collectTextRuns(element, context) {
  const runs = []
  const visit = node => {
    if (node.nodeType === Node.TEXT_NODE) {
      const raw = node.nodeValue?.replace(/\s+/g, ' ') || ''
      if (!raw.trim()) return
      const style = getComputedStyle(node.parentElement)
      const color = cssColor(style.color) || { color: '202723', transparency: 0 }
      runs.push({
        text: textTransform(raw, style.textTransform),
        options: {
          bold: fontWeight(style),
          italic: style.fontStyle === 'italic',
          color: color.color,
          transparency: color.transparency,
          fontFace: fontFace(style),
          fontSize: clamp(pointSize(parseFloat(style.fontSize) || 16, context), 6, 60),
          lang: 'zh-CN'
        }
      })
      return
    }
    if (node.nodeType !== Node.ELEMENT_NODE) return
    if (node.tagName === 'BR') {
      runs.push({ text: '\n', options: { breakLine: true } })
      return
    }
    node.childNodes.forEach(visit)
  }
  element.childNodes.forEach(visit)
  if (runs.length) {
    runs[0].text = runs[0].text.replace(/^\s+/, '')
    runs[runs.length - 1].text = runs[runs.length - 1].text.replace(/\s+$/, '')
  }
  return runs.filter(run => run.text)
}

function isTextContainer(element) {
  if (['SCRIPT', 'STYLE', 'SVG', 'TABLE', 'THEAD', 'TBODY', 'TFOOT', 'TR', 'UL', 'OL'].includes(element.tagName)) return false
  const hasText = Array.from(element.childNodes).some(node => (
    node.nodeType === Node.TEXT_NODE && node.nodeValue?.trim()
  ))
  if (!hasText && !['P', 'H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'LI'].includes(element.tagName)) return false
  return Array.from(element.children).every(child => {
    const display = getComputedStyle(child).display
    return child.tagName === 'BR' || display === 'inline' || display === 'inline-block'
  })
}

function lineOptions(style, side, context) {
  const width = parseFloat(style[`border${side}Width`]) || 0
  const color = cssColor(style[`border${side}Color`])
  if (!color || width <= 0 || style[`border${side}Style`] === 'none') return null
  return {
    color: color.color,
    transparency: color.transparency,
    width: clamp(pointSize(width, context), 0.25, 6),
    dashType: style[`border${side}Style`] === 'dashed' ? 'dash' : 'solid'
  }
}

function addElementVisual(slide, pptx, element, context) {
  const style = getComputedStyle(element)
  const box = boxOf(element, context)
  const background = cssColor(style.backgroundColor)
  const opacity = clamp(Number(style.opacity) || 1, 0, 1)
  if (background && background.transparency < 100) {
    const radius = parseFloat(style.borderRadius) || 0
    const circular = radius >= Math.min(element.getBoundingClientRect().width, element.getBoundingClientRect().height) * 0.45
    slide.addShape(circular ? pptx.ShapeType.ellipse : pptx.ShapeType.rect, {
      ...box,
      fill: {
        color: background.color,
        transparency: clamp(background.transparency + Math.round((1 - opacity) * 100), 0, 100)
      },
      line: { color: background.color, transparency: 100 },
      objectName: `背景 ${++context.objectIndex}`
    })
  }

  const sides = {
    Top: [box.x, box.y, box.w, 0],
    Right: [box.x + box.w, box.y, 0, box.h],
    Bottom: [box.x, box.y + box.h, box.w, 0],
    Left: [box.x, box.y, 0, box.h]
  }
  Object.entries(sides).forEach(([side, [x, y, w, h]]) => {
    const line = lineOptions(style, side, context)
    if (!line) return
    slide.addShape(pptx.ShapeType.line, {
      x, y, w, h, line,
      objectName: `边框 ${++context.objectIndex}`
    })
  })
}

function textAlignment(style, element) {
  if (['center', 'right', 'justify'].includes(style.textAlign)) return style.textAlign
  if (style.display.includes('flex') && isTextContainer(element)) {
    if (style.justifyContent === 'center') return 'center'
    if (['flex-end', 'end'].includes(style.justifyContent)) return 'right'
  }
  return 'left'
}

function verticalAlignment(style) {
  if (style.display.includes('flex')) {
    if (style.alignItems === 'center') return 'middle'
    if (['flex-end', 'end'].includes(style.alignItems)) return 'bottom'
  }
  return 'top'
}

function addElementText(slide, element, context) {
  const runs = collectTextRuns(element, context)
  if (!runs.length) return
  const style = getComputedStyle(element)
  const box = boxOf(element, context, true)
  if (box.w < 0.01 || box.h < 0.01) return
  const fontSizePx = parseFloat(style.fontSize) || 16
  const lineHeightPx = parseFloat(style.lineHeight)
  const lineSpacingMultiple = Number.isFinite(lineHeightPx)
    ? clamp(lineHeightPx / fontSizePx, 0.8, 3)
    : undefined
  const letterSpacing = parseFloat(style.letterSpacing)
  slide.addText(runs, {
    ...box,
    margin: 0,
    align: textAlignment(style, element),
    valign: verticalAlignment(style),
    lineSpacingMultiple,
    charSpacing: Number.isFinite(letterSpacing) ? pointSize(letterSpacing, context) : undefined,
    breakLine: false,
    fit: 'shrink',
    wrap: !['nowrap', 'pre'].includes(style.whiteSpace),
    bullet: element.tagName === 'LI' ? { indent: 12 } : undefined,
    objectName: `文本 ${++context.objectIndex}`
  })
}

function cellBorders(style, context) {
  return ['Top', 'Right', 'Bottom', 'Left'].map(side => {
    const line = lineOptions(style, side, context)
    return line
      ? { type: line.dashType === 'dash' ? 'dash' : 'solid', color: line.color, pt: line.width }
      : { type: 'none', color: 'FFFFFF', pt: 0 }
  })
}

function addTable(slide, table, context) {
  const rows = Array.from(table.rows)
  if (!rows.length) return
  const tableBox = boxOf(table, context)
  const matrix = rows.map(row => Array.from(row.cells).map(cell => {
    const style = getComputedStyle(cell)
    const color = cssColor(style.color) || { color: '202723' }
    const fill = effectiveColor(cell, 'backgroundColor', table)
    const padding = ['Top', 'Right', 'Bottom', 'Left'].map(side => (
      pointSize(parseFloat(style[`padding${side}`]) || 0, context)
    ))
    return {
      text: cell.innerText.trim(),
      options: {
        bold: fontWeight(style),
        color: color.color,
        fontFace: fontFace(style),
        fontSize: clamp(pointSize(parseFloat(style.fontSize) || 14, context), 6, 40),
        align: ['center', 'right', 'justify'].includes(style.textAlign) ? style.textAlign : 'left',
        valign: 'middle',
        margin: padding,
        fill: fill ? { color: fill.color, transparency: fill.transparency } : { color: 'FFFFFF', transparency: 100 },
        border: cellBorders(style, context),
        colspan: cell.colSpan > 1 ? cell.colSpan : undefined,
        rowspan: cell.rowSpan > 1 ? cell.rowSpan : undefined,
        lang: 'zh-CN'
      }
    }
  }))
  const firstRowCells = Array.from(rows[0].cells)
  const colW = firstRowCells.map(cell => boxOf(cell, context).w / Math.max(cell.colSpan, 1))
  const rowH = rows.map(row => boxOf(row, context).h)
  slide.addTable(matrix, {
    ...tableBox,
    colW,
    rowH,
    autoPage: false,
    margin: 0,
    border: { type: 'none', color: 'FFFFFF', pt: 0 },
    objectName: `表格 ${++context.objectIndex}`
  })
}

function svgDataUri(svg) {
  const clone = svg.cloneNode(true)
  const sourceElements = [svg, ...svg.querySelectorAll('*')]
  const cloneElements = [clone, ...clone.querySelectorAll('*')]
  sourceElements.forEach((source, index) => {
    const target = cloneElements[index]
    const style = getComputedStyle(source)
    ;['fill', 'stroke', 'strokeWidth', 'opacity', 'fontFamily', 'fontSize', 'fontWeight'].forEach(property => {
      const value = style[property]
      if (value && value !== 'none' && value !== 'normal') target.style[property] = value
    })
  })
  clone.setAttribute('xmlns', 'http://www.w3.org/2000/svg')
  const xml = new XMLSerializer().serializeToString(clone)
  const bytes = new TextEncoder().encode(xml)
  let binary = ''
  for (let index = 0; index < bytes.length; index += 8192) {
    binary += String.fromCharCode(...bytes.subarray(index, index + 8192))
  }
  return `data:image/svg+xml;base64,${btoa(binary)}`
}

function addSvg(slide, svg, context) {
  slide.addImage({
    data: svgDataUri(svg),
    ...boxOf(svg, context),
    objectName: `SVG 图形 ${++context.objectIndex}`
  })
}

function addDomElement(slide, pptx, element, context) {
  if (!isVisible(element, context)) return
  if (element.tagName === 'TABLE') {
    addTable(slide, element, context)
    return
  }
  if (element.tagName === 'SVG') {
    addSvg(slide, element, context)
    return
  }
  addElementVisual(slide, pptx, element, context)
  if (isTextContainer(element)) {
    addElementText(slide, element, context)
    return
  }
  Array.from(element.children).forEach(child => addDomElement(slide, pptx, child, context))
}

export async function downloadEditablePpt(nodes, fileName, onProgress) {
  const { default: PptxGenJS } = await import('pptxgenjs')
  const pptx = new PptxGenJS()
  pptx.layout = 'LAYOUT_WIDE'
  pptx.author = '蘑菇云经营分析系统'
  pptx.company = '蘑菇云'
  pptx.subject = '经营分析报告'
  pptx.title = fileName
  pptx.theme = {
    headFontFace: DEFAULT_FONT,
    bodyFontFace: DEFAULT_FONT,
    lang: 'zh-CN'
  }

  const roots = Array.from(nodes)
  let addedSlides = 0
  for (let index = 0; index < roots.length; index += 1) {
    const root = roots[index]
    const slideElement = root.querySelector(':scope > .slide') || root.firstElementChild
    if (!slideElement) continue
    const rootRect = root.getBoundingClientRect()
    const slideRect = slideElement.getBoundingClientRect()
    const context = {
      rootRect,
      transformScale: slideRect.width / Math.max(slideElement.offsetWidth || rootRect.width, 1),
      objectIndex: 0
    }
    const slide = pptx.addSlide()
    addedSlides += 1
    const background = cssColor(getComputedStyle(slideElement).backgroundColor) || { color: 'FBFAF6' }
    slide.background = { color: background.color }
    Array.from(slideElement.children).forEach(child => addDomElement(slide, pptx, child, context))
    onProgress?.(index + 1, roots.length)
  }

  if (!addedSlides) throw new Error('当前预览中没有可导出的幻灯片')
  await pptx.writeFile({ fileName: `${fileName}.pptx`, compression: true })
}
