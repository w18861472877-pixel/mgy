<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { aiStream } from '../api'
import { renderMd } from '../md'
import pandaAnalyze from '../assets/panda/panda-analyze.png'
import pandaCelebrate from '../assets/panda/panda-celebrate.png'
import pandaWave from '../assets/panda/panda-wave.png'

const props = defineProps({
  period: { type: String, default: 'all' },
  company: { type: String, default: 'all' },
  pageName: { type: String, default: '经营概览' }
})

const STORAGE_KEY = 'finance-panda-assistant-position-v1'
const PANEL_STORAGE_KEY = 'finance-panda-assistant-panel-position-v1'
const HINT_KEY = 'finance-panda-assistant-hint-seen-v1'
const poses = [pandaWave, pandaAnalyze, pandaCelebrate]
const petEl = ref(null)
const panelEl = ref(null)
const chatEl = ref(null)
const questionInput = ref(null)
const position = ref({ x: 0, y: 0 })
const panelPosition = ref({ x: 24, y: 24 })
const poseIndex = ref(0)
const panelOpen = ref(false)
const panelPositioned = ref(false)
const dragging = ref(false)
const moved = ref(false)
const panelDragging = ref(false)
const panelMoved = ref(false)
const petReacting = ref(false)
const busy = ref(false)
const stopping = ref(false)
const error = ref('')
const question = ref('')
const messages = ref([])
const conversationId = ref(null)
const showHint = ref(true)
let dragStart = null
let panelDragStart = null
let requestController = null
let poseTimer = null
let celebrateTimer = null
let hintTimer = null
let reactionTimer = null

const currentPose = computed(() => busy.value ? pandaAnalyze : poses[poseIndex.value])
const currentPoseName = computed(() => busy.value ? 'analyze' : ['wave', 'analyze', 'celebrate'][poseIndex.value])
const celebrating = computed(() => !busy.value && poseIndex.value === 2)
const periodLabel = computed(() => {
  if (props.period === 'all') return '全部期间'
  if (props.period === 'none') return '未选择期间'
  const values = String(props.period || '').split(',').map((item) => item.trim()).filter(Boolean)
  if (values.length === 1) return values[0]
  return values.length ? `已选 ${values.length} 个期间` : '全部期间'
})
const companyLabel = computed(() => props.company === 'all' ? '全部公司' : props.company)
const currentPageGreeting = computed(() =>
  `你好，我是熊猫经营助手。你现在位于“${props.pageName}”，可以问我经营表现、利润变化、费用异常、SKU盈利、生产成本或改善建议。`
)
const petStyle = computed(() => ({ left: `${position.value.x}px`, top: `${position.value.y}px` }))
const panelStyle = computed(() => ({
  left: `${panelPosition.value.x}px`,
  top: `${panelPosition.value.y}px`,
  visibility: panelPositioned.value ? 'visible' : 'hidden'
}))

function clampPosition(next) {
  const width = petEl.value?.offsetWidth || 116
  const height = petEl.value?.offsetHeight || 116
  return {
    x: Math.min(Math.max(8, Number(next.x) || 8), Math.max(8, window.innerWidth - width - 8)),
    y: Math.min(Math.max(70, Number(next.y) || 70), Math.max(70, window.innerHeight - height - 8))
  }
}

function savePosition() {
  try { localStorage.setItem(STORAGE_KEY, JSON.stringify(position.value)) } catch { /* storage may be unavailable */ }
}

function restorePosition() {
  let saved = null
  try { saved = JSON.parse(localStorage.getItem(STORAGE_KEY) || 'null') } catch { saved = null }
  position.value = clampPosition(saved && Number.isFinite(Number(saved.x)) && Number.isFinite(Number(saved.y))
    ? saved
    : { x: window.innerWidth - 148, y: window.innerHeight - 166 })
}

function clampPanelPosition(next) {
  const margin = window.innerWidth <= 640 ? 10 : 12
  const width = panelEl.value?.offsetWidth || Math.min(440, window.innerWidth - margin * 2)
  const height = panelEl.value?.offsetHeight || Math.min(680, window.innerHeight - margin * 2)
  const x = Number(next?.x)
  const y = Number(next?.y)
  return {
    x: Math.min(Math.max(margin, Number.isFinite(x) ? x : margin), Math.max(margin, window.innerWidth - width - margin)),
    y: Math.min(Math.max(margin, Number.isFinite(y) ? y : margin), Math.max(margin, window.innerHeight - height - margin))
  }
}

function savePanelPosition() {
  try { localStorage.setItem(PANEL_STORAGE_KEY, JSON.stringify(panelPosition.value)) } catch { /* storage may be unavailable */ }
}

function restorePanelPosition() {
  let saved = null
  try { saved = JSON.parse(localStorage.getItem(PANEL_STORAGE_KEY) || 'null') } catch { saved = null }
  const width = panelEl.value?.offsetWidth || Math.min(440, window.innerWidth - 24)
  const height = panelEl.value?.offsetHeight || Math.min(680, window.innerHeight - 24)
  panelPosition.value = clampPanelPosition(saved && Number.isFinite(Number(saved.x)) && Number.isFinite(Number(saved.y))
    ? saved
    : { x: window.innerWidth - width - 24, y: window.innerHeight - height - 24 })
}

function startDrag(event) {
  if (event.button !== undefined && event.button !== 0) return
  dragging.value = true
  moved.value = false
  dragStart = {
    pointerX: event.clientX,
    pointerY: event.clientY,
    x: position.value.x,
    y: position.value.y
  }
  event.currentTarget.setPointerCapture?.(event.pointerId)
}

function moveDrag(event) {
  if (!dragging.value || !dragStart) return
  const dx = event.clientX - dragStart.pointerX
  const dy = event.clientY - dragStart.pointerY
  if (Math.abs(dx) + Math.abs(dy) > 5) moved.value = true
  position.value = clampPosition({ x: dragStart.x + dx, y: dragStart.y + dy })
  event.preventDefault()
}

function finishDrag(event, cancelled = false) {
  if (!dragging.value) return
  dragging.value = false
  dragStart = null
  event.currentTarget.releasePointerCapture?.(event.pointerId)
  if (moved.value) savePosition()
  else if (!cancelled) {
    activatePet()
  }
}

function playPetReaction() {
  window.clearTimeout(reactionTimer)
  petReacting.value = true
  reactionTimer = window.setTimeout(() => { petReacting.value = false }, 900)
}

function activatePet() {
  playPetReaction()
  togglePanel()
}

function startPanelDrag(event) {
  if (event.button !== undefined && event.button !== 0) return
  if (event.target instanceof Element && event.target.closest('button, input, textarea, select, a')) return
  panelDragging.value = true
  panelMoved.value = false
  panelDragStart = {
    pointerX: event.clientX,
    pointerY: event.clientY,
    x: panelPosition.value.x,
    y: panelPosition.value.y
  }
  event.currentTarget.setPointerCapture?.(event.pointerId)
  event.preventDefault()
}

function movePanelDrag(event) {
  if (!panelDragging.value || !panelDragStart) return
  const dx = event.clientX - panelDragStart.pointerX
  const dy = event.clientY - panelDragStart.pointerY
  if (Math.abs(dx) + Math.abs(dy) > 4) panelMoved.value = true
  panelPosition.value = clampPanelPosition({ x: panelDragStart.x + dx, y: panelDragStart.y + dy })
  event.preventDefault()
}

function finishPanelDrag(event) {
  if (!panelDragging.value) return
  panelDragging.value = false
  panelDragStart = null
  event.currentTarget.releasePointerCapture?.(event.pointerId)
  if (panelMoved.value) savePanelPosition()
}

function initializeConversation() {
  if (messages.value.length) return
  messages.value = [{
    role: 'assistant',
    text: currentPageGreeting.value,
    isGreeting: true
  }]
}

async function togglePanel() {
  showHint.value = false
  try { localStorage.setItem(HINT_KEY, '1') } catch { /* storage may be unavailable */ }
  panelOpen.value = !panelOpen.value
  if (!panelOpen.value) return
  panelPositioned.value = false
  initializeConversation()
  await nextTick()
  restorePanelPosition()
  panelPositioned.value = true
  await scrollChat()
  questionInput.value?.focus()
}

function closePanel() {
  panelOpen.value = false
}

function answerHtml(text) {
  return renderMd(text || '')
}

async function scrollChat() {
  await nextTick()
  if (chatEl.value) chatEl.value.scrollTop = chatEl.value.scrollHeight
}

function stopAnswer() {
  if (!busy.value || !requestController || stopping.value) return
  stopping.value = true
  requestController.abort()
}

function celebrate() {
  window.clearTimeout(celebrateTimer)
  poseIndex.value = 2
  celebrateTimer = window.setTimeout(() => { poseIndex.value = 0 }, 5000)
}

async function askAssistant() {
  const userQuestion = question.value.trim()
  if (!userQuestion || busy.value) return
  panelOpen.value = true
  initializeConversation()
  const controller = new AbortController()
  requestController = controller
  busy.value = true
  stopping.value = false
  error.value = ''
  messages.value.push({ role: 'user', text: userQuestion })
  question.value = ''
  const answer = messages.value[messages.value.push({ role: 'assistant', text: '', model: '', streaming: true }) - 1]
  await scrollChat()
  try {
    await aiStream(userQuestion, props.period, props.company, conversationId.value, {
      sourcePage: props.pageName,
      onMeta: (meta) => {
        answer.model = meta.model || ''
        if (meta.conversationId) conversationId.value = Number(meta.conversationId)
      },
      onDelta: async (text) => {
        answer.text += text
        await scrollChat()
      },
      signal: controller.signal
    })
    if (!answer.text) answer.text = '熊猫助手没有返回内容，请换个问题再试。'
    celebrate()
  } catch (requestError) {
    if (controller.signal.aborted || requestError?.name === 'AbortError') {
      answer.stopped = true
      if (!answer.text) answer.text = '已停止本次分析，可以重新提问。'
    } else {
      error.value = '熊猫助手分析失败：' + (requestError?.response?.data?.detail || requestError?.response?.data?.message || requestError.message)
      answer.text = error.value
    }
  } finally {
    if (requestController === controller) requestController = null
    answer.streaming = false
    busy.value = false
    stopping.value = false
    if (conversationId.value) {
      window.dispatchEvent(new CustomEvent('finance-ai-conversations-changed', {
        detail: { conversationId: conversationId.value, source: 'panda' }
      }))
    }
    await scrollChat()
  }
}

function askPreset(value) {
  if (busy.value) return
  question.value = value
  askAssistant()
}

function onResize() {
  position.value = clampPosition(position.value)
  savePosition()
  if (panelOpen.value && panelPositioned.value) {
    panelPosition.value = clampPanelPosition(panelPosition.value)
    savePanelPosition()
  }
}

function onKeydown(event) {
  if (event.key === 'Escape' && panelOpen.value) closePanel()
}

onMounted(async () => {
  await nextTick()
  restorePosition()
  try { showHint.value = localStorage.getItem(HINT_KEY) !== '1' } catch { showHint.value = true }
  poseTimer = window.setInterval(() => {
    if (!busy.value && !dragging.value) poseIndex.value = (poseIndex.value + 1) % poses.length
  }, 6500)
  hintTimer = window.setTimeout(() => { showHint.value = false }, 9000)
  window.addEventListener('resize', onResize)
  window.addEventListener('keydown', onKeydown)
})

onBeforeUnmount(() => {
  requestController?.abort()
  window.clearInterval(poseTimer)
  window.clearTimeout(celebrateTimer)
  window.clearTimeout(hintTimer)
  window.clearTimeout(reactionTimer)
  window.removeEventListener('resize', onResize)
  window.removeEventListener('keydown', onKeydown)
})

watch(() => props.pageName, () => {
  const greeting = messages.value.find(message => message.isGreeting)
  if (greeting) greeting.text = currentPageGreeting.value
})
</script>

<template>
  <Teleport to="body">
    <div class="panda-assistant-layer">
      <div
        ref="petEl"
        class="panda-pet"
        :class="{ dragging, busy, reacting: petReacting, celebrating }"
        :style="petStyle"
        role="button"
        tabindex="0"
        aria-label="打开熊猫经营助手，可拖动位置"
        title="拖动熊猫调整位置，点击打开AI提问"
        @pointerdown="startDrag"
        @pointermove="moveDrag"
        @pointerup="finishDrag"
        @pointercancel="finishDrag($event, true)"
        @keydown.enter.prevent="activatePet"
        @keydown.space.prevent="activatePet"
      >
        <div v-if="showHint && !panelOpen" class="panda-tip">拖动我 · 点击提问</div>
        <div class="panda-ground"></div>
        <div class="panda-motion" :class="`pose-${currentPoseName}`">
          <Transition name="panda-pose" mode="out-in">
            <img :key="currentPose" :src="currentPose" alt="熊猫经营助手" draggable="false" />
          </Transition>
          <span class="panda-blink-eyes" aria-hidden="true">
            <i class="panda-eye panda-eye-left"></i>
            <i class="panda-eye panda-eye-right"></i>
          </span>
          <span class="panda-sparkles" aria-hidden="true">
            <i></i><i></i><i></i>
          </span>
        </div>
        <span v-if="petReacting" class="panda-heart" aria-hidden="true">♥</span>
        <span v-if="busy" class="panda-thinking"><i></i><i></i><i></i></span>
      </div>

      <Transition name="panda-panel">
        <section
          v-if="panelOpen"
          ref="panelEl"
          class="panda-panel"
          :class="{ dragging: panelDragging }"
          :style="panelStyle"
          role="dialog"
          aria-modal="false"
          aria-label="熊猫经营助手提问框"
        >
          <header
            class="panda-panel-head"
            title="按住标题栏拖动对话框"
            @pointerdown="startPanelDrag"
            @pointermove="movePanelDrag"
            @pointerup="finishPanelDrag"
            @pointercancel="finishPanelDrag"
          >
            <div class="panda-panel-identity">
              <img :src="pandaWave" alt="" />
              <div>
                <h3>熊猫经营助手</h3>
                <p>{{ props.pageName }} · {{ periodLabel }} · {{ companyLabel }}</p>
              </div>
            </div>
            <div class="panda-panel-actions">
              <span v-if="busy" class="panda-status">{{ stopping ? '正在停止…' : '正在分析…' }}</span>
              <span class="panda-drag-grip" aria-hidden="true">⠿</span>
              <button type="button" class="panda-close" aria-label="关闭提问框" @click="closePanel">×</button>
            </div>
          </header>

          <div ref="chatEl" class="panda-chat">
            <div v-for="(message, index) in messages" :key="index" class="panda-message" :class="message.role">
              <div class="panda-message-avatar">
                <img v-if="message.role === 'assistant'" :src="pandaWave" alt="" />
                <span v-else>我</span>
              </div>
              <div class="panda-bubble">
                <div v-if="message.role === 'assistant'" class="panda-answer" v-html="answerHtml(message.text || (message.streaming ? '正在分析…' : ''))"></div>
                <div v-else>{{ message.text }}</div>
                <small v-if="message.stopped">已停止 · 可继续提问</small>
                <small v-else-if="message.model">{{ message.model }}</small>
              </div>
            </div>
          </div>

          <div v-if="error" class="panda-error">{{ error }}</div>

          <div class="panda-presets">
            <button type="button" :disabled="busy" @click="askPreset('本期营业利润变化的主要原因是什么？')">利润变化</button>
            <button type="button" :disabled="busy" @click="askPreset('当前页面有哪些异常需要重点关注？')">异常关注</button>
            <button type="button" :disabled="busy" @click="askPreset('请给出本期经营改善建议。')">改善建议</button>
          </div>

          <div class="panda-input-row">
            <input
              ref="questionInput"
              v-model="question"
              :placeholder="busy ? '分析完成或停止后可继续提问…' : '输入经营问题，按 Enter 发送'"
              @keyup.enter="askAssistant"
            />
            <button type="button" :class="{ stop: busy }" :disabled="busy ? stopping : !question.trim()" @click="busy ? stopAnswer() : askAssistant()">
              {{ busy ? (stopping ? '停止中…' : '■ 停止') : '发送' }}
            </button>
          </div>
        </section>
      </Transition>
    </div>
  </Teleport>
</template>

<style scoped>
.panda-assistant-layer{position:fixed;inset:0;z-index:1500;pointer-events:none;font-family:"Microsoft YaHei","微软雅黑",system-ui,sans-serif}
.panda-pet{position:fixed;width:118px;height:118px;pointer-events:auto;touch-action:none;user-select:none;cursor:grab;outline:none;z-index:2;filter:drop-shadow(0 12px 14px rgba(18,43,77,.2));transition:filter .2s ease}
.panda-pet:focus-visible{border-radius:34px;box-shadow:0 0 0 4px rgba(47,111,237,.24)}
.panda-pet.dragging{cursor:grabbing;filter:drop-shadow(0 18px 18px rgba(18,43,77,.28))}
.panda-motion{position:absolute;inset:0;display:grid;place-items:center;transform-origin:50% 88%;animation:panda-idle 5.2s ease-in-out infinite}
.panda-pet.dragging .panda-motion{animation:none;transform:scale(1.04) rotate(-2deg)}
.panda-pet.busy .panda-motion{animation:panda-think 1.5s ease-in-out infinite}
.panda-pet.reacting:not(.busy) .panda-motion{animation:panda-react .9s cubic-bezier(.2,.8,.25,1)}
.panda-pet.celebrating:not(.busy):not(.reacting) .panda-motion{animation:panda-celebrate 1.35s ease-in-out infinite}
.panda-motion img{width:100%;height:100%;object-fit:contain;display:block;pointer-events:none}
.panda-motion.pose-wave{--eye-left-x:46%;--eye-left-y:37%;--eye-right-x:63.7%;--eye-right-y:38.5%;--eye-left-rotate:-8deg;--eye-right-rotate:7deg}
.panda-motion.pose-analyze{--eye-left-x:37.1%;--eye-left-y:40.5%;--eye-right-x:56.2%;--eye-right-y:42.5%;--eye-left-rotate:-5deg;--eye-right-rotate:7deg}
.panda-motion.pose-celebrate{--eye-left-x:44.6%;--eye-left-y:36.2%;--eye-right-x:62.7%;--eye-right-y:37%;--eye-left-rotate:-7deg;--eye-right-rotate:7deg}
.panda-blink-eyes{position:absolute;inset:0;z-index:2;pointer-events:none}
.panda-eye{position:absolute;width:10.5%;height:13.5%;border-radius:50%;background:#232426;opacity:0;transform:translate(-50%,-50%) rotate(var(--eye-rotate)) scaleY(.12);transform-origin:50% 55%;animation:panda-blink 5.8s linear infinite}
.panda-eye::after{content:"";position:absolute;left:19%;right:19%;top:52%;height:2px;border-radius:50%;background:rgba(255,239,218,.76);box-shadow:0 1px 1px rgba(0,0,0,.22)}
.panda-eye-left{left:var(--eye-left-x);top:var(--eye-left-y);--eye-rotate:var(--eye-left-rotate)}
.panda-eye-right{left:var(--eye-right-x);top:var(--eye-right-y);--eye-rotate:var(--eye-right-rotate);animation-delay:.035s}
.panda-sparkles{position:absolute;inset:0;z-index:3;pointer-events:none}
.panda-sparkles i{position:absolute;color:#58a3ff;font-style:normal;opacity:0;filter:drop-shadow(0 2px 3px rgba(47,111,237,.2))}
.panda-sparkles i::before{content:"✦"}
.panda-sparkles i:nth-child(1){right:8%;top:13%;font-size:14px;animation:panda-sparkle 6.4s ease-in-out infinite}
.panda-sparkles i:nth-child(2){right:0;top:29%;font-size:9px;animation:panda-sparkle 6.4s .28s ease-in-out infinite}
.panda-sparkles i:nth-child(3){left:12%;top:7%;font-size:8px;color:#ffb15c;animation:panda-sparkle 6.4s .52s ease-in-out infinite}
.panda-motion.pose-analyze .panda-sparkles i{color:#77b5ff;animation-duration:4.2s}
.panda-motion.pose-celebrate .panda-sparkles i{color:#ffb15c;animation-duration:2.1s}
.panda-heart{position:absolute;left:50%;top:6px;z-index:4;color:#ff6f91;font-size:20px;line-height:1;text-shadow:0 3px 8px rgba(255,85,125,.28);pointer-events:none;animation:panda-heart-pop .9s cubic-bezier(.2,.8,.2,1) both}
.panda-ground{position:absolute;left:25%;right:25%;bottom:5px;height:13px;border-radius:50%;background:rgba(30,59,92,.14);filter:blur(5px);animation:panda-shadow 5.2s ease-in-out infinite}
.panda-pet.reacting .panda-ground{animation:panda-shadow-react .9s ease-out}
.panda-tip{position:absolute;right:88px;top:2px;min-width:142px;padding:9px 12px;border:1px solid #dbe8fb;border-radius:13px;background:rgba(255,255,255,.96);box-shadow:0 10px 28px rgba(39,84,145,.15);color:#244160;font-size:12px;font-weight:800;white-space:nowrap;animation:panda-tip-in .35s ease both}
.panda-tip::after{content:"";position:absolute;right:-7px;top:23px;width:12px;height:12px;background:#fff;border-top:1px solid #dbe8fb;border-right:1px solid #dbe8fb;transform:rotate(45deg)}
.panda-thinking{position:absolute;right:4px;top:4px;display:flex;gap:3px;padding:7px 8px;border-radius:14px;background:#fff;box-shadow:0 6px 18px rgba(35,80,140,.18)}
.panda-thinking i{width:5px;height:5px;border-radius:50%;background:#2f6fed;animation:panda-dot 1s ease-in-out infinite}
.panda-thinking i:nth-child(2){animation-delay:.15s}.panda-thinking i:nth-child(3){animation-delay:.3s}
.panda-panel{position:fixed;width:min(440px,calc(100vw - 24px));max-height:min(680px,calc(100vh - 24px));display:flex;flex-direction:column;pointer-events:auto;overflow:hidden;border:1px solid rgba(185,207,239,.88);border-radius:22px;background:linear-gradient(180deg,#fff 0%,#f6faff 100%);box-shadow:0 24px 70px rgba(24,55,95,.24);z-index:4;will-change:left,top}
.panda-panel.dragging{transition:none!important;box-shadow:0 30px 80px rgba(24,55,95,.3)}
.panda-panel-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:14px 16px;border-bottom:1px solid #e4edf9;background:linear-gradient(135deg,#f8fbff,#edf5ff);cursor:grab;touch-action:none;user-select:none}
.panda-panel.dragging .panda-panel-head{cursor:grabbing}
.panda-panel-identity{display:flex;align-items:center;min-width:0;gap:10px}.panda-panel-identity>img{width:48px;height:48px;object-fit:contain}.panda-panel-identity div{min-width:0}
.panda-panel-identity h3{margin:0;color:#172d4b;font-size:17px}.panda-panel-identity p{margin:3px 0 0;max-width:275px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:#71839d;font-size:11px}
.panda-panel-actions{display:flex;align-items:center;gap:8px}.panda-status{color:#2f6fed;font-size:11px;font-weight:800;white-space:nowrap}.panda-drag-grip{color:#91a6c2;font-size:20px;line-height:1;pointer-events:none}.panda-close{width:32px;height:32px;border:1px solid #dbe7f7;border-radius:10px;background:#fff;color:#647995;font-size:23px;line-height:1;cursor:pointer}.panda-close:hover{background:#edf5ff;color:#2f6fed}
.panda-chat{min-height:250px;max-height:360px;overflow:auto;padding:16px;display:flex;flex-direction:column;gap:12px;scrollbar-width:thin;scrollbar-color:#c9d9ef transparent}
.panda-message{display:flex;align-items:flex-start;gap:8px}.panda-message.user{flex-direction:row-reverse}.panda-message-avatar{width:34px;height:34px;flex:0 0 34px;display:grid;place-items:center;border-radius:11px;background:#eaf3ff;color:#59718f;font-size:12px;font-weight:800;overflow:hidden}.panda-message-avatar img{width:36px;height:36px;object-fit:contain}
.panda-bubble{max-width:calc(100% - 48px);padding:10px 12px;border:1px solid #e1eaf7;border-radius:14px;background:#fff;color:#253b58;font-size:13px;line-height:1.65;box-shadow:0 4px 14px rgba(39,84,145,.06)}.panda-message.user .panda-bubble{border-color:#2f6fed;background:#2f6fed;color:#fff}.panda-bubble small{display:block;margin-top:5px;color:#8394aa;font-size:10px}.panda-message.user .panda-bubble small{color:rgba(255,255,255,.72)}
.panda-answer :deep(p){margin:0 0 7px}.panda-answer :deep(p:last-child){margin-bottom:0}.panda-answer :deep(ul),.panda-answer :deep(ol){margin:6px 0;padding-left:20px}.panda-answer :deep(strong){color:#153a6a}
.panda-error{margin:0 16px 10px;padding:9px 11px;border-radius:10px;background:#fff1f3;color:#cc3651;font-size:12px}
.panda-presets{display:flex;gap:7px;flex-wrap:wrap;padding:0 16px 10px}.panda-presets button{border:1px solid #cfe0f7;border-radius:999px;padding:7px 10px;background:#fff;color:#315579;font-size:11px;font-weight:700;cursor:pointer}.panda-presets button:hover{border-color:#8ebcff;background:#edf5ff;color:#1e5fc4}.panda-presets button:disabled{opacity:.55;cursor:not-allowed}
.panda-input-row{display:grid;grid-template-columns:1fr 82px;gap:8px;padding:12px 16px 16px;border-top:1px solid #e5edf8;background:rgba(255,255,255,.82)}.panda-input-row input{min-width:0;border:1px solid #cfdef2;border-radius:12px;padding:10px 11px;background:#fff;color:#1b304d;font-size:13px;outline:none}.panda-input-row input:focus{border-color:#7db0f5;box-shadow:0 0 0 3px rgba(47,111,237,.12)}.panda-input-row button{border:0;border-radius:12px;background:linear-gradient(135deg,#2f6fed,#65a8ff);color:#fff;font-size:13px;font-weight:800;cursor:pointer;box-shadow:0 8px 18px rgba(47,111,237,.2)}.panda-input-row button.stop{border:1px solid #f2a7b2;background:#fff1f3;color:#d33550;box-shadow:none}.panda-input-row button:disabled{opacity:.55;cursor:not-allowed}
.panda-pose-enter-active,.panda-pose-leave-active{transition:opacity .25s ease,transform .25s ease}.panda-pose-enter-from{opacity:0;transform:scale(.86) rotate(5deg)}.panda-pose-leave-to{opacity:0;transform:scale(.9) rotate(-5deg)}
.panda-panel-enter-active,.panda-panel-leave-active{transition:opacity .22s ease,transform .28s cubic-bezier(.2,.8,.2,1)}.panda-panel-enter-from,.panda-panel-leave-to{opacity:0;transform:translateY(18px) scale(.96)}
@keyframes panda-idle{0%,100%{transform:translateY(0) rotate(-1deg) scale(1)}22%{transform:translateY(-3px) rotate(.4deg) scale(1.015,.99)}48%{transform:translateY(-7px) rotate(1.35deg) scale(.99,1.015)}72%{transform:translateY(-3px) rotate(-.35deg) scale(1.012,.992)}}
@keyframes panda-think{0%,100%{transform:translateY(0) rotate(-2deg)}50%{transform:translateY(-4px) rotate(2deg)}}
@keyframes panda-react{0%{transform:translateY(0) rotate(0) scale(1)}28%{transform:translateY(-14px) rotate(-5deg) scale(.94,1.08)}52%{transform:translateY(-7px) rotate(5deg) scale(1.06,.96)}74%{transform:translateY(-2px) rotate(-2deg) scale(.98,1.02)}100%{transform:none}}
@keyframes panda-celebrate{0%,100%{transform:translateY(0) rotate(-2deg)}50%{transform:translateY(-10px) rotate(2deg) scale(1.035)}}
@keyframes panda-blink{0%,44%,47.6%,50.5%,100%{opacity:0;transform:translate(-50%,-50%) rotate(var(--eye-rotate)) scaleY(.12)}45%,46.8%,48.7%,49.7%{opacity:1;transform:translate(-50%,-50%) rotate(var(--eye-rotate)) scaleY(1)}}
@keyframes panda-sparkle{0%,68%,100%{opacity:0;transform:translateY(5px) scale(.4) rotate(-16deg)}73%{opacity:1;transform:translateY(0) scale(1.15) rotate(8deg)}80%{opacity:.75;transform:translateY(-3px) scale(.8) rotate(20deg)}}
@keyframes panda-heart-pop{0%{opacity:0;transform:translate(-50%,12px) scale(.3) rotate(-10deg)}35%{opacity:1;transform:translate(-50%,-10px) scale(1.2) rotate(8deg)}72%{opacity:.9;transform:translate(-50%,-22px) scale(.9) rotate(-4deg)}100%{opacity:0;transform:translate(-50%,-32px) scale(.65) rotate(4deg)}}
@keyframes panda-shadow{0%,100%{transform:scaleX(1);opacity:.8}48%{transform:scaleX(.8);opacity:.46}}
@keyframes panda-shadow-react{0%,100%{transform:scaleX(1);opacity:.8}32%{transform:scaleX(.68);opacity:.34}58%{transform:scaleX(.9);opacity:.58}}
@keyframes panda-dot{0%,60%,100%{transform:translateY(0);opacity:.45}30%{transform:translateY(-3px);opacity:1}}
@keyframes panda-tip-in{from{opacity:0;transform:translateX(8px) scale(.96)}to{opacity:1;transform:none}}
@media(max-width:640px){.panda-pet{width:96px;height:96px}.panda-tip{right:76px;top:-4px}.panda-panel{width:calc(100vw - 20px);max-height:calc(100vh - 20px);border-radius:18px}.panda-chat{min-height:220px;max-height:calc(100vh - 280px)}.panda-panel-identity p{max-width:190px}.panda-input-row{grid-template-columns:1fr 74px;padding:10px 12px 12px}.panda-presets{padding-left:12px;padding-right:12px}}
@media(prefers-reduced-motion:reduce){.panda-motion,.panda-ground,.panda-thinking i,.panda-eye,.panda-sparkles i,.panda-heart{animation:none!important}.panda-eye,.panda-sparkles i,.panda-heart{display:none}.panda-pose-enter-active,.panda-pose-leave-active,.panda-panel-enter-active,.panda-panel-leave-active{transition:none!important}}
</style>
