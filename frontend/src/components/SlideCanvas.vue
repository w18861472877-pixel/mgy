<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { sanitizeSlideHtml, stabilizeSlideLayout } from '../slideHtml'

const props = defineProps({
  html: { type: String, default: '' }
})

const boardEl = ref(null)
const safeHtml = computed(() => sanitizeSlideHtml(props.html))

// 与原研报预览一致：仅在内容纵向溢出时整页等比缩小，作为最后安全网。
function fit() {
  const board = boardEl.value
  const slide = board?.firstElementChild
  if (!board || !slide) return
  stabilizeSlideLayout(board)
  const boardHeight = board.clientHeight
  const slideHeight = slide.scrollHeight
  if (slideHeight > boardHeight + 2) {
    slide.style.transformOrigin = 'top center'
    slide.style.transform = `scale(${(boardHeight / slideHeight).toFixed(4)})`
  }
}

let resizeObserver
watch(safeHtml, () => nextTick(fit))
onMounted(() => {
  resizeObserver = new ResizeObserver(fit)
  if (boardEl.value) resizeObserver.observe(boardEl.value)
  nextTick(fit)
  document.fonts?.ready?.then(() => nextTick(fit))
})
onBeforeUnmount(() => resizeObserver?.disconnect())
</script>

<template>
  <div ref="boardEl" class="slide-canvas" v-html="safeHtml"></div>
</template>

<style scoped>
/* 16:9 锁定画板：container-type:size 让子级 cqw/cqh 始终相对本画板计算。 */
.slide-canvas {
  position: relative;
  contain: layout paint style;
  isolation: isolate;
  width: 100%;
  aspect-ratio: 16 / 9;
  container-type: size;
  overflow: hidden;
  border-radius: 8px;
  background: #fff;
  box-shadow: 0 8px 30px rgba(20, 28, 48, .14);
  --accent: #0e5a50;
  --accent-d: #0a3f38;
  --accent-m: #12796b;
  --accent-soft: #e6f0ec;
  --warm: #c46a1b;
  --warm-soft: #f6e9d8;
  --ink: #202723;
  --text: #202723;
  --muted: #5e6b64;
  --faint: #9fc4bb;
  --pos: #2e9e6b;
  --neg: #d6492f;
  --line: #dcd8cc;
  --hair: #dcd8cc;
  --surface: #fbfaf6;
  --font: "MiSans", "Microsoft YaHei", "微软雅黑", system-ui, -apple-system, sans-serif;
}
.slide-canvas :deep(.slide) {
  position: absolute;
  inset: 0;
  box-sizing: border-box;
  display: flex;
  flex-direction: column;
  justify-content: center;
  padding: 5cqw 6cqw;
  overflow: hidden;
  background: var(--surface);
  color: var(--text);
  font-family: var(--font);
  font-size: 2.3cqw;
  line-height: 1.5;
}
.slide-canvas :deep(.slide.cover),
.slide-canvas :deep(.slide.closing) {
  justify-content: center;
}
.slide-canvas :deep(.slide:not(.closing)) {
  color: var(--text);
}
.slide-canvas :deep(.slide:not(.closing) h1),
.slide-canvas :deep(.slide:not(.closing) h2),
.slide-canvas :deep(.slide:not(.closing) h3) {
  color: var(--ink);
}
.slide-canvas :deep([data-slide-region="header"]) {
  flex: 0 0 auto;
  position: relative;
  z-index: 2;
}
.slide-canvas :deep([data-slide-region="body"]) {
  flex: 1 1 auto;
  min-height: 0;
  overflow: hidden;
}
.slide-canvas :deep(svg text),
.slide-canvas :deep(svg tspan) {
  fill: var(--ink);
}
.slide-canvas :deep(*) {
  box-sizing: border-box;
}
</style>
