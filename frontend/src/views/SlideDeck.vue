<script setup>
// 研报幻灯片查看器：把设计(B)角色产出的 HTML（若干 <section class="slide">）放进锁定 16:9 的画板逐页渲染。
import { ref, computed, watch, onActivated, onMounted, onBeforeUnmount, onDeactivated } from 'vue'
import SlideCanvas from '../components/SlideCanvas.vue'
import { splitSlideHtml } from '../slideHtml'

const props = defineProps({
  html: { type: String, default: '' },     // 累积的设计 HTML（可为流式中间态）
  busy: { type: Boolean, default: false },  // 是否仍在生成
  complete: { type: Boolean, default: false }, // 是否已通过服务端完整性校验
  progress: { type: String, default: '' },
  model: { type: String, default: '' },     // 设计模型名
  title: { type: String, default: '研报' }, // 取自分析问题
  error: { type: String, default: '' },
  mode: { type: String, default: 'ultra' }
})
const emit = defineEmits(['close', 'save', 'regenerate', 'restart'])

const slides = computed(() => splitSlideHtml(props.html))

const idx = ref(0)
const copied = ref(false)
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
  if (e.key === 'Escape') emit('close')
  else if (e.key === 'ArrowRight' || e.key === 'PageDown') next()
  else if (e.key === 'ArrowLeft' || e.key === 'PageUp') prev()
}
async function copyHtml() {
  try { await navigator.clipboard.writeText(slides.value.join('\n')); copied.value = true; setTimeout(() => copied.value = false, 1500) } catch { /* ignore */ }
}
onMounted(() => window.addEventListener('keydown', onKey))
onActivated(() => window.addEventListener('keydown', onKey))
onDeactivated(() => window.removeEventListener('keydown', onKey))
onBeforeUnmount(() => window.removeEventListener('keydown', onKey))
</script>

<template>
  <div class="deck-mask" @click.self="emit('close')">
    <div class="deck">
      <div class="deck-hd">
        <div style="min-width:0">
          <b style="font-size:15px">🎨 研报设计</b>
          <span class="muted" style="font-size:12px;margin-left:8px">{{ title }}</span>
        </div>
        <div class="deck-meta">
          <span v-if="busy" class="tag o">{{ progress || `设计中…（${slides.length} 页）` }}</span>
          <span v-else-if="complete && slides.length" class="tag g">{{ slides.length }} 页 · 完整性校验通过</span>
          <span v-else-if="slides.length" class="tag o">{{ slides.length }} 页 · 未完成</span>
          <span class="tag g">{{ modeLabel }}</span>
          <span v-if="model" class="tag m">{{ model }}</span>
        </div>
        <div class="deck-act">
          <button class="btn o sm" :disabled="!slides.length" @click="copyHtml">{{ copied ? '✓ 已复制' : '复制HTML' }}</button>
          <button class="btn t sm" :disabled="!slides.length || busy || !complete || !!error" @click="emit('save', slides.join('\n'))">保存到报告中心</button>
          <button v-if="!complete" class="btn o sm" :disabled="busy" @click="emit('regenerate')">{{ regenerateLabel }}</button>
          <button v-if="complete || (mode === 'economy' && slides.length)" class="btn o sm" :disabled="busy" @click="emit('restart')">{{ mode === 'ultra' ? '重新生成' : '从头设计' }}</button>
          <button class="btn o sm" @click="emit('close')">关闭 ✕</button>
        </div>
      </div>

      <div class="deck-stage">
        <div v-if="error" class="deck-tip err deck-warning">{{ error }}</div>
        <template v-if="slides.length">
          <button class="navbtn l" :disabled="idx === 0" @click="prev">‹</button>
          <div class="board-fit">
            <SlideCanvas :html="cur" />
          </div>
          <button class="navbtn r" :disabled="idx >= slides.length - 1" @click="next">›</button>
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
</template>

<style scoped>
.deck-mask { position: fixed; inset: 0; background: rgba(16, 22, 38, .62); z-index: 60; display: flex; align-items: center; justify-content: center; padding: 24px; }
.deck { background: #f4f6fa; border-radius: 14px; width: min(1180px, 96vw); height: min(760px, 94vh); display: flex; flex-direction: column; overflow: hidden; box-shadow: 0 24px 70px rgba(0, 0, 0, .35); }
.deck-hd { display: flex; align-items: center; gap: 14px; padding: 12px 16px; background: #fff; border-bottom: 1px solid var(--line); }
.deck-meta { display: flex; gap: 6px; align-items: center; flex: 1; }
.deck-act { display: flex; gap: 7px; }
.deck-stage { flex: 1; display: flex; align-items: center; justify-content: center; gap: 10px; padding: 22px; min-height: 0; position: relative; }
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
.spin { font-size: 30px; animation: sp 1.1s linear infinite; display: inline-block; color: var(--accent); }
@keyframes sp { to { transform: rotate(360deg); } }
</style>
