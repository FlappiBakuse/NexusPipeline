<script setup lang="ts">
import { computed, defineAsyncComponent } from 'vue';
import { locale, registerMessages, t } from '../app/locale';
import type { CatalogEntry, ExtensionState, LocalExtensionCandidate } from '../control/extensions';
import type { ExtensionMetadata } from '../control/extension-metadata';
type PluginDetailsInput = { name: string; summary: string; kind: string; version: string; metadata?: ExtensionMetadata; candidate?: CatalogEntry; installed?: ExtensionState; local?: LocalExtensionCandidate };
import { releaseDocument, type ExtensionDetails } from '../control/extensions';
import { metadataText } from '../control/extension-metadata';
import { type PluginBadge } from '../pages/plugin-catalog';
const MarkdownDocument = defineAsyncComponent(() => import('./MarkdownDocument.vue'));
registerMessages({ 插件操作历史: 'Plugin operation history' });
const props = defineProps<{
  row: PluginDetailsInput;
  details?: ExtensionDetails;
  loading: boolean;
  error: string;
  badges: readonly PluginBadge[];
  actionError: string;
  hasHistory: boolean;
}>();
const readme = computed(() => releaseDocument(props.details, 'README', locale.value));
const changelog = computed(() => releaseDocument(props.details, 'CHANGELOG', locale.value));
const metadata = computed(() => props.row.metadata);
const text = computed(() => metadata.value && metadataText(metadata.value, locale.value));
const reason = computed(() => {
  const value = props.row.local?.reason ?? props.row.installed?.unavailableReason;
  return value && value !== 'debug_simulation_readonly' ? value : '';
});
const facts = computed(() => props.row.local ? [
  ['版本', props.row.version ? 'v' + props.row.version : ''],
  ...(props.row.kind ? [['插件类型', t(props.badges[0]!.label)]] : []),
  ['最低宿主版本', props.row.local.minHostVersion ? 'v' + props.row.local.minHostVersion : ''],
  ['文件位置', props.row.local.relativePath],
  ...(props.row.kind === 'data-specialized' ? [
    ['适用项目', props.row.local.gameName || ''], ['申报能力', props.row.local.capabilities.join(' · ') || t('未申报')]
  ] : [])
] : [
  [
    '版本',
    props.details?.packageVersion
      ? 'v' + props.details.packageVersion
      : props.row.version
        ? 'v' + props.row.version
        : ''
  ],
  ['创建时间', metadata.value?.createdAt ? new Date(metadata.value.createdAt).toLocaleString(locale.value) : ''],
  ['更新时间', metadata.value?.updatedAt ? new Date(metadata.value.updatedAt).toLocaleString(locale.value) : ''],
  ['适用项目', text.value?.gameName || t('通用')],
  ['插件类型', t(props.badges[0]!.label)],
  [
    '最低宿主版本',
    props.details?.manifest?.minHostVersion
      ? 'v' + props.details.manifest.minHostVersion
      : props.row.candidate?.minHostVersion
        ? 'v' + props.row.candidate.minHostVersion
        : ''
  ],
  ['作者', metadata.value?.author || ''],
  ['标签', metadata.value?.tags.join(' · ') || ''],
]);
</script>
<template>
  <nexus-scroll-area
    class="plugin-details"
    :label="t('插件详情')"
    :aria-label="t('插件详情')"
    :aria-busy="loading"
  >
    <header>
      <div class="detail-actions">
        <nexus-badge v-for="badge in badges.slice(1)" :key="badge.label" class="detail-status"
          :tone="badge.tone" :label="t(badge.label)" />
        <slot name="actions" />
      </div>
      <h3 tabindex="-1">{{ row.name }}</h3>
    </header>
    <p v-if="row.summary" class="plugin-summary">{{ row.summary }}</p>
    <dl class="plugin-facts">
      <div v-for="fact in facts" :key="fact[0]">
        <dt>{{ t(fact[0]) }}</dt>
        <dd><code v-if="fact[0] === '文件位置'">{{ fact[1] }}</code><template v-else>{{ fact[1] || t('未提供') }}</template></dd>
      </div>
    </dl>
    <p v-if="actionError" class="detail-error" role="alert">{{ t(actionError) }}</p>
    <p v-else-if="reason" class="detail-reason">{{ t(reason) }}</p>
    <template v-if="!row.local">
      <nexus-spinner v-if="loading && !details" :label="t('正在验证发行文档…')" />
      <nexus-toast v-if="error" tone="danger" :message.prop="t(error)" />
      <section class="plugin-document">
        <h4>README</h4>
        <MarkdownDocument v-if="readme" :text="readme" />
        <p v-else-if="!loading" class="empty-document">{{ t('没有随包发行文档') }}</p>
      </section>
      <section class="plugin-document plugin-changelog">
        <h4>{{ t('更新记录') }}</h4>
        <MarkdownDocument v-if="changelog" :text="changelog" />
        <h4 v-if="changelog && hasHistory">{{ t('插件操作历史') }}</h4>
        <slot v-if="!changelog || hasHistory" name="history">
          <p class="empty-document">{{ t('暂无更新记录') }}</p>
        </slot>
      </section>
    </template>
  </nexus-scroll-area>
</template>
<style scoped>
.plugin-details {
  min-height: 0;
  overflow: hidden;
  padding: 20px;
  border: 1px solid var(--border);
  border-radius: var(--nx-radius-lg);
  background: var(--content-card);
  box-shadow: var(--nx-surface-shadow);
}
header {
  display: grid;
  grid-template-columns: minmax(0, 1fr) auto;
  align-items: center;
  gap: 10px 12px;
}
.detail-actions {
  grid-column: 2;
  grid-row: 1;
  display: flex;
  align-items: center;
  gap: 8px;
}
@media (min-width: 720px) {
  .detail-status:not([tone="warning"], [tone="danger"]) { display: none; }
}
h3 {
  grid-column: 1;
  grid-row: 1;
  margin: 0;
  font-size: 18px;
  line-height: 26px;
  font-weight: 650;
  overflow-wrap: anywhere;
}
.plugin-summary {
  margin: 18px 0 22px;
  font-size: 13px;
  line-height: 1.8;
  color: var(--muted);
}
.plugin-facts {
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1fr);
  column-gap: 16px;
  margin: 16px 0 0;
  border-top: 1px solid var(--border);
}
.plugin-facts > div {
  padding: 10px 0;
  border-bottom: 1px solid var(--border);
  min-width: 0;
}
dt {
  margin-bottom: 4px;
  color: var(--muted);
  font-size: 12px;
  line-height: 18px;
}
dd {
  margin: 0;
  font-size: 14px;
  line-height: 20px;
  overflow-wrap: anywhere;
}
.plugin-document h4 {
  margin: 16px 0 4px;
  font-size: 15px;
  line-height: 1.5;
  font-weight: 700;
}
.plugin-changelog {
  margin-top: 16px;
}
.empty-document {
  margin: 0;
  font-size: 12px;
  color: var(--muted);
}
.detail-error {
  color: var(--bad);
  overflow-wrap: anywhere;
  font-size: 12px;
}
.detail-reason {
  color: var(--muted);
  overflow-wrap: anywhere;
  font-size: 12px;
}
@media (max-width: 719px) {
  .plugin-details { padding: 16px; }
  header { display: flex; flex-wrap: wrap; gap: 12px; }
  h3 { flex: 1 1 8em; }
  .detail-actions { order: 1; margin-inline-start: auto; gap: var(--nx-action-gap); flex-wrap: wrap; }
  .plugin-facts > div {
    display: grid;
    grid-template-columns: minmax(82px, 35%) minmax(0, 1fr);
    gap: 8px;
    align-items: center;
    padding: 12px 2px;
  }
  dt { font-size: 13px; margin: 0; }
  dd { text-align: end; }
  .plugin-document h4 { margin: 20px 0 6px; }
  .plugin-facts {
    grid-template-columns: minmax(0, 1fr);
  }
}
@media (max-width: 600px) {
  .detail-actions :deep(button) {
    min-height: 44px;
  }
}
</style>
