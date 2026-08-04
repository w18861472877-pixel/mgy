<script setup>
import { computed, nextTick, ref, onActivated } from 'vue'
import { getReports, saveReport, delReport } from '../api'
import { renderMd } from '../md'
import SlideCanvas from '../components/SlideCanvas.vue'
import { sanitizeSlideHtml, splitSlideHtml } from '../slideHtml'
import { captureSlideImages, downloadReportHtml, downloadSlidePdf, downloadSlidePpt, safeExportName } from '../reportExport'
import { downloadEditablePpt } from '../editablePptExport'

defineOptions({ name: 'ReportCenter' }) // 供 keep-alive include 匹配，切换页面时保留浏览状态
defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 吸收全局切片(报告中心不随其过滤)
const list = ref([]); const picked = ref([])
const publishing = ref(false)
const notice = ref('')
const reportPreviewEl = ref(null)
const exporting = ref('')
const exportProgress = ref(0)
async function load() { list.value = await getReports() }
function toggle(r) {
  const i = picked.value.findIndex(x => x.id === r.id)
  if (i >= 0) picked.value.splice(i, 1); else picked.value.push(r)
  notice.value = ''
}
const isPicked = (r) => picked.value.some(x => x.id === r.id)
async function remove(r) { await delReport(r.id); picked.value = picked.value.filter(x => x.id !== r.id); load() }
function reportHtml(r) {
  return r.kind === '研报' ? sanitizeSlideHtml(r.content) : renderMd(r.content)
}
function reportSlides(r) {
  if (r.kind !== '研报' || !/<section\b[^>]*\bclass\s*=\s*["'][^"']*\bslide\b/i.test(r.content || '')) return []
  return splitSlideHtml(r.content)
}
const exportSlideCount = computed(() => picked.value.reduce((sum, report) => sum + reportSlides(report).length, 0))
const canDownloadSlides = computed(() => picked.value.length > 0 && picked.value.every(report => reportSlides(report).length))
function esc(s) {
  return String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')
}
function reportTitle() {
  const now = new Date()
  const d = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`
  return `蘑菇云 · 经营分析报告 ${d}`
}
function composedHtml() {
  return `
    <h1>${esc(reportTitle())}</h1>
    <div class="subtitle">汽车外饰件代工厂 · 生成人 王经理 + AI 助手</div>
    ${picked.value.map((r, i) => `
      <section class="report-section">
        <h2>${i + 1}. ${esc(r.title)}</h2>
        <div class="report-body report-md">${reportHtml(r)}</div>
      </section>
    `).join('')}
  `
}
function printableComposedHtml() {
  const onlySlides = picked.value.length > 0 && picked.value.every(r => reportSlides(r).length)
  const cover = onlySlides ? '' : `
    <h1>${esc(reportTitle())}</h1>
    <div class="subtitle">汽车外饰件代工厂 · 生成人 王经理 + AI 助手</div>
  `
  const body = picked.value.map((r, i) => {
    const slides = reportSlides(r)
    if (slides.length) {
      return slides.map(slide => `<div class="print-slide-frame">${slide}</div>`).join('')
    }
    return `
      <section class="report-section">
        <h2>${i + 1}. ${esc(r.title)}</h2>
        <div class="report-body report-md">${reportHtml(r)}</div>
      </section>
    `
  }).join('')
  return cover + body
}
function printablePage() {
  return `<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <title>${esc(reportTitle())}</title>
  <style>
    @page { size: A4; margin: 16mm 14mm; }
    * { box-sizing: border-box; }
    body { margin: 0; color: #182b47; font-family: "Segoe UI", "Microsoft YaHei", sans-serif; font-size: 13px; line-height: 1.75; }
    h1 { text-align: center; font-size: 24px; margin: 0 0 8px; }
    .subtitle { text-align: center; color: #74859f; border-bottom: 1px solid #e5edf8; padding-bottom: 14px; margin-bottom: 18px; }
    .report-section { break-inside: avoid; page-break-inside: avoid; margin: 0 0 18px; padding: 0 0 14px; border-bottom: 1px solid #e5edf8; }
    h2 { font-size: 17px; color: #2f6fed; margin: 0 0 10px; }
    h3 { font-size: 15px; margin: 14px 0 7px; }
    h4 { font-size: 14px; margin: 12px 0 6px; }
    p { margin: 8px 0; }
    ul, ol { margin: 8px 0 8px 22px; }
    table { width: 100%; border-collapse: collapse; font-size: 12px; margin: 10px 0; }
    th, td { border: 1px solid #e5edf8; padding: 6px 8px; text-align: left; }
    thead th { background: #f3f8ff; color: #5d6f89; }
    blockquote { border-left: 3px solid #2f6fed; background: #f7f9fc; padding: 8px 12px; margin: 10px 0; color: #5d6f89; }
    pre { background: #1b2538; color: #e6ecf7; border-radius: 8px; padding: 10px 12px; overflow: auto; }
    code { font-family: Consolas, Menlo, monospace; font-size: 12px; }
    a { color: #2f6fed; }
    .print-slide-frame {
      position: relative; width: 100%; aspect-ratio: 16 / 9; container-type: size;
      overflow: hidden; break-inside: avoid; page-break-inside: avoid; break-after: page;
      background: #fff;
      --accent:#0E5A50; --accent-d:#0A3F38; --accent-m:#12796B; --accent-soft:#E6F0EC;
      --warm:#C46A1B; --warm-soft:#F6E9D8; --ink:#202723; --text:#202723;
      --muted:#5E6B64; --faint:#9FC4BB; --pos:#2E9E6B; --neg:#D6492F;
      --line:#DCD8CC; --hair:#DCD8CC; --surface:#FBFAF6;
      --font:"MiSans","Microsoft YaHei","微软雅黑",system-ui,sans-serif;
    }
    .print-slide-frame > .slide {
      position: absolute; inset: 0; box-sizing: border-box; display: flex; flex-direction: column;
      justify-content: center; padding: 5cqw 6cqw; overflow: hidden;
      background: var(--surface); color: var(--text); font-family: var(--font);
      font-size: 2.3cqw; line-height: 1.5;
    }
    .print-slide-frame > .slide.cover, .print-slide-frame > .slide.closing { justify-content: center; }
    .print-slide-frame * { box-sizing: border-box; }
  </style>
</head>
<body>${printableComposedHtml()}</body>
</html>`
}
function printReport() {
  if (!picked.value.length) { alert('请先从左侧选择要导出的报告素材'); return }
  const w = window.open('', '_blank')
  if (!w) { alert('浏览器拦截了打印窗口，请允许弹窗后再试'); return }
  w.document.open()
  w.document.write(printablePage())
  w.document.close()
  w.focus()
  setTimeout(() => w.print(), 300)
  notice.value = '已打开打印窗口。'
}
async function renderedSlideImages(type) {
  if (!canDownloadSlides.value) {
    throw new Error('直接下载仅支持 16:9 研报，请先将普通 AI 结论生成研报')
  }
  await nextTick()
  await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  const nodes = reportPreviewEl.value?.querySelectorAll('.report-slide-canvas') || []
  if (nodes.length !== exportSlideCount.value) {
    throw new Error('幻灯片尚未渲染完成，请稍后重试')
  }
  exportProgress.value = 0
  return captureSlideImages(nodes, (done, total) => {
    exportProgress.value = done
    notice.value = `正在生成 ${type.toUpperCase()}：${done} / ${total} 页`
  })
}
async function renderedSlideNodes() {
  if (!canDownloadSlides.value) {
    throw new Error('直接下载仅支持 16:9 研报，请先将普通 AI 结论生成研报')
  }
  await nextTick()
  await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  const nodes = reportPreviewEl.value?.querySelectorAll('.report-slide-canvas') || []
  if (nodes.length !== exportSlideCount.value) {
    throw new Error('幻灯片尚未渲染完成，请稍后重试')
  }
  return nodes
}
async function downloadPdf() {
  if (exporting.value) return
  exporting.value = 'pdf'
  notice.value = '正在准备 PDF...'
  try {
    const images = await renderedSlideImages('pdf')
    await downloadSlidePdf(images, safeExportName(reportTitle()))
    notice.value = `PDF 已下载，共 ${images.length} 页。`
  } catch (e) {
    notice.value = `PDF 下载失败：${e?.message || e}`
  } finally {
    exporting.value = ''
    exportProgress.value = 0
  }
}
async function downloadHtml() {
  if (!picked.value.length || exporting.value) return
  exporting.value = 'html'
  notice.value = '正在准备 HTML 研报...'
  try {
    downloadReportHtml(printablePage(), safeExportName(reportTitle()))
    notice.value = 'HTML 研报已下载，可使用浏览器离线打开或打印为 PDF。'
  } catch (e) {
    notice.value = `HTML 下载失败：${e?.message || e}`
  } finally {
    exporting.value = ''
  }
}
async function downloadImagePpt() {
  if (exporting.value) return
  exporting.value = 'image-ppt'
  notice.value = '正在准备高清一致版 PPT...'
  try {
    const images = await renderedSlideImages('高清一致版 PPT')
    await downloadSlidePpt(images, safeExportName(`${reportTitle()}（高清一致版）`))
    notice.value = `高清一致版 PPT 已下载，共 ${images.length} 页；每页为高清图片，显示效果与预览一致。`
  } catch (e) {
    notice.value = `高清一致版 PPT 下载失败：${e?.message || e}`
  } finally {
    exporting.value = ''
    exportProgress.value = 0
  }
}
async function downloadEditableCompatiblePpt() {
  if (exporting.value) return
  exporting.value = 'editable-ppt'
  notice.value = '正在准备可编辑 PPT（兼容版）...'
  try {
    const nodes = await renderedSlideNodes()
    exportProgress.value = 0
    await downloadEditablePpt(nodes, safeExportName(`${reportTitle()}（可编辑兼容版）`), (done, total) => {
      exportProgress.value = done
      notice.value = `正在生成可编辑 PPT（兼容版）：${done} / ${total} 页`
    })
    notice.value = `可编辑 PPT（兼容版）已下载，共 ${nodes.length} 页。复杂图形或排版在不同 Office 软件中可能略有差异。`
  } catch (e) {
    notice.value = `可编辑 PPT（兼容版）下载失败：${e?.message || e}`
  } finally {
    exporting.value = ''
    exportProgress.value = 0
  }
}
async function publishReport() {
  if (!picked.value.length || publishing.value) return
  publishing.value = true
  notice.value = ''
  try {
    await saveReport({
      title: `【研报】${reportTitle()}`,
      question: picked.value.map(r => r.title).join('；'),
      content: composedHtml(),
      kind: '研报'
    })
    notice.value = '发布成功，已保存到左侧素材库。'
    await load()
  } catch (e) {
    notice.value = '发布失败：' + (e?.response?.data?.detail || e?.response?.data?.message || e.message || e)
  } finally {
    publishing.value = false
  }
}
// 组件保活时不重建页面；每次返回仅刷新素材列表，以便显示刚从 AI 分析采集的报告。
onActivated(load)
</script>

<template>
  <div class="rc" style="display:grid;grid-template-columns:300px 1fr;gap:16px">
    <div class="card">
      <h3>AI 结论素材库</h3><div class="hint">点击加入右侧报告 →</div>
      <div v-if="!list.length" class="muted" style="font-size:13px;padding:10px 0">还没有素材。去「AI 分析」生成结论并采集。</div>
      <div v-for="r in list" :key="r.id" class="block" :style="{ borderColor: isPicked(r) ? '#2f6fed' : '' }" style="cursor:pointer" @click="toggle(r)">
        <div class="between"><b style="font-size:13px">{{ r.title }}</b><span class="tag b">{{ r.kind }}</span></div>
        <div class="muted" style="font-size:12px;margin-top:5px;max-height:42px;overflow:hidden">{{ r.content }}</div>
        <div class="between" style="margin-top:6px">
          <span class="muted" style="font-size:11px">{{ r.created_at }}</span>
          <span class="muted" style="font-size:11px" @click.stop="remove(r)">🗑 删除</span>
        </div>
      </div>
    </div>
    <div class="card" style="min-height:560px">
      <div class="between" style="margin-bottom:6px">
        <h3>经营分析报告（拼装预览）</h3>
        <div class="report-actions">
          <button class="btn o sm" :disabled="!picked.length || !!exporting" title="保留研报原生 HTML 样式，可离线用浏览器打开" @click="downloadHtml">
            {{ exporting === 'html' ? 'HTML 生成中...' : '下载 HTML 研报' }}
          </button>
          <button class="btn o sm" :disabled="!canDownloadSlides || !!exporting" title="每页导出为高清图片，PowerPoint/WPS 显示效果与预览一致" @click="downloadPdf">
            {{ exporting === 'pdf' ? `PDF 生成中 ${exportProgress}/${exportSlideCount}` : '下载 PDF' }}
          </button>
          <button class="btn o sm" :disabled="!canDownloadSlides || !!exporting" title="每页为高清图片，不可逐项编辑，但 PowerPoint/WPS 显示稳定" @click="downloadImagePpt">
            {{ exporting === 'image-ppt' ? `高清 PPT 生成中 ${exportProgress}/${exportSlideCount}` : '下载高清一致版 PPT' }}
          </button>
          <button class="btn o sm" :disabled="!canDownloadSlides || !!exporting" title="文本和表格尽量可编辑；复杂 CSS、SVG 在不同 Office 软件中可能略有差异" @click="downloadEditableCompatiblePpt">
            {{ exporting === 'editable-ppt' ? `可编辑 PPT 生成中 ${exportProgress}/${exportSlideCount}` : '下载可编辑 PPT（兼容版）' }}
          </button>
          <button class="btn o sm" :disabled="!picked.length || !!exporting" @click="printReport">打印</button>
          <button class="btn p sm" :disabled="!picked.length || publishing || !!exporting" @click="publishReport">{{ publishing ? '发布中...' : '发布' }}</button>
        </div>
      </div>
      <div class="hint">从左侧点选 AI 结论，自动拼到下面 · 已选 {{ picked.length }} 段</div>
      <div v-if="picked.length && !canDownloadSlides" class="hint export-hint">HTML 与打印支持所有报告；PDF 和两种 PPT 仅支持 16:9 研报。</div>
      <div v-else-if="canDownloadSlides" class="hint export-hint">高清一致版 PPT 使用整页高清图片，适合展示；可编辑兼容版可修改文本/表格，但复杂排版在 PowerPoint、WPS 中可能略有差异。</div>
      <div v-if="notice" class="rc-notice">{{ notice }}</div>
      <div v-if="!picked.length" class="ph" style="padding:80px 20px">
        <div class="big">📑</div>从左侧素材库点选结论开始拼装报告
      </div>
      <div v-else ref="reportPreviewEl" class="report-preview">
        <h2 style="text-align:center;font-size:20px;margin:6px 0">蘑菇云 · 经营分析报告</h2>
        <div style="text-align:center;color:var(--text-muted);font-size:12px;border-bottom:1px solid var(--border-subtle);padding-bottom:12px;margin-bottom:16px">汽车外饰件代工厂 · 生成人 王经理 + AI 助手</div>
        <div v-for="(r, i) in picked" :key="r.id" class="block">
          <h4>{{ i + 1 }}. {{ r.title }}</h4>
          <div v-if="reportSlides(r).length" class="report-slide-list">
            <div v-for="(slide, slideIndex) in reportSlides(r)" :key="slideIndex" class="report-slide-entry">
              <div class="report-slide-index">第 {{ slideIndex + 1 }} / {{ reportSlides(r).length }} 页</div>
              <SlideCanvas class="report-slide-canvas" :html="slide" />
            </div>
          </div>
          <div v-else class="report-body report-md" v-html="reportHtml(r)"></div>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.report-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 6px; }
.export-hint { margin-top: 4px; color: var(--state-attention); }
.report-slide-list { display: flex; flex-direction: column; gap: 18px; margin-top: 10px; }
.report-slide-entry { min-width: 0; }
.report-slide-index { margin: 0 0 6px; color: var(--text-muted); font-size: 11px; text-align: right; }
.report-slide-canvas { border: 1px solid var(--border-strong); box-shadow: 0 6px 22px rgba(0, 0, 0, .35); }
.report-body {
  position: relative;
  contain: layout paint style;
  isolation: isolate;
  overflow: auto;
  font-size: 13.5px;
  line-height: 1.85;
  color: var(--text-body);
}
.report-md :deep(h1) { font-size: 20px; margin: 6px 0 12px; color: var(--text-strong); }
.report-md :deep(h2) { font-size: 17px; margin: 18px 0 9px; padding-bottom: 5px; border-bottom: 1px solid var(--border-subtle); color: var(--text-strong); }
.report-md :deep(h3) { font-size: 15px; margin: 14px 0 7px; color: var(--accent-finance); }
.report-md :deep(h4) { font-size: 14px; margin: 12px 0 6px; color: var(--text-strong); }
.report-md :deep(p) { margin: 8px 0; color: var(--text-body); }
.report-md :deep(ul), .report-md :deep(ol) { margin: 8px 0 8px 22px; color: var(--text-body); }
.report-md :deep(li) { margin: 3px 0; }
.report-md :deep(strong) { color: var(--text-strong); font-weight: 700; }
.report-md :deep(em) { color: var(--text-body); font-style: italic; }
.report-md :deep(code) { background: var(--surface-raised); border: 1px solid var(--border-subtle); border-radius: 4px; padding: 1px 5px; font-size: 12px; font-family: Consolas, Menlo, monospace; color: var(--accent-finance); }
.report-md :deep(pre) { background: #1b2538; color: #e6ecf7; border: 1px solid var(--border-subtle); border-radius: 9px; padding: 13px 15px; overflow: auto; margin: 10px 0; }
.report-md :deep(pre code) { background: none; border: none; color: inherit; padding: 0; }
.report-md :deep(blockquote) { border-left: 3px solid var(--accent-finance); background: var(--surface-raised); padding: 8px 14px; margin: 10px 0; color: var(--text-muted); border-radius: 0 8px 8px 0; }
.report-md :deep(hr) { border: none; border-top: 1px solid var(--border-subtle); margin: 16px 0; }
.report-md :deep(.md-tbl) { width: 100%; border-collapse: collapse; font-size: 12.5px; margin: 12px 0; }
.report-md :deep(.md-tbl th), .report-md :deep(.md-tbl td) { border: 1px solid var(--border-subtle); padding: 7px 10px; text-align: left; color: var(--text-body); }
.report-md :deep(.md-tbl thead th) { background: var(--surface-raised); color: var(--text-muted); font-weight: 600; }
.report-md :deep(.md-tbl tbody tr:nth-child(even)) { background: var(--surface-hover); }
.report-md :deep(.md-tbl tbody tr:hover) { background: var(--surface-raised); }
.report-md :deep(a) { color: var(--accent-finance); }
.rc-notice { margin: 8px 0 12px; padding: 9px 12px; border: 1px solid var(--accent-finance); background: var(--accent-finance-soft); color: var(--text-strong); border-radius: 10px; font-size: 12px; }
</style>
