<script setup>
import { ref } from 'vue'
import { login } from '../api'

const emit = defineEmits(['login'])
const props = defineProps({ preselect: { type: String, default: '' } })

const username = ref('')
const password = ref('')
const busy = ref(false)
const err = ref('')

async function submit() {
  if (!username.value) { err.value = '请选择或填写账号'; return }
  busy.value = true; err.value = ''
  try {
    const r = await login(username.value, password.value)
    if (r.ok) emit('login', r)
    else err.value = r.message || '登录失败'
  } catch (e) {
    err.value = e?.response?.data?.message || ('登录失败：' + e.message)
  } finally { busy.value = false }
}

if (props.preselect) username.value = props.preselect
</script>

<template>
  <div class="login-wrap">
    <div class="login-card">
      <div class="login-brand"><span class="dot"></span>蘑菇云·经营分析<small>汽车外饰件代工厂</small></div>
      <h2 class="login-title">登录</h2>
      <div class="login-sub">请输入用户名和密码；账号角色由服务器会话验证。</div>

      <div class="field" style="margin-top:18px"><label>用户名</label>
        <input v-model="username" placeholder="如 wang" @keyup.enter="submit" /></div>
      <div class="field"><label>密码</label>
        <input v-model="password" type="password" autocomplete="current-password" placeholder="请输入密码" @keyup.enter="submit" /></div>

      <div v-if="err" class="login-err">{{ err }}</div>
      <button class="btn p" style="width:100%;margin-top:8px;padding:11px" :disabled="busy" @click="submit">
        {{ busy ? '登录中…' : '登 录' }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.login-wrap { min-height: 100vh; display: flex; align-items: center; justify-content: center; background: var(--surface-app); padding: 20px; }
.login-card { width: 380px; max-width: 92vw; background: var(--surface-panel); border: 1px solid var(--border-subtle); border-radius: 10px; padding: 30px 32px; box-shadow: var(--shadow-panel); }
.login-brand { display: flex; align-items: center; gap: 9px; font-size: 17px; font-weight: 500; color: var(--text-strong); }
.login-brand .dot { width: 11px; height: 11px; border-radius: 3px; background: var(--accent-finance); }
.login-brand small { display: block; font-size: 11px; color: var(--text-muted); font-weight: 400; margin-top: 2px; }
.login-title { font-size: 22px; margin: 22px 0 4px; color: var(--text-strong); font-weight: 500; }
.login-sub { color: var(--text-muted); font-size: 12px; margin-bottom: 16px; }
.acct-list { display: flex; flex-direction: column; gap: 8px; max-height: 230px; overflow: auto; }
.acct { display: flex; align-items: center; gap: 11px; border: 1px solid var(--border-subtle); border-radius: 8px; padding: 10px 12px; cursor: pointer; transition: .15s; color: var(--text-body); }
.acct:hover { border-color: var(--border-strong); background: var(--surface-hover); }
.acct.on { border-color: var(--accent-finance); box-shadow: 0 0 0 2px var(--accent-finance-soft); }
.acct .ava { width: 34px; height: 34px; border-radius: 50%; background: var(--accent-finance-soft); color: var(--accent-finance); display: flex; align-items: center; justify-content: center; font-weight: 500; font-size: 13px; flex-shrink: 0; }
.login-err { background: var(--state-negative-soft); border: 1px solid var(--state-negative); color: var(--state-negative); font-size: 12px; padding: 8px 11px; border-radius: 8px; margin-top: 10px; }
</style>
