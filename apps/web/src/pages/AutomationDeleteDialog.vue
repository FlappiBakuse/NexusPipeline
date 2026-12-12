<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import ModalTransition from '../components/ModalTransition.vue';
import { t } from '../app/locale';
import type { EntityKind } from './automation-editor';

const props = defineProps<{ target: { name: string } | null; kind: EntityKind; visible: boolean;
  saving: boolean; confirming: boolean; pending: boolean; pendingLabel: string; error: string }>();
const emit = defineEmits<{ confirm: [name?: string]; cancel: [] }>();
const input = ref('');
watch(() => props.target, () => { input.value = ''; });
const titles = { users: '删除用户', scripts: '删除脚本实例', queues: '删除调度队列' };
const consequences = {
  users: '删除「{name}」会解除其全部脚本绑定，并移除这些绑定的当前配置。',
  scripts: '删除「{name}」会移除相关账号绑定及其当前配置，并将此实例从队列中移除。',
  queues: '删除「{name}」也会移除该队列的定时计划。'
};
const message = computed(() => t(consequences[props.kind]).replace('{name}', () => props.target?.name ?? ''));
const matches = computed(() => props.kind !== 'users' || !!props.target && input.value === props.target.name);
</script>

<template>
  <ModalTransition>
    <nexus-modal v-if="target" :open.prop="visible" :locked.prop="saving" :title="t(titles[kind])" @nexus-close="emit('cancel')">
      <div class="account-confirmation">
        <p>{{ message }}</p>
        <label v-if="kind === 'users'">
          {{ t('输入完整用户名以确认删除') }}
          <input v-model="input" type="text" autocomplete="off" autocapitalize="off" spellcheck="false" :disabled="pending" />
        </label>
        <p v-if="error || pending && !saving" role="status">{{ error ? t(error) : pendingLabel }}</p>
      </div>
      <div slot="footer" class="confirmation-actions">
        <button type="button" autofocus :disabled="saving" @click="emit('cancel')">{{ t(pending ? '关闭' : '取消') }}</button>
        <button type="button" class="danger" :disabled="!matches || saving || pending"
          :aria-busy="(saving || confirming) || undefined" @click="matches && emit('confirm', input)">
          {{ saving ? t('删除中…') : pending ? pendingLabel : t('确认删除') }}
        </button>
      </div>
    </nexus-modal>
  </ModalTransition>
</template>

<style scoped>
.account-confirmation, label {
  display: grid;
}
.account-confirmation { gap: var(--nx-form-group-gap); overflow-wrap: anywhere; }
label { gap: var(--nx-form-label-gap); }
p { margin: 0; }
.confirmation-actions { display: flex; flex-wrap: wrap; gap: var(--nx-action-gap); }
.confirmation-actions > button { min-width: 80px; }
</style>
