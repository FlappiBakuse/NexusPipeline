<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import { t } from '../app/locale';
import type { DashboardBeat } from './dashboard-data';

const props = defineProps<{ now: Date; beats: DashboardBeat[]; unavailable: boolean }>();
const focus = ref<string>();
const picked = ref<string>();
const open = ref<string>();
const closeButton = ref<HTMLButtonElement>();
let trigger: HTMLButtonElement | undefined;

const dayMinutes = 24 * 60;
const pipe = { left: 24, right: 354, top: 13, radius: 22, width: 400, height: 80 };
const lane = pipe.right - pipe.left;
const bend = Math.PI * pipe.radius;
const totalLength = 2 * lane + bend;
const { left, right, top, radius } = pipe;
const start = `M${left} ${top}`;
const turn = `${start}H${right}A${radius} ${radius} 0 0 1`;
const returnLane = `${turn} ${right} ${top + 2 * radius}H`;
const route = returnLane + left;
const clock = (value: number) => String(Math.floor(value / 60)).padStart(2, '0') + ':' + String(value % 60).padStart(2, '0');

function pipePoint(minute: number) {
  let distance = minute / dayMinutes * totalLength;
  if (distance <= lane) return { x: left + distance, y: top };
  distance -= lane;
  if (distance <= bend) {
    const angle = distance / radius;
    return { x: right + radius * Math.sin(angle), y: top + radius * (1 - Math.cos(angle)) };
  }
  return { x: right - (distance - bend), y: top + 2 * radius };
}

const ticks = [0, 360, 720, 1080, dayMinutes].map(minute => {
  const point = pipePoint(minute);
  return { minute, x: Math.min(point.x, right - radius), y: minute > dayMinutes / 2 ? 73 : top + radius };
});
const minute = computed(() => props.now.getHours() * 60 + props.now.getMinutes());
const currentPoint = computed(() => pipePoint(minute.value));
const progressRoute = computed(() => {
  const { x, y } = currentPoint.value;
  if (y === top) return start + 'H' + x;
  if (x > right) return turn + ' ' + x + ' ' + y;
  return returnLane + x;
});
const upcoming = computed(() => props.beats.find(beat => !beat.finished));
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
  return rows.map(items => {
    const first = items[0]!, last = items.at(-1)!;
    return {
      key: first.minute + ':' + first.finished,
      first, items, point: pipePoint((first.minute + last.minute) / 2),
      range: first.minute === last.minute ? clock(first.minute) : clock(first.minute) + '–' + clock(last.minute)
    };
  });
});
type Group = typeof groups.value[number];
const active = computed(() => groups.value.find(group => group.key === (focus.value ?? picked.value)));
const opened = computed(() => groups.value.find(group => group.key === open.value && group.items.length > 1));
const name = (beat: DashboardBeat) => beat.label || t(beat.finished ? '已结束运行' : '计划触发');
const label = (group: Group) => group.items.length === 1 ? name(group.first) :
  t(group.first.finished ? '已结束' : '待触发') + ' ' + group.items.length;
const detail = (group: Group) => group.range + ' · ' + label(group);
const readout = computed(() => active.value ? label(active.value) : upcoming.value
  ? t('下一场') + ' · ' + clock(upcoming.value.minute) + ' · ' + name(upcoming.value)
  : t(props.unavailable ? '运行记录不可用' : '今日无待触发日程'));

function close(restoreFocus = true) {
  open.value = undefined;
  const previous = trigger;
  trigger = undefined;
  if (restoreFocus) previous?.focus({ preventScroll: true });
}

function choose(group: Group, event: MouseEvent) {
  picked.value = group.key;
  close(false);
  if (group.items.length <= 1) return;
  open.value = group.key;
  trigger = event.currentTarget as HTMLButtonElement;
  void nextTick(() => closeButton.value?.focus({ preventScroll: true }));
}

function dismiss(event: KeyboardEvent) {
  if (!opened.value) return;
  event.stopPropagation();
  close();
}

watch(opened, value => { if (!value && open.value) close(false); });
</script>

<template>
  <header class="dashboard-card-head">
    <h2><span class="dashboard-card-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9" /><path d="M12 7v5l3 2" /></svg></span>{{ t('24h 节拍') }}</h2>
    <span class="dashboard-badge quiet">{{ t('本地时间') }} {{ clock(minute) }}</span>
  </header>
  <div class="dashboard-rhythm dashboard-plot" @keydown.esc="dismiss">
    <div class="dashboard-rhythm-graphic">
      <div class="dashboard-pipe-readout">
        <strong>{{ clock(active?.first.minute ?? upcoming?.minute ?? minute) }}</strong>
        <small>{{ readout }}</small>
      </div>
      <div class="dashboard-pipe">
        <svg preserveAspectRatio="none" :viewBox="`0 0 ${pipe.width} ${pipe.height}`" aria-hidden="true">
          <path class="dashboard-pipe-track" :d="route" />
          <path class="dashboard-pipe-progress" :d="progressRoute" />
        </svg>
        <span v-for="tick in ticks" :key="tick.minute" class="pipe-tick" aria-hidden="true"
          :style="{ left: tick.x / pipe.width * 100 + '%', top: tick.y / pipe.height * 100 + '%' }">{{ clock(tick.minute) }}</span>
        <i class="dashboard-pipe-now" :style="{ left: currentPoint.x / pipe.width * 100 + '%', top: currentPoint.y / pipe.height * 100 + '%' }"></i>
        <button v-for="group in groups" :key="group.key" type="button" class="dashboard-pipe-node"
          :class="{ finished: group.first.finished }"
          :style="{ left: group.point.x / pipe.width * 100 + '%', top: group.point.y / pipe.height * 100 + '%' }"
          :aria-label="detail(group)" :title="detail(group)"
          :aria-pressed="active?.key === group.key" :aria-expanded="group.items.length > 1 ? open === group.key : undefined"
          @pointerenter="focus = group.key" @pointerleave="focus = undefined"
          @focus="focus = group.key" @blur="focus = undefined" @click="choose(group, $event)">
          <span v-if="group.items.length > 1">{{ group.items.length }}</span>
        </button>
      </div>
    </div>
    <div v-if="groups.length" class="dashboard-beat-slots" :aria-label="t('今日运行时段')">
      <button v-for="group in groups" :key="group.key" type="button" :class="{ finished: group.first.finished }" :title="detail(group)"
        :aria-pressed="active?.key === group.key" :aria-expanded="group.items.length > 1 ? open === group.key : undefined"
        @pointerenter="focus = group.key" @pointerleave="focus = undefined"
        @focus="focus = group.key" @blur="focus = undefined" @click="choose(group, $event)">
        <i></i><b>{{ group.range }}</b><span>{{ label(group) }}</span>
      </button>
    </div>
    <div v-if="opened" class="dashboard-beat-detail" role="region" :aria-label="t('时段明细')">
      <header>
        <strong>{{ opened.range }}</strong>
        <button ref="closeButton" type="button" :aria-label="t('关闭时段明细')" @click="close()">
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 6 12 12M18 6 6 18" /></svg>
        </button>
      </header>
      <ul>
        <li v-for="(beat, index) in opened.items" :key="index">
          <time :datetime="clock(beat.minute)">{{ clock(beat.minute) }}</time><span>{{ name(beat) }}</span>
        </li>
      </ul>
    </div>
  </div>
  <footer class="dashboard-chart-foot dashboard-beat-counts">
    <span>{{ t('已结束') }} <b>{{ finishedCount }}</b></span>
    <span>{{ t('待触发') }} <b>{{ beats.length - finishedCount }}</b></span>
  </footer>
</template>
