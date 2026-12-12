<script setup lang="ts">
import { computed, ref } from 'vue';
import { t } from '../app/locale';
import type { DashboardSize } from '../control/interface';
import type { DashboardBeat } from './dashboard-data';
import ModalTransition from '../components/ModalTransition.vue';

const props = defineProps<{ now: Date; beats: DashboardBeat[]; size: DashboardSize; unavailable: boolean; loading: boolean }>();
const picked = ref<string>();
const open = ref<string>();
const icons = { signin:'M4 5h16v16H4zM4 10h16M8 3v4M16 3v4m-8 8 3 3 5-5',
 gift:'M4 10v11h16V10M2 6h20v5H2zM12 6v15M12 6C3 7 5-3 12 6C19-3 21 7 12 6',
 cup:'M4 8h13v6a6 6 0 0 1-6 6h-1a6 6 0 0 1-6-6zM17 9h2a3 3 0 0 1 0 6h-2M7 3v2m4-2v2m4-2v2',
 sweep:'m13 2 2.7 7.2L23 12l-7.3 2.8L13 22l-2.7-7.2L3 12l7.3-2.8zM4 3v4M2 5h4',
 cube:'m12 2 9 5v10l-9 5-9-5V7zM3 7l9 5 9-5M12 12v10M8 5l8 5',
 horizon:'M2 17h20M5 21h14M6 17a6 6 0 0 1 12 0M12 3v4M3 8l3 3M21 8l-3 3',

  moon: 'M20 15A9 9 0 0 1 9 3a9 9 0 1 0 11 12Z'
};
function symbol(beat: DashboardBeat) {
  if (/签到|check.?in/i.test(beat.label)) return icons.signin;
  if (/领奖|奖励|reward/i.test(beat.label)) return icons.gift;
  if (/扫荡|清理|sweep/i.test(beat.label)) return icons.sweep;
  return beat.minute >= 1200 ? icons.moon : beat.minute < 600 ? icons.cup : beat.finished ? icons.signin : icons.cube;
}
const clock = (value: number) => String(Math.floor(value / 60)).padStart(2, '0') + ':' + String(value % 60).padStart(2, '0');


const minute = computed(() => props.now.getHours() * 60 + props.now.getMinutes());

const finishedCount = computed(() => props.beats.filter(beat => beat.finished).length);
const groups = computed(() => {
  const rows: DashboardBeat[][] = [];
  for (const beat of props.beats) {
    const recent = rows.at(-1);
    const last = recent?.at(-1);
    // Bounds keep a dense burst legible while letting activity later in the day form its own node.
    if (recent && last?.finished === beat.finished &&
      beat.minute - last.minute < 40 && beat.minute - recent[0]!.minute <= 90) recent.push(beat);
    else rows.push([beat]);
  }

  // Keep the boundary between recorded and scheduled work when merging busy slots.
  while (rows.length > 6) {
    let best = 0, gap = Infinity;
    for (let i = 1; i < rows.length; i++) {
      const next = rows[i]![0]!, prior = rows[i - 1]!;
      const distance = rows[i]!.at(-1)!.minute - prior[0]!.minute;
      if (next.finished === prior[0]!.finished && distance < gap) { best = i; gap = distance; }
    }
    rows[best - 1]!.push(...rows.splice(best, 1)[0]!);
  }
  const margin = [0, 50, 26, 17, 12, 10, 9][rows.length]!;
  return rows.map((items, index) => {
    const first = items[0]!, last = items.at(-1)!;
    const x = margin + (100 - 2 * margin) * index / Math.max(1, rows.length - 1);
    const y = rows.length === 1 ? 48 : [61, 35, 57, 38, 60, 35][index]!;
    return { key: first.minute + ':' + first.finished, first, items, x, y,
      range: first.minute === last.minute ? clock(first.minute) : clock(first.minute) + '–' + clock(last.minute) };
  });
});
const route = computed(() => {
  const points = [{ x: 0, y: 52 }, ...groups.value, { x: 100, y: 51 }];
  let path = 'M0 52';
  for (let i = 1; i < points.length; i++) {
    const a = points[i - 1]!, b = points[i]!, mid = (a.x + b.x) / 2;
    path += ` C${mid} ${a.y} ${mid} ${b.y} ${b.x} ${b.y}`;
  }
  return groups.value.length ? path : 'M0 69 C22 69 22 26 50 26 S78 69 100 69';
});
const upcoming = computed(() => groups.value.find(group => !group.first.finished));
const cut = computed(() => {
  const left = groups.value.filter(group => group.first.finished).at(-1);
  const right = upcoming.value;
  return left && right ? { x: (left.x + right.x) / 2, y: (left.y + right.y) / 2 } : { x: left ? 100 : 0, y: 50 };
});
const hours = computed(() => {
  const marks = Array<string>(24).fill('');
  for (const beat of props.beats) marks[Math.floor(beat.minute / 60)] = beat.finished ? 'ran' : 'due';
  marks[props.now.getHours()] = 'present';
  return marks;
});
type Group = typeof groups.value[number];
const active = computed(() => groups.value.find(group => group.key === picked.value) ?? upcoming.value ?? groups.value.at(-1));
const opened = computed(() => groups.value.find(group => group.key === open.value && group.items.length > 1));
const name = (beat: DashboardBeat) => beat.label || t(beat.finished ? '已结束运行' : '计划触发');
const label = (group: Group) => group.items.length === 1 ? name(group.first) :
  t(group.first.finished ? '已结束' : '待触发') + ' ' + group.items.length;
const detail = (group: Group) => group.range + ' · ' + label(group);

const status = (group: Group) => t(group.first.finished ? '已结束' : group === upcoming.value ? '下一场' : '待触发');
</script>

<template>
  <header class="dashboard-card-head">
    <h2><span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 6v6l4 2"/></svg></span>{{ t('24h 节拍') }}</h2>
    <small v-if="unavailable && groups.length">{{ t('运行记录不可用') }}</small>
    <small class="local" :title="t('本地时间')"><svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.horizon" /></svg>{{ size !== 'small' && cut.x > 0 && cut.x < 100 ? t('今天') : clock(minute) }}</small>
  </header>
  <div class="dashboard-rhythm" :class="size">
    <div class="trail">
      <svg class="stream" viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
        <defs>
          <linearGradient id="day-fill" x2="0" y2="1"><stop stop-color="var(--accent)" stop-opacity=".13"/><stop offset="1" stop-color="var(--accent)" stop-opacity="0"/></linearGradient>
          <clipPath id="day-progress"><rect :width="cut.x" height="100"/></clipPath>
        </defs>
        <path :d="route + ' V100H0Z'" fill="url(#day-fill)" stroke="none"/>
        <path :d="route" stroke="var(--accent)" stroke-opacity=".1" stroke-width="10" vector-effect="non-scaling-stroke"/>
        <path :d="route" :stroke="groups.length ? 'var(--accent)' : 'var(--muted)'" stroke-dasharray="2 6" stroke-width="2.5" vector-effect="non-scaling-stroke"/>
        <path v-if="cut.x" :d="route" clip-path="url(#day-progress)" stroke="var(--ok)" stroke-width="3" vector-effect="non-scaling-stroke"/>
      </svg>
      <div v-if="cut.x > 0 && cut.x < 100" class="cut" :style="{ left: cut.x + '%', top: cut.y + '%' }" aria-hidden="true"><i></i><em v-if="size !== 'small'">{{ clock(minute) }}</em></div>
      <div v-if="!groups.length" class="rest"><svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.horizon"/></svg>
        {{ t(unavailable ? '运行记录不可用' : loading ? '正在读取运行数据…' : '今天没有日程') }}</div>
      <button v-for="group in groups" :key="group.key" type="button" class="way"
        :class="[group.first.finished ? 'ended' : group === upcoming ? 'soon' : 'later', group.y > 50 ? 'below' : 'above']"
        :style="{ left: group.x + '%', top: group.y + '%' }" :aria-label="status(group) + ' · ' + detail(group)" :aria-pressed="active === group"
        :title="detail(group)" @click="picked = group.key; open = group.items.length > 1 ? group.key : undefined">
        <span class="medal"><b v-if="group.items.length > 1">{{ group.items.length }}</b>
          <svg v-else viewBox="0 0 24 24" aria-hidden="true"><path :d="symbol(group.first)"/></svg></span>
        <span class="routeText"><b>{{ clock(group.first.minute) }}</b><span v-if="size !== 'small'">{{ label(group) }}</span></span>
      </button>
    </div>
    <footer v-if="active" class="journey">
      <div class="chosenStep" aria-live="polite"><span :class="{ done: active.first.finished }">{{ status(active) }}</span>
        <b>{{ active.range }}</b><strong :title="label(active)">{{ label(active) }}</strong></div>
      <div v-if="size === 'large'" class="clockrail" :aria-label="t('今日运行时段')"><i v-for="(mark, i) in hours" :key="i" :class="mark"></i></div>
      <span class="countSteps" :title="t('已结束')"><i v-for="group in groups" :key="group.key" :class="{ doneStep: group.first.finished }"></i>
        <small>{{ finishedCount }}/{{ beats.length }}</small></span>
    </footer>
    <footer v-else class="journey"><span>00:00</span><span>12:00</span><span>24:00</span></footer>
  </div>
  <ModalTransition>
    <nexus-modal v-if="opened" :open.prop="true" :title="t('时段明细') + ' · ' + opened.range" @nexus-close="open = undefined">
      <div v-for="(item, index) in opened.items" :key="index" class="slot"><time>{{ clock(item.minute) }}</time><span>{{ name(item) }}</span></div>
    </nexus-modal>
  </ModalTransition>
</template>

<style scoped>
.dashboard-rhythm { display: flex; flex-direction: column; flex: 1; gap: 12px; }
svg { fill: none; stroke-linecap: round; stroke-linejoin: round; }
svg:not(.stream) { width: 19px; height: 19px; stroke: currentColor; stroke-width: 1.8; }
.local,.journey,.chosenStep,.countSteps,.quiettime { display: flex; align-items: center; gap: 8px; }
.journey { justify-content: space-between; min-height: 30px; border-top: 1px solid var(--border); padding-top: 11px; gap: 4px; }
.chosenStep { color: inherit; gap: 9px; font-size: 13px; }
.chosenStep span { font-size: 12px; font-weight: 600; }
.chosenStep strong { font-weight: 500; }
.countSteps { gap: 3px; }
.countSteps small { margin-left: 6px; }
.countSteps i { width: 12px; height: 5px; background: var(--dashboard-track); border-radius: 4px; }
.countSteps i.doneStep { background: var(--ok); }
.trail { position: relative; flex: 1; min-height: 0; isolation: isolate; }
.stream { position: absolute; width: 100%; height: 100%; inset: 0; overflow: visible; }
.trail .way { position: absolute; transform: translate(-50%,-50%); width: 42px; height: 42px; border: none; border-radius: 50%; padding: 0; z-index: 2; font-size: 12px; }
.trail .way:enabled:hover { background: transparent; }
.medal { color: var(--accent); background: var(--panel); display: grid; place-items: center; border: 2px solid currentColor; width: 34px; height: 34px; border-radius: 50%; box-shadow: 0 0 0 4px var(--panel); transition: box-shadow .15s; }
.medal svg { width: 18px; height: 18px; stroke-width: 2; }
.ended .medal { color: var(--ok); background: color-mix(in srgb,var(--ok) 14%,var(--panel)); }
.soon .medal { background: var(--accent-strong); color: var(--nx-capture-foreground); border-color: var(--accent); }
.later .medal { border-width: 1.5px; }
.routeText { position: absolute; display: grid; gap: 2px; place-items: center; pointer-events: none; font-size: 12px; line-height: 17px; color: var(--muted); font-weight: 450; }
.routeText b { color: inherit; font-weight: 650; font-size: 13px; }
.above .routeText { bottom: calc(50% + 23px); }
.below .routeText { top: calc(50% + 23px); }
.way:is([aria-pressed=true],:hover) .medal { box-shadow: 0 0 0 4px var(--panel),0 0 0 6px var(--accent),0 0 20px var(--accent-soft); }
.way.ended:is([aria-pressed=true],:hover) .medal { box-shadow: 0 0 0 4px var(--panel),0 0 0 6px var(--ok); }
.way[aria-pressed=true] .routeText b { color: var(--accent); }
.way.ended[aria-pressed=true] .routeText b { color: var(--ok); }
.cut { position: absolute; left: 50%; translate: -50% -50%; height: 16px; width: 16px; display: grid; place-items: center; z-index: 1; pointer-events: none; }
.cut i { border-radius: 50%; width: 10px; height: 10px; background: var(--warn); box-shadow: 0 0 0 3px var(--panel),0 0 0 6px color-mix(in srgb,var(--warn) 19%,transparent); }
.large .trail .medal { width: 42px; height: 42px; }
.large .medal svg { width: 21px; height: 21px; }
.large .routeText,.large .chosenStep { font-size: 14px; }
.large .routeText b { font-size: 16px; }
.large .below .routeText { top: calc(50% + 32px); }
.large .above .routeText { bottom: calc(50% + 32px); }
.large .countSteps i { width: 21px; height: 6px; }
.small .medal { width: 27px; height: 27px; border-width: 1.5px; }
.small .medal svg { width: 15px; height: 15px; }
.small .trail .way { width: min(38px,15cqw); height: 38px; }
.small .routeText b { font-size: 11px; }
.small .countSteps i { width: 6px; }
.small .chosenStep { gap: 6px; font-size: 12px; }
.small .countSteps { gap: 2px; }
.cut em { position: absolute; top: 24px; color: var(--warn); font: 600 11px/16px "Segoe UI",sans-serif; }
.cut em:before { content: ""; width: 1px; height: 10px; background: var(--warn); opacity: .55; position: absolute; left: 50%; bottom: 16px; }
.clockrail { display: flex; gap: 4px; align-items: center; width: 41%; justify-content: space-between; position: relative; height: 21px; }
.clockrail i { height: 5px; flex: 1; background: var(--dashboard-track); border-radius: 3px; max-width: 7px; }
.clockrail i.ran { height: 14px; background: var(--ok); }
.clockrail i.due { height: 14px; background: var(--accent); }
.clockrail i.present { height: 20px; background: var(--warn); }
.clockrail:before,.clockrail:after { font-size: 10px; color: var(--muted); }
.clockrail:before { content: "00"; margin-right: 5px; }
.clockrail:after { content: "24"; margin-left: 5px; }
.large .journey .countSteps i { display: none; }
.journey .chosenStep { white-space: nowrap; }
.medium .trail { margin-block: -7px; }
.large .trail { margin-block: -8px; }
.medium .routeText { line-height: 15px; gap: 0; }
.medium .above .routeText { bottom: calc(50% + 22px); }
.medium .below .routeText { top: calc(50% + 22px); }
.large .routeText { gap: 1px; }
.medium .cut em { top: 20px; }
.local, .journey, small { font-size: 12px; color: var(--muted); }
.trail .way { min-height: 0; box-shadow: none; background: transparent; display: grid; place-items: center; }
.routeText { width: 17cqw; left: 50%; transform: translateX(-50%); }
.routeText span, .chosenStep strong { min-width: 0; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.chosenStep { min-width: 0; color: var(--text); }
.chosenStep span { color: var(--accent); }
.chosenStep span.done { color: var(--ok); }
.clockrail, .countSteps { flex-shrink: 0; }
.rest { position: absolute; inset: 26% 0 auto; margin-top: -18px; display: grid; justify-items: center; gap: 12px; font-size: 14px; }
.rest svg { width: 36px; height: 36px; background: var(--panel); color: var(--warn); }
.slot { display: flex; gap: 16px; padding: 10px; overflow-wrap: anywhere; }
.slot time { color: var(--accent); }
@container dashboard-card (max-width: 300px) {
  .countSteps i { display: none; }
  .small .way .medal { width: 23px; height: 23px; }
  .cut i { width: 6px; height: 6px; }
}
</style>
