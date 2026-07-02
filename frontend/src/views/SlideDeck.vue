<script setup>
// 研报幻灯片查看器：把设计(B)角色产出的 HTML（若干 <section class="slide">）放进锁定 16:9 的画板逐页渲染。
// 提供 slide-skill 约定的 CSS 变量 token 与 cqw/cqh 容器查询环境；溢出时整页等比缩小（安全网）。
import { ref, computed, watch, nextTick, onMounted, onBeforeUnmount } from 'vue'

const props = defineProps({
  html: { type: String, default: '' },     // 累积的设计 HTML（可为流式中间态）
  busy: { type: Boolean, default: false },  // 是否仍在生成
  model: { type: String, default: '' },     // 设计模型名
  title: { type: String, default: '研报' }, // 取自分析问题
  error: { type: String, default: '' }
})
const emit = defineEmits(['close', 'save', 'regenerate'])

// 防御性清洗：移除脚本/事件/iframe/外链等（与 slide-skill「会被系统清除」一致）
function sanitize(h) {
  if (!h) return ''
  return h
    .replace(/```html|```/gi, '')
    .replace(/<script[\s\S]*?<\/script>/gi, '')
    .replace(/<iframe[\s\S]*?<\/iframe>/gi, '')
    .replace(/<(link|img|object|embed)\b[^>]*>/gi, '')
    .replace(/\son\w+\s*=\s*"[^"]*"/gi, '')
    .replace(/\son\w+\s*=\s*'[^']*'/gi, '')
    .replace(/javascript:/gi, '')
}

// 拆成单页：每个 <section>…</section> 一页；取不到则整体作一页
const slides = computed(() => {
  const clean = sanitize(props.html)
  const secs = clean.match(/<section\b[\s\S]*?<\/section>/gi)
  if (secs && secs.length) return secs
  const body = clean.trim()
  return body ? [`<section class="slide">${body}</section>`] : []
})

const idx = ref(0)
const stageEl = ref(null)
const boardEl = ref(null)
const copied = ref(false)
const cur = computed(() => slides.value[idx.value] || '')

function go(n) { idx.value = Math.min(Math.max(0, n), Math.max(0, slides.value.length - 1)) }
function prev() { go(idx.value - 1) }
function next() { go(idx.value + 1) }

// 生成过程中自动跟随到最新页；页数变化后夹紧索引
watch(() => slides.value.length, (n) => { if (props.busy) idx.value = Math.max(0, n - 1); else if (idx.value > n - 1) idx.value = Math.max(0, n - 1) })
watch(cur, () => nextTick(fit))

// 整页等比缩小安全网：内容超出 16:9 画板高度时按比例缩放（origin 顶部居中，不改 cqw 计算）
function fit() {
  const board = boardEl.value
  if (!board) return
  const slide = board.firstElementChild
  if (!slide) return
  slide.style.transform = ''
  const ch = board.clientHeight, sh = slide.scrollHeight
  if (sh > ch + 2) { slide.style.transformOrigin = 'top center'; slide.style.transform = `scale(${(ch / sh).toFixed(4)})` }
}

function onKey(e) {
  if (e.key === 'Escape') emit('close')
  else if (e.key === 'ArrowRight' || e.key === 'PageDown') next()
  else if (e.key === 'ArrowLeft' || e.key === 'PageUp') prev()
}
async function copyHtml() {
  try { await navigator.clipboard.writeText(slides.value.join('\n')); copied.value = true; setTimeout(() => copied.value = false, 1500) } catch { /* ignore */ }
}
const ro = new ResizeObserver(() => fit())
onMounted(() => { window.addEventListener('keydown', onKey); if (stageEl.value) ro.observe(stageEl.value); nextTick(fit) })
onBeforeUnmount(() => { window.removeEventListener('keydown', onKey); ro.disconnect() })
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
          <span v-if="busy" class="tag o">设计中…（{{ slides.length }} 页）</span>
          <span v-else-if="slides.length" class="tag g">{{ slides.length }} 页 · 完成</span>
          <span v-if="model" class="tag m">{{ model }}</span>
        </div>
        <div class="deck-act">
          <button class="btn o sm" :disabled="!slides.length" @click="copyHtml">{{ copied ? '✓ 已复制' : '复制HTML' }}</button>
          <button class="btn t sm" :disabled="!slides.length || busy" @click="emit('save', slides.join('\n'))">保存到报告中心</button>
          <button class="btn o sm" :disabled="busy" @click="emit('regenerate')">重新设计</button>
          <button class="btn o sm" @click="emit('close')">关闭 ✕</button>
        </div>
      </div>

      <div class="deck-stage" ref="stageEl">
        <div v-if="error" class="deck-tip err" style="max-width:560px">{{ error }}</div>
        <template v-else-if="slides.length">
          <button class="navbtn l" :disabled="idx === 0" @click="prev">‹</button>
          <div class="board-fit">
            <div class="slide-board" ref="boardEl" v-html="cur"></div>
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
        <div class="muted" style="font-size:12px">第 {{ idx + 1 }} / {{ slides.length }} 页 · ← → 翻页 · Esc 关闭</div>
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
/* 16:9 锁定画板：container-type:size 让子级 cqw/cqh 相对本画板恒定 */
.slide-board {
  position: relative; width: 100%; aspect-ratio: 16 / 9; container-type: size;
  background: #fff; border-radius: 8px; overflow: hidden; box-shadow: 0 8px 30px rgba(20, 28, 48, .14);
  /* slide-skill 调色板 token（冷调 teal） */
  --accent: #2f7f88; --accent-d: #2a6e76; --accent-soft: #e4eff0;
  --ink: #16323a; --text: #28323c; --muted: #6b7a83; --faint: #9aa7ad;
  --pos: #2e9e6b; --neg: #d6492f; --line: #dde6e8; --hair: #eaf0f1; --surface: #f5f8f8;
  --font: "Microsoft YaHei", "微软雅黑", system-ui, -apple-system, sans-serif;
}
.slide-board :deep(.slide) {
  position: absolute; inset: 0; box-sizing: border-box; display: flex; flex-direction: column; justify-content: center;
  padding: 5cqw 6cqw; font-family: var(--font); color: var(--text); font-size: 2.3cqw; line-height: 1.5; background: #fff;
}
.slide-board :deep(.slide.cover), .slide-board :deep(.slide.closing) { justify-content: center; }
.slide-board :deep(*) { box-sizing: border-box; }
.navbtn { flex-shrink: 0; width: 40px; height: 40px; border-radius: 50%; border: 1px solid var(--line); background: #fff; color: var(--mut); font-size: 22px; cursor: pointer; display: flex; align-items: center; justify-content: center; }
.navbtn:hover:not(:disabled) { border-color: var(--accent); color: var(--accent); }
.navbtn:disabled { opacity: .35; cursor: not-allowed; }
.deck-ft { padding: 10px 16px; background: #fff; border-top: 1px solid var(--line); display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.dots { display: flex; gap: 6px; flex-wrap: wrap; overflow: auto; }
.dot { width: 24px; height: 24px; border-radius: 6px; border: 1px solid var(--line); font-size: 12px; display: flex; align-items: center; justify-content: center; cursor: pointer; color: var(--mut); background: #fff; }
.dot.on { background: var(--accent); color: #fff; border-color: var(--accent); }
.deck-tip { text-align: center; color: var(--mut); }
.deck-tip.err { background: #fdecec; border: 1px solid #f5c2c2; color: #a12; border-radius: 10px; padding: 18px 20px; font-size: 13px; line-height: 1.7; }
.spin { font-size: 30px; animation: sp 1.1s linear infinite; display: inline-block; color: var(--accent); }
@keyframes sp { to { transform: rotate(360deg); } }
</style>
