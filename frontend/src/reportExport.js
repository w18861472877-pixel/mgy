const PDF_WIDTH_MM = 338.666
const PDF_HEIGHT_MM = 190.5

function waitForImage(image) {
  if (image.complete) return Promise.resolve()
  return new Promise(resolve => {
    const done = () => resolve()
    image.addEventListener('load', done, { once: true })
    image.addEventListener('error', done, { once: true })
    setTimeout(done, 5000)
  })
}

async function waitForSlideAssets(node) {
  if (document.fonts?.ready) await document.fonts.ready
  await Promise.all(Array.from(node.querySelectorAll('img')).map(waitForImage))
}

export function safeExportName(title) {
  return String(title || '经营分析报告')
    .replace(/[<>:"/\\|?*\u0000-\u001f]/g, '-')
    .replace(/[.\s]+$/g, '')
    .slice(0, 100) || '经营分析报告'
}

export async function captureSlideImages(nodes, onProgress) {
  const { getFontEmbedCSS, toPng } = await import('html-to-image')
  const slides = Array.from(nodes)
  if (!slides.length) throw new Error('当前预览中没有可导出的 16:9 幻灯片')

  let fontEmbedCSS
  try {
    fontEmbedCSS = await getFontEmbedCSS(slides[0])
  } catch {
    // 系统字体或跨域字体无法内嵌时，保留浏览器当前字体渲染结果。
  }

  const images = []
  for (let index = 0; index < slides.length; index += 1) {
    const node = slides[index]
    await waitForSlideAssets(node)
    const width = Math.max(node.getBoundingClientRect().width, 1)
    const pixelRatio = Math.max(1, Math.min(3, 1920 / width))
    images.push(await toPng(node, {
      backgroundColor: '#FBFAF6',
      cacheBust: true,
      fontEmbedCSS,
      pixelRatio,
      style: {
        border: '0',
        borderRadius: '0',
        boxShadow: 'none'
      }
    }))
    onProgress?.(index + 1, slides.length)
  }
  return images
}

export async function downloadSlidePdf(images, fileName) {
  const { jsPDF } = await import('jspdf')
  const pdf = new jsPDF({
    orientation: 'landscape',
    unit: 'mm',
    format: [PDF_WIDTH_MM, PDF_HEIGHT_MM],
    compress: true
  })
  const pageWidth = pdf.internal.pageSize.getWidth()
  const pageHeight = pdf.internal.pageSize.getHeight()

  images.forEach((image, index) => {
    if (index) pdf.addPage([PDF_WIDTH_MM, PDF_HEIGHT_MM], 'landscape')
    pdf.addImage(image, 'PNG', 0, 0, pageWidth, pageHeight, undefined, 'FAST')
  })
  await pdf.save(`${safeExportName(fileName)}.pdf`, { returnPromise: true })
}

export async function downloadSlidePpt(images, fileName) {
  if (!images.length) throw new Error('当前预览中没有可导出的幻灯片')
  const { default: PptxGenJS } = await import('pptxgenjs')
  const pptx = new PptxGenJS()
  pptx.layout = 'LAYOUT_WIDE'
  pptx.author = '蘑菇云经营分析系统'
  pptx.company = '蘑菇云'
  pptx.subject = '经营分析报告（高清一致版）'
  pptx.title = fileName
  pptx.theme = { lang: 'zh-CN' }

  images.forEach(image => {
    const slide = pptx.addSlide()
    slide.addImage({ data: image, x: 0, y: 0, w: 13.333, h: 7.5 })
  })
  await pptx.writeFile({ fileName: `${safeExportName(fileName)}.pptx`, compression: true })
}

export function downloadReportHtml(html, fileName) {
  const blob = new Blob([html], { type: 'text/html;charset=utf-8' })
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url
  link.download = `${safeExportName(fileName)}.html`
  document.body.appendChild(link)
  link.click()
  link.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 0)
}
