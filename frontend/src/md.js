// 极简 Markdown → HTML 渲染（用于「分析画布」整形展示 AI 结论）
// 仅依赖字符串处理，无第三方库。先转义 HTML，再做块级/行内解析，避免 XSS。

function esc(s) {
  return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
}

// 行内：加粗、斜体、行内代码、链接（在已转义文本上操作）
function inline(s) {
  return s
    .replace(/`([^`]+)`/g, (_, c) => `<code>${c}</code>`)
    .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
    .replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<em>$2</em>')
    .replace(/\[([^\]]+)\]\((https?:[^)\s]+)\)/g, '<a href="$2" target="_blank" rel="noopener">$1</a>')
}

function splitRow(line) {
  return line.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(c => c.trim())
}

export function renderMd(src) {
  if (!src) return ''
  const lines = esc(src).replace(/\r\n/g, '\n').split('\n')
  const out = []
  let i = 0
  let para = []     // 暂存普通段落行
  const flushPara = () => {
    if (para.length) { out.push('<p>' + para.map(inline).join('<br>') + '</p>'); para = [] }
  }

  while (i < lines.length) {
    const line = lines[i]

    // 围栏代码块 ```
    if (/^\s*```/.test(line)) {
      flushPara()
      i++
      const code = []
      while (i < lines.length && !/^\s*```/.test(lines[i])) { code.push(lines[i]); i++ }
      i++ // 跳过结束围栏
      out.push('<pre><code>' + code.join('\n') + '</code></pre>')
      continue
    }

    // 标题 # ~ ######
    const h = line.match(/^(#{1,6})\s+(.*)$/)
    if (h) { flushPara(); out.push(`<h${h[1].length}>${inline(h[2])}</h${h[1].length}>`); i++; continue }

    // 水平线
    if (/^\s*([-*_])\1{2,}\s*$/.test(line)) { flushPara(); out.push('<hr>'); i++; continue }

    // 表格：当前行含 | 且下一行是分隔行
    if (line.includes('|') && i + 1 < lines.length && /^\s*\|?[\s:|-]+\|?\s*$/.test(lines[i + 1]) && lines[i + 1].includes('-')) {
      flushPara()
      const head = splitRow(line)
      i += 2
      const rows = []
      while (i < lines.length && lines[i].includes('|') && lines[i].trim()) { rows.push(splitRow(lines[i])); i++ }
      let t = '<table class="md-tbl"><thead><tr>' + head.map(c => `<th>${inline(c)}</th>`).join('') + '</tr></thead><tbody>'
      t += rows.map(r => '<tr>' + r.map(c => `<td>${inline(c)}</td>`).join('') + '</tr>').join('')
      out.push(t + '</tbody></table>')
      continue
    }

    // 引用块 >
    if (/^\s*>\s?/.test(line)) {
      flushPara()
      const q = []
      while (i < lines.length && /^\s*>\s?/.test(lines[i])) { q.push(lines[i].replace(/^\s*>\s?/, '')); i++ }
      out.push('<blockquote>' + q.map(inline).join('<br>') + '</blockquote>')
      continue
    }

    // 无序列表 - * +
    if (/^\s*[-*+]\s+/.test(line)) {
      flushPara()
      const items = []
      while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) { items.push(lines[i].replace(/^\s*[-*+]\s+/, '')); i++ }
      out.push('<ul>' + items.map(t => `<li>${inline(t)}</li>`).join('') + '</ul>')
      continue
    }

    // 有序列表 1. 2.
    if (/^\s*\d+\.\s+/.test(line)) {
      flushPara()
      const items = []
      while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) { items.push(lines[i].replace(/^\s*\d+\.\s+/, '')); i++ }
      out.push('<ol>' + items.map(t => `<li>${inline(t)}</li>`).join('') + '</ol>')
      continue
    }

    // 空行 → 段落分隔
    if (!line.trim()) { flushPara(); i++; continue }

    // 普通段落行
    para.push(line); i++
  }
  flushPara()
  return out.join('\n')
}
