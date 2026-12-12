<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { t } from '../app/locale';
import { createIdentity } from '../control/identity';

import type { DashboardSize } from '../control/interface';

const props = defineProps<{ instanceId: string; size: DashboardSize }>();
type Line = { id: string; text: string; color: number; done: boolean | null; start?: true };
const line = (color: number): Line => ({ id: createIdentity(), text: '', color, done: null });
const lines = ref<Line[]>([]);
const desk = ref<HTMLElement>();
const failed = ref(false);
const deleting = ref<string>();
const selected = ref<Record<string, string>>({});
const key = computed(() => 'nexus.dashboard.memo.' + props.instanceId);
const offset = ref(0);
const capacity = computed(() => props.size === 'large' ? 3 : props.size === 'medium' ? 2 : 1);
const sheets = computed(() => {
  const groups: Line[][] = [];
  for (const item of lines.value) {
    if (!groups.length || item.start && groups.length < 3) groups.push([]);
    groups.at(-1)!.push(item);
  }
  return groups.map(rows => {
    const first = rows[0]!;
    return { id: first.id, color: first.color, rows, current: rows.find(row => row.id === selected.value[first.id]) ?? first };
  });
});
const first = computed(() => Math.min(offset.value, Math.max(0, sheets.value.length - capacity.value)));
const visible = computed(() => sheets.value.slice(first.value, first.value + capacity.value));
let timer: ReturnType<typeof setTimeout> | undefined;
function flush(storageKey = key.value) {
  if (!timer) return;
  clearTimeout(timer);
  timer = undefined;
  try {
    localStorage.setItem(storageKey, JSON.stringify(lines.value));
    failed.value = false;
  } catch { failed.value = true; }
}
function save() {
  clearTimeout(timer);
  timer = setTimeout(flush, 220);
}
function read() {
  failed.value = false;
  offset.value = 0;
  deleting.value = undefined;
  selected.value = {};
  lines.value = [];
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(key.value) ?? '[]');
    if (Array.isArray(stored)) lines.value = stored.filter((item): item is Line =>
      item && typeof item.id === 'string' && typeof item.text === 'string' &&
      Number.isInteger(item.color) && item.color >= 0 && item.color < 4 &&
      (item.done === null || typeof item.done === 'boolean'));
  } catch { failed.value = true; }
  if (!lines.value.length) lines.value.push(line(0));
}
function focus(item: Line, index = 0) {
  void nextTick(() => {
    if (!desk.value) return;
    const input = Array.from(desk.value.querySelectorAll('textarea')).find(el => el.dataset.id === item.id);
    input?.focus();
    input?.setSelectionRange(index, index);
  });
}
function add() {
  if (sheets.value.length >= 3) return;
  const next = line((sheets.value.at(-1)!.color + 1) % 4);
  next.start = true;
  lines.value.push(next);
  offset.value = Math.max(0, sheets.value.length - capacity.value);
  save();
  focus(next);
}
function erase(rows: Line[]) {
  lines.value.splice(lines.value.indexOf(rows[0]!), rows.length);
  if (!lines.value.length) lines.value.push(line(0));
  deleting.value = undefined;
  offset.value = first.value;
  save();
}
function edit(event: KeyboardEvent, item: Line, index: number) {
  if (event.isComposing) return;
  const field = event.currentTarget as HTMLTextAreaElement;
  const at = lines.value.indexOf(item);
  if (event.key === 'Enter' && !event.shiftKey) {
    event.preventDefault();
    const next = line(item.color);
    next.text = item.text.slice(field.selectionEnd);
    item.text = item.text.slice(0, field.selectionStart);
    lines.value.splice(at + 1, 0, next);
    focus(next);
  } else if (event.key === 'Backspace' && index && !field.selectionEnd) {
    event.preventDefault();
    const previous = lines.value[at - 1]!;
    focus(previous, previous.text.length);
    previous.text += item.text;
    lines.value.splice(at, 1);
  } else return;
  save();
}
const synchronize = (event: StorageEvent) => { if (!timer && (event.key === key.value || event.key === null)) read(); };
const commit = () => flush();
watch(key, (_, previous) => { flush(previous); read(); }, { immediate: true });
onMounted(() => {
  window.addEventListener('storage', synchronize);
  window.addEventListener('pagehide', commit);
});
onBeforeUnmount(() => {
  flush();
  window.removeEventListener('storage', synchronize);
  window.removeEventListener('pagehide', commit);
});
</script>

<template>
  <header class="dashboard-card-head">
    <h2><span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 3h16v12l-6 6H4zM14 21v-6h6M8 8h8m-8 4h4" /></svg></span>{{ t('备忘录') }}</h2>
    <button v-if="capacity < sheets.length" type="button" class="dashboard-add" :aria-label="t('上一张便签')" :disabled="!first" @click="offset = first - 1">‹</button>
    <small>{{ capacity < sheets.length ? first + 1 + (capacity > 1 ? '–' + (first + capacity) : '') + '/' + sheets.length : sheets.length + ' / 3' }}</small>
    <button v-if="capacity < sheets.length" type="button" class="dashboard-add" :aria-label="t('下一张便签')" :disabled="first + capacity >= sheets.length" @click="offset = first + 1">›</button>
    <button v-if="sheets.length < 3" class="dashboard-add new" type="button" @click="add">{{ t('新便签') }}</button>
  </header>
  <div v-if="failed" role="alert">{{ t('备忘录存储不可用') }}</div>
  <div ref="desk" class="desk" :style="{ '--num': visible.length }" @focusout="commit">
    <section v-for="(sheet, page) in visible" :key="sheet.id" class="sticky" :class="'c' + sheet.color">
      <div class="sheetBody" @click.self="focus(sheet.rows.at(-1)!, sheet.rows.at(-1)!.text.length)">
        <div v-for="(item, index) in sheet.rows" :key="item.id" class="entry" :class="{ struck: item.done }">
          <input v-if="item.done !== null" v-model="item.done" type="checkbox" :aria-label="item.text || t('已完成')" @change="save" @focus="selected[sheet.id] = item.id">
          <textarea v-model="item.text" :data-id="item.id" class="ink" rows="1" :aria-label="t('便签') + ' ' + (first + page + 1) + ' · ' + (index + 1)"
            :placeholder="t(index ? '继续写…' : '直接写在这里…')" @input="save" @focus="selected[sheet.id] = item.id" @keydown="edit($event, item, index)"></textarea>
        </div>
      </div>
      <div class="paperbar">
        <template v-if="deleting === sheet.id">
          <button type="button" @click="deleting = undefined">{{ t('取消') }}</button>
          <button type="button" class="danger" @click="erase(sheet.rows)">{{ t('确认删除') }}</button>
        </template>
        <template v-else>
          <button type="button" :aria-pressed="sheet.current.done !== null" :title="t('添加或取消当前行复选框')" :aria-label="t('添加或取消当前行复选框')"
            @click="sheet.current.done = sheet.current.done === null ? false : null; save(); focus(sheet.current, sheet.current.text.length)">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M20 12v8H4V4h12M9 10l4 4 9-10"/></svg>
          </button>
          <button type="button" :title="t('切换纸张颜色')" :aria-label="t('切换纸张颜色')" @click="sheet.rows[0]!.color = (sheet.color + 1) % 4; save()">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 3a9 9 0 1 0 0 18c5 0-2-6 4-6C26 15 21 3 12 3ZM7 12h.1M10 8h.1M15 8h.1"/></svg>
          </button>
          <button type="button" :aria-label="t('删除便签')" @click="deleting = sheet.id">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 6h18M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7"/></svg>
          </button>
        </template>
      </div>
    </section>
  </div>
</template>

<style scoped>
.desk { flex: 1; min-height: 0; display: grid; grid-template-columns: repeat(var(--num),minmax(0,1fr)); gap: 14px; padding: 6px 1px 0; }
.sticky { --paper: var(--nx-paper-lemon); --fold: var(--nx-paper-lemon-fold); position: relative; min-width: 0; min-height: 0; display: flex; flex-direction: column; isolation: isolate; border-radius: 5px 5px 18px 5px; color: var(--nx-paper-lemon-ink); padding: 15px 12px 6px; background: linear-gradient(-45deg,transparent 16px,var(--paper) 16.5px); filter: drop-shadow(0 3px 3px var(--nx-paper-shadow)); color-scheme: light; }
.sticky.c1 { --paper: var(--nx-paper-mint); --fold: var(--nx-paper-mint-fold); color: var(--nx-paper-mint-ink); }
.sticky.c2 { --paper: var(--nx-paper-lavender); --fold: var(--nx-paper-lavender-fold); color: var(--nx-paper-lavender-ink); }
.sticky.c3 { --paper: var(--nx-paper-peach); --fold: var(--nx-paper-peach-fold); color: var(--nx-paper-peach-ink); }
.sticky:before,.sticky:after { content: ""; position: absolute; pointer-events: none; }
.sticky:before { top: -6px; width: 60px; height: 15px; left: 50%; translate: -50%; rotate: -3deg; background: repeating-linear-gradient(110deg,var(--nx-paper-tape-stripe) 0 2px,var(--nx-paper-tape-gloss) 2px 5px),var(--nx-paper-tape); border: 1px solid var(--nx-paper-tape-border); box-shadow: 0 1px 2px var(--nx-paper-tape-shadow); }
.sticky:nth-child(2):before { rotate: 3deg; }
.sticky:after { right: 0; bottom: 0; width: 23px; height: 23px; border-top-left-radius: 4px; background: linear-gradient(135deg,var(--fold) 49%,transparent 51%); }
.sheetBody { min-height: 0; flex: 1; overflow: auto; scrollbar-width: thin; scrollbar-color: var(--nx-paper-thumb) transparent; overscroll-behavior: contain; background: repeating-linear-gradient(transparent 0 25px,var(--nx-paper-rule) 25px 26px) local; cursor: text; }
.entry { display: flex; align-items: flex-start; gap: 7px; min-height: 26px; }
.entry input { accent-color: var(--nx-paper-check); flex: none; width: 18px; height: 18px; min-height: 18px; margin: 4px 0 0; cursor: pointer; }
.entry textarea.ink { width: 100%; flex: 1; min-width: 0; field-sizing: content; min-height: 26px; max-height: none; border: none; background: none; color: inherit; border-radius: 0; padding: 0; resize: none; line-height: 26px; overflow: auto; overflow-wrap: anywhere; font-size: 13px; box-shadow: none; }
.entry:first-child textarea.ink { font-size: 15px; font-weight: 700; }
.entry.struck textarea.ink { text-decoration: line-through; opacity: .6; }
.entry textarea.ink:focus { background: var(--nx-paper-focus); box-shadow: inset 0 -1px var(--nx-paper-underline); }
.paperbar { display: flex; align-items: center; margin-top: 4px; padding-right: 12px; gap: 3px; }
.paperbar button { min-height: 30px; padding: 4px 7px; border: none; background: transparent; box-shadow: none; color: inherit; font-size: 12px; }
.paperbar .danger { color: var(--nx-paper-danger); }
.paperbar button:is(:enabled:hover,[aria-pressed=true]) { background: var(--nx-paper-hover); }
.paperbar svg { width: 16px; height: 16px; }
.dashboard-add { font-size: 18px; }
.dashboard-add.new { width: auto; padding: 0 8px; font-size: 12px; }
.paperbar svg { fill: none; stroke: currentColor; stroke-width: 2; display: block; stroke-linejoin: round; stroke-linecap: round; }
.paperbar button:last-child { margin-inline-start: auto; }
.entry input:not(:checked) { background: transparent; border: 1.5px solid currentColor; color: inherit; box-shadow: none; border-radius: 4px; }
.entry textarea.ink::placeholder { color: inherit; opacity: .62; }
small { color: var(--muted); }
@container dashboard-card (min-width: 750px) {
  .sticky { padding: 21px 16px 10px; }
  .entry textarea.ink { font-size: 14px; }
}
</style>
