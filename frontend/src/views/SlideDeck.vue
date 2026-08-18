<script setup>
// 研报幻灯片查看器：把设计(B)角色产出的 HTML（若干 <section class="slide">）放进锁定 16:9 的画板逐页渲染。
import { ref, computed, watch, nextTick, onActivated, onMounted, onBeforeUnmount, onDeactivated } from 'vue'
import SlideCanvas from '../components/SlideCanvas.vue'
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
  fallbackBatches: { type: Array, default: () => [] } // 由固定模板补齐的批次序号，可用设计模型重做
})
const emit = defineEmits(['close', 'save', 'regenerate', 'restart', 'retry-fallback', 'stop'])

const slides = computed(() => splitSlideHtml(props.html))

const idx = ref(0)
const copied = ref(false)
const presenting = ref(false)
const stageEl = ref(null)
const cur = computed(() => slides.value[idx.value] || '')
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

function go(n) { idx.value = Math.min(Math.max(0, n), Math.max(0, slides.value.length - 1)) }
function prev() { go(idx.value - 1) }
function next() { go(idx.value + 1) }

// 生成过程中自动跟随到最新页；页数变化后夹紧索引
watch(() => slides.value.length, (n) => { if (props.busy) idx.value = Math.max(0, n - 1); else if (idx.value > n - 1) idx.value = Math.max(0, n - 1) })

function onKey(e) {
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
          <button class="btn o sm" :disabled="!slides.length" @click="copyHtml">{{ copied ? '✓ 已复制' : '复制HTML' }}</button>
          <button class="btn t sm" :disabled="!slides.length || busy || !complete || !!error" @click="emit('save', slides.join('\n'))">保存到报告中心</button>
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
          <div class="board-fit">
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
.tag.w { background: var(--state-attention-soft); color: var(--gold); cursor: help; }
.spin { font-size: 30px; animation: sp 1.1s linear infinite; display: inline-block; color: var(--accent); }
@keyframes sp { to { transform: rotate(360deg); } }
</style>
