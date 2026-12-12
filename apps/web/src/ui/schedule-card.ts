import type { ScheduleChangeDetail, UiElement } from '@nexuspipeline/extension-sdk';
import { NexusElement, elementAttributes } from './element-base.js';
import { controlStyles } from './control-styles.js';
import './schedule-card-fields.css';

const layout = `
:host{display:block;min-width:0;padding-block:8px 14px;--nx-drag-size:32px}
@media(max-width:600px),(pointer:coarse){:host{--nx-drag-size:44px}}
.schedule-heading{display:flex;align-items:center;gap:8px}
.schedule-heading>button{display:flex;gap:6px;align-items:center;flex:1;text-align:start;padding:8px 0;border:0;background:transparent;box-shadow:none}
.schedule-heading>button:hover{background:transparent}
.schedule-heading span{color:var(--nx-color-muted)}
.schedule-toggle-hint{flex:none;margin-inline-start:auto;font-size:12px}
.schedule-content{display:grid;grid-template-columns:minmax(0,3fr) minmax(150px,1fr);column-gap:var(--nx-form-group-gap);padding-block-start:14px;padding-inline-start:40px}
.schedule-content[hidden]{display:none}
::slotted([slot=actions]){grid-column:1/-1}
@media(max-width:600px){.schedule-content{grid-template-columns:1fr;row-gap:var(--nx-form-group-gap);padding-inline-start:0}}
`;

const messages = {
  zh: { schedule: '定时', days: '天', expand: '点击展开', collapse: '点击收回', drag: '调整定时顺序',
    period: '执行周期（可多选）', time: '执行时间', enabled: '启用定时', remove: '删除定时',
    weekdays: ['日', '一', '二', '三', '四', '五', '六'] },
  en: { schedule: 'Schedule', days: 'days', expand: 'Click to expand', collapse: 'Click to collapse', drag: 'Reorder schedules',
    period: 'Repeat on (multiple allowed)', time: 'Run time', enabled: 'Enable schedule', remove: 'Delete schedule',
    weekdays: ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'] }
};

export class ScheduleCard extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-schedule-card');
  private readonly heading: HTMLButtonElement;
  private readonly body: HTMLElement;
  private readonly daysField: HTMLElement;
  private readonly timeField: HTMLLabelElement;
  private readonly actionField: HTMLElement;
  private readonly days: readonly HTMLButtonElement[];
  private readonly timePicker: UiElement<'nexus-time-picker'>;
  private readonly enabledSwitch: UiElement<'nexus-switch'>;
  private readonly removeButton: UiElement<'nexus-icon-button'>;

  constructor() {
    super('nexus-schedule-card', controlStyles + layout, `
      <div class="schedule-heading">
        <nexus-drag-handle></nexus-drag-handle>
        <button type="button" aria-controls="schedule-content"><strong></strong><span class="summary"></span><span class="schedule-toggle-hint" aria-hidden="true"></span></button>
      </div>
      <div class="schedule-content" id="schedule-content"><slot name="days"></slot><slot name="time"></slot><slot name="actions"></slot></div>
      <template>
        <div slot="days" class="schedule-days" role="group"><span></span><div class="weekdays">${Array.from({ length: 7 }, () => '<button type="button"></button>').join('')}</div></div>
        <label slot="time" class="schedule-time"><span></span><nexus-time-picker data-draft-field="schedule.time"></nexus-time-picker></label>
        <div slot="actions" class="end-actions entity-card-actions"><nexus-switch data-draft-field="schedule.enabled"></nexus-switch><nexus-icon-button icon="trash" class="danger-action"></nexus-icon-button></div>
      </template>`);
    this.heading = this.root.querySelector('button')!;
    this.body = this.root.querySelector('.schedule-content')!;
    const fields = this.root.querySelector('template')!.content;
    this.daysField = fields.querySelector('[slot=days]')!;
    this.timeField = fields.querySelector('[slot=time]')!;
    this.actionField = fields.querySelector('[slot=actions]')!;
    this.days = [...this.daysField.querySelectorAll('button')];
    this.timePicker = this.timeField.querySelector<UiElement<'nexus-time-picker'>>('nexus-time-picker')!;
    this.enabledSwitch = this.actionField.querySelector<UiElement<'nexus-switch'>>('nexus-switch')!;
    this.removeButton = this.actionField.querySelector<UiElement<'nexus-icon-button'>>('nexus-icon-button')!;
  }

  protected connect(signal: AbortSignal): void {
    this.heading.addEventListener('click', (event) => {
      const expanded = !this.values.expanded;
      this.setProperty('expanded', expanded);
      this.emit('nexus-toggle', { expanded, source: event.detail === 0 ? 'keyboard' : 'pointer' });
    }, { signal });
    this.days.forEach((day, index) => day.addEventListener('click', () => {
      const weekdays = this.schedule.weekdays;
      this.update('weekdays', weekdays.includes(index) ? weekdays.filter(value => value !== index) : [...weekdays, index].sort());
    }, { signal }));
    this.timePicker.addEventListener('nexus-change', event =>
      this.update('time', (event as CustomEvent<{ value: string }>).detail.value), { signal });
    this.enabledSwitch.addEventListener('nexus-change', event =>
      this.update('enabled', (event as CustomEvent<{ value: boolean }>).detail.value), { signal });
    this.removeButton.addEventListener('click', (event) =>
      this.emit('nexus-action', { actionId: 'remove', source: event.detail === 0 ? 'keyboard' : 'pointer' }), { signal });
  }

  override focus(options?: FocusOptions): void {
    this.heading.focus(options);
  }

  private get schedule(): ScheduleChangeDetail {
    return {
      weekdays: this.values.weekdays as readonly number[],
      time: String(this.values.time),
      enabled: Boolean(this.values.enabled)
    };
  }

  private update<K extends keyof ScheduleChangeDetail>(key: K, value: ScheduleChangeDetail[K]): void {
    this.setProperty(key, value);
    this.emit('nexus-schedule-change', this.schedule);
  }

  protected render(): void {
    const { itemId, index, expanded, summary } = this.values;
    const labels = this.ownerDocument.documentElement.lang.startsWith('zh') ? messages.zh : messages.en;
    const editable = Number(index) > 0;
    const schedule = this.schedule;
    this.dataset.itemId = String(itemId);
    const handle = this.root.querySelector<UiElement<'nexus-drag-handle'>>('nexus-drag-handle')!;
    handle.itemId = String(itemId);
    handle.label = labels.drag;
    this.heading.querySelector('strong')!.textContent = editable ? labels.schedule + ' ' + index : '';
    this.heading.querySelector('.summary')!.textContent = editable ?
      schedule.time + ' · ' + schedule.weekdays.length + ' ' + labels.days : String(summary);
    this.heading.querySelector('.schedule-toggle-hint')!.textContent = expanded ? labels.collapse : labels.expand;
    this.heading.setAttribute('aria-expanded', String(expanded));
    this.body.hidden = this.body.inert = !expanded;
    if (!editable || !expanded) {
      this.daysField.remove();
      this.timeField.remove();
      this.actionField.remove();
      return;
    }
    this.daysField.setAttribute('aria-label', labels.period);
    this.daysField.querySelector('span')!.textContent = labels.period;
    this.days.forEach((button, day) => {
      button.textContent = labels.weekdays[day]!;
      button.setAttribute('aria-pressed', String(schedule.weekdays.includes(day)));
    });
    this.timeField.querySelector('span')!.textContent = labels.time;
    this.timePicker.setAttribute('aria-label', labels.time);
    this.timePicker.value = schedule.time;
    this.enabledSwitch.setAttribute('aria-label', labels.enabled);
    this.enabledSwitch.value = schedule.enabled;
    this.removeButton.label = labels.remove;
    if (this.daysField.parentElement !== this) this.append(this.daysField, this.timeField, this.actionField);
  }
}
