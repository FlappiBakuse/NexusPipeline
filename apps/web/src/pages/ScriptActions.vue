<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue';
import type { AutomationStore } from '../app/store-ports';
import type { AutomationBundle } from '../control/wire.generated';
import { automationBundle } from '../control/automation';
import { BlobDownloads } from '../control/blob-downloads';
import { t } from '../app/locale';

const props = defineProps<{
  store: AutomationStore;
  script: AutomationBundle['scripts'][number];
  existing: boolean;
  locked: boolean;
}>();
const emit = defineEmits<{ import: [file: File]; error: [message: string] }>();
const picker = ref<HTMLInputElement>();
const busy = ref(false);
const downloads = new BlobDownloads();
const owner = new AbortController();

function choose(event: Event): void {
  const input = event.target as HTMLInputElement;
  const file = input.files?.[0];
  input.value = '';
  if (file && !props.locked && !busy.value) emit('import', file);
}

async function exportScript(): Promise<void> {
  const revision = props.store.state.automation?.catalogRevision;
  if (busy.value || props.locked || revision === undefined || !props.store.can('automation.exchange')) return;
  const scriptId = props.script.id;
  const signal = AbortSignal.any([owner.signal, props.store.client.authoritySignal]);
  busy.value = true;
  try {
    const response = await props.store.client.response(
      '/control/v1/automation/export/files?revision=' + revision + '&templateScriptId=' + encodeURIComponent(scriptId), signal);
    const parts = await response.formData();
    const manifest = parts.get('bundle');
    if (!(manifest instanceof File) || parts.get('complete') !== '1') throw new Error('导出文件不完整。');
    const bundle: unknown = JSON.parse(await manifest.text());
    const checked = automationBundle(bundle);
    if (checked.exportKind !== 'scriptTemplate' || checked.scripts.length !== 1 || checked.scripts[0]?.id !== scriptId ||
        [...parts.keys()].length !== checked.attachments.length + 2)
      throw new Error('导出结果与脚本不匹配。');
    const files = checked.attachments.map(attachment => {
      const data = parts.get(attachment.id);
      if (!(data instanceof File) || data.size !== attachment.sizeBytes) throw new Error('导出附件不完整。');
      return { name: attachment.path.split(/[\\/]/).pop() || attachment.id, data };
    });
    signal.throwIfAborted();
    downloads.save(
      new Blob([JSON.stringify(bundle, null, 2)], { type: 'application/json' }),
      'NexusPipeline-template-' + scriptId + '.json'
    );
    for (const file of files) downloads.save(file.data, file.name);
  } catch (reason) {
    if (!signal.aborted) {
      emit('error', reason instanceof Error ? reason.message : '导出失败。');
    }
  } finally {
    busy.value = false;
  }
}

onBeforeUnmount(() => {
  owner.abort();
  downloads.release();
});
</script>

<template>
  <div v-if="script.kind === 'generic'" class="script-heading-actions">
    <button
      v-if="existing"
      type="button"
      :disabled="locked || busy || !store.can('automation.exchange')"
      @click="exportScript"
    >
      {{ t('导出') }}
    </button>
    <template v-else>
      <button type="button" :disabled="locked || !store.can('automation.exchange')" @click="picker?.click()">
        {{ t('导入') }}
      </button>
      <input ref="picker" type="file" accept=".json,application/json" hidden @change="choose" />
    </template>
  </div>
</template>

<style scoped>
.script-heading-actions {
  display: flex;
  align-items: center;
  flex: none;
}
button {
  min-width: 80px;
  color: var(--muted);
}
</style>
