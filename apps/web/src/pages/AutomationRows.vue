<script setup lang="ts">
import { computed } from 'vue';
import type { AutomationEntity, ScriptDraft, UserDraft } from '../control/automation';
import { loadedScriptIcon } from '../control/script-icons';
import type { AutomationStore } from '../app/store';
import type { AutomationBundle } from '../control/wire.generated';
import ExtensionOutlet, { useSurfaceAvailability } from '../extensions/ExtensionOutlet.vue';
import AccountAvatar from './AccountAvatar.vue';
import AvatarStack from '../components/AvatarStack.vue';
import CardRemark from '../components/CardRemark.vue';
import OutcomeTrend from '../components/OutcomeTrend.vue';
import type { OutcomeTrendState } from '../control/records';
import { orderedBindings } from '../app/script-icon-preparation';
import { locale, registerMessages, t } from '../app/locale';
import { completionLabels } from './execution-plan';
import type { AccountSummary } from '../control/automation';
import type { ExtensionState } from '../control/extensions';
import { metadataText } from '../control/extension-metadata';

registerMessages({
  暂未编排脚本任务: 'No script tasks queued',
  暂未绑定脚本: 'No scripts bound',
  点击编辑按顺序添加要执行的脚本: 'Edit the queue to add scripts in execution order',
  点击用户管理添加脚本绑定: 'Open user management to bind scripts',
  通用: 'Generic', 安卓: 'Android', 关键字: 'Keywords', 脚本判定: 'Script check', 无判定: 'No check', 长时: 'Long run',
  手动: 'Manual', 定时: 'Schedule', 自启: 'Startup', 无操作: 'No action', 退出: 'Exit', 通知开: 'Notify on', 通知关: 'Notify off',
  最近正常: 'Healthy', 有异常: 'Issues', 未运行: 'No runs', 无报告: 'No report', 记录已删: 'Run deleted',
  无定时: 'No schedule', '{time} 后': 'In {time}', '{days}天{hours}时后': 'In {days}d {hours}h'
});
type Row = AutomationEntity;
type Badge = { label: string; tone: string };
const props = defineProps<{
  kind: 'scripts' | 'users' | 'queues';
  rows: Row[];
  bundle: AutomationBundle;
  scriptCatalog?: readonly ExtensionState[];
  store: AutomationStore;
  visible: boolean;
  locked: boolean;
  committing?: boolean;
  feedback?: { id: string; action: 'move' | 'avatar' | 'remove'; label: string };
  summaries: ReadonlyMap<string, AccountSummary>;
  summaryNow: number;
  trend?: (id: string) => OutcomeTrendState;
}>();
const emit = defineEmits<{
  edit: [row: Row];
  global: [row: Row];
  remove: [row: Row];
  reorder: [ids: string[], itemId: string];
  avatar: [user: AutomationBundle['users'][number], revision: number, catalogRevision: number];
  error: [message: string];
}>();
const controlsLocked = computed(() => props.locked && !props.committing);
const ids = computed(() => props.rows.map(row => row.id));
const badgeSurface = computed(() => ('automation.' + props.kind + '.badges') as
  'automation.scripts.badges' | 'automation.users.badges' | 'automation.queues.badges');
const hasBadgeSurface = useSurfaceAvailability(() => badgeSurface.value);
const revisions = computed(() => new Map((props.store.state.automation?.revisions || []).filter(item => item.kind === 'user').map(item => [item.id, item.revision])));
const isUser = (row: Row): row is UserDraft => !('judgement' in row) && !('scriptIds' in row);
const characters = new Intl.Segmenter();
const initial = (name: string): string => characters.segment(name.trim())[Symbol.iterator]().next().value?.segment ?? '';
const avatars = computed(() => {
  const scripts = new Map(props.bundle.scripts.map(script => [script.id, script]));
  return new Map(props.rows.map(row => {
    const script = 'scriptIds' in row ? scripts.get(row.scriptIds[0] ?? '') : 'judgement' in row ? row : undefined;
    return [row.id, loadedScriptIcon(script)];
  }));
});
const stacks = computed(() => {
  const scripts = new Map(props.bundle.scripts.map(script => [script.id, script]));
  const bindings = props.kind === 'users' ? orderedBindings(props.bundle) : undefined;
  const users = new Map(props.bundle.users.map(user => [user.id, user]));
  return new Map(props.rows.map(row => {
    const general = users.get(row.id)?.bindingOverrides?.general;
    const entries = 'scriptIds' in row
      ? row.scriptIds.map((scriptId, index) => ({ id: scriptId + '/' + index, scriptId, dimmed: false }))
      : (bindings?.get(row.id) ?? []).map(binding =>
        ({ id: binding.id, scriptId: binding.scriptId, dimmed: !(general?.syncEnabled ? general.enabled : binding.enabled) }));
    return [row.id, entries.flatMap(({ id, scriptId, dimmed }, index) => {
      const script = scripts.get(scriptId);
      return script ? [{ id, name: script.name, fallback: initial(script.name), dimmed,
        image: index < 5 ? loadedScriptIcon(script) : undefined }] : [];
    })];
  }));
});
const scriptExtensions = computed(() => new Map(props.scriptCatalog?.map(item => [item.extensionId, item])));
// The catalog receipt preserves unchanged rows. Include each input rendered outside the row itself.
function rowDependencies(row: Row): unknown[] {
  const shared = [row, props.kind, locale.value, controlsLocked.value, props.store.can('automation.delete'),
    hasBadgeSurface.value, hasBadgeSurface.value && props.visible, props.feedback?.id === row.id ? props.feedback : undefined];
  if (isUser(row)) {
    const summary = props.summaries.get(row.id);
    return [...shared, props.store.can('automation.write'), props.store.state.automation?.catalogRevision,
      revisions.value.get(row.id), stacks.value.get(row.id), row.notes, summary, summary?.nextRunAt && props.summaryNow];
  }
  if ('scriptIds' in row) return [...shared, avatars.value.get(row.id), stacks.value.get(row.id), props.bundle.schedules];
  return [...shared, avatars.value.get(row.id), props.trend?.(row.id), !!props.scriptCatalog,
    row.extensionId && scriptExtensions.value.get(row.extensionId)];
}
function scriptTypeBadge(script: ScriptDraft): Badge {
  if (script.kind === 'generic') return { label: t('通用'), tone: 'neutral' };
  if (!props.scriptCatalog) return { label: script.extensionId || t('专项'), tone: 'neutral' };
  const extension = script.extensionId && scriptExtensions.value.get(script.extensionId);
  if (!extension || !extension.isInstalled || !extension.desiredEnabled ||
    (extension.unavailableReason !== 'debug_simulation_readonly' && (!extension.activationId || extension.unavailableReason)))
    return { label: t('未知专项'), tone: 'danger' };
  const name = extension.metadata ? metadataText(extension.metadata, locale.value).displayName : extension.artifactName || extension.extensionId;
  return { label: name.replace(/\s*(?:专项|speciali[sz]ed)\s*$/iu, '') || name, tone: 'neutral' };
}
function scriptBadges(script: ScriptDraft): Badge[] {
  const result = [scriptTypeBadge(script)];
  if (script.target?.launchByHost)
    result.push({ label: t(script.target.kind === 'android' ? '安卓' : 'PC'), tone: 'neutral' });
  const { judgement } = script;
  if (script.limits.stallTimeoutSeconds === 0) result.push({ label: t('长时'), tone: 'warning' });
  else if (judgement.language !== 'keywords') result.push({ label: t('脚本判定'), tone: 'neutral' });
  else result.push({ label: t(judgement.successKeywords.length || judgement.failureKeywords.length ? '关键字' : '无判定'), tone: 'neutral' });
  return result;
}
function badges(row: Row): Badge[] {
  if (props.kind === 'users')
    return [{ label: nextLabel(props.summaries.get(row.id)), tone: 'info' }];
  if ('judgement' in row) return scriptBadges(row);
  if (!('scriptIds' in row)) return [];
  return [
    {
      label: t(
        row.runOnStartup
          ? '自启'
          : row.scriptIds.length > 0 && row.scheduleEnabled !== false && props.bundle.schedules.some(item => item.queueId === row.id && item.enabled)
            ? '定时'
            : '手动'
      ),
      tone: 'info'
    },
    { label: t(row.completionAction === 'exit' ? '退出' : completionLabels[row.completionAction] || '无操作'), tone: 'neutral' },
    {
      label: t(row.notifyEnabled ? '通知开' : '通知关'),
      tone: row.notifyEnabled ? 'success' : 'neutral'
    }
  ];
}
const summaryLabels = { no_bindings: '未配置', not_run: '未运行', record_deleted: '记录已删', no_task_report: '无报告' };
const tones = { bad: 'danger', warn: 'warning', muted: 'neutral', ok: 'success' };
function summaryLabel(item?: AccountSummary): string {
  if (!item) return t('不可读取');
  if (item.summaryReason !== 'latest') return t(summaryLabels[item.summaryReason]);
  return t(item.summaryTone === 'ok' ? '最近正常' : item.summaryTone === 'muted' ? '无报告' : '有异常');
}
function nextLabel(item?: AccountSummary): string {
  if (!item?.nextRunAt) return t('无定时');
  const minutes = Math.max(0, Math.ceil((Date.parse(item.nextRunAt) - props.summaryNow) / 60000));
  const hours = Math.floor(minutes / 60);
  if (hours >= 24) return t('{days}天{hours}时后').replace('{days}', String(Math.floor(hours / 24))).replace('{hours}', String(hours % 24));
  const clock = [hours, minutes % 60].map(value => String(value).padStart(2, '0')).join(':');
  return t('{time} 后').replace('{time}', clock);
}
async function openSummary(row: Row): Promise<void> {
  const run = props.summaries.get(row.id)?.runId;
  if (!run) { emit('edit', row); return; }
  await props.store.navigate('history', false);
  if (props.store.state.page === 'history') location.hash = '#/history?run=' + encodeURIComponent(run) + '&user=' + encodeURIComponent(row.id);
}
</script>

<template>
  <nexus-sortable-list
    class="automation-rows entity-card-grid"
    :class="kind"
    :ids.prop="ids"
    :disabled.prop="locked"
    :inert="committing"
    @nexus-reorder="emit('reorder', $event.detail.ids, $event.detail.itemId)"
  >
    <article v-for="row in rows" :key="row.id" v-memo="rowDependencies(row)" :data-item-id="row.id" class="automation-row entity-card">
      <div class="entity-card-top">
        <nexus-drag-handle :item-id="row.id" :label="t('拖动或使用方向键排序')" :disabled.prop="controlsLocked" />
        <div v-if="kind === 'users' && isUser(row)" class="avatar-feedback">
          <AccountAvatar
            :user="row"
            :disabled="controlsLocked || !store.can('automation.write')"
            :revision="revisions.get(row.id) || 0"
            :catalog-revision="store.state.automation?.catalogRevision || 0"
            @change="(user, revision, catalogRevision) => emit('avatar', user, revision, catalogRevision)"
            @error="emit('error', $event)"
          />
          <span v-if="feedback?.id === row.id && feedback.action === 'avatar'" class="row-feedback avatar-status">{{ feedback.label }}</span>
        </div>
        <span v-else class="script-avatar entity-card-avatar" aria-hidden="true">
          <img v-if="avatars.get(row.id)" :src="avatars.get(row.id)" alt="" />
          <template v-else>{{ initial(row.name) }}</template>
        </span>
        <div class="row-main entity-card-copy">
          <h2 class="entity-card-name" :title="row.name">{{ row.name }}</h2>
          <span v-if="feedback?.id === row.id && feedback.action !== 'avatar'" class="entity-card-feedback" role="status">{{ feedback.label }}</span>
          <div class="row-meta entity-card-meta">
            <button v-if="kind === 'users'" type="button" class="summary-link" :disabled="controlsLocked" @click="openSummary(row)">
              <nexus-badge :label="summaryLabel(summaries.get(row.id))"
                :tone="tones[summaries.get(row.id)?.summaryTone || 'muted']" />
            </button>
            <nexus-badge
              v-for="(badge, index) in badges(row)"
              :key="index"
              :label="badge.label"
              :title="badge.label"
              :tone="badge.tone"
            />
            <nexus-badge v-if="kind === 'users' && summaries.get(row.id)?.activeCount" tone="info" :label="t('运行中')" />
            <ExtensionOutlet
              v-if="hasBadgeSurface"
              :target="badgeSurface"
              :store="store"
              :visible="visible"
              :entity-id="row.id"
            />
          </div>
        </div>
      </div>
      <div class="entity-card-middle" :class="{ 'empty-well': kind !== 'scripts' && !stacks.get(row.id)?.length }">
        <OutcomeTrend v-if="kind === 'scripts'" :series="trend?.(row.id) ?? 'unavailable'" />
        <AvatarStack v-else-if="stacks.get(row.id)?.length" :kind="kind" :items="stacks.get(row.id)!" />
        <template v-else>
          <span class="entity-card-empty-icon" aria-hidden="true">
            <svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-linecap="round">
              <path v-if="kind === 'queues'" d="M5 4h9M5 8h9M5 12h9M2 4h.5M2 8h.5M2 12h.5" />
              <path v-else d="M7 5l1.2-1.2a2.8 2.8 0 0 1 4 4L11 9M5 7l-1.2 1.2a2.8 2.8 0 0 0 4 4L9 11M6 10l4-4" />
            </svg>
          </span>
          <div class="entity-card-empty-copy">
            <strong>{{ t(kind === 'queues' ? '暂未编排脚本任务' : '暂未绑定脚本') }}</strong>
            <span>{{ t(kind === 'queues' ? '点击编辑按顺序添加要执行的脚本' : '点击用户管理添加脚本绑定') }}</span>
          </div>
        </template>
      </div>
      <div class="entity-card-actions">
        <CardRemark :text="isUser(row) ? row.notes : undefined" />
        <div class="entity-card-action-group">
          <nexus-icon-button :icon="kind === 'users' ? 'user' : 'edit'" :disabled.prop="controlsLocked"
            :label="t(kind === 'users' ? '用户管理' : kind === 'scripts' ? '编辑脚本' : '编辑队列')" @click="emit('edit', row)" />
          <nexus-icon-button v-if="kind === 'users'" icon="settings" :label="t('全局管理')"
            :disabled.prop="controlsLocked" @click="emit('global', row)" />
          <nexus-icon-button icon="trash" class="danger-action"
            :label="t(kind === 'users' ? '删除用户' : kind === 'scripts' ? '删除脚本' : '删除队列')"
            :disabled.prop="controlsLocked || !store.can('automation.delete')" @click="emit('remove', row)" />
        </div>
      </div>
    </article>
  </nexus-sortable-list>
</template>

<style scoped>
.avatar-feedback { position: relative; }
.avatar-status { position: absolute; inset-block-start: 100%; inset-inline-start: 0; white-space: nowrap; }
.row-feedback { color: var(--muted); font-size: 12px; }
.automation-row:nth-child(n + 20) {
  content-visibility: auto;
  contain-intrinsic-block-size: auto 193px;
}
.summary-link { display: inline-flex; align-items: center; border: 0; background: transparent; padding: 0; min-height: 0; min-width: 0; max-width: 100%; box-shadow: none; }
@media (pointer: coarse) {
  .row-meta { overflow: visible; }
  .summary-link { min-height: 44px; margin-block: -11px; }
}
</style>
