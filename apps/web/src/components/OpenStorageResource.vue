<script setup lang="ts">
import { ref } from 'vue';
import type { AppStore } from '../app/store';
import { registerMessages } from '../app/locale';
import { openStorageResource, type StorageResource } from '../control/runtime-storage';

registerMessages({
  local_resource_missing: 'The requested file or folder is missing',
  local_resource_unavailable: 'The requested file or folder is unavailable',
  local_explorer_unavailable: 'File Explorer could not be opened'
});

const props = defineProps<{ store: Pick<AppStore, 'state' | 'can' | 'client' | 'report'>;
  kind: StorageResource }>();
const busy = ref(false);
async function open() {
  if (busy.value) return;
  busy.value = true;
  try { await openStorageResource(props.store.client, props.kind); }
  catch (error) { props.store.report(error); }
  finally { busy.value = false; }
}
</script>

<template>
  <nexus-button v-if="store.state.status?.storage?.localActions && store.can('configuration.repair')"
    :disabled.prop="busy" @click="open"><slot /></nexus-button>
</template>
