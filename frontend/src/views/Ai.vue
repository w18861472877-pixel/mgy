<script setup>
import { ref, nextTick, computed, onActivated, onBeforeUnmount, onMounted, watch } from 'vue'
import { aiStream, aiDesign, saveReport, getConversations, getConversation, delConversation, getAiInsights } from '../api'
import { renderMd } from '../md'
import SlideDeck from './SlideDeck.vue'

defineOptions({ name: 'Ai' }) // 供 keep-alive include 匹配，切换页面保活

const props = defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } })
const emit = defineEmits(['navigate'])
const GREETING = () => ({ role: 'a', text: '你好，我是经营分析助手。我会基于 PG 实时数据帮你做归因、对标、给建议。可多轮追问，历史对话会保留。', model: '' })
const msgs = ref([GREETING()])
const q = ref(''); const busy = ref(false); const stopping = ref(false); const msgsEl = ref(null); const qEl = ref(null)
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
const visibleInsights = computed(() => canvasMsg.value?.insights?.items?.length
  ? canvasMsg.value.insights.items
  : (insightReport.value?.items || []))

function toggleHist() { histCollapsed.value = !histCollapsed.value; localStorage.setItem('ai_hist_collapsed', histCollapsed.value ? '1' : '0') }
async function loadConvs() { try { conversations.value = await getConversations() } catch { /* ignore */ } }
function newChat() { if (busy.value) return; convId.value = null; msgs.value = [GREETING()]; q.value = ''; canvasMsg.value = null }
function pickCanvas(m) { if (m.role === 'a' && m.question) canvasMsg.value = m } // 点击历史助手气泡 → 投射到画布
async function openConv(c) {
  if (busy.value || c.id === convId.value) return
  try {
    const d = await getConversation(c.id)
    msgs.value = d.messages.length
      ? d.messages.map(m => m.role === 'user'
        ? { role: 'u', text: m.content }
        : { role: 'a', text: m.content, model: '', question: '已分析', tools: [] })
      : [GREETING()]
    convId.value = c.id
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

function stopAnalysis() {
  if (!busy.value || !streamController || stopping.value) return
  stopping.value = true
  streamController.abort()
}

async function retryQuestion(m) {
  if (busy.value) return
  q.value = m.question || ''
  await nextTick()
  qEl.value?.focus()
}

async function send(text) {
  const question = (text ?? q.value).trim(); if (!question || busy.value) return
  const controller = new AbortController()
  streamController = controller
  msgs.value.push({ role: 'u', text: question }); q.value = ''; busy.value = true; stopping.value = false
  // 取数组里的响应式代理（直接改原始对象不会触发更新）
  const a = msgs.value[msgs.value.push({ role: 'a', text: '', model: '', question, streaming: true, tools: [], subs: [] }) - 1]
  await scroll()
  try {
    await aiStream(question, props.period, props.company, convId.value, {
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
async function design() {
  const m = canvasMsg.value
  if (!m || !m.text || deckBusy.value) return
  deckOpen.value = true; deckBusy.value = true; deckHtml.value = ''; deckErr.value = ''; deckModel.value = ''
  deckTitle.value = m.question || 'AI 分析结论'
  try {
    await aiDesign({ question: m.question || '', analysis: m.text }, {
      onMeta: (meta) => { deckModel.value = meta.model || '' },
      onError: (msg) => { deckErr.value = msg },
      onDelta: (d) => { deckHtml.value += d }
    })
  } catch (e) {
    deckErr.value = '设计失败：' + (e?.message || e)
  } finally { deckBusy.value = false }
}
async function saveDeck(html) {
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
onActivated(scroll) // 切回页面时滚到底，露出最新分析
onMounted(async () => {
  await loadInsights()
  await loadConvs()
  if (conversations.value.length) await openConv(conversations.value[0]) // 自动续上最近一次会话
})
onBeforeUnmount(() => streamController?.abort())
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
      <div class="inbar">
        <input ref="qEl" class="q" v-model="q" :placeholder="busy ? '可先输入下一条问题，停止后发送…' : '向 AI 提问，例如：分析委外成本上升的原因…'" @keyup.enter="send()" />
        <button class="btn" :class="busy ? 'stop' : 'p'" :disabled="busy ? stopping : !q.trim()" @click="busy ? stopAnalysis() : send()">
          {{ busy ? (stopping ? '停止中…' : '■ 停止') : '发送' }}
        </button>
      </div>
    </section>

    <!-- 右栏：分析画布（回复完成后整形渲染） -->
    <section class="canvas">
      <div class="canvas-top">
        <div>
          <h3>分析画布</h3>
          <div class="muted" style="font-size:11px">{{ canvasMsg ? canvasMsg.question : '回复完成后在此渲染结论' }}</div>
        </div>
        <div v-if="canvasMsg" class="canvas-act">
          <button class="btn p sm" :disabled="deckBusy" @click="design">🎨 设计研报</button>
          <button class="btn o sm" @click="copyCanvas">{{ canvasCopied ? '✓ 已复制' : '复制' }}</button>
          <button class="btn t sm" :disabled="canvasMsg.collected" @click="collect(canvasMsg)">{{ canvasMsg.collected ? '✓ 已采集' : '采集到报告中心' }}</button>
        </div>
      </div>
      <section class="insight-board">
        <div class="insight-head">
          <div><b>自动异常 Top 10</b><span>固定口径实时扫描 · 点击结论查看对应明细</span></div>
          <button class="btn o sm" :disabled="insightLoading" @click="loadInsights">{{ insightLoading ? '扫描中…' : '重新扫描' }}</button>
        </div>
        <div v-if="insightError" class="insight-error">{{ insightError }}</div>
        <div v-else-if="insightLoading && !visibleInsights.length" class="insight-empty">正在生成异常清单…</div>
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
        <div v-else class="insight-empty">当前口径下未发现达到阈值的异常</div>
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
    <SlideDeck v-if="deckOpen" :html="deckHtml" :busy="deckBusy" :model="deckModel" :title="deckTitle" :error="deckErr"
      @close="deckOpen = false" @save="saveDeck" @regenerate="design" />
  </div>
</template>

<style scoped>
.ai3 { display: grid; grid-template-columns: 248px 1fr 1.05fr; gap: 14px; height: calc(100vh - 102px); transition: grid-template-columns .18s; }
.ai3.hist-off { grid-template-columns: 52px 1fr 1.05fr; }
.ai3 > * { min-width: 0; min-height: 0; }

/* 左栏 历史 */
.hist { background: #fff; border: 1px solid var(--line); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; }
.hist-top { display: flex; align-items: center; gap: 8px; padding: 12px 12px 10px; border-bottom: 1px solid var(--line); }
.hist.collapsed .hist-top { padding: 12px 0; justify-content: center; }
.hist-title { flex: 1; font-size: 15px; font-weight: 700; }
.icobtn { border: 1px solid var(--line); background: #fff; color: var(--mut); width: 28px; height: 28px; border-radius: 7px; cursor: pointer; font-size: 14px; line-height: 1; display: flex; align-items: center; justify-content: center; }
.icobtn:hover { border-color: var(--accent); color: var(--accent); }
.icobtn.new { margin: 10px auto; font-size: 18px; }
.hist-list { flex: 1; min-height: 0; overflow: auto; padding: 8px; }
.conv { display: flex; align-items: center; gap: 6px; padding: 8px 10px; border-radius: 8px; cursor: pointer; border: 1px solid transparent; margin-bottom: 2px; }
.conv:hover { background: #f1f4f9; }
.conv.on { background: #eaf1ff; border-color: var(--accent); }
.conv-t { font-size: 13px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.conv-x { color: var(--mut); font-size: 16px; padding: 0 4px; border-radius: 5px; }
.conv-x:hover { background: #fdecec; color: var(--down); }

/* 中栏 对话 */
.chatbox { background: #fff; border: 1px solid var(--line); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; min-height: 0; }
.msgs { flex: 1; min-height: 0; overflow: auto; padding: 18px; display: flex; flex-direction: column; gap: 14px; }
.m { max-width: 88%; padding: 12px 14px; border-radius: 12px; font-size: 13px; line-height: 1.8; white-space: pre-wrap; }
.m.u { align-self: flex-end; background: var(--accent); color: #fff; border-bottom-right-radius: 3px; }
.m.a { align-self: flex-start; background: #f1f4f9; border-bottom-left-radius: 3px; }
.m.a.pick { cursor: pointer; }
.m.a.pick:hover { background: #e9eef6; }
.m-foot { margin-top: 8px; display: flex; gap: 8px; align-items: center; }
.retry-btn { margin-left: auto; border: 0; background: transparent; color: var(--accent); font-size: 11px; cursor: pointer; padding: 2px 0; }
.retry-btn:hover { text-decoration: underline; }
.tpls { display: flex; flex-wrap: wrap; gap: 7px; padding: 0 14px 4px; }
.tpl { font-size: 12px; padding: 5px 10px; border: 1px solid var(--line); border-radius: 16px; background: #fbfcfe; cursor: pointer; white-space: nowrap; }
.tpl:hover { border-color: var(--accent); color: var(--accent); }
.inbar { border-top: 1px solid var(--line); padding: 12px; display: flex; gap: 9px; }
.inbar input.q { flex: 1; min-width: 0; border: 1px solid var(--line); border-radius: 8px; padding: 9px 12px; font-size: 13px; outline: none; }
.inbar input.q:focus { border-color: var(--accent); }
.btn.stop { background: #fff1f2; border-color: #ef4d63; color: #d9364e; }
.btn.stop:hover { background: #ffe5e8; }

/* 右栏 画布 */
.canvas { background: #fff; border: 1px solid var(--line); border-radius: 12px; display: flex; flex-direction: column; overflow: hidden; height: 100%; min-height: 0; }
.canvas-top { display: flex; align-items: flex-start; justify-content: space-between; gap: 10px; padding: 14px 16px; border-bottom: 1px solid var(--line); }
.canvas-top h3 { font-size: 15px; }
.canvas-act { display: flex; gap: 8px; flex-shrink: 0; }
.canvas-body { flex: 1; min-height: 0; overflow: auto; padding: 18px 22px; }
.canvas-empty { flex: 1; display: flex; flex-direction: column; align-items: center; justify-content: center; color: var(--mut); padding: 24px; }
.canvas-empty .big { font-size: 44px; margin-bottom: 12px; }

/* 自动异常与可追溯结论 */
.insight-board { border-bottom: 1px solid var(--line); background: #fbfcfe; padding: 11px 13px; max-height: 48%; display: flex; flex-direction: column; gap: 9px; }
.insight-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; }
.insight-head > div { display: flex; flex-direction: column; }
.insight-head b { font-size: 13px; }
.insight-head span { color: var(--mut); font-size: 9px; margin-top: 2px; }
.insight-list { overflow: auto; display: flex; flex-direction: column; gap: 7px; padding-right: 3px; }
.insight-card { position: relative; background: #fff; border: 1px solid var(--line); border-left: 4px solid #e0a72f; border-radius: 8px; padding: 9px 10px; cursor: pointer; transition: transform .12s, border-color .12s, box-shadow .12s; }
.insight-card:hover { transform: translateY(-1px); border-color: #8eb5f6; box-shadow: 0 5px 14px rgba(34, 70, 120, .09); }
.insight-card.critical { border-left-color: #df4057; }.insight-card.high { border-left-color: #ef7650; }.insight-card.medium { border-left-color: #e0a72f; }
.insight-title { display: flex; align-items: center; gap: 6px; min-width: 0; }
.insight-title b { font-size: 11px; flex: 1; min-width: 0; }.insight-title strong { color: #263b56; font-size: 10px; white-space: nowrap; }
.insight-rank { width: 18px; height: 18px; border-radius: 5px; background: #edf3fb; color: #315e9e; font-size: 9px; font-weight: 800; display: inline-flex; align-items: center; justify-content: center; }
.insight-level { font-size: 8px; border-radius: 4px; padding: 2px 4px; color: #9a6811; background: #fff2d7; }.critical .insight-level { color: #b0223a; background: #ffe7eb; }.high .insight-level { color: #b94b2b; background: #ffede7; }
.insight-card p { font-size: 10px; line-height: 1.55; color: #465b74; margin: 6px 0; }
.insight-proof { display: grid; grid-template-columns: 46px 1fr; gap: 5px; font-size: 8.5px; line-height: 1.45; margin-top: 3px; }
.insight-proof span { color: #73849a; font-weight: 700; }.insight-proof em { color: #5b6d83; font-style: normal; word-break: break-word; }
.insight-jump { text-align: right; color: var(--accent); font-size: 9px; font-weight: 700; margin-top: 5px; }
.insight-empty,.insight-error { text-align: center; padding: 14px; font-size: 10px; color: var(--mut); }.insight-error { color: var(--down); }

/* 公共：思考 / 子代理 / 工具 / 光标 */
.think { border: 1px solid #e2d9f3; background: #f7f4fc; border-radius: 8px; margin-bottom: 8px; overflow: hidden; }
.think-h { display: flex; justify-content: space-between; align-items: center; padding: 6px 10px; font-size: 12px; color: #6b4ea8; cursor: pointer; user-select: none; font-weight: 600; }
.think-c { color: var(--mut); font-weight: 400; }
.think-b { padding: 8px 11px; border-top: 1px dashed #e2d9f3; font-size: 12px; line-height: 1.7; color: #6a6a80; white-space: pre-wrap; max-height: 300px; overflow: auto; }
.subs { border: 1px solid #cfe0fb; background: #f2f7ff; border-radius: 8px; padding: 8px 11px; margin-bottom: 8px; }
.subs-h { font-size: 12px; font-weight: 600; color: var(--accent); margin-bottom: 6px; }
.sub-i { display: flex; align-items: flex-start; gap: 7px; font-size: 12px; line-height: 1.6; color: #4a566f; }
.sub-dot { flex-shrink: 0; width: 16px; text-align: center; color: var(--gold); }
.sub-dot.ok { color: var(--up); }
.sub-t { flex: 1; }
.toolbar-ai { font-size: 12px; color: var(--teal); background: #eafaf7; border: 1px solid #c7ece5; border-radius: 7px; padding: 4px 9px; margin-bottom: 8px; display: inline-block; }
.cursor { animation: blink 1s steps(1) infinite; color: var(--accent); font-weight: 700; }
@keyframes blink { 50% { opacity: 0 } }

/* 画布内 Markdown 排版 */
.md { font-size: 13.5px; line-height: 1.85; color: var(--text); }
.md :deep(h1) { font-size: 20px; margin: 6px 0 12px; }
.md :deep(h2) { font-size: 17px; margin: 18px 0 9px; padding-bottom: 5px; border-bottom: 1px solid var(--line); }
.md :deep(h3) { font-size: 15px; margin: 14px 0 7px; color: var(--accent); }
.md :deep(h4) { font-size: 14px; margin: 12px 0 6px; }
.md :deep(p) { margin: 8px 0; }
.md :deep(ul), .md :deep(ol) { margin: 8px 0 8px 22px; }
.md :deep(li) { margin: 3px 0; }
.md :deep(strong) { color: #16203a; }
.md :deep(code) { background: #f1f4f9; border: 1px solid var(--line); border-radius: 4px; padding: 1px 5px; font-size: 12px; font-family: Consolas, Menlo, monospace; }
.md :deep(pre) { background: #1b2538; color: #e6ecf7; border-radius: 9px; padding: 13px 15px; overflow: auto; margin: 10px 0; }
.md :deep(pre code) { background: none; border: none; color: inherit; padding: 0; }
.md :deep(blockquote) { border-left: 3px solid var(--accent); background: #f7f9fc; padding: 8px 14px; margin: 10px 0; color: var(--mut); border-radius: 0 8px 8px 0; }
.md :deep(hr) { border: none; border-top: 1px solid var(--line); margin: 16px 0; }
.md :deep(.md-tbl) { width: 100%; border-collapse: collapse; font-size: 12.5px; margin: 12px 0; }
.md :deep(.md-tbl th), .md :deep(.md-tbl td) { border: 1px solid var(--line); padding: 7px 10px; text-align: left; }
.md :deep(.md-tbl thead th) { background: #f7f9fc; color: var(--mut); font-weight: 600; }
.md :deep(.md-tbl tbody tr:nth-child(even)) { background: #fafbfd; }
.md :deep(a) { color: var(--accent); }
</style>
