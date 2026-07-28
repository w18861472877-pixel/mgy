import DOMPurify from 'dompurify'

// 研报 HTML 的统一清洗与拆页逻辑。
// 预览页、报告中心和打印导出必须共用，避免同一份研报在不同入口产生不同结果。
const ALLOWED_TAGS = [
  'section', 'article', 'div', 'header', 'footer', 'main', 'aside', 'nav',
  'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'p', 'span', 'strong', 'b', 'em', 'i',
  'small', 'mark', 'sub', 'sup', 'br', 'hr', 'blockquote', 'pre', 'code',
  'ul', 'ol', 'li', 'dl', 'dt', 'dd',
  'table', 'caption', 'colgroup', 'col', 'thead', 'tbody', 'tfoot', 'tr', 'th', 'td',
  'a',
  // 仅保留不具备加载外部资源能力的基础 SVG 图形。
  'svg', 'g', 'path', 'line', 'polyline', 'polygon', 'circle', 'ellipse', 'rect', 'text', 'tspan'
]

const ALLOWED_ATTR = [
  'class', 'id', 'style', 'title', 'role',
  'href', 'target', 'rel',
  'colspan', 'rowspan', 'scope', 'headers', 'abbr', 'start', 'type',
  'viewbox', 'preserveaspectratio',
  'd', 'points', 'x', 'y', 'x1', 'y1', 'x2', 'y2', 'cx', 'cy', 'r', 'rx', 'ry',
  'width', 'height', 'fill', 'fill-opacity', 'stroke', 'stroke-width',
  'stroke-linecap', 'stroke-linejoin', 'stroke-dasharray', 'stroke-opacity',
  'font-size', 'font-family', 'font-weight', 'text-anchor', 'transform'
]

const ALLOWED_STYLE_PROPERTIES = new Set([
  'align-content', 'align-items', 'align-self',
  'aspect-ratio',
  'background', 'background-attachment', 'background-blend-mode', 'background-clip',
  'background-color', 'background-image', 'background-origin', 'background-position',
  'background-repeat', 'background-size',
  'border', 'border-bottom', 'border-bottom-color', 'border-bottom-style', 'border-bottom-width',
  'border-collapse', 'border-color', 'border-left', 'border-left-color', 'border-left-style',
  'border-left-width', 'border-radius', 'border-right', 'border-right-color', 'border-right-style',
  'border-right-width', 'border-style', 'border-top', 'border-top-color', 'border-top-style',
  'border-top-width', 'border-width',
  'bottom', 'box-shadow', 'box-sizing',
  'color', 'column-gap',
  'display',
  'flex', 'flex-basis', 'flex-direction', 'flex-grow', 'flex-shrink', 'flex-wrap',
  'font-family', 'font-size', 'font-style', 'font-weight',
  'gap', 'grid-area', 'grid-auto-flow', 'grid-column', 'grid-row',
  'grid-template-columns', 'grid-template-rows',
  'height',
  'inset', 'isolation',
  'justify-content', 'justify-self',
  'left', 'letter-spacing', 'line-height',
  'margin', 'margin-bottom', 'margin-left', 'margin-right', 'margin-top',
  'max-height', 'max-width', 'min-height', 'min-width',
  'opacity', 'order', 'overflow', 'overflow-wrap', 'overflow-x', 'overflow-y',
  'padding', 'padding-bottom', 'padding-left', 'padding-right', 'padding-top',
  'place-content', 'place-items', 'position',
  'right', 'row-gap',
  'table-layout', 'text-align', 'text-decoration', 'text-overflow', 'text-transform',
  'top', 'transform', 'transform-origin',
  'vertical-align', 'visibility',
  'white-space', 'width', 'word-break',
  'z-index'
])

function decodeCssEscapes(value) {
  return value.replace(/\\([0-9a-f]{1,6}\s?|.)/gi, (_, escaped) => {
    const hex = escaped.trim()
    if (/^[0-9a-f]+$/i.test(hex)) {
      const point = Number.parseInt(hex, 16)
      return point > 0 && point <= 0x10ffff ? String.fromCodePoint(point) : ''
    }
    return escaped
  })
}

function unsafeCssValue(value) {
  const normalized = decodeCssEscapes(value)
    .replace(/[\u0000-\u0020\u007f]+/g, '')
    .toLowerCase()
  return normalized.includes('url(')
    || normalized.includes('image-set(')
    || normalized.includes('cross-fade(')
    || normalized.includes('expression(')
    || normalized.includes('javascript:')
    || normalized.includes('vbscript:')
    || normalized.includes('data:')
    || normalized.includes('-moz-binding')
    || normalized.includes('behavior:')
    || normalized.includes('@import')
}

function sanitizeInlineStyle(cssText) {
  if (!cssText || typeof document === 'undefined') return ''
  const probe = document.createElement('span')
  probe.style.cssText = cssText
  const safe = document.createElement('span').style

  for (const property of Array.from(probe.style)) {
    const name = property.toLowerCase()
    const value = probe.style.getPropertyValue(property)
    const priority = probe.style.getPropertyPriority(property)
    const allowed = name.startsWith('--')
      ? /^--[a-z0-9_-]{1,64}$/i.test(name)
      : ALLOWED_STYLE_PROPERTIES.has(name)
    if (!allowed || unsafeCssValue(value)) continue
    if (name === 'position' && /^(fixed|sticky)$/i.test(value.trim())) continue
    safe.setProperty(name, value, priority)
  }
  return safe.cssText
}

DOMPurify.addHook('uponSanitizeAttribute', (node, data) => {
  if (data.attrName === 'style') {
    data.attrValue = sanitizeInlineStyle(data.attrValue)
    data.keepAttr = Boolean(data.attrValue)
  }
  if (['fill', 'stroke'].includes(data.attrName) && unsafeCssValue(data.attrValue)) {
    data.keepAttr = false
  }
  if (data.attrName === 'href' && node.nodeName.toLowerCase() !== 'a') {
    data.keepAttr = false
  }
})

DOMPurify.addHook('afterSanitizeAttributes', node => {
  if (node.nodeName.toLowerCase() !== 'a') return
  const href = node.getAttribute('href') || ''
  if (!/^(https?:|mailto:)/i.test(href)) {
    node.removeAttribute('href')
  }
  node.setAttribute('target', '_blank')
  node.setAttribute('rel', 'noopener noreferrer')
})

export function sanitizeSlideHtml(html) {
  if (!html) return ''
  const withoutFences = String(html).replace(/```html|```/gi, '')
  return DOMPurify.sanitize(withoutFences, {
    ALLOWED_TAGS,
    ALLOWED_ATTR,
    ALLOW_ARIA_ATTR: true,
    ALLOW_DATA_ATTR: true,
    FORBID_TAGS: [
      'script', 'style', 'iframe', 'frame', 'frameset', 'link', 'meta', 'base',
      'img', 'picture', 'source', 'video', 'audio', 'track',
      'object', 'embed', 'applet', 'canvas',
      'form', 'input', 'button', 'select', 'option', 'textarea',
      'foreignObject', 'use', 'image', 'animate', 'animateMotion', 'animateTransform', 'set'
    ],
    FORBID_ATTR: ['src', 'srcset', 'action', 'formaction', 'xlink:href'],
    SANITIZE_DOM: true,
    SANITIZE_NAMED_PROPS: true
  })
}

export function splitSlideHtml(html) {
  const clean = sanitizeSlideHtml(html)
  const sections = clean.match(/<section\b[\s\S]*?<\/section>/gi)
  if (sections?.length) return sections
  const body = clean.trim()
  return body ? [`<section class="slide">${body}</section>`] : []
}

const ORIGINAL_HEIGHT_ATTR = 'data-slide-original-height'
const ADJUSTED_ATTR = 'data-slide-layout-adjusted'

function visibleRect(element) {
  const style = getComputedStyle(element)
  if (style.display === 'none' || style.visibility === 'hidden' || Number(style.opacity) === 0) return null
  const rect = element.getBoundingClientRect()
  return rect.width > 0.5 && rect.height > 0.5 ? rect : null
}

function hasDirectText(element) {
  return Array.from(element.childNodes).some(node => (
    node.nodeType === Node.TEXT_NODE && node.nodeValue?.trim()
  ))
}

function titleBoundary(slide, slideRect) {
  const marked = slide.querySelector('[data-slide-region="header"],[data-slide-header]')
  const markedRect = marked && visibleRect(marked)
  if (markedRect) return markedRect.bottom

  const first = slide.firstElementChild
  const firstRect = first && visibleRect(first)
  let boundary = firstRect
    && firstRect.top < slideRect.top + slideRect.height * 0.28
    && firstRect.bottom < slideRect.top + slideRect.height * 0.48
    ? firstRect.bottom
    : slideRect.top

  const largeText = Array.from(slide.querySelectorAll('*')).filter(element => {
    if (!hasDirectText(element)) return false
    const rect = visibleRect(element)
    if (!rect || rect.top > slideRect.top + slideRect.height * 0.34) return false
    return parseFloat(getComputedStyle(element).fontSize) >= slideRect.width * 0.025
  })
  largeText.forEach(element => {
    boundary = Math.max(boundary, element.getBoundingClientRect().bottom)
  })

  Array.from(slide.querySelectorAll('*')).forEach(element => {
    const rect = visibleRect(element)
    if (!rect || rect.width < slideRect.width * 0.55 || rect.height > slideRect.height * 0.08) return
    const style = getComputedStyle(element)
    const hasRule = (parseFloat(style.borderBottomWidth) || 0) > 0
      || (parseFloat(style.borderTopWidth) || 0) > 0
    if (hasRule && rect.top >= boundary - 2 && rect.top <= boundary + slideRect.width * 0.05) {
      boundary = Math.max(boundary, rect.bottom)
    }
  })
  return boundary
}

function restoreAutoHeights(slide) {
  slide.querySelectorAll(`[${ORIGINAL_HEIGHT_ATTR}]`).forEach(element => {
    element.style.height = element.getAttribute(ORIGINAL_HEIGHT_ATTR) || ''
    element.removeAttribute(ORIGINAL_HEIGHT_ATTR)
    element.removeAttribute(ADJUSTED_ATTR)
  })
}

function isPotentialBar(element, slideRect) {
  if (element.hasAttribute('data-chart-bar')) return Boolean(visibleRect(element))
  if (element.textContent?.trim()) return false
  const inlineStyle = element.getAttribute('style') || ''
  if (!/height\s*:\s*[\d.]+\s*(?:cqw|cqh|px)/i.test(inlineStyle)) return false
  if (!/(?:background|background-color)\s*:/i.test(inlineStyle)) return false
  const rect = visibleRect(element)
  if (!rect || rect.width > slideRect.width * 0.16 || rect.height > slideRect.height * 0.82) return false
  const parentStyle = element.parentElement ? getComputedStyle(element.parentElement) : null
  return Boolean(parentStyle?.display.includes('flex') && parentStyle.flexDirection === 'column')
}

function groupRootForBar(bar, bars, slide) {
  let current = bar.parentElement
  while (current && current !== slide) {
    const contained = bars.filter(candidate => current.contains(candidate))
    if (contained.length >= 2) return current
    current = current.parentElement
  }
  return null
}

function numericValueForBar(bar) {
  const siblings = Array.from(bar.parentElement?.children || []).filter(element => element !== bar)
  const before = siblings.filter(element => (
    element.compareDocumentPosition(bar) & Node.DOCUMENT_POSITION_FOLLOWING
  )).reverse()
  for (const element of [...before, ...siblings]) {
    const text = element.textContent?.trim().replace(/[−—]/g, '-').replace(/,/g, '') || ''
    const matches = text.match(/[+-]?\d+(?:\.\d+)?/g)
    if (matches?.length === 1) {
      const value = Number(matches[0])
      if (Number.isFinite(value)) return value
    }
  }
  return null
}

function setAutoHeight(element, pixels) {
  if (!element.hasAttribute(ORIGINAL_HEIGHT_ATTR)) {
    element.setAttribute(ORIGINAL_HEIGHT_ATTR, element.style.height || '')
  }
  element.style.height = `${Math.max(0, pixels).toFixed(2)}px`
  element.setAttribute(ADJUSTED_ATTR, 'true')
}

function nonBarReserveForColumn(bar) {
  const column = bar.parentElement
  if (!column) return 0
  const siblings = Array.from(column.children)
    .filter(element => element !== bar)
    .map(element => visibleRect(element))
    .filter(Boolean)
  const style = getComputedStyle(column)
  const rowGap = Number.parseFloat(style.rowGap || style.gap || '0') || 0
  return siblings.reduce((sum, rect) => sum + rect.height, 0)
    + Math.max(0, siblings.length) * rowGap
}

function normalizeBarGroup(group, bars, safeTop, slideRect) {
  const groupRect = visibleRect(group)
  if (!groupRect || groupRect.width < slideRect.width * 0.3) return false

  const items = bars.map(bar => ({
    bar,
    rect: visibleRect(bar),
    columnRect: visibleRect(bar.parentElement),
    labelReserve: nonBarReserveForColumn(bar),
    value: numericValueForBar(bar)
  })).filter(item => item.rect && item.columnRect)
  if (items.length < 2) return false

  const labelReserve = Math.max(...items.map(item => item.labelReserve))
  const gap = Math.max(4, slideRect.width * 0.006)
  const availableFromRegion = groupRect.bottom - Math.max(groupRect.top, safeTop) - labelReserve - gap
  const availableMax = Math.min(groupRect.height - labelReserve - gap, availableFromRegion)
  if (availableMax <= 1) return false

  const currentMax = Math.max(...items.map(item => item.rect.height))
  const targetMax = Math.min(currentMax, availableMax)
  const valuesComplete = items.every(item => Number.isFinite(item.value))
  const maxAbs = valuesComplete ? Math.max(...items.map(item => Math.abs(item.value))) : 0
  let changed = false

  items.forEach(item => {
    const proportional = maxAbs > 0 ? targetMax * Math.abs(item.value) / maxAbs : 0
    const nextHeight = valuesComplete ? proportional : item.rect.height * Math.min(1, availableMax / currentMax)
    if (Math.abs(nextHeight - item.rect.height) > 0.5) {
      setAutoHeight(item.bar, nextHeight)
      changed = true
    }
  })
  return changed
}

function normalizeSvgCharts(slide, safeTop, slideRect) {
  let changed = false
  const header = slide.querySelector('[data-slide-region="header"],[data-slide-header]')
  slide.querySelectorAll('svg').forEach(svg => {
    const markedChart = svg.closest('[data-chart-region]')
    const looksLikeTrend = markedChart
      || svg.querySelector('polyline')
      || svg.querySelectorAll('circle').length >= 2
    if (!looksLikeTrend || header?.contains(svg)) return
    const rect = visibleRect(svg)
    if (!rect || rect.width < slideRect.width * 0.3 || rect.top >= safeTop - 1) return
    const available = rect.bottom - safeTop
    if (available > 1 && available < rect.height) {
      setAutoHeight(svg, available)
      changed = true
    }
  })
  return changed
}

// 统一修正设计模型生成的趋势图：
// 1) 依据标签中的同组最大绝对值重新同比例计算柱高；
// 2) 若图形进入标题安全区，只压缩图表，不移动或缩小标题。
export function stabilizeSlideLayout(board) {
  const slide = board?.firstElementChild
  if (!slide || !slide.classList.contains('slide') || typeof getComputedStyle !== 'function') return
  slide.style.transform = ''
  slide.style.transformOrigin = ''
  restoreAutoHeights(slide)
  if (slide.classList.contains('cover') || slide.classList.contains('closing')) return

  const slideRect = slide.getBoundingClientRect()
  const safeTop = titleBoundary(slide, slideRect) + Math.max(6, slideRect.width * 0.012)
  const allBars = Array.from(slide.querySelectorAll('[data-chart-bar],[style]'))
    .filter(element => isPotentialBar(element, slideRect))
  const groups = new Map()
  allBars.forEach(bar => {
    const root = bar.closest('[data-chart-region]') || groupRootForBar(bar, allBars, slide)
    if (!root) return
    if (!groups.has(root)) groups.set(root, [])
    groups.get(root).push(bar)
  })

  for (let pass = 0; pass < 3; pass += 1) {
    let changed = false
    groups.forEach((bars, group) => {
      changed = normalizeBarGroup(group, bars, safeTop, slideRect) || changed
    })
    changed = normalizeSvgCharts(slide, safeTop, slideRect) || changed
    if (!changed) break
  }
}
