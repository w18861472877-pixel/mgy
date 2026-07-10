<script setup>
import { ref, onMounted } from 'vue'
import { getAccounts, login } from '../api'

const emit = defineEmits(['login'])
const props = defineProps({ preselect: { type: String, default: '' } })

const accounts = ref([])
const username = ref('')
const password = ref('123456')
const busy = ref(false)
const err = ref('')
const ROLE = { '财务总监': 'b', '成本会计': 'b', '车间主管': 'o', '只读': 'm' }

function pick(a) { username.value = a.username; err.value = '' }

async function submit() {
  if (!username.value) { err.value = '请选择或填写账号'; return }
  busy.value = true; err.value = ''
  try {
    const r = await login(username.value, password.value)
    if (r.ok) emit('login', r.user)
    else err.value = r.message || '登录失败'
  } catch (e) {
    err.value = e?.response?.data?.message || ('登录失败：' + e.message)
  } finally { busy.value = false }
}

onMounted(async () => {
  try { accounts.value = await getAccounts() } catch { /* ignore */ }
  if (props.preselect) username.value = props.preselect
  else if (accounts.value.length) username.value = accounts.value[0].username
})
</script>

<template>
  <div class="login-wrap">
    <div class="login-card">
      <div class="login-brand"><span class="dot"></span>蘑菇云·经营分析<small>汽车外饰件代工厂</small></div>
      <h2 class="login-title">登录</h2>
      <div class="login-sub">选择账号并输入密码登录（演示默认密码 123456）</div>

      <div class="acct-list">
        <div v-for="a in accounts" :key="a.id" class="acct" :class="{ on: username === a.username }" @click="pick(a)">
          <div class="ava">{{ (a.display_name || '?')[0] }}</div>
          <div style="flex:1;min-width:0">
            <b>{{ a.display_name }}</b>
            <div class="muted" style="font-size:12px">@{{ a.username }}</div>
          </div>
          <span class="tag" :class="ROLE[a.role] || 'm'">{{ a.role }}</span>
        </div>
        <div v-if="!accounts.length" class="muted" style="font-size:13px;padding:8px">未取到账号列表，可直接输入用户名登录。</div>
      </div>

      <div class="field" style="margin-top:14px"><label>用户名</label>
        <input v-model="username" placeholder="如 wang" @keyup.enter="submit" /></div>
      <div class="field"><label>密码</label>
        <input v-model="password" type="password" placeholder="默认 123456" @keyup.enter="submit" /></div>

      <div v-if="err" class="login-err">{{ err }}</div>
      <button class="btn p" style="width:100%;margin-top:8px;padding:11px" :disabled="busy" @click="submit">
        {{ busy ? '登录中…' : '登 录' }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.login-wrap { min-height: 100vh; display: flex; align-items: center; justify-content: center; background: linear-gradient(135deg, #f8fbff, #eaf3ff); padding: 20px; }
.login-card { width: 380px; max-width: 92vw; background: #fff; border: 1px solid var(--line); border-radius: 16px; padding: 30px 32px; box-shadow: 0 24px 70px rgba(47, 111, 237, .16); }
.login-brand { display: flex; align-items: center; gap: 9px; font-size: 17px; font-weight: 700; color: var(--text); }
.login-brand .dot { width: 11px; height: 11px; border-radius: 3px; background: var(--gold); }
.login-brand small { display: block; font-size: 11px; color: var(--mut); font-weight: 400; margin-top: 2px; }
.login-title { font-size: 22px; margin: 22px 0 4px; }
.login-sub { color: var(--mut); font-size: 12px; margin-bottom: 16px; }
.acct-list { display: flex; flex-direction: column; gap: 8px; max-height: 230px; overflow: auto; }
.acct { display: flex; align-items: center; gap: 11px; border: 1px solid var(--line); border-radius: 10px; padding: 10px 12px; cursor: pointer; transition: .15s; }
.acct:hover { border-color: #c9d6f5; background: #fafbfe; }
.acct.on { border-color: var(--accent); box-shadow: 0 0 0 2px #e3edff; }
.acct .ava { width: 34px; height: 34px; border-radius: 50%; background: linear-gradient(135deg, #2f6fed, #65a8ff); color: #fff; display: flex; align-items: center; justify-content: center; font-weight: 700; font-size: 13px; flex-shrink: 0; }
.login-err { background: #fdecec; color: var(--down); font-size: 12px; padding: 8px 11px; border-radius: 8px; margin-top: 10px; }
</style>
