<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import { validControlBearer } from '../control/client';
import { registerMessages, t } from './locale';

registerMessages({
  '枢链 · 远程控制台': 'NexusPipeline remote console',
  远程访问认证: 'Remote access authentication',
  连接已中断: 'Connection lost',
  目标宿主: 'Target Host',
  请输入远程访问令牌: 'Enter the remote access token',
  '请输入远程访问令牌。': 'Enter the remote access token.',
  '令牌格式无效，请使用 4–256 位英文字母、数字、短横线或下划线。':
    'Use 4–256 letters, digits, hyphens or underscores for the token.',
  显示令牌: 'Show token',
  隐藏令牌: 'Hide token',
  '正在验证并连接…': 'Verifying and connecting…',
  '令牌无效或已轮换。请在宿主的「设置 → 远程访问和 MCP」中查看当前令牌。':
    'The token is invalid or has been rotated. Check the current token in Settings → Remote Access and MCP on the Host.',
  '验证过于频繁，请稍后再试。': 'Too many authentication attempts. Try again shortly.',
  '无法连接到宿主服务，请检查宿主是否正在运行。': 'Could not connect to the Host service. Check that it is running.',
  '令牌仅保存在当前浏览器标签页内存中，关闭页面后自动清除。':
    'The token stays in this browser tab’s memory and is cleared when you close the page.'
});
const props = defineProps<{ busy: boolean; error: string; themeIcon: string }>();
const emit = defineEmits<{ authenticate: [token?: string]; theme: [] }>();
const credential = ref('');
const input = ref<HTMLInputElement>();
const revealed = ref(false);
const fieldError = ref('');
const host = location.host;
const disconnected = computed(() => props.error === 'connection_lost');
const invalid = computed(() => !props.busy && (!!fieldError.value || props.error === 'access_denied'));
watch(() => !props.busy && props.error === 'access_denied', value => {
  if (value) input.value?.focus();
}, { flush: 'post', immediate: true });
const errors: Record<string, string> = {
  access_denied: '令牌无效或已轮换。请在宿主的「设置 → 远程访问和 MCP」中查看当前令牌。',
  authentication_throttled: '验证过于频繁，请稍后再试。',
  connection_lost: '无法连接到宿主服务，请检查宿主是否正在运行。'
};
async function connect(): Promise<void> {
  if (props.busy) return;
  if (!credential.value.trim()) fieldError.value = '请输入远程访问令牌。';
  else if (!validControlBearer(credential.value))
    fieldError.value = '令牌格式无效，请使用 4–256 位英文字母、数字、短横线或下划线。';
  if (fieldError.value) {
    await nextTick();
    input.value?.focus();
    return;
  }
  emit('authenticate', credential.value);
  credential.value = '';
  revealed.value = false;
}
</script>

<template>
  <main class="remote-auth-gate" aria-labelledby="remote-auth-title">
    <button type="button" class="auth-theme" :aria-label="t('切换主题')" @click="emit('theme')">
      <nexus-icon :name="themeIcon" aria-hidden="true" />
    </button>
    <section class="auth-card">
      <header class="auth-brand">
        <span class="auth-mark" aria-hidden="true">N</span>
        <div>
          <h1 id="remote-auth-title">NexusPipeline</h1>
          <p>{{ t('枢链 · 远程控制台') }}</p>
        </div>
      </header>
      <nexus-badge :tone="disconnected ? 'warning' : 'neutral'" :label="t(disconnected ? '连接已中断' : '远程访问认证')" />
      <div class="auth-host" :class="{ disconnected }">
        <span aria-hidden="true" />
        <code>{{ host }}</code>
        <small>{{ t('目标宿主') }}</small>
      </div>
      <form class="authentication" :aria-busy="busy" @submit.prevent="connect">
        <p v-if="error && !busy" id="remote-auth-error" class="auth-error" role="alert">{{ t(errors[error] ?? error) }}</p>
        <label for="remote-auth-token">{{ t('远程访问令牌') }}</label>
        <div class="auth-input" :data-invalid="invalid">
          <input id="remote-auth-token" ref="input" v-model="credential" :type="revealed ? 'text' : 'password'"
            autocomplete="off" spellcheck="false" autocapitalize="off" enterkeyhint="go"
            :placeholder="t('请输入远程访问令牌')" :disabled="busy" :aria-invalid="invalid"
            :aria-describedby="fieldError ? 'remote-auth-field-error' : invalid ? 'remote-auth-error' : undefined"
            @input="fieldError = ''" />
          <button type="button" :aria-label="t(revealed ? '隐藏令牌' : '显示令牌')"
            :disabled="busy" @click="revealed = !revealed">
            <nexus-icon :name="revealed ? 'eyeOff' : 'eye'" aria-hidden="true" />
          </button>
        </div>
        <p v-if="fieldError" id="remote-auth-field-error" class="auth-field-error">{{ t(fieldError) }}</p>
        <button class="primary" type="submit" :disabled="busy">{{ t(busy ? '正在验证并连接…' : '连接') }}</button>
        <button v-if="disconnected" type="button" :disabled="busy" @click="emit('authenticate')">{{ t('重新连接') }}</button>
      </form>
      <p class="auth-storage">{{ t('令牌仅保存在当前浏览器标签页内存中，关闭页面后自动清除。') }}</p>
    </section>
  </main>
</template>

<style scoped>
.remote-auth-gate {
  position: fixed;
  inset: var(--nx-desktop-offset, 0px) 0 0;
  z-index: 2;
  display: flex;
  flex-direction: column;
  overflow: auto;
  padding: 16px clamp(16px, 4vw, 32px) 32px;
}
.auth-theme {
  align-self: flex-end;
  flex: none;
  width: 44px;
  height: 44px;
  padding: 10px;
}
.auth-theme nexus-icon { width: 20px; height: 20px; }
.auth-card {
  display: grid;
  gap: 18px;
  justify-items: start;
  width: min(420px, 100%);
  margin: auto;
  padding: clamp(20px, 6vw, 32px);
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-lg);
  background: var(--panel);
  box-shadow: var(--nx-surface-shadow);
}
.auth-brand { display: flex; align-items: center; gap: 14px; }
.auth-mark {
  display: grid;
  place-items: center;
  flex: none;
  width: 48px;
  height: 48px;
  border-radius: var(--nx-radius-md);
  background: linear-gradient(145deg, #3196ef, #4f46c8);
  color: white;
  font-size: 25px;
  font-weight: 800;
}
.auth-brand h1 { margin: 0; font-size: clamp(21px, 6vw, 27px); }
.auth-brand p, .auth-storage { margin: 0; color: var(--muted); font-size: 12px; line-height: 1.5; }
.auth-host {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  width: 100%;
  padding: 10px 12px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-md);
  background: var(--content-control);
}
.auth-host span { flex: none; width: 7px; height: 7px; border-radius: 50%; background: var(--accent); }
.auth-host.disconnected span { background: var(--bad); }
.auth-host code { min-width: 0; overflow-wrap: anywhere; }
.auth-host small { margin-inline-start: auto; color: var(--muted); flex: none; }
.authentication { display: grid; width: 100%; gap: 8px; }
.authentication label { font-weight: 600; }
.auth-error {
  margin: 0 0 4px;
  padding: 10px 12px;
  border: 1px solid var(--bad);
  border-radius: var(--nx-radius-md);
  background: color-mix(in srgb, var(--bad) 9%, var(--panel));
  color: var(--text);
  font-size: 13px;
  line-height: 1.5;
}
.auth-input {
  display: flex;
  border-radius: var(--nx-radius-sm);
  box-shadow: var(--nx-surface-shadow);
}
.auth-input input, .auth-input button {
  height: 44px;
  border: 1px solid var(--nx-color-border);
  border-radius: var(--nx-radius-sm);
  background: var(--content-embedded-fill, var(--content-control));
  box-shadow: none;
}
.auth-input input {
  flex: 1;
  min-width: 0;
  padding: 8px 12px;
  border-inline-end: 0;
  border-start-end-radius: 0;
  border-end-end-radius: 0;
}
.auth-input button {
  display: grid;
  place-items: center;
  flex: 0 0 44px;
  padding: 0;
  border-start-start-radius: 0;
  border-end-start-radius: 0;
}
.auth-input button:hover { background: var(--content-control-hover); }
.auth-input nexus-icon { width: 16px; height: 16px; }
.auth-input input:focus, .auth-input button:focus-visible { outline: none; }
.auth-input:focus-within { outline: 2px solid var(--nx-color-accent); outline-offset: -2px; }
.auth-input[data-invalid="true"] { outline: 1px solid var(--nx-color-danger); outline-offset: -1px; }
.auth-input[data-invalid="true"]:focus-within { outline-width: 2px; outline-offset: -2px; }
.auth-field-error { margin: 0; color: var(--nx-color-danger); font-size: 13px; }
.authentication > button { min-height: 44px; }
.authentication > .primary { margin-top: 6px; }
</style>
