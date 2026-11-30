<script setup>
import { ref, nextTick, computed, onActivated, onBeforeUnmount, onMounted, watch } from 'vue'
import { aiStream, aiDesign, saveReport, getConversations, getConversation, delConversation, getAiInsights } from '../api'
import { renderMd } from '../md'
import SlideDeck from './SlideDeck.vue'
import { splitSlideHtml } from '../slideHtml'

defineOptions({ name: 'Ai' }) // 供 keep-alive include 匹配，切换页面保活

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } })
const emit = defineEmits(['navigate'])
const GREETING = () => ({ role: 'a', text: '你好，我是经营分析助手。我会基于 PG 实时数据帮你做归因、对标、给建议。可多轮追问，历史对话会保留。', model: '' })
const msgs = ref([GREETING()])
const q = ref(''); const busy = ref(false); const stopping = ref(false); const msgsEl = ref(null); const qEl = ref(null)
const attachments = ref([])
const imageInput = ref(null)
const imageLoading = ref(false)
const imageError = ref('')
const previewImage = ref('')

async function addImages(files) {
  if (busy.value || imageLoading.value) return
  imageError.value = ''
  imageLoading.value = true
  try {
    const selected = Array.from(files)
    if (attachments.value.length + selected.length > 4) throw new Error('每次最多上传 4 张图片。')
    let total = attachments.value.reduce((sum, image) => sum + image.size, 0)
    for (const file of selected) {
      if (!['image/png', 'image/jpeg', 'image/webp'].includes(file.type)) throw new Error('仅支持 PNG、JPEG、WebP 图片。')
      if (!file.size || file.size > 4 * 1024 * 1024) throw new Error('单张图片最多 4 MB。')
      total += file.size
    }
    if (total > 8 * 1024 * 1024) throw new Error('图片合计最多 8 MB。')
    const loaded = await Promise.all(selected.map(file => new Promise((resolve, reject) => {
      const reader = new FileReader()
      reader.onload = () => resolve({ name: file.name, size: file.size, url: reader.result })
      reader.onerror = () => reject(new Error('图片读取失败，请重新选择。'))
      reader.readAsDataURL(file)
    })))
    attachments.value.push(...loaded)
  } catch (error) { imageError.value = error.message }
  finally { imageLoading.value = false; if (imageInput.value) imageInput.value.value = '' }
}
function pasteImages(event) {
  const files = Array.from(event.clipboardData?.items || []).filter(item => item.kind === 'file' && item.type.startsWith('image/')).map(item => item.getAsFile()).filter(Boolean)
  if (!files.length) return
  event.preventDefault()
  addImages(files)
}
function restoredImages(urls) {
  return (urls || []).map((url, index) => ({ name: `图片 ${index + 1}`, url, size: Math.floor(url.split(',')[1].length * 3 / 4) }))
}
let streamController = null
const convId = ref(null)            // 当前会话 id（null=新对话，首次发送后由后端分配）
const conversations = ref([])       // 历史会话列表
const canvasMsg = ref(null)         // 当前在右侧「画布」渲染的助手消息
const histCollapsed = ref(localStorage.getItem('ai_hist_collapsed') === '1') // 左栏折叠态
const templates = ['本月经营利润归因分析', '哪些 SKU 在亏损？为什么', '机加生产效率为何下滑', '呆滞库存与资金占用诊断', '委外成本与报废扣款核查']
const insightReport = ref(null)
const insightLoading = ref(false)
const insightError = ref('')

const canvasHtml = computed(() => canvasMsg.value ? renderMd(canvasMsg.value.text) : '')
const periodLabel = computed(() => {
  if (props.period === 'all') return '全部'
  const values = props.period.split(',').filter(Boolean).sort()
  return values.length <= 2 ? values.join('、') : `已选 ${values.length} 个月`
})
const visibleInsightReport = computed(() => canvasMsg.value?.insights || insightReport.value)
const visibleInsights = computed(() => visibleInsightReport.value?.items || [])
const insightEmptyText = computed(() => {
  if (visibleInsightReport.value?.scanStatus === 'unsupported')
    return '当前数据范围没有可可靠隔离的异常扫描数据源'
  if (visibleInsightReport.value?.scanStatus === 'partial')
    return '在上述已覆盖的数据范围内，未发现达到阈值的异常'
  return '当前口径下未发现达到阈值的异常'
})

function toggleHist() { histCollapsed.value = !histCollapsed.value; localStorage.setItem('ai_hist_collapsed', histCollapsed.value ? '1' : '0') }
async function loadConvs() { try { conversations.value = await getConversations() } catch { /* ignore */ } }
function newChat() { if (busy.value || imageLoading.value) return; convId.value = null; msgs.value = [GREETING()]; q.value = ''; attachments.value = []; imageError.value = ''; canvasMsg.value = null }
function pickCanvas(m) { if (m.role === 'a' && m.question) canvasMsg.value = m } // 点击历史助手气泡 → 投射到画布
async function openConv(c, force = false) {
  if (busy.value || imageLoading.value || (!force && c.id === convId.value)) return
  try {
    const d = await getConversation(c.id)
    msgs.value = d.messages.length
      ? d.messages.map(m => m.role === 'user'
        ? { role: 'u', text: m.content, images: m.images || [] }
        : { role: 'a', text: m.content, model: '', question: '已分析', tools: [] })
      : [GREETING()]
    convId.value = c.id
    attachments.value = []; imageError.value = ''; q.value = ''
    // 自动把最后一条助手结论投射到画布
    const lastA = [...msgs.value].reverse().find(m => m.role === 'a' && m.question)
    canvasMsg.value = lastA || null
    await scroll()
  } catch { /* ignore */ }
}
async function removeConv(c) {
  if (!confirm('删除该会话？')) return
  await delConversation(c.id)
  if (c.id === convId.value) newChat()
  await loadConvs()
}

async function syncExternalConversation(event) {
  await loadConvs()
  const id = Number(event?.detail?.conversationId || 0)
  if (!id || busy.value) return
  const conversation = conversations.value.find(item => Number(item.id) === id)
  if (conversation && (!convId.value || Number(convId.value) === id)) await openConv(conversation, true)
}

function stopAnalysis() {
  if (!busy.value || !streamController || stopping.value) return
  stopping.value = true
  streamController.abort()
}

async function retryQuestion(m) {
  if (busy.value || imageLoading.value) return
  q.value = m.question || ''
  attachments.value = restoredImages(m.images)
  await nextTick()
  qEl.value?.focus()
}

async function send(text) {
  if (busy.value || imageLoading.value) return
  const images = attachments.value.map(image => image.url)
  const question = (text ?? q.value).trim() || (images.length ? '请分析这些图片中的内容。' : '')
  if (!question) return
  const controller = new AbortController()
  streamController = controller
  msgs.value.push({ role: 'u', text: question, images }); q.value = ''; attachments.value = []; imageError.value = ''; busy.value = true; stopping.value = false
  // 取数组里的响应式代理（直接改原始对象不会触发更新）
  const a = msgs.value[msgs.value.push({ role: 'a', text: '', model: '', question, images, streaming: true, tools: [], subs: [] }) - 1]
  await scroll()
  try {
    await aiStream(question, props.period, props.company, convId.value, {
      images,
      onMeta: (m) => { a.model = m.model; if (m.conversationId) convId.value = m.conversationId },
      onInsights: (report) => { a.insights = report; insightReport.value = report },
      onSubagents: (tasks) => { a.subs = tasks.map(t => ({ task: t, done: false })); scroll() },
      onSubDone: (i) => { if (a.subs[i]) a.subs[i].done = true },
      onTool: (t) => { a.tools.push(t); scroll() },
      onDelta: (d) => { a.text += d; scroll() },
      signal: controller.signal
    })
    if (!a.text) a.text = '(模型未返回内容)'
  } catch (e) {
    if (controller.signal.aborted || e?.name === 'AbortError') {
      a.stopped = true
      if (!a.text) a.text = '已停止本次分析，可重新提问。'
    } else {
      a.text = (a.text || '') + '\n分析失败：' + (e?.message || e)
    }
  } finally {
    if (streamController === controller) streamController = null
    a.streaming = false; busy.value = false; stopping.value = false
    canvasMsg.value = a            // 回复完成 → 在右侧画布渲染
    await scroll(); await loadConvs()
  }
}
async function collect(m) {
  await saveReport({ title: m.question || 'AI 分析结论', question: m.question || '', content: m.text, kind: 'AI结论' })
  m.collected = true
}
async function copyCanvas() {
  try { await navigator.clipboard.writeText(canvasMsg.value?.text || ''); canvasCopied.value = true; setTimeout(() => canvasCopied.value = false, 1500) } catch { /* ignore */ }
}
const canvasCopied = ref(false)

// ===== AB 编排：A(分析) → 设计按钮 → B(设计) 排成研报幻灯片 =====
const deckOpen = ref(false)
const deckBusy = ref(false)
const deckHtml = ref('')
const deckModel = ref('')
const deckErr = ref('')
const deckTitle = ref('')
const deckComplete = ref(false)
const deckProgress = ref('')
const deckReview = ref([])
const deckFallbackBatches = ref([])
const storedDeckMode = localStorage.getItem('ai_deck_mode')
const deckMode = ref(['ultra', 'economy', 'creative'].includes(storedDeckMode) ? storedDeckMode : 'ultra')
const deckSourceIdentity = ref('')
const deckController = ref(null)
const deckStopping = ref(false)
const deckStopped = ref(false)
const deckRepairBusy = ref(false)
const deckRepairError = ref('')
const deckRepairStatus = ref('')
let deckRepairController = null
watch(deckMode, value => localStorage.setItem('ai_deck_mode', value))

function markDeckStopped() {
  deckStopped.value = true
  deckComplete.value = false
  deckBusy.value = false
  deckStopping.value = false
  const pages = splitSlideHtml(deckHtml.value).length
  deckProgress.value = pages
    ? `已停止 · 已完成 ${pages} 页${deckMode.value === 'economy' ? ' · 可点「继续生成」' : ''}`
    : '已停止 · 尚未生成页面'
  deckErr.value = ''
}

function stopDesign() {
  if (!deckBusy.value) return
  markDeckStopped()
  deckController.value?.abort()
}

function openDeck() {
  const m = canvasMsg.value
  if (!m?.text) return
  if (deckBusy.value || deckHtml.value) {
    deckOpen.value = true
    return
  }
  design(false)
}

function closeDeck() {
  deckOpen.value = false
}

async function design(forceRestart = false, retryBatches = null) {
  const m = canvasMsg.value
  if (!m || !m.text || deckRepairBusy.value) return
  if (deckBusy.value && !forceRestart && !(Array.isArray(retryBatches) && retryBatches.length)) {
    deckOpen.value = true
    return
  }
  const isRetry = Array.isArray(retryBatches) && retryBatches.length > 0
  const sourceIdentity = `${m.question || ''}\u0000${m.text}`
  const clientResumeHtml = isRetry
    ? deckHtml.value
    : deckMode.value === 'economy'
      && !forceRestart
      && deckSourceIdentity.value === sourceIdentity
        ? deckHtml.value
        : ''
  deckSourceIdentity.value = sourceIdentity
  deckOpen.value = true
  deckBusy.value = true
  deckStopping.value = false
  deckStopped.value = false
  deckController.value?.abort()
  deckController.value = new AbortController()
  deckHtml.value = ''
  deckErr.value = ''
  deckModel.value = ''
  deckComplete.value = false
  deckReview.value = []
  deckRepairError.value = ''
  deckRepairStatus.value = ''
  if (!isRetry) deckFallbackBatches.value = []
  deckProgress.value = isRetry ? '正在用设计模型重做固定模板页' : '正在拆分原始分析并建立完整性计划'
  deckTitle.value = m.question || 'AI 分析结论'
  try {
    await aiDesign({
      question: m.question || '',
      analysis: m.text,
      currentHtml: clientResumeHtml,
      mode: deckMode.value,
      economy: deckMode.value === 'economy',
      forceRestart,
      retryBatches: isRetry ? retryBatches : undefined
    }, {
      onMeta: (meta) => { deckModel.value = meta.model || '' },
      onPlan: (plan) => {
        if (plan.mode === 'ultra' || plan.zeroDesignTokens) {
          deckProgress.value = `固定模板正在校验 ${plan.sourceUnits || 0} 个来源单元，预计 ${plan.pages || 0} 页 · 0 设计 Token`
          return
        }
        const resumed = Number(plan.resumedBatches || 0)
        deckProgress.value = resumed
          ? `发现断点：已完成 ${resumed}/${plan.batches || 0} 批，缓存 ${plan.cachedPages || 0} 页`
          : `已拆分 ${plan.sourceUnits || 0} 个来源单元，共 ${plan.batches || 0} 批`
      },
      onResume: (resume) => {
        deckProgress.value = resume.message || `已恢复前 ${resume.completedBatches || 0} 批`
      },
      onProgress: (progress) => {
        const base = progress.message || `正在设计第 ${progress.batch || 0}/${progress.total || 0} 批`
        deckProgress.value = progress.detail ? `${base} · ${progress.detail}` : base
      },
      onBatchDone: (batch) => {
        deckProgress.value = `已完成第 ${batch.batch || 0}/${batch.total || 0} 批，当前 ${batch.totalPages || 0} 页${batch.fallbackUsed ? ' · 固定模板已补齐原始数据' : ''}${batch.checkpointSaved ? ' · 断点已保存' : ''}`
        for (const n of batch.reviewNumbers || []) if (!deckReview.value.includes(n)) deckReview.value.push(n)
      },
      onError: (msg) => { deckErr.value = msg },
      onDelta: (d) => { deckHtml.value += (deckHtml.value ? '\n' : '') + d },
      onDone: (result) => {
        if (result.stopped) {
          if (!deckStopped.value) markDeckStopped()
          return
        }
        deckStopped.value = false
        deckComplete.value = result.complete === true
        for (const n of result.reviewNumbers || []) if (!deckReview.value.includes(n)) deckReview.value.push(n)
        deckFallbackBatches.value = Array.isArray(result.fallbackBatchIndexes) ? result.fallbackBatchIndexes : []
        deckProgress.value = deckComplete.value
          ? result.mode === 'ultra' || result.zeroDesignTokens
            ? `固定 SAP 16:9 模板生成完成：${result.pages || 0} 页 · 0 设计 Token`
            : result.cached
            ? `已直接恢复完整缓存：${result.pages || 0} 页，本次未重复调用模型`
            : `完整性校验通过：${result.sourceUnits || 0} 个来源单元，${result.pages || 0} 页${result.fallbackBatches ? ` · ${result.fallbackBatches} 批由固定模板补齐` : ''}`
          : '报告未通过完整性校验'
      }
    }, { signal: deckController.value.signal })
  } catch (e) {
    if (deckController.value?.signal.aborted || e?.name === 'AbortError') {
      if (!deckStopped.value) markDeckStopped()
    } else {
      deckComplete.value = false
      deckErr.value = '设计失败：' + (e?.message || e)
    }
  } finally {
    if (!deckStopped.value) deckBusy.value = false
    deckStopping.value = false
    deckController.value = null
  }
}
async function restartDesign() {
  if (deckMode.value === 'ultra') {
    await design(true)
    return
  }
  const warning = deckMode.value === 'economy'
    ? '确定从头设计？这会清除当前分析已保存的研报断点，并重新消耗设计模型 Token。'
    : '确定重新设计？创意模式会重新调用设计模型并消耗 Token。'
  if (!confirm(warning)) return
  await design(true)
}
async function retryFallback() {
  const batches = deckFallbackBatches.value.slice()
  if (!batches.length || deckBusy.value) return
  if (!confirm(`将用设计模型重做 ${batches.length} 页固定模板补齐页，会消耗设计 Token。继续？`)) return
  await design(false, batches)
}
async function repairDeckSlide({ slideIndex, screenshotDataUrl, instruction, instructionHistory }) {
  const m = canvasMsg.value
  const pages = splitSlideHtml(deckHtml.value)
  const index = Number(slideIndex)
  if (!m?.text || deckBusy.value || deckRepairBusy.value || !Number.isInteger(index) || !pages[index]) return
  const explicitInstruction = String(instruction || '').trim()
  if (!explicitInstruction) {
    deckRepairError.value = '请先告诉 AI 这一页具体应该怎么调整。'
    return
  }

  deckRepairController?.abort()
  deckRepairController = new AbortController()
  deckRepairBusy.value = true
  deckRepairError.value = ''
  deckRepairStatus.value = ''
  deckProgress.value = `AI 正在按你的要求修改第 ${index + 1} 页`
  let replacement = ''
  let completed = false
  try {
    await aiDesign({
      question: m.question || '',
      analysis: m.text,
      refine: true,
      instruction: explicitInstruction,
      repairHistory: Array.isArray(instructionHistory) ? instructionHistory.slice(-6) : [],
      currentHtml: pages[index],
      screenshotDataUrl,
      slideIndex: index + 1,
      mode: 'creative'
    }, {
      onMeta: meta => { deckModel.value = meta.model || deckModel.value },
      onProgress: progress => { deckProgress.value = progress.message || deckProgress.value },
      onDelta: html => { replacement += html },
      onError: message => { deckRepairError.value = message },
      onDone: result => { completed = result.complete === true && result.mode === 'refine' }
    }, { signal: deckRepairController.signal })

    if (!completed || deckRepairError.value) return
    const repairedPages = splitSlideHtml(replacement)
    if (repairedPages.length !== 1) throw new Error(`AI 应返回 1 页，实际返回 ${repairedPages.length} 页`)
    pages[index] = repairedPages[0]
    deckHtml.value = pages.join('\n')
    deckComplete.value = true
    deckRepairStatus.value = `第 ${index + 1} 页已按你的要求修改，其他 ${Math.max(0, pages.length - 1)} 页未改动。`
    deckProgress.value = `按指令修改完成：第 ${index + 1} / ${pages.length} 页`
  } catch (error) {
    if (deckRepairController?.signal.aborted || error?.name === 'AbortError') {
      deckRepairError.value = '已取消当前页截图修复。'
    } else {
      deckRepairError.value = '截图修复失败：' + (error?.message || error)
    }
  } finally {
    deckRepairBusy.value = false
    deckRepairController = null
  }
}
async function saveDeck(html) {
  if (!deckComplete.value || deckErr.value) {
    alert('报告尚未通过完整性校验，不能保存。请重新设计。')
    return
  }
  await saveReport({ title: '【研报】' + (deckTitle.value || 'AI 分析'), question: deckTitle.value || '', content: html, kind: '研报' })
  alert('已保存到报告中心（类型：研报）')
}
function toolSummary(tools) {
  const c = {}; tools.forEach(t => c[t] = (c[t] || 0) + 1)
  return Object.entries(c).map(([k, v]) => v > 1 ? `${k}×${v}` : k).join(' · ')
}
async function loadInsights() {
  insightLoading.value = true
  insightError.value = ''
  try { insightReport.value = await getAiInsights(props.period, props.company) }
  catch (e) { insightError.value = e?.response?.data?.message || e.message || '异常扫描失败' }
  finally { insightLoading.value = false }
}
function severityText(value) {
  return value === 'critical' ? '严重' : value === 'high' ? '高' : value === 'medium' ? '中' : '提示'
}
function jumpInsight(item) {
  emit('navigate', {
    module: item.targetModule,
    period: item.targetParams?.period || props.period,
    company: item.targetParams?.company || props.company,
    params: item.targetParams || {}
  })
}
async function scroll() { await nextTick(); if (msgsEl.value) msgsEl.value.scrollTop = msgsEl.value.scrollHeight }
onActivated(async () => {
  await loadConvs()
  await scroll()
}) // 切回页面时刷新历史并滚到底，露出其他 AI 入口产生的最新分析
onMounted(async () => {
  window.addEventListener('finance-ai-conversations-changed', syncExternalConversation)
  await loadInsights()
  await loadConvs()
  if (conversations.value.length) await openConv(conversations.value[0]) // 自动续上最近一次会话
})
onBeforeUnmount(() => {
  streamController?.abort()
  deckController.value?.abort()
  deckRepairController?.abort()
  window.removeEventListener('finance-ai-conversations-changed', syncExternalConversation)
})
watch(() => [props.period, props.company], loadInsights)
</script>

<template>
  <div class="ai3" :class="{ 'hist-off': histCollapsed }">
    <!-- 左栏：历史对话（可折叠） -->
    <aside class="hist" :class="{ collapsed: histCollapsed }">
      <div class="hist-top">
        <button class="icobtn" :title="histCollapsed ? '展开历史' : '收起历史'" @click="toggleHist">{{ histCollapsed ? '»' : '«' }}</button>
        <span v-if="!histCollapsed" class="hist-title">对话历史</span>
        <button v-if="!histCollapsed" class="btn p sm" :disabled="busy" @click="newChat">＋ 新建</button>
      </div>
      <button v-if="histCollapsed" class="icobtn new" title="新建对话" :disabled="busy" @click="newChat">＋</button>
      <div v-show="!histCollapsed" class="hist-list">
        <div v-for="c in conversations" :key="c.id" class="conv" :class="{ on: c.id === convId }" @click="openConv(c)">
          <div style="flex:1;min-width:0">
            <div class="conv-t">{{ c.title }}</div>
            <div class="muted" style="font-size:11px">{{ c.updated_at }} · {{ c.msg_count }} 条</div>
          </div>
          <span class="conv-x" title="删除" @click.stop="removeConv(c)">×</span>
        </div>
        <div v-if="!conversations.length" class="muted" style="font-size:12px;padding:10px">还没有历史会话</div>
      </div>
    </aside>

    <!-- 中栏：对话窗口（流式预览） -->
    <section class="chatbox">
      <div class="msgs" ref="msgsEl">
        <div v-for="(m, i) in msgs" :key="i" class="m" :class="[m.role, { pick: m.role === 'a' && m.question }]" @click="pickCanvas(m)">
          <div v-if="m.subs && m.subs.length" class="subs">
            <div class="subs-h">🤖 子代理协作（{{ m.subs.filter(s => s.done).length }}/{{ m.subs.length }} 完成）</div>
            <div v-for="(s, si) in m.subs" :key="si" class="sub-i">
              <span class="sub-dot" :class="{ ok: s.done }">{{ s.done ? '✓' : '⟳' }}</span>
              <span class="sub-t">{{ s.task }}</span>
            </div>
          </div>
          <div v-if="m.tools && m.tools.length" class="toolbar-ai">🔧 数据探索：{{ toolSummary(m.tools) }}</div>
          {{ m.text }}<span v-if="m.streaming" class="cursor">▌</span>
          <div v-if="m.role === 'u' && m.images?.length" class="image-list">
            <button v-for="(url, index) in m.images" :key="index" class="image-thumb" :aria-label="`查看图片 ${index + 1}`" @click.stop="previewImage = url"><img :src="url" :alt="`图片 ${index + 1}`" /></button>
          </div>
          <div v-if="m.role === 'a' && m.question && !m.streaming" class="m-foot" @click.stop>
            <span class="tag m">{{ m.stopped ? '已停止' : (m.model || '模型') }}</span>
            <span class="muted" style="font-size:11px">点击气泡可在右侧画布查看</span>
            <button v-if="m.question !== '已分析'" class="retry-btn" @click="retryQuestion(m)">重新提问</button>
          </div>
        </div>
        <div v-if="busy && !msgs[msgs.length - 1]?.text" class="m a muted">分析中…（基于 {{ periodLabel }} 数据实时取数）</div>
      </div>
      <div class="tpls">
        <span v-for="t in templates" :key="t" class="tpl" @click="send(t)">💡 {{ t }}</span>
      </div>
      <div v-if="attachments.length" class="image-list attachments">
        <div v-for="(image, index) in attachments" :key="index" class="attachment">
          <button class="image-thumb" :aria-label="`预览${image.name}`" @click="previewImage = image.url"><img :src="image.url" :alt="image.name" /></button>
          <button class="image-remove" :disabled="imageLoading" :aria-label="`删除${image.name}`" @click="attachments.splice(index, 1)">×</button>
        </div>
      </div>
      <div v-if="imageError" class="image-error" role="alert">{{ imageError }}</div>
      <div class="image-hint">可粘贴截图 · 最多 4 张，单张 4 MB、合计 8 MB · 需使用支持图片的分析模型</div>
      <div class="inbar" @paste="pasteImages">
        <input ref="imageInput" type="file" accept="image/png,image/jpeg,image/webp" multiple hidden @change="addImages($event.target.files)" />
        <button class="btn o" :disabled="busy || imageLoading || attachments.length >= 4" @click="imageInput?.click()">{{ imageLoading ? '读取中…' : '＋ 图片' }}</button>
        <input ref="qEl" class="q" v-model="q" :placeholder="busy ? '可先输入下一条问题，停止后发送…' : '输入问题，或粘贴截图…'" @keydown.enter="!$event.isComposing && send()" />
        <button class="btn" :class="busy ? 'stop' : 'p'" :disabled="busy ? stopping : imageLoading || (!q.trim() && !attachments.length)" @click="busy ? stopAnalysis() : send()">
          {{ busy ? (stopping ? '停止中…' : '■ 停止') : '发送' }}
        </button>
      </div>
    </section>
    <Teleport to="body">
      <div v-if="previewImage" class="image-preview" role="dialog" aria-modal="true" aria-label="图片预览" @click.self="previewImage = ''" @keydown.esc="previewImage = ''">
        <button class="btn" aria-label="关闭图片预览" autofocus @click="previewImage = ''">关闭 ×</button>
        <img :src="previewImage" alt="提问图片预览" />
      </div>
    </Teleport>

    <!-- 右栏：分析画布（回复完成后整形渲染） -->
    <section class="canvas">
      <div class="canvas-top">
        <div>
          <h3>分析画布</h3>
          <div class="muted" style="font-size:11px">{{ canvasMsg ? canvasMsg.question : '回复完成后在此渲染结论' }}</div>
        </div>
        <div v-if="canvasMsg" class="canvas-act">
          <label class="design-mode" title="极省模式不调用设计模型；节省模式支持断点续传；创意模式允许模型自由排版">
            <span>研报模式</span>
            <select v-model="deckMode" :disabled="deckBusy">
              <option value="ultra">极省 · 固定模板 · 0 Token</option>
              <option value="economy">节省 · Kimi + 断点</option>
              <option value="creative">创意 · Kimi 自由排版</option>
            </select>
          </label>
          <button class="btn p sm" :disabled="!canvasMsg" @click="openDeck">
            {{ deckBusy ? '🎨 查看设计中…' : deckHtml ? '🎨 查看研报' : '🎨 设计研报' }}
          </button>
          <button class="btn o sm" @click="copyCanvas">{{ canvasCopied ? '✓ 已复制' : '复制' }}</button>
          <button class="btn t sm" :disabled="canvasMsg.collected" @click="collect(canvasMsg)">{{ canvasMsg.collected ? '✓ 已采集' : '采集到报告中心' }}</button>
        </div>
      </div>
      <section class="insight-board">
        <div class="insight-head">
          <div><b>自动异常 Top 10</b><span>固定口径实时扫描 · 点击结论查看对应明细</span></div>
          <button class="btn o sm" :disabled="insightLoading" @click="loadInsights">{{ insightLoading ? '扫描中…' : '重新扫描' }}</button>
        </div>
        <div v-if="insightError" class="insight-error">
          {{ insightError }}
          <small v-if="insightError.includes('AI 请求正在运行')">
            每个账号最多同时 2 个 AI 任务。请到对应位置点「■ 停止」：中间对话发送钮、研报设计窗口右上角「■ 停止设计」、右下角熊猫助手。都已停止仍提示时，刷新页面或运行「重启.bat」。
          </small>
        </div>
        <template v-else>
          <div v-if="visibleInsightReport?.scanStatus !== 'complete'" class="insight-scope-note"
            :class="{ unsupported: visibleInsightReport?.scanStatus === 'unsupported' }">
            <b>{{ visibleInsightReport?.scanStatus === 'unsupported' ? '当前范围暂不支持扫描' : '扫描范围受限' }}</b>
            <span>{{ visibleInsightReport?.scopeMessage }}</span>
            <small v-if="visibleInsightReport?.coveredCategories?.length">
              已覆盖：{{ visibleInsightReport.coveredCategories.join('、') }}
            </small>
          </div>
          <div v-if="insightLoading && !visibleInsights.length" class="insight-empty">正在生成异常清单…</div>
          <div v-else-if="visibleInsights.length" class="insight-list">
            <article v-for="item in visibleInsights" :key="item.id" class="insight-card" :class="item.severity" @click="jumpInsight(item)">
              <div class="insight-title">
                <span class="insight-rank">{{ item.rank }}</span>
                <span class="insight-level">{{ severityText(item.severity) }}</span>
                <b>{{ item.title }}</b>
                <strong>{{ item.valueText }}</strong>
              </div>
              <p>{{ item.conclusion }}</p>
              <div class="insight-proof"><span>数据来源</span><em>{{ item.dataSources.join('；') }}</em></div>
              <div class="insight-proof"><span>计算口径</span><em>{{ item.calculation }}</em></div>
              <div class="insight-jump">{{ item.targetLabel }} →</div>
            </article>
          </div>
          <div v-else class="insight-empty">{{ insightEmptyText }}</div>
        </template>
      </section>
      <div v-if="canvasMsg" class="canvas-body md" v-html="canvasHtml"></div>
      <div v-else class="canvas-empty">
        <div class="big">🖼️</div>
        <div style="font-weight:600;margin-bottom:10px">画布待命中</div>
        <div class="muted" style="font-size:12px;line-height:1.9;text-align:left;max-width:300px">
          · 当前期间：<b>{{ periodLabel }}</b><br>
          · 在中间窗口提问，AI 流式预览<br>
          · 回复完成后，结论会自动在此整形渲染<br>
          · 点击任一历史结论气泡也可投射到画布<br>
          · 渲染后点 <b>🎨 设计研报</b> 由设计 AI 排成 16:9 幻灯片
        </div>
      </div>
    </section>

    <!-- B 角色：研报幻灯片查看器 -->
    <SlideDeck v-if="deckOpen" :html="deckHtml" :busy="deckBusy" :stopping="deckStopping" :stopped="deckStopped"
      :complete="deckComplete" :progress="deckProgress"
      :model="deckModel" :title="deckTitle" :error="deckErr" :mode="deckMode" :review="deckReview"
      :fallback-batches="deckFallbackBatches" :repair-busy="deckRepairBusy" :repair-error="deckRepairError"
      :repair-status="deckRepairStatus"
      @close="closeDeck" @save="saveDeck" @regenerate="design(false)" @restart="restartDesign"
      @retry-fallback="retryFallback" @stop="stopDesign" @repair-slide="repairDeckSlide" />
  </div>
</template>

<style scoped>
.image-list { display:flex; flex-wrap:wrap; gap:8px; margin-top:8px; }
.attachments { padding:0 12px; }
.attachment { position:relative; }
.image-thumb { display:block; width:72px; height:64px; padding:3px; border:1px solid var(--border-subtle); background:var(--surface-raised); border-radius:7px; cursor:pointer; }
.image-thumb img { width:100%; height:100%; object-fit:contain; }
.image-remove { position:absolute; right:-5px; top:-6px; width:22px; height:22px; border:0; border-radius:50%; background:var(--text-strong); color:var(--surface-raised); cursor:pointer; }
.image-hint { padding:7px 12px 0; color:var(--text-muted); font-size:11px; line-height:1.5; }
.image-error { padding:7px 12px 0; color:var(--state-negative); font-size:12px; }
.image-preview { position:fixed; inset:0; z-index:10000; background:rgba(0,0,0,.85); display:flex; align-items:center; justify-content:center; padding:60px 20px 20px; }
.image-preview > img { max-width:100%; max-height:100%; object-fit:contain; }
.image-preview > button { position:absolute; top:16px; right:20px; }
.ai3 { display: grid; grid-template-columns: 248px 1fr 1.05fr; gap: 14px; height: calc(100vh - 102px); transition: grid-template-columns .18s; }
.ai3.hist-off { grid-template-columns: 52px 1fr 1.05fr; }
.ai3 > * { min-width: 0; min-height: 0; }

/* 左栏 历史 */
.hist { background: var(--surface-panel); border: 1px solid var(--border-subtle); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; }
.hist-top { display: flex; align-items: center; gap: 8px; padding: 12px 12px 10px; border-bottom: 1px solid var(--border-subtle); }
.hist.collapsed .hist-top { padding: 12px 0; justify-content: center; }
.hist-title { flex: 1; font-size: 15px; font-weight: 700; color: var(--text-strong); }
.icobtn { border: 1px solid var(--border-subtle); background: var(--surface-raised); color: var(--text-muted); width: 28px; height: 28px; border-radius: 7px; cursor: pointer; font-size: 14px; line-height: 1; display: flex; align-items: center; justify-content: center; }
.icobtn:hover { border-color: var(--accent-finance); color: var(--accent-finance); }
.icobtn.new { margin: 10px auto; font-size: 18px; }
.hist-list { flex: 1; min-height: 0; overflow: auto; padding: 8px; }
.conv { display: flex; align-items: center; gap: 6px; padding: 8px 10px; border-radius: 8px; cursor: pointer; border: 1px solid transparent; margin-bottom: 2px; color: var(--text-body); }
.conv:hover { background: var(--surface-hover); }
.conv.on { background: var(--accent-finance-soft); border-color: var(--accent-finance); }
.conv-t { font-size: 13px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; color: var(--text-strong); }
.conv-x { color: var(--text-muted); font-size: 16px; padding: 0 4px; border-radius: 5px; }
.conv-x:hover { background: var(--state-negative-soft); color: var(--state-negative); }

/* 中栏 对话 */
.chatbox { background: var(--surface-panel); border: 1px solid var(--border-subtle); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; min-height: 0; }
.msgs { flex: 1; min-height: 0; overflow: auto; padding: 18px; display: flex; flex-direction: column; gap: 14px; }
.m { max-width: 88%; padding: 12px 14px; border-radius: 12px; font-size: 13px; line-height: 1.8; white-space: pre-wrap; color: var(--text-body); }
.m.u { align-self: flex-end; background: var(--accent-finance); color: var(--surface-app); border-bottom-right-radius: 3px; }
.m.a { align-self: flex-start; background: var(--surface-raised); color: var(--text-body); border-bottom-left-radius: 3px; }
.m.a.pick { cursor: pointer; }
.m.a.pick:hover { background: var(--surface-hover); }
.m-foot { margin-top: 8px; display: flex; gap: 8px; align-items: center; }
.retry-btn { margin-left: auto; border: 0; background: transparent; color: var(--accent-finance); font-size: 11px; cursor: pointer; padding: 2px 0; }
.retry-btn:hover { text-decoration: underline; }
.tpls { display: flex; flex-wrap: wrap; gap: 7px; padding: 0 14px 4px; }
.tpl { font-size: 12px; padding: 5px 10px; border: 1px solid var(--border-subtle); border-radius: 16px; background: var(--surface-raised); cursor: pointer; white-space: nowrap; color: var(--text-body); }
.tpl:hover { border-color: var(--accent-finance); color: var(--accent-finance); }
.inbar { border-top: 1px solid var(--border-subtle); padding: 12px; display: flex; gap: 9px; }
.inbar input.q { flex: 1; min-width: 0; border: 1px solid var(--border-subtle); border-radius: 8px; padding: 9px 12px; font-size: 13px; outline: none; background: var(--surface-raised); color: var(--text-strong); }
.inbar input.q:focus { border-color: var(--accent-finance); }
.btn.stop { background: var(--state-negative-soft); border-color: var(--state-negative); color: var(--state-negative); }
.btn.stop:hover { background: var(--state-negative-soft); }

/* 右栏 画布 */
.canvas { background: var(--surface-panel); border: 1px solid var(--border-subtle); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; min-height: 0; }
.canvas-top { display: flex; align-items: flex-start; justify-content: space-between; gap: 10px; padding: 14px 16px; border-bottom: 1px solid var(--border-subtle); }
.canvas-top h3 { font-size: 15px; color: var(--text-strong); }
.canvas-act { display: flex; align-items: center; gap: 8px; flex-shrink: 0; }
.design-mode { display: inline-flex; align-items: center; gap: 6px; padding: 3px 5px 3px 8px; border: 1px solid var(--state-positive); border-radius: 7px; background: var(--state-positive-soft); color: var(--state-positive); font-size: 11px; font-weight: 700; white-space: nowrap; }
.design-mode select { max-width: 176px; border: 0; outline: 0; background: transparent; color: var(--state-positive); font: inherit; cursor: pointer; }
.design-mode:has(select:disabled) { opacity: .55; }
.canvas-body { flex: 1; min-height: 0; overflow: auto; padding: 18px 22px; }
.canvas-empty { flex: 1; display: flex; flex-direction: column; align-items: center; justify-content: center; color: var(--text-muted); padding: 24px; }
.canvas-empty .big { font-size: 44px; margin-bottom: 12px; }

/* 自动异常与可追溯结论 */
.insight-board { border-bottom: 1px solid var(--border-subtle); background: var(--surface-raised); padding: 11px 13px; max-height: 48%; display: flex; flex-direction: column; gap: 9px; }
.insight-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
.insight-head > div { display: flex; flex-direction: column; }
.insight-head b { font-size: 13px; color: var(--text-strong); }
.insight-head span { color: var(--text-muted); font-size: 9px; margin-top: 2px; }
.insight-scope-note { display: grid; gap: 3px; padding: 8px 10px; border: 1px solid var(--state-attention); border-radius: 7px; background: var(--state-attention-soft); color: var(--state-attention); font-size: 9.5px; line-height: 1.55; }
.insight-scope-note b { font-size: 10.5px; }.insight-scope-note small { color: var(--text-muted); }.insight-scope-note.unsupported { border-color: var(--state-negative); background: var(--state-negative-soft); color: var(--state-negative); }
.insight-list { overflow: auto; display: flex; flex-direction: column; gap: 7px; padding-right: 3px; }
.insight-card { position: relative; background: var(--surface-panel); border: 1px solid var(--border-subtle); border-left: 4px solid var(--state-attention); border-radius: 8px; padding: 9px 10px; cursor: pointer; transition: transform .12s, border-color .12s, box-shadow .12s; }
.insight-card:hover { transform: translateY(-1px); border-color: var(--accent-finance); box-shadow: 0 5px 14px rgb(0 0 0 / .18); }
.insight-card.critical { border-left-color: var(--state-negative); }.insight-card.high { border-left-color: var(--state-attention); }.insight-card.medium { border-left-color: var(--state-attention); }
.insight-title { display: flex; align-items: center; gap: 6px; min-width: 0; }
.insight-title b { font-size: 11px; flex: 1; min-width: 0; color: var(--text-strong); }.insight-title strong { color: var(--text-strong); font-size: 10px; white-space: nowrap; }
.insight-rank { width: 18px; height: 18px; border-radius: 5px; background: var(--surface-raised); color: var(--accent-finance); font-size: 9px; font-weight: 800; display: inline-flex; align-items: center; justify-content: center; }
.insight-level { font-size: 8px; border-radius: 4px; padding: 2px 4px; color: var(--state-attention); background: var(--state-attention-soft); }.critical .insight-level { color: var(--state-negative); background: var(--state-negative-soft); }.high .insight-level { color: var(--state-attention); background: var(--state-attention-soft); }
.insight-card p { font-size: 10px; line-height: 1.55; color: var(--text-muted); margin: 6px 0; }
.insight-proof { display: grid; grid-template-columns: 46px 1fr; gap: 5px; font-size: 8.5px; line-height: 1.45; margin-top: 3px; }
.insight-proof span { color: var(--text-muted); font-weight: 700; }.insight-proof em { color: var(--text-muted); font-style: normal; word-break: break-word; }
.insight-jump { text-align: right; color: var(--accent-finance); font-size: 9px; font-weight: 700; margin-top: 5px; }
.insight-empty,.insight-error { text-align: center; padding: 14px; font-size: 10px; color: var(--text-muted); }
.insight-error { color: var(--state-negative); }
.insight-error small { display: block; margin-top: 8px; color: var(--text-muted); font-size: 10px; line-height: 1.6; text-align: left; }

/* 公共：思考 / 子代理 / 工具 / 光标 */
.think { border: 1px solid var(--state-info); background: var(--state-info-soft); border-radius: 8px; margin-bottom: 8px; overflow: hidden; }
.think-h { display: flex; justify-content: space-between; align-items: center; padding: 6px 10px; font-size: 12px; color: var(--accent-finance); cursor: pointer; user-select: none; font-weight: 600; }
.think-c { color: var(--text-muted); font-weight: 400; }
.think-b { padding: 8px 11px; border-top: 1px dashed var(--state-info); font-size: 12px; line-height: 1.7; color: var(--text-muted); white-space: pre-wrap; max-height: 300px; overflow: auto; }
.subs { border: 1px solid var(--accent-finance); background: var(--accent-finance-soft); border-radius: 8px; padding: 8px 11px; margin-bottom: 8px; }
.subs-h { font-size: 12px; font-weight: 600; color: var(--accent-finance); margin-bottom: 6px; }
.sub-i { display: flex; align-items: flex-start; gap: 7px; font-size: 12px; line-height: 1.6; color: var(--text-body); }
.sub-dot { flex-shrink: 0; width: 16px; text-align: center; color: var(--state-attention); }
.sub-dot.ok { color: var(--state-positive); }
.sub-t { flex: 1; }
.toolbar-ai { font-size: 12px; color: var(--state-positive); background: var(--state-positive-soft); border: 1px solid var(--state-positive); border-radius: 7px; padding: 4px 9px; margin-bottom: 8px; display: inline-block; }
.cursor { animation: blink 1s steps(1) infinite; color: var(--accent-finance); font-weight: 700; }
@keyframes blink { 50% { opacity: 0 } }

/* 画布内 Markdown 排版 */
.md { font-size: 13.5px; line-height: 1.85; color: var(--text-body); }
.md :deep(h1) { font-size: 20px; margin: 6px 0 12px; color: var(--text-strong); }
.md :deep(h2) { font-size: 17px; margin: 18px 0 9px; padding-bottom: 5px; border-bottom: 1px solid var(--border-subtle); color: var(--text-strong); }
.md :deep(h3) { font-size: 15px; margin: 14px 0 7px; color: var(--accent-finance); }
.md :deep(h4) { font-size: 14px; margin: 12px 0 6px; color: var(--text-strong); }
.md :deep(p) { margin: 8px 0; color: var(--text-body); }
.md :deep(ul), .md :deep(ol) { margin: 8px 0 8px 22px; color: var(--text-body); }
.md :deep(li) { margin: 3px 0; }
.md :deep(strong) { color: var(--text-strong); font-weight: 700; }
.md :deep(em) { color: var(--text-body); font-style: italic; }
.md :deep(code) { background: var(--surface-raised); border: 1px solid var(--border-subtle); border-radius: 4px; padding: 1px 5px; font-size: 12px; font-family: Consolas, Menlo, monospace; color: var(--accent-finance); }
.md :deep(pre) { background: #1b2538; color: #e6ecf7; border: 1px solid var(--border-subtle); border-radius: 9px; padding: 13px 15px; overflow: auto; margin: 10px 0; }
.md :deep(pre code) { background: none; border: none; color: inherit; padding: 0; }
.md :deep(blockquote) { border-left: 3px solid var(--accent-finance); background: var(--surface-raised); padding: 8px 14px; margin: 10px 0; color: var(--text-muted); border-radius: 0 8px 8px 0; }
.md :deep(hr) { border: none; border-top: 1px solid var(--border-subtle); margin: 16px 0; }
.md :deep(.md-tbl) { width: 100%; border-collapse: collapse; font-size: 12.5px; margin: 12px 0; }
.md :deep(.md-tbl th), .md :deep(.md-tbl td) { border: 1px solid var(--border-subtle); padding: 7px 10px; text-align: left; color: var(--text-body); }
.md :deep(.md-tbl thead th) { background: var(--surface-raised); color: var(--text-muted); font-weight: 600; }
.md :deep(.md-tbl tbody tr:nth-child(even)) { background: var(--surface-hover); }
.md :deep(.md-tbl tbody tr:hover) { background: var(--surface-raised); }
.md :deep(a) { color: var(--accent-finance); }

@container page-content (max-width: 900px) {
  .ai3,.ai3.hist-off{grid-template-columns:minmax(0,1fr);height:auto}
  .hist,.chatbox,.canvas{height:min(620px,calc(100vh - 150px));min-height:420px}
}
</style>
