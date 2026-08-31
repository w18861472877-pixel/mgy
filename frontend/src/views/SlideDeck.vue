<script setup>
// 研报幻灯片查看器：把设计(B)角色产出的 HTML（若干 <section class="slide">）放进锁定 16:9 的画板逐页渲染。
import { ref, computed, watch, nextTick, onActivated, onMounted, onBeforeUnmount, onDeactivated } from 'vue'
import SlideCanvas from '../components/SlideCanvas.vue'
import { captureSlideImages } from '../reportExport'
import { splitSlideHtml } from '../slideHtml'

const props = defineProps({
  html: { type: String, default: '' },     // 累积的设计 HTML（可为流式中间态）
  busy: { type: Boolean, default: false },  // 是否仍在生成
  stopping: { type: Boolean, default: false },
  stopped: { type: Boolean, default: false },
  complete: { type: Boolean, default: false }, // 是否已通过服务端完整性校验
  progress: { type: String, default: '' },
  model: { type: String, default: '' },     // 设计模型名
  title: { type: String, default: '研报' }, // 取自分析问题
  error: { type: String, default: '' },
  mode: { type: String, default: 'ultra' },
  review: { type: Array, default: () => [] }, // 待核对数字（格式/单位差异），仅提示不阻断保存
  fallbackBatches: { type: Array, default: () => [] }, // 由固定模板补齐的批次序号，可用设计模型重做
  repairBusy: { type: Boolean, default: false },
  repairError: { type: String, default: '' },
  repairStatus: { type: String, default: '' }
})
const emit = defineEmits(['close', 'save', 'regenerate', 'restart', 'retry-fallback', 'stop', 'repair-slide'])

const slides = computed(() => splitSlideHtml(props.html))

const idx = ref(0)
const copied = ref(false)
const presenting = ref(false)
const stageEl = ref(null)
const canvasWrapEl = ref(null)
const repairInputEl = ref(null)
const repairOpen = ref(false)
const repairScreenshot = ref('')
const repairCaptureBusy = ref(false)
const repairLocalError = ref('')
const repairInstruction = ref('')
const repairThreads = ref({})
const repairAwaitingReply = ref(false)
const cur = computed(() => slides.value[idx.value] || '')
const repairThread = computed(() => repairThreads.value[String(idx.value)] || [])
const modeLabel = computed(() => (
  props.mode === 'ultra'
    ? '极省固定模板'
    : props.mode === 'economy'
      ? '节省断点模式'
      : '创意设计模式'
))
const regenerateLabel = computed(() => (
  props.mode === 'economy' && slides.value.length
    ? '继续生成'
    : props.mode === 'ultra'
      ? '重新生成'
      : '重新设计'
))

function go(n) {
  if (props.repairBusy || repairAwaitingReply.value) return
  idx.value = Math.min(Math.max(0, n), Math.max(0, slides.value.length - 1))
}
function prev() { go(idx.value - 1) }
function next() { go(idx.value + 1) }

// 生成过程中自动跟随到最新页；页数变化后夹紧索引
watch(() => slides.value.length, (n) => { if (props.busy) idx.value = Math.max(0, n - 1); else if (idx.value > n - 1) idx.value = Math.max(0, n - 1) })

function onKey(e) {
  const tag = e.target?.tagName?.toLowerCase()
  if (['input', 'textarea', 'select'].includes(tag) || e.target?.isContentEditable) return
  if (e.key === 'Escape') {
    if (presenting.value) exitPresent()
    else requestClose()
  } else if (e.key === 'f' || e.key === 'F') {
    if (slides.value.length) togglePresent()
  } else if (e.key === 'ArrowRight' || e.key === 'PageDown') next()
  else if (e.key === 'ArrowLeft' || e.key === 'PageUp') prev()
}
function requestClose() {
  if (presenting.value) {
    exitPresent()
    return
  }
  if (props.repairBusy || repairAwaitingReply.value) {
    window.alert('AI 正在按你的要求修改当前页，请等待完成后再关闭。')
    return
  }
  if (props.busy) {
    if (!window.confirm('设计仍在进行中。关闭预览后可在分析画布点「查看设计中…」重新打开。确定关闭？')) return
  }
  emit('close')
}
async function enterPresent() {
  if (!slides.value.length) return
  presenting.value = true
  await nextTick()
  try {
    if (stageEl.value?.requestFullscreen) await stageEl.value.requestFullscreen()
  } catch { /* 部分浏览器不支持时仍用 CSS 铺满 */ }
}
async function exitPresent() {
  presenting.value = false
  if (document.fullscreenElement === stageEl.value) {
    try { await document.exitFullscreen() } catch { /* ignore */ }
  }
}
async function togglePresent() {
  if (presenting.value) await exitPresent()
  else await enterPresent()
}
function onFullscreenChange() {
  presenting.value = document.fullscreenElement === stageEl.value
}
async function copyHtml() {
  try { await navigator.clipboard.writeText(slides.value.join('\n')); copied.value = true; setTimeout(() => copied.value = false, 1500) } catch { /* ignore */ }
}
async function captureCurrentSlide() {
  if (!slides.value.length || repairCaptureBusy.value) return
  repairCaptureBusy.value = true
  repairLocalError.value = ''
  try {
    await nextTick()
    const node = canvasWrapEl.value?.querySelector('.slide-canvas')
    if (!node) throw new Error('未找到当前研报页')
    const [image] = await captureSlideImages([node])
    repairScreenshot.value = image
  } catch (error) {
    repairLocalError.value = '截取当前页失败：' + (error?.message || error)
  } finally {
    repairCaptureBusy.value = false
  }
}
async function openRepair() {
  if (!slides.value.length || props.busy || props.repairBusy) return
  if (presenting.value) await exitPresent()
  repairOpen.value = true
  repairScreenshot.value = ''
  repairInstruction.value = ''
  repairLocalError.value = ''
  await captureCurrentSlide()
}
function closeRepair() {
  if (props.repairBusy || repairAwaitingReply.value) return
  repairOpen.value = false
  repairLocalError.value = ''
}
function appendRepairMessage(role, text) {
  const key = String(idx.value)
  repairThreads.value = {
    ...repairThreads.value,
    [key]: [
      ...(repairThreads.value[key] || []),
      { id: `${Date.now()}-${Math.random()}`, role, text }
    ]
  }
}
function readScreenshotFile(file) {
  repairLocalError.value = ''
  if (!file || !['image/png', 'image/jpeg', 'image/webp'].includes(file.type)) {
    repairLocalError.value = '只支持 PNG、JPEG 或 WebP 截图。'
    return
  }
  if (file.size > 8 * 1024 * 1024) {
    repairLocalError.value = '截图不能超过 8 MB。'
    return
  }
  const reader = new FileReader()
  reader.onload = () => { repairScreenshot.value = String(reader.result || '') }
  reader.onerror = () => { repairLocalError.value = '读取截图失败。' }
  reader.readAsDataURL(file)
}
function onRepairFile(event) {
  readScreenshotFile(event.target.files?.[0])
  event.target.value = ''
}
function onRepairPaste(event) {
  const file = Array.from(event.clipboardData?.items || [])
    .find(item => item.type?.startsWith('image/'))?.getAsFile()
  if (!file) return
  event.preventDefault()
  readScreenshotFile(file)
}
function submitRepair() {
  const instruction = repairInstruction.value.trim()
  if (!repairScreenshot.value || props.repairBusy || repairAwaitingReply.value) return
  if (!instruction) {
    repairLocalError.value = '请先告诉 AI 这一页具体应该怎么调整。'
    return
  }
  const instructionHistory = repairThread.value
    .filter(message => message.role === 'user')
    .map(message => message.text)
    .slice(-6)
  appendRepairMessage('user', instruction)
  repairInstruction.value = ''
  repairLocalError.value = ''
  repairAwaitingReply.value = true
  emit('repair-slide', {
    slideIndex: idx.value,
    screenshotDataUrl: repairScreenshot.value,
    instruction,
    instructionHistory
  })
}
watch(idx, () => {
  if (!repairOpen.value) return
  repairOpen.value = false
  repairScreenshot.value = ''
  repairLocalError.value = ''
})
watch(() => props.repairStatus, async value => {
  if (!value) return
  if (repairAwaitingReply.value) {
    appendRepairMessage('assistant', '已按你的要求修改当前页。你可以继续告诉我下一步怎么调。')
    repairAwaitingReply.value = false
  }
  if (repairOpen.value) await captureCurrentSlide()
})
watch(() => props.repairError, value => {
  if (!value || !repairAwaitingReply.value) return
  appendRepairMessage('assistant', value)
  repairAwaitingReply.value = false
})
onMounted(() => {
  window.addEventListener('keydown', onKey)
  document.addEventListener('fullscreenchange', onFullscreenChange)
})
onActivated(() => window.addEventListener('keydown', onKey))
onDeactivated(() => window.removeEventListener('keydown', onKey))
onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKey)
  document.removeEventListener('fullscreenchange', onFullscreenChange)
  if (document.fullscreenElement === stageEl.value) document.exitFullscreen().catch(() => {})
})
</script>

<template>
  <Teleport to="body">
  <div class="deck-mask" role="dialog" aria-modal="true">
    <div class="deck">
      <div class="deck-hd">
        <div style="min-width:0">
          <b style="font-size:15px">🎨 研报设计</b>
          <span class="muted" style="font-size:12px;margin-left:8px">{{ title }}</span>
        </div>
        <div class="deck-meta">
          <span v-if="busy" class="tag o">{{ progress || `设计中…（${slides.length} 页）` }}</span>
          <span v-else-if="stopped && slides.length" class="tag w">{{ slides.length }} 页 · 已停止</span>
          <span v-else-if="stopped" class="tag w">已停止</span>
          <span v-else-if="complete && slides.length" class="tag g">{{ slides.length }} 页 · 完整性校验通过</span>
          <span v-else-if="slides.length" class="tag o">{{ slides.length }} 页 · 未完成</span>
          <span v-if="!busy && review.length" class="tag w" :title="`以下数字与原文可能存在格式/单位差异，请人工核对：\n${review.join('、')}`">⚠ {{ review.length }} 个数字待核对</span>
          <span v-if="!busy && fallbackBatches.length" class="tag o" :title="`第 ${fallbackBatches.join('、')} 批因模型输出未通过结构校验，已由固定模板补齐`">{{ fallbackBatches.length }} 批为固定模板</span>
          <span class="tag g">{{ modeLabel }}</span>
          <span v-if="model" class="tag m">{{ model }}</span>
        </div>
        <div class="deck-act">
          <button v-if="busy" class="btn stop sm" @click="emit('stop')">■ 停止设计</button>
          <button class="btn repair sm" :disabled="!slides.length || busy || repairBusy" title="截取当前页后，把你的具体修改要求告诉 AI" @click="openRepair">💬 截图问 AI 改本页</button>
          <button class="btn o sm" :disabled="!slides.length" @click="copyHtml">{{ copied ? '✓ 已复制' : '复制HTML' }}</button>
          <button class="btn t sm" :disabled="!slides.length || busy || repairBusy || !complete || !!error" @click="emit('save', slides.join('\n'))">保存到报告中心</button>
          <button v-if="!complete" class="btn o sm" :disabled="busy" @click="emit('regenerate')">{{ regenerateLabel }}</button>
          <button v-if="complete && mode !== 'ultra' && fallbackBatches.length" class="btn o sm" :disabled="busy" @click="emit('retry-fallback')" title="用设计模型重做被固定模板补齐的页面，让全篇风格统一">重做固定模板页</button>
          <button v-if="complete || (mode === 'economy' && slides.length)" class="btn o sm" :disabled="busy" @click="emit('restart')">{{ mode === 'ultra' ? '重新生成' : '从头设计' }}</button>
          <button class="btn p sm" :disabled="!slides.length" @click="togglePresent">{{ presenting ? '退出全屏' : '⛶ 全屏演示' }}</button>
          <button class="btn o sm" @click="requestClose">关闭 ✕</button>
        </div>
      </div>

      <div ref="stageEl" class="deck-stage" :class="{ presenting }">
        <div v-if="error" class="deck-tip err deck-warning">{{ error }}</div>
        <template v-if="slides.length">
          <button class="navbtn l" :disabled="idx === 0" @click="prev">‹</button>
          <div ref="canvasWrapEl" class="board-fit">
            <SlideCanvas :html="cur" />
          </div>
          <button class="navbtn r" :disabled="idx >= slides.length - 1" @click="next">›</button>
          <div v-if="presenting" class="present-hud">
            <span>第 {{ idx + 1 }} / {{ slides.length }} 页</span>
            <button type="button" class="present-exit" @click="exitPresent">Esc 退出全屏</button>
          </div>
        </template>
        <div v-else class="deck-tip">
          <div class="spin">◴</div>
          <div style="margin-top:10px">{{ busy ? '设计师正在排版第一页…' : '暂无内容' }}</div>
        </div>

        <aside v-if="repairOpen" class="repair-panel" tabindex="0" @paste="onRepairPaste">
          <div class="repair-head">
            <div><b>💬 AI 页面修改助手</b><small>第 {{ idx + 1 }} 页 · 你下指令，AI 只修改本页</small></div>
            <button type="button" :disabled="repairBusy" @click="closeRepair">×</button>
          </div>
          <div class="repair-shot" :class="{ empty: !repairScreenshot }">
            <img v-if="repairScreenshot" :src="repairScreenshot" alt="当前研报页截图" />
            <span v-else>{{ repairCaptureBusy ? '正在截取当前页…' : '请粘贴或选择截图' }}</span>
          </div>
          <div class="repair-tools">
            <button type="button" class="btn o sm" :disabled="repairCaptureBusy || repairBusy" @click="captureCurrentSlide">
              {{ repairCaptureBusy ? '截图中…' : '重新截取当前页' }}
            </button>
            <button type="button" class="btn o sm" :disabled="repairBusy" @click="repairInputEl?.click()">选择/替换截图</button>
            <input ref="repairInputEl" type="file" accept="image/png,image/jpeg,image/webp" hidden @change="onRepairFile" />
          </div>
          <div class="repair-paste-tip">当前截图只帮助 AI 看懂页面。也可按 <kbd>Ctrl+V</kbd> 粘贴你画过批注的截图。</div>
          <div v-if="repairThread.length" class="repair-chat" aria-label="本页修改记录">
            <div v-for="message in repairThread" :key="message.id" class="repair-bubble" :class="message.role">
              <small>{{ message.role === 'user' ? '你' : 'AI' }}</small>
              <span>{{ message.text }}</span>
            </div>
          </div>
          <label class="repair-label">
            <span>告诉 AI 这一页具体怎么改 <em>（必填）</em></span>
            <textarea v-model="repairInstruction" rows="4" maxlength="800" placeholder="例如：把底部横向滚动的表格改成四列卡片；右侧“核心矛盾”整体上移，并与左侧标题顶端对齐。不要改动其他区域。" @keydown.ctrl.enter.prevent="submitRepair"></textarea>
          </label>
          <div v-if="repairLocalError || repairError" class="repair-message err">{{ repairLocalError || repairError }}</div>
          <div v-else-if="repairStatus" class="repair-message ok">{{ repairStatus }}</div>
          <button type="button" class="btn p repair-submit" :disabled="!repairScreenshot || !repairInstruction.trim() || repairCaptureBusy || repairBusy || repairAwaitingReply" @click="submitRepair">
            {{ repairBusy || repairAwaitingReply ? 'AI 正在按你的要求修改…' : '发送要求并修改本页' }}
          </button>
          <small class="repair-note">AI 不会自行决定修改内容，只执行你本轮写明的要求。完成后可继续追问调整；截图与当前页 HTML 会发送给支持图片理解的“设计角色 B”。</small>
        </aside>
      </div>

      <div v-if="slides.length" class="deck-ft">
        <div class="dots">
          <span v-for="(s, i) in slides" :key="i" class="dot" :class="{ on: i === idx }" @click="go(i)">{{ i + 1 }}</span>
        </div>
        <div class="muted" style="font-size:12px">{{ progress }} · 第 {{ idx + 1 }} / {{ slides.length }} 页 · ← → 翻页</div>
      </div>
    </div>
  </div>
  </Teleport>
</template>

<style scoped>
.deck-mask { position: fixed; inset: 0; background: rgba(16, 22, 38, .62); z-index: 1600; display: flex; align-items: center; justify-content: center; padding: 24px; }
.deck { background: #f4f6fa; border-radius: 14px; width: min(1180px, 96vw); height: min(760px, 94vh); display: flex; flex-direction: column; overflow: hidden; box-shadow: 0 24px 70px rgba(0, 0, 0, .35); }
.deck-hd { display: flex; align-items: center; gap: 14px; padding: 12px 16px; background: #fff; border-bottom: 1px solid var(--line); }
.deck-meta { display: flex; gap: 6px; align-items: center; flex: 1; }
.deck-act { display: flex; gap: 7px; flex-wrap: wrap; justify-content: flex-end; }
.btn.stop { background: var(--state-negative-soft); border-color: var(--state-negative); color: var(--state-negative); }
.btn.stop:hover:not(:disabled) { background: var(--state-negative-soft); filter: brightness(.96); }
.btn.stop:disabled { opacity: .55; cursor: not-allowed; }
.btn.repair { background: #eef4ff; border-color: #8aa8dd; color: #315d9f; }
.btn.repair:hover:not(:disabled) { background: #dfeaff; }
.deck-stage { flex: 1; display: flex; align-items: center; justify-content: center; gap: 10px; padding: 22px; min-height: 0; position: relative; }
.deck-stage.presenting,
.deck-stage:fullscreen { background: #0d1117; padding: 16px 24px; }
.deck-stage.presenting .board-fit,
.deck-stage:fullscreen .board-fit { flex: 1; max-width: none; width: 100%; height: 100%; display: flex; align-items: center; justify-content: center; }
.deck-stage.presenting :deep(.slide-canvas),
.deck-stage:fullscreen :deep(.slide-canvas) { width: min(calc(100vw - 120px), calc((100vh - 80px) * 16 / 9)); max-height: calc(100vh - 80px); aspect-ratio: 16 / 9; box-shadow: 0 20px 60px rgba(0, 0, 0, .45); }
.deck-stage.presenting .navbtn,
.deck-stage:fullscreen .navbtn { position: fixed; top: 50%; transform: translateY(-50%); z-index: 5; background: rgba(255, 255, 255, .92); border-color: rgba(255, 255, 255, .35); }
.deck-stage.presenting .navbtn.l,
.deck-stage:fullscreen .navbtn.l { left: 18px; }
.deck-stage.presenting .navbtn.r,
.deck-stage:fullscreen .navbtn.r { right: 18px; }
.present-hud { position: fixed; left: 50%; bottom: 18px; transform: translateX(-50%); z-index: 6; display: flex; align-items: center; gap: 12px; padding: 8px 14px; border-radius: 999px; background: rgba(0, 0, 0, .62); color: #fff; font-size: 12px; backdrop-filter: blur(6px); }
.present-exit { border: 1px solid rgba(255, 255, 255, .28); border-radius: 999px; padding: 4px 10px; background: transparent; color: #fff; font-size: 12px; cursor: pointer; }
.present-exit:hover { background: rgba(255, 255, 255, .12); }
.board-fit { flex: 1; max-width: 1040px; display: flex; align-items: center; }
.navbtn { flex-shrink: 0; width: 40px; height: 40px; border-radius: 50%; border: 1px solid var(--line); background: #fff; color: var(--mut); font-size: 22px; cursor: pointer; display: flex; align-items: center; justify-content: center; }
.navbtn:hover:not(:disabled) { border-color: var(--accent); color: var(--accent); }
.navbtn:disabled { opacity: .35; cursor: not-allowed; }
.deck-ft { padding: 10px 16px; background: #fff; border-top: 1px solid var(--line); display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.dots { display: flex; gap: 6px; flex-wrap: wrap; overflow: auto; }
.dot { width: 24px; height: 24px; border-radius: 6px; border: 1px solid var(--line); font-size: 12px; display: flex; align-items: center; justify-content: center; cursor: pointer; color: var(--mut); background: #fff; }
.dot.on { background: var(--accent); color: #fff; border-color: var(--accent); }
.deck-tip { text-align: center; color: var(--mut); }
.deck-tip.err { background: #fdecec; border: 1px solid #f5c2c2; color: #a12; border-radius: 10px; padding: 18px 20px; font-size: 13px; line-height: 1.7; }
.deck-warning { position: absolute; top: 10px; left: 50%; transform: translateX(-50%); z-index: 3; max-width: 720px; padding: 9px 14px !important; box-shadow: 0 6px 20px rgba(120, 20, 20, .12); }
.repair-panel { position: absolute; top: 10px; right: 10px; bottom: 10px; z-index: 8; width: min(360px, calc(100% - 20px)); display: flex; flex-direction: column; gap: 10px; padding: 14px; overflow: auto; border: 1px solid #c8d5e8; border-radius: 12px; background: rgba(255, 255, 255, .98); box-shadow: 0 14px 42px rgba(30, 52, 84, .24); color: #26364d; }
.repair-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 10px; }
.repair-head > div { display: grid; gap: 2px; }.repair-head b { font-size: 14px; }.repair-head small { color: #73819a; font-size: 11px; }
.repair-head button { border: 0; background: transparent; color: #71809a; font-size: 22px; cursor: pointer; }
.repair-shot { min-height: 152px; display: flex; align-items: center; justify-content: center; overflow: hidden; border: 1px solid #d7dfeb; border-radius: 8px; background: #eef1f6; }
.repair-shot img { display: block; width: 100%; aspect-ratio: 16 / 9; object-fit: contain; background: #fff; }
.repair-shot.empty span { color: #77849a; font-size: 12px; }
.repair-tools { display: flex; flex-wrap: wrap; gap: 6px; }.repair-tools .btn { flex: 1; white-space: nowrap; }
.repair-paste-tip { padding: 7px 9px; border-radius: 7px; background: #f1f5fb; color: #60718a; font-size: 11px; }
.repair-paste-tip kbd { padding: 1px 5px; border: 1px solid #cbd5e3; border-radius: 4px; background: #fff; font-family: inherit; }
.repair-chat { display: grid; gap: 7px; max-height: 170px; overflow: auto; padding: 2px; }
.repair-bubble { display: grid; gap: 3px; max-width: 92%; padding: 8px 10px; border-radius: 10px; font-size: 11px; line-height: 1.5; }
.repair-bubble small { font-weight: 700; opacity: .72; }.repair-bubble span { white-space: pre-wrap; }
.repair-bubble.user { justify-self: end; background: #315d9f; color: #fff; border-bottom-right-radius: 3px; }
.repair-bubble.assistant { justify-self: start; background: #edf1f6; color: #35445a; border-bottom-left-radius: 3px; }
.repair-label { display: grid; gap: 6px; font-size: 12px; font-weight: 600; }
.repair-label em { color: #b74435; font-style: normal; font-weight: 500; }
.repair-label textarea { width: 100%; resize: vertical; min-height: 82px; box-sizing: border-box; border: 1px solid #c9d3e2; border-radius: 8px; padding: 9px 10px; color: #26364d; background: #fff; font: inherit; font-weight: 400; line-height: 1.5; }
.repair-message { border-radius: 7px; padding: 8px 10px; font-size: 11px; line-height: 1.5; }.repair-message.err { background: #fdecec; color: #a12; }.repair-message.ok { background: #e8f5ed; color: #26734d; }
.repair-submit { width: 100%; justify-content: center; min-height: 36px; }.repair-note { color: #7a879a; font-size: 10.5px; line-height: 1.55; }
.tag.w { background: var(--state-attention-soft); color: var(--gold); cursor: help; }
.spin { font-size: 30px; animation: sp 1.1s linear infinite; display: inline-block; color: var(--accent); }
@keyframes sp { to { transform: rotate(360deg); } }
</style>
