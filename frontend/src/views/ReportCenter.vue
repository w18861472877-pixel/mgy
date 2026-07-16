<script setup>
import { ref, onActivated } from 'vue'
import { getReports, saveReport, delReport } from '../api'
import { renderMd } from '../md'

defineOptions({ name: 'ReportCenter' }) // 供 keep-alive include 匹配，切换页面时保留浏览状态
defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 吸收全局切片(报告中心不随其过滤)
const list = ref([]); const picked = ref([])
const publishing = ref(false)
const notice = ref('')
async function load() { list.value = await getReports() }
function toggle(r) {
  const i = picked.value.findIndex(x => x.id === r.id)
  if (i >= 0) picked.value.splice(i, 1); else picked.value.push(r)
  notice.value = ''
}
const isPicked = (r) => picked.value.some(x => x.id === r.id)
async function remove(r) { await delReport(r.id); picked.value = picked.value.filter(x => x.id !== r.id); load() }
function reportHtml(r) {
  return r.kind === '研报' ? r.content : renderMd(r.content)
}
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
    .slide { break-inside: avoid; page-break-inside: avoid; }
  </style>
</head>
<body>${composedHtml()}</body>
</html>`
}
function exportPdf() {
  if (!picked.value.length) { alert('请先从左侧选择要导出的报告素材'); return }
  const w = window.open('', '_blank')
  if (!w) { alert('浏览器拦截了打印窗口，请允许弹窗后再试'); return }
  w.document.open()
  w.document.write(printablePage())
  w.document.close()
  w.focus()
  setTimeout(() => w.print(), 300)
  notice.value = '已打开打印窗口，可在打印对话框中选择“另存为 PDF”。'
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
        <div><button class="btn o sm" :disabled="!picked.length" @click="exportPdf">导出 PDF</button> <button class="btn p sm" :disabled="!picked.length || publishing" @click="publishReport">{{ publishing ? '发布中...' : '发布' }}</button></div>
      </div>
      <div class="hint">从左侧点选 AI 结论，自动拼到下面 · 已选 {{ picked.length }} 段</div>
      <div v-if="notice" class="rc-notice">{{ notice }}</div>
      <div v-if="!picked.length" class="ph" style="padding:80px 20px">
        <div class="big">📑</div>从左侧素材库点选结论开始拼装报告
      </div>
      <template v-else>
        <h2 style="text-align:center;font-size:20px;margin:6px 0">蘑菇云 · 经营分析报告</h2>
        <div style="text-align:center;color:var(--mut);font-size:12px;border-bottom:1px solid var(--line);padding-bottom:12px;margin-bottom:16px">汽车外饰件代工厂 · 生成人 王经理 + AI 助手</div>
        <div v-for="(r, i) in picked" :key="r.id" class="block">
          <h4>{{ i + 1 }}. {{ r.title }}</h4>
          <div class="report-body report-md" v-html="reportHtml(r)"></div>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.report-body { font-size: 13.5px; line-height: 1.85; color: var(--text); }
.report-md :deep(h1) { font-size: 20px; margin: 6px 0 12px; }
.report-md :deep(h2) { font-size: 17px; margin: 18px 0 9px; padding-bottom: 5px; border-bottom: 1px solid var(--line); color: var(--text); }
.report-md :deep(h3) { font-size: 15px; margin: 14px 0 7px; color: var(--accent); }
.report-md :deep(h4) { font-size: 14px; margin: 12px 0 6px; }
.report-md :deep(p) { margin: 8px 0; }
.report-md :deep(ul), .report-md :deep(ol) { margin: 8px 0 8px 22px; }
.report-md :deep(li) { margin: 3px 0; }
.report-md :deep(strong) { color: #16203a; }
.report-md :deep(code) { background: #f1f4f9; border: 1px solid var(--line); border-radius: 4px; padding: 1px 5px; font-size: 12px; font-family: Consolas, Menlo, monospace; }
.report-md :deep(pre) { background: #1b2538; color: #e6ecf7; border-radius: 9px; padding: 13px 15px; overflow: auto; margin: 10px 0; }
.report-md :deep(pre code) { background: none; border: none; color: inherit; padding: 0; }
.report-md :deep(blockquote) { border-left: 3px solid var(--accent); background: #f7f9fc; padding: 8px 14px; margin: 10px 0; color: var(--mut); border-radius: 0 8px 8px 0; }
.report-md :deep(hr) { border: none; border-top: 1px solid var(--line); margin: 16px 0; }
.report-md :deep(.md-tbl) { width: 100%; border-collapse: collapse; font-size: 12.5px; margin: 12px 0; }
.report-md :deep(.md-tbl th), .report-md :deep(.md-tbl td) { border: 1px solid var(--line); padding: 7px 10px; text-align: left; }
.report-md :deep(.md-tbl thead th) { background: #f7f9fc; color: var(--mut); font-weight: 600; }
.report-md :deep(.md-tbl tbody tr:nth-child(even)) { background: #fafbfd; }
.report-md :deep(a) { color: var(--accent); }
.rc-notice { margin: 8px 0 12px; padding: 9px 12px; border: 1px solid #d8e8ff; background: #f1f7ff; color: var(--accent); border-radius: 10px; font-size: 12px; }
</style>
