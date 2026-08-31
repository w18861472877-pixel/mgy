<script setup>
import { ref, onMounted, computed } from 'vue'
import { getLlms, setLlmDefault, setLlmRole, saveLlm, delLlm, testLlm, toggleLlmEnabled } from '../api'

defineProps({ period: { type: String, default: 'all' }, company: { type: String, default: 'all' }, warehouse: { type: String, default: 'all' } }) // 配置页不使用切片，仅吸收
const list = ref([])
const testing = ref(0)
const showModal = ref(false)

// 厂商预设：选厂商即自动带出 Base URL 与常用模型
const PRESETS = [
  { provider: 'DeepSeek', baseUrl: 'https://api.deepseek.com', model: 'deepseek-chat' },
  { provider: '阿里通义千问', baseUrl: 'https://dashscope.aliyuncs.com/compatible-mode/v1', model: 'qwen-max' },
  { provider: 'OpenAI', baseUrl: 'https://api.openai.com/v1', model: 'gpt-4o' },
  { provider: '智谱 GLM', baseUrl: 'https://open.bigmodel.cn/api/paas/v4', model: 'glm-4' },
  { provider: '月之暗面 Kimi', baseUrl: 'https://api.moonshot.cn/v1', model: 'moonshot-v1-8k' },
  { provider: 'Anthropic Claude', baseUrl: 'https://api.anthropic.com', model: 'claude-sonnet-4-6' },
  { provider: '本地 Ollama', baseUrl: 'http://localhost:11434/v1', model: 'qwen2.5' },
]
const COLORS = { D: '#4d6bfe', 阿: '#ff6a00', O: '#10a37f', 智: '#3859ff', 月: '#16161a', A: '#d97757', 本: '#7c5cff' }
const colorOf = (p) => COLORS[(p || '?')[0]] || '#2f6fed'

// 思考开关：auto=不下发(用模型默认)；enabled/disabled 按厂商映射到真实字段
const THINK_OPTS = [
  { v: 'auto', label: '自动（不下发）' },
  { v: 'disabled', label: '关闭思考（更快）' },
  { v: 'enabled', label: '开启思考' },
]
const empty = () => ({ id: 0, provider: 'DeepSeek', baseUrl: 'https://api.deepseek.com', model: 'deepseek-chat', apiKey: '', temperature: '', maxTokens: '', topP: '', thinking: 'auto' })
const form = ref(empty())
const thinkLabel = (v) => (THINK_OPTS.find(o => o.v === v) || THINK_OPTS[0]).label
const numOrNull = (v) => (v === '' || v === null || v === undefined) ? null : Number(v)

const modelName = m => `${m.provider} / ${m.model}`
const defaultModel = computed(() => list.value.find(m => m.is_default))
const analystModel = computed(() => list.value.find(m => m.is_analyst))
const designerModel = computed(() => list.value.find(m => m.is_designer))
const defaultName = computed(() => {
  const d = defaultModel.value
  return d ? `${modelName(d)}${d.enabled ? '' : '（已停用）'}` : '未设置'
})
function activeRoleName(assigned) {
  if (assigned?.enabled) return modelName(assigned)
  const fallback = defaultModel.value
  if (fallback?.enabled) return `${modelName(fallback)}（默认${assigned ? '，原指派已停用' : ''}）`
  return assigned ? `${modelName(assigned)}（已停用，无可用回退）` : '未指派'
}
const analystName = computed(() => activeRoleName(analystModel.value))
const designerName = computed(() => activeRoleName(designerModel.value))
const enabledCount = computed(() => list.value.filter(m => m.enabled).length)
const presetMissing = computed(() => !PRESETS.some(p => p.provider === form.value.provider))

async function load() { list.value = await getLlms() }
function openAdd() { form.value = empty(); showModal.value = true }
function openEdit(m) {
  form.value = {
    id: m.id, provider: m.provider, baseUrl: m.base_url, model: m.model, apiKey: '',
    temperature: m.temperature ?? '', maxTokens: m.max_tokens ?? '', topP: m.top_p ?? '', thinking: m.thinking || 'auto'
  }
  showModal.value = true
}
function closeModal() { showModal.value = false }
function onProvider() { const p = PRESETS.find(x => x.provider === form.value.provider); if (p) { form.value.baseUrl = p.baseUrl; form.value.model = p.model } }
async function save() {
  if (!form.value.baseUrl || !form.value.model) { alert('请填写 API Base URL 和模型名称'); return }
  await saveLlm({
    id: form.value.id, provider: form.value.provider, model: form.value.model, baseUrl: form.value.baseUrl, apiKey: form.value.apiKey,
    temperature: numOrNull(form.value.temperature), maxTokens: numOrNull(form.value.maxTokens), topP: numOrNull(form.value.topP), thinking: form.value.thinking
  })
  showModal.value = false; await load()
}
async function setDefault(id) { await setLlmDefault(id); await load() }
async function setRole(id, role) { await setLlmRole(id, role); await load() }
async function toggleEnabled(m) { await toggleLlmEnabled(m.id, !m.enabled); await load() }
async function remove(m) { if (!confirm(`确认删除「${m.provider} / ${m.model}」？`)) return; await delLlm(m.id); await load() }
async function test(m) {
  testing.value = m.id
  try {
    const r = await testLlm(m.id)
    alert((r.ok ? '✓ ' : '✗ ') + (r.status || '') + (r.message ? '：' + r.message : '') + (r.reply ? `\n模型回复：${r.reply}` : ''))
  } catch (e) { alert('测试失败：' + (e?.response?.data?.message || e.message)) }
  finally { testing.value = 0; await load() }
}
onMounted(load)
</script>

<template>
  <!-- 头部：说明 + 添加模型 -->
  <div class="between" style="margin-bottom:16px">
    <div class="muted" style="font-size:13px">选择厂商即自动带出 API 地址，只需填 Key。仅支持 OpenAI 兼容接口（Anthropic 自动适配）。<b>分析(A)</b> 与 <b>设计(B)</b> 角色可各指派不同模型。</div>
    <button class="btn p" @click="openAdd">＋ 添加模型</button>
  </div>

  <!-- 概览：多角色模型 -->
  <div class="card" style="margin-bottom:16px">
    <div><b style="font-size:15px">概览</b> <span class="muted" style="font-size:12px;margin-left:6px">AB 角色编排 · 当前接入状态</span></div>
    <div style="display:flex;gap:48px;margin-top:14px;flex-wrap:wrap">
      <div>
        <div class="muted" style="font-size:13px">🔍 分析角色 A <span class="tag b" style="margin-left:4px">归因取数</span></div>
        <div style="font-size:18px;font-weight:700;margin-top:4px">{{ analystName }}</div>
      </div>
      <div>
        <div class="muted" style="font-size:13px">🎨 设计角色 B <span class="tag o" style="margin-left:4px">研报排版·截图修复需支持图片</span></div>
        <div style="font-size:18px;font-weight:700;margin-top:4px">{{ designerName }}</div>
      </div>
      <div>
        <div class="muted" style="font-size:13px">已启用</div>
        <div style="font-size:18px;font-weight:700;margin-top:4px">{{ enabledCount }} <span class="muted" style="font-size:14px">/ {{ list.length }}</span></div>
      </div>
    </div>
    <div class="muted" style="font-size:12px;margin-top:10px">只有“已启用”模型才会被调用；角色指派停用或不可用时，仅回退到已启用的「默认」模型。</div>
  </div>

  <!-- 模型卡片网格 -->
  <div class="modelgrid">
    <div v-for="m in list" :key="m.id" class="mcard">
      <div class="mcard-top">
        <div class="logo" :style="{ background: colorOf(m.provider) }">{{ (m.provider || '?')[0] }}</div>
        <div style="flex:1;min-width:0">
          <b>{{ m.provider }}</b>
          <div class="muted" style="font-size:12px">{{ m.model }}</div>
        </div>
        <label class="switch" :title="m.enabled ? '已启用' : '已停用'">
          <input type="checkbox" :checked="m.enabled" @change="toggleEnabled(m)">
          <span class="slider"></span>
        </label>
      </div>
      <div class="muted" style="font-size:12px;margin:12px 0 8px;word-break:break-all">{{ m.base_url }}</div>
      <!-- 调用参数小标 -->
      <div style="display:flex;gap:6px;flex-wrap:wrap;margin-bottom:9px">
        <span class="ppill">温度 {{ m.temperature ?? '默认' }}</span>
        <span class="ppill">输出 {{ m.max_tokens ?? '默认' }}</span>
        <span class="ppill">Top-P {{ m.top_p ?? '默认' }}</span>
        <span class="ppill" :class="{ on: m.thinking && m.thinking !== 'auto' }">思考 {{ m.thinking === 'disabled' ? '关' : m.thinking === 'enabled' ? '开' : '默认' }}</span>
      </div>
      <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-bottom:12px">
        <span class="muted" style="font-size:12px">API Key</span>
        <span class="tag" :class="m.api_key_masked ? 'g' : 'm'">{{ m.api_key_masked ? '已配置' : '未配置' }}</span>
        <span v-if="m.is_default" class="tag b">默认</span>
        <span v-if="m.is_analyst" class="tag b">🔍 分析A</span>
        <span v-if="m.is_designer" class="tag o">🎨 设计B</span>
        <span v-if="!m.enabled" class="tag r">已停用·不会调用</span>
        <span v-if="m.status && m.status !== '未配置Key'" class="tag" :class="m.status === '正常' ? 'g' : (m.status === '连接失败' || m.status?.startsWith('失败') ? 'r' : 'm')">{{ m.status }}</span>
      </div>
      <div class="mcard-actions">
        <button class="btn o sm" :disabled="testing === m.id || !m.enabled" :title="m.enabled ? '测试模型连接' : '请先启用模型再测试'" @click="test(m)">{{ testing === m.id ? '测试中…' : '测试' }}</button>
        <button class="btn o sm" :disabled="m.is_default" @click="setDefault(m.id)">{{ m.is_default ? '已默认' : '设默认' }}</button>
        <button class="btn o sm" :disabled="m.is_analyst" @click="setRole(m.id, 'analyst')">{{ m.is_analyst ? '✓ 分析A' : '设为分析A' }}</button>
        <button class="btn o sm" :disabled="m.is_designer" @click="setRole(m.id, 'designer')">{{ m.is_designer ? '✓ 设计B' : '设为设计B' }}</button>
        <button class="btn o sm" @click="openEdit(m)">编辑</button>
        <button class="btn o sm" style="color:var(--down)" @click="remove(m)">删除</button>
      </div>
    </div>
    <div v-if="!list.length" class="ph" style="grid-column:1/-1">还没有模型，点右上角「添加模型」</div>
  </div>

  <!-- 添加/编辑 弹窗 -->
  <div v-if="showModal" class="modal-mask" @click.self="closeModal">
    <div class="modal">
      <div class="between" style="margin-bottom:18px">
        <h3 style="font-size:18px">{{ form.id ? '编辑模型 #' + form.id : '添加模型' }}</h3>
        <span class="modal-x" @click="closeModal">×</span>
      </div>
      <div class="mrow">
        <label>厂商</label>
        <select class="msel" v-model="form.provider" @change="onProvider">
          <option v-if="presetMissing" :value="form.provider">{{ form.provider }}</option>
          <option v-for="p in PRESETS" :key="p.provider" :value="p.provider">{{ p.provider }}</option>
        </select>
      </div>
      <div class="mrow"><label>API Base URL</label><input v-model="form.baseUrl" placeholder="https://api.deepseek.com/v1" /></div>
      <div class="mrow"><label>模型名称</label><input v-model="form.model" placeholder="deepseek-chat" /></div>
      <div class="mrow"><label>API Key</label><input v-model="form.apiKey" type="password" :placeholder="form.id ? '留空则不修改' : 'sk-…（自托管本地模型可留空）'" /></div>

      <div style="margin:18px 0 10px;font-size:13px;font-weight:600;color:var(--text)">调用参数 <span class="muted" style="font-weight:400">（留空＝用模型默认）</span></div>
      <div class="mrow">
        <label>温度</label>
        <div style="display:flex;align-items:center;gap:10px">
          <input v-model="form.temperature" type="number" step="0.1" min="0" max="2" placeholder="默认" style="width:120px" />
          <span class="muted" style="font-size:12px">0 更稳定 · 越高越发散（部分模型如 Kimi 仅允许默认）</span>
        </div>
      </div>
      <div class="mrow">
        <label>最大输出 tokens</label>
        <div style="display:flex;align-items:center;gap:10px">
          <input v-model="form.maxTokens" type="number" step="256" min="1" placeholder="默认" style="width:120px" />
          <span class="muted" style="font-size:12px">max_tokens · 研报建议给到 8192+</span>
        </div>
      </div>
      <div class="mrow">
        <label>Top-P</label>
        <div style="display:flex;align-items:center;gap:10px">
          <input v-model="form.topP" type="number" step="0.05" min="0" max="1" placeholder="默认" style="width:120px" />
          <span class="muted" style="font-size:12px">核采样，0~1</span>
        </div>
      </div>
      <div class="mrow">
        <label>思考开关</label>
        <div style="display:flex;align-items:center;gap:10px">
          <select class="msel" v-model="form.thinking" style="width:180px">
            <option v-for="o in THINK_OPTS" :key="o.v" :value="o.v">{{ o.label }}</option>
          </select>
          <span class="muted" style="font-size:12px">按厂商自动映射：通义→enable_thinking · Ollama→think · Kimi/DeepSeek/GLM→thinking.type · OpenAI→reasoning_effort</span>
        </div>
      </div>

      <div class="muted" style="font-size:12px;margin-top:8px;line-height:1.7">仅支持 OpenAI 兼容接口；保存后点「测试」会经官方 SDK 真实调用一次模型校验联通（Key / 地址 / 模型名）。思考开关仅对确知支持的最新模型开启，避免给非推理模型注入未知字段。</div>
      <div style="display:flex;justify-content:flex-end;gap:10px;margin-top:22px">
        <button class="btn o" @click="closeModal">取消</button>
        <button class="btn p" @click="save">确定</button>
      </div>
    </div>
  </div>
</template>
