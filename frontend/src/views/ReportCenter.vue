<script setup>
import { ref, onMounted } from 'vue'
import { getReports, delReport } from '../api'

defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 吸收全局切片(报告中心不随其过滤)
const list = ref([]); const picked = ref([])
async function load() { list.value = await getReports() }
function toggle(r) {
  const i = picked.value.findIndex(x => x.id === r.id)
  if (i >= 0) picked.value.splice(i, 1); else picked.value.push(r)
}
const isPicked = (r) => picked.value.some(x => x.id === r.id)
async function remove(r) { await delReport(r.id); picked.value = picked.value.filter(x => x.id !== r.id); load() }
onMounted(load)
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
        <div><button class="btn o sm">导出 PDF</button> <button class="btn p sm">发布</button></div>
      </div>
      <div class="hint">从左侧点选 AI 结论，自动拼到下面 · 已选 {{ picked.length }} 段</div>
      <div v-if="!picked.length" class="ph" style="padding:80px 20px">
        <div class="big">📑</div>从左侧素材库点选结论开始拼装报告
      </div>
      <template v-else>
        <h2 style="text-align:center;font-size:20px;margin:6px 0">蘑菇云 · 经营分析报告</h2>
        <div style="text-align:center;color:var(--mut);font-size:12px;border-bottom:1px solid var(--line);padding-bottom:12px;margin-bottom:16px">汽车外饰件代工厂 · 生成人 王经理 + AI 助手</div>
        <div v-for="(r, i) in picked" :key="r.id" class="block">
          <h4>{{ i + 1 }}. {{ r.title }}</h4>
          <div style="font-size:13px;line-height:1.8;white-space:pre-wrap;color:#3a4a63">{{ r.content }}</div>
        </div>
      </template>
    </div>
  </div>
</template>
