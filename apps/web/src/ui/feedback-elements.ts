import { NexusElement, elementAttributes } from './element-base.js';
import type { UiElement } from '@nexuspipeline/extension-sdk';

const tones = `:host{color:var(--nx-color-text,#e9edf5)}:host([data-tone=info]){--tone:var(--nx-color-accent,#80a7ff)}
:host([data-tone=success]){--tone:var(--success,#6bcf9b)}:host([data-tone=warning]){--tone:var(--warning,#e9b66b)}
:host([data-tone=danger]){--tone:var(--nx-color-danger,#ef7070)}`;

export class NexusBadgeElement extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-badge');
  constructor() {
    super(
      'nexus-badge',
      tones +
        `:host{display:inline-flex;align-items:center;min-width:0;max-width:100%;height:24px;
    padding:2px 9px;border:1px solid var(--content-control-border,var(--nx-color-border));border-radius:var(--nx-radius-compact);
    background:var(--muted-soft,var(--content-card-soft));color:var(--nx-color-muted);font-size:12px;font-weight:650;line-height:18px;white-space:nowrap;
  box-shadow: var(--nx-surface-shadow);}
    :host([data-tone=info]){background:var(--accent-soft);color:var(--nx-color-accent)}
    :host([data-tone=success]){background:var(--ok-soft);color:var(--success)}
    :host([data-tone=warning]){background:var(--warn-soft);color:var(--warning)}
    :host([data-tone=danger]){background:var(--bad-soft);color:var(--nx-color-danger)}span,slot{min-width:0;overflow:hidden;text-overflow:ellipsis}`,
      '<slot><span></span></slot>'
    );
  }
  protected render(): void {
    this.dataset.tone = String(this.values.tone);
    this.root.querySelector('span')!.textContent = String(this.values.label);
  }
}

export class OverflowText extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-overflow-text');
  private readonly contentSpan: HTMLElement;
  private readonly tooltip: UiElement<'nexus-tooltip'>;
  private observer: ResizeObserver | null = null;
  constructor() {
    super(
      'nexus-overflow-text',
      `:host{display:inline-block;min-width:0;max-width:100%;overflow:hidden;white-space:nowrap;text-overflow:ellipsis}
    span{display:inline-block;max-width:100%;overflow:hidden;text-overflow:ellipsis;vertical-align:bottom}
    :host([data-overflow]):is(:hover,:focus) span{max-width:none;animation:scroll var(--duration,5s) .6s ease-in-out infinite alternate}
    @keyframes scroll{to{transform:translateX(var(--distance,0px))}}@media(prefers-reduced-motion:reduce){span{animation:none!important}}`,
      '<span><slot><span class="fallback"></span></slot></span>'
    );
    this.contentSpan = this.root.querySelector('span')!;
    this.tooltip = document.createElement('nexus-tooltip') as UiElement<'nexus-tooltip'>;
    this.tooltip.style.cssText = 'position:absolute;width:0;height:0';
    this.tooltip.anchor = this;
    this.root.append(this.tooltip);
  }
  protected connect(signal: AbortSignal): void {
    if (typeof ResizeObserver !== 'undefined') {
      this.observer = new ResizeObserver(() => this.measure());
      this.observer.observe(this);
    }
    signal.addEventListener(
      'abort',
      () => {
        this.observer?.disconnect();
        this.observer = null;
      },
      { once: true }
    );
  }
  protected render(): void {
    this.root.querySelector('.fallback')!.textContent = String(this.values.text);
    queueMicrotask(() => {
      if (this.isConnected) this.measure();
    });
  }
  private measure(): void {
    const distance = Math.max(0, this.contentSpan.scrollWidth - this.clientWidth);
    this.toggleAttribute('data-overflow', distance > 1);
    this.tooltip.content = distance > 1 ? String(this.values.text) : '';
    if (distance <= 1) this.tooltip.open = false;
    this.tabIndex = distance > 1 ? 0 : -1;
    this.style.setProperty('--distance', -distance + 'px');
    this.style.setProperty('--duration', Math.max(3, distance / 28) + 's');
  }
}

export class NexusSpinnerElement extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-spinner');
  constructor() {
    super(
      'nexus-spinner',
      `:host{display:inline-flex;align-items:center;gap:8px;color:var(--nx-color-muted,#9eacc1)}
    .ring{width:20px;height:20px;border:2px solid var(--nx-color-border,#394152);border-top-color:var(--nx-color-accent,#80a7ff);
    border-radius:50%;animation:spin .7s linear infinite}:host([data-size=small]) .ring{width:14px;height:14px}
    @keyframes spin{to{transform:rotate(360deg)}}@media(prefers-reduced-motion:reduce){.ring{animation:none}}`,
      '<span class="ring" aria-hidden="true"></span><span></span>'
    );
  }
  protected render(): void {
    this.dataset.size = String(this.values.size);
    this.setAttribute('role', 'status');
    this.root.querySelector('span:last-child')!.textContent = String(this.values.label);
  }
}

export class EmptyState extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-empty-state');
  constructor() {
    super(
      'nexus-empty-state',
      tones +
        `:host{box-sizing:border-box;display:grid;justify-items:center;align-content:center;gap:4px;min-height:147px;padding:24px 16px;text-align:center;border:1px solid var(--content-card-border,var(--nx-color-border));border-radius:var(--nx-radius-lg);background:var(--content-embedded-fill,var(--content-card,var(--nx-color-surface)));box-shadow:var(--nx-surface-shadow)}
      :host([hidden]){display:none}
      h3{margin:0;font-size:15px;line-height:1.45;font-weight:650;color:var(--tone,var(--nx-color-text))}
      p{margin:0;font-size:13px;line-height:21px;max-width:370px;color:var(--nx-color-muted);overflow-wrap:anywhere;text-wrap:balance}
      p:empty{display:none}
      ::slotted([slot=icon]){width:40px;height:40px;margin-bottom:8px;color:var(--tone,var(--nx-color-accent))}
      :host(:has([slot=icon])) h3{font-size:18px}
      ::slotted([slot=actions]){margin-top:12px}
      @media(max-width:767px){p{max-width:255px}::slotted([slot=actions]){min-height:44px}}
      `,
      '<slot name="icon"></slot><h3></h3><p></p><slot name="actions"></slot>'
    );
  }
  protected render(): void {
    this.dataset.tone = String(this.values.tone);
    this.root.querySelector('h3')!.textContent = String(this.values.title);
    this.root.querySelector('p')!.textContent = String(this.values.description);
  }
}

export { NexusTooltipElement } from './tooltip-element.js';

export { NexusToastElement } from './toast-element.js';

export class NexusIconElement extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-icon');
  constructor() {
    super(
      'nexus-icon',
      ':host{display:inline-flex;width:1.25em;height:1.25em;align-items:center;justify-content:center}svg{width:100%;height:100%}',
      '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" focusable="false"></svg>'
    );
  }
  protected render(): void {
    const name = String(this.values.name);
    this.root.querySelector('svg')!.innerHTML = iconPaths[name] ?? iconPaths.dashboard!;
    this.toggleAttribute('aria-hidden', Boolean(this.values.decorative));
    if (!this.values.decorative) this.setAttribute('role', 'img');
    else this.removeAttribute('role');
    this.setAttribute('aria-label', String(this.values.title || name));
  }
}

export { ScrollArea } from './scroll-area-element.js';

export class LoadingState extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-loading-state');
  constructor() {
    super(
      'nexus-loading-state',
      `:host{display:grid;justify-items:center;align-content:center;gap:8px;min-height:176px;padding:32px 24px;color:var(--nx-color-text)}
    .bar{width:min(280px,100%);height:6px;border-radius:var(--nx-radius-pill);background:var(--content-card-soft);overflow:hidden}
    .fill{height:100%;border-radius:inherit;background:var(--nx-color-accent);transition:width .2s ease}
    :host([data-indeterminate]) .fill{animation:loading 1.4s ease-in-out infinite}:host([data-paused]) .fill{animation-play-state:paused}
    @keyframes loading{0%{transform:translateX(-120%)}50%{transform:translateX(100%)}100%{transform:translateX(240%)}}
    @media(prefers-reduced-motion:reduce){.fill{animation:none!important}:host([data-indeterminate]) .fill{transform:translateX(-120%)}}`,
      '<div class="bar" role="progressbar" aria-valuemin="0" aria-valuemax="100"><div class="fill"></div></div><strong></strong>'
    );
  }
  protected connect(signal: AbortSignal): void {
    const visibility = () => this.toggleAttribute('data-paused', document.hidden);
    document.addEventListener('visibilitychange', visibility, { signal });
    visibility();
  }
  protected render(): void {
    this.setAttribute('role', 'status');
    this.root.querySelector('strong')!.textContent = String(this.values.label);
    const progress =
      this.values.progress === null ? null : Math.max(0, Math.min(100, Number(this.values.progress)));
    const bar = this.root.querySelector<HTMLElement>('.bar')!;
    this.toggleAttribute('data-indeterminate', progress === null);
    bar.querySelector<HTMLElement>('.fill')!.style.width = (progress ?? 42) + '%';
    if (progress === null) bar.removeAttribute('aria-valuenow');
    else bar.setAttribute('aria-valuenow', String(progress));
    bar.setAttribute('aria-label', String(this.values.label));
  }
}

export const iconPaths: Record<string, string> = {
  emulators: '<rect x="6" y="3" width="12" height="18" rx="2"/><path d="M10 6h4m-3 12h2"/>',
  dashboard: '<path d="M4 13.5h6V20H4zM14 4h6v6.5h-6zM14 13.5h6V20h-6zM4 4h6v6.5H4z"/>',
  scripts: '<path d="M7 3.5h7l4 4V20.5H7z"/><path d="M14 3.5v4h4M10 12h5M10 15.5h5"/>',
  users: '<circle cx="12" cy="8" r="3.25"/><path d="M5.5 20c.8-3.7 3-5.5 6.5-5.5s5.7 1.8 6.5 5.5"/>',
  user: '<circle cx="12" cy="8" r="3.25"/><path d="M5.5 20c.8-3.7 3-5.5 6.5-5.5s5.7 1.8 6.5 5.5"/>',
  queues: '<path d="M5 6h14M5 12h14M5 18h14"/><path d="M3.5 6h.01M3.5 12h.01M3.5 18h.01" stroke-width="3"/>',
  dispatch: '<path d="m8 5 11 7-11 7z"/>',
  pause: '<path d="M9 5v14m6-14v14"/>',
  history: '<circle cx="12" cy="12" r="8.5"/><path d="M12 7v5l3.5 2M4.5 5.5 3 4"/>',
  plugins: '<path d="M9 3H4v6h2a2 2 0 1 1 0 4H4v7h6v-2a2 2 0 1 1 4 0v2h6v-7h-2a2 2 0 1 1 0-4h2V3h-7v2a2 2 0 1 1-4 0z"/>',
  checkin: '<rect x="4" y="5" width="16" height="16" rx="2"/><path d="M8 3v4M16 3v4M4 10h16m-12 5 3 3 5-5"/>',
  bell: '<path d="M6 9a6 6 0 0 1 12 0v5l2 3H4l2-3z"/><path d="M10 20h4"/>',
  settings:
    '<path d="M12 8.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7Z"/><path d="m19.4 15 .1.1a1.8 1.8 0 0 1-2.5 2.5l-.1-.1a1.8 1.8 0 0 0-3.1 1.3v.2a1.8 1.8 0 0 1-3.6 0v-.2a1.8 1.8 0 0 0-3.1-1.3l-.1.1a1.8 1.8 0 1 1-2.5-2.5l.1-.1a1.8 1.8 0 0 0-1.3-3.1h-.2a1.8 1.8 0 0 1 0-3.6h.2A1.8 1.8 0 0 0 4.6 5l-.1-.1A1.8 1.8 0 0 1 7 2.4l.1.1a1.8 1.8 0 0 0 3.1-1.3V1a1.8 1.8 0 0 1 3.6 0v.2a1.8 1.8 0 0 0 3.1 1.3l.1-.1a1.8 1.8 0 1 1 2.5 2.5l-.1.1a1.8 1.8 0 0 0 1.3 3.1h.2a1.8 1.8 0 0 1 0 3.6h-.2a1.8 1.8 0 0 0-1.3 3.1Z" transform="scale(.82) translate(2.6 2.6)"/>',
  file: '<path d="M6.5 3.5h7l4 4v13h-11z"/><path d="M13.5 3.5v4h4M9.5 12h5M9.5 15.5h5"/>',
  script: '<path d="M6.6 5.4h7.8l3.6 3.6v9.6H6.6z"/><path d="M14.4 5.4V9h3.6"/>',
  folder:
    '<path d="M3.5 6.5h6l2 2h9v10a2 2 0 0 1-2 2h-15z"/><path d="M3.5 6.5V5a2 2 0 0 1 2-2h4l2 2h6a2 2 0 0 1 2 2v1.5"/>',
  menu: '<path d="M4 7h16M4 12h16M4 17h16"/>',
  theme: '<circle cx="12" cy="12" r="8.5"/><path d="M12 3.5a8.5 8.5 0 0 1 0 17z"/>',
  sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5"/>',
  moon: '<path d="M20.5 14.5A8.5 8.5 0 0 1 9.5 3.5a8.5 8.5 0 1 0 11 11z"/>',
  system: '<rect x="3" y="4" width="18" height="13" rx="2"/><path d="M8 21h8m-4-4v4"/>',
  close: '<path d="m6 6 12 12M18 6 6 18"/>',
  chevronRight: '<path d="m9 6.5 5.5 5.5L9 17.5"/>',
  chevronDown: '<path d="m6.5 9 5.5 5.5L17.5 9"/>',
  arrowLeft: '<path d="M19 12H5M11 6l-6 6 6 6"/>',
  grip: '<path d="M8 6h.01M16 6h.01M8 12h.01M16 12h.01M8 18h.01M16 18h.01" stroke-width="3"/>',
  calendar: '<rect x="3.5" y="5" width="17" height="15.5" rx="2"/><path d="M3.5 9.5h17M8 3v4M16 3v4"/>',
  wifi: '<path d="M2 8a16 16 0 0 1 20 0M5 12a11 11 0 0 1 14 0M8.5 16a6 6 0 0 1 7 0M12 20h.01"/>',
  copy: '<rect x="8" y="8" width="13" height="13" rx="2"/><path d="M15 5a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2"/>',
  shield: '<path d="M12 2 4 5v6q0 7 8 11 8-4 8-11V5z"/>',
  shieldCheck: '<path d="M12 2 4 5v6q0 7 8 11 8-4 8-11V5zM8 11l3 3 5-5"/>',
  refresh: '<path d="M20 12a8 8 0 1 1-2.34-5.66"/><path d="M20 4v4h-4"/>',
  plus: '<path d="M12 5v14M5 12h14"/>',
  edit: '<path d="m15 5 4 4M4 20l4.5-1 11-11a2.8 2.8 0 0 0-4-4l-11 11L4 20Z"/>',
  trash: '<path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13M10 11v5m4-5v5"/>',
  check: '<path d="m5 12.5 4.5 4.5L19 7.5"/>',
  filter: '<path d="M4 5h16l-6.5 7.5v5l-5 2v-7z"/>',
  eye: '<path d="M2.5 12s3.4-5.5 9.5-5.5 9.5 5.5 9.5 5.5-3.4 5.5-9.5 5.5S2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="2.5"/>',
  eyeOff:
    '<path d="m3 3 18 18M10.6 6.7A10.8 10.8 0 0 1 12 6.5c6.1 0 9.5 5.5 9.5 5.5a17.5 17.5 0 0 1-3.1 3.4M6.3 6.9C3.8 8.3 2.5 12 2.5 12s3.4 5.5 9.5 5.5c1.2 0 2.3-.2 3.3-.6"/><path d="M9.9 9.9a2.5 2.5 0 0 0 3.5 3.5"/>'
};
