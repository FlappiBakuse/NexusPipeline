<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue';
import type { AppStore } from '../app/store';
import { ControlFailure, arrayValue, objectValue, stringValue } from '../control/client';
import { errorMessage, registerMessages, t } from '../app/locale';

registerMessages({ '当前已是最新版本。': 'NexusPipeline is up to date.', 发布说明: 'Release notes' });

const props = defineProps<{ store: AppStore; visible: boolean; channel: 'stable' | 'prerelease' }>();
const feedFailures = new Set(['update_feed_unavailable', 'resource_unavailable', 'host_unavailable', 'request_failed', 'control_failed']);
const busy = ref(false);
const message = ref('尚未检查更新。');
const releaseNotes = ref('');
const error = ref('');
let owner: AbortController | undefined;
watch(
  () => [props.visible, props.channel] as const,
  ([visible]) => {
    owner?.abort();
    if (visible) void read();
  },
  { immediate: true }
);
onBeforeUnmount(() => owner?.abort());
function show(value: unknown): void {
  releaseNotes.value = '';
  if (value === null) {
    message.value = '尚未检查更新。';
    return;
  }
  const feed = objectValue(value);
  const releases = arrayValue(feed.releases, (item) => {
    const row = objectValue(item);
    return { version: stringValue(row.hostVersion), notes: row.releaseNotes == null ? '' : stringValue(row.releaseNotes) };
  });
  const latest = releases[0];
  message.value = !latest ? '当前没有可用更新。' : latest.version === props.store.state.capabilities?.hostVersion
    ? '当前已是最新版本。' : t('最新版本：') + latest.version;
  releaseNotes.value = latest?.notes ?? '';
}
async function read(): Promise<void> {
  error.value = releaseNotes.value = '';
  const current = new AbortController();
  owner = current;
  try {
    const value = await props.store.client.read(
      '/control/v1/maintenance/feed/' + props.channel,
      (value) => value,
      current.signal
    );
    current.signal.throwIfAborted();
    show(value);
  } catch {
    if (!current.signal.aborted) {
      error.value = '更新状态读取失败。';
    }
  }
}
async function check(): Promise<void> {
  if (busy.value || !props.store.can('maintenance.write')) return;
  const channel = props.channel;
  busy.value = true;
  error.value = '';
  try {
    const value = await props.store.client.write(
      '/control/v1/maintenance/feed/' + channel + '/refresh',
      null,
      (value) => value
    );
    if (props.visible && props.channel === channel) show(value);
  } catch (failure) {
    if (props.visible && props.channel === channel) {
      error.value = failure instanceof ControlFailure && !feedFailures.has(failure.code)
        ? errorMessage(failure.code)
        : '未能连接更新源或读取更新清单，请检查网络、代理设置或切换更新通道后重试。';
    }
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <div class="update-status">
    <dl>
      <div>
        <dt>{{ t('当前版本') }}</dt>
        <dd>v{{ store.state.capabilities?.hostVersion }}</dd>
      </div>
      <div>
        <dt>{{ t('更新渠道') }}</dt>
        <dd>{{ t(channel === 'stable' ? '稳定版 (Stable)' : '预发布 (Pre-release)') }}</dd>
      </div>
    </dl>
    <p role="status">{{ t(message) }}</p>
    <p v-if="releaseNotes"><strong>{{ t('发布说明') }}</strong> {{ releaseNotes }}</p>
    <nexus-toast v-if="visible && error" tone="danger" :message.prop="t(error)" />
    <div class="actions">
      <button type="button" :disabled="busy || !store.can('maintenance.write')" @click="check">
        {{ t(busy ? '检查中…' : '检查更新') }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.update-status {
  margin-top: -20px;
}
dl,
dd,
p {
  margin: 0;
}
dl > div {
  display: flex;
  gap: 12px;
  min-height: 34px;
  align-items: center;
  border-bottom: 1px solid var(--border);
}
dt {
  width: 94px;
  color: var(--muted);
}
p {
  margin-top: 12px;
  color: var(--muted);
  font-size: 12px;
}
.actions {
  display: flex;
  justify-content: flex-end;
  margin-top: 36px;
}
</style>
