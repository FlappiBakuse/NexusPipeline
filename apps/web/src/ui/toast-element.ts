import { NexusElement, elementAttributes } from './element-base.js';
import { ModalSurface } from './modal-surface.js';

const toasts = new Set<HTMLElement>();
export const toastStackGap = 10;
const toastMotionOffset = 10;
const toastHidden = { opacity: 0, transform: `translateY(${toastMotionOffset}px)` };
const toastShown = { opacity: 1, transform: 'none' };

function arrange(): void {
  let bottom = 24;
  for (const toast of [...toasts].reverse()) {
    toast.style.setProperty('--nx-toast-bottom', bottom + 'px');
    if (toast.getClientRects().length) bottom += toast.getBoundingClientRect().height + toastStackGap;
  }
}

function joinToastStack(toast: HTMLElement, signal: AbortSignal): void {
  toasts.add(toast);
  const observer = new ResizeObserver(arrange);
  observer.observe(toast);
  arrange();
  signal.addEventListener('abort', () => {
    observer.disconnect();
    toasts.delete(toast);
    arrange();
  }, { once: true });
}

export class NexusToastElement extends NexusElement {
  static readonly observedAttributes = elementAttributes('nexus-toast');
  // The shell owns the lifetime of its installation notification.
  persistent = false;
  private timer: ReturnType<typeof setTimeout> | undefined;
  private lastMessage = '';
  private animation?: Animation;
  private stack?: AbortController;
  constructor() {
    super('nexus-toast', `
      :host{position:fixed;inset:auto 24px calc(var(--nx-toast-bottom,24px) + var(--nx-toast-reserved-block,0px)) auto;margin:0;max-width:calc(100vw - 48px);
      box-sizing:border-box;padding:12px 16px;border:1px solid var(--nx-color-border);border-radius:var(--nx-radius-md);
      background:var(--nx-color-surface,#1e2330);color:var(--nx-color-text,#e9edf5);box-shadow:var(--nx-surface-shadow);
      white-space:pre-wrap;overflow-wrap:anywhere;pointer-events:none}
      :host(:not(:popover-open)){display:none}
      :host([data-tone=danger]){border-color:var(--nx-color-danger)}
      :host([data-tone=warning]){border-color:var(--warning)}
      :host([data-tone=success]){border-color:var(--success)}`, '<span></span>');
  }
  protected connect(signal: AbortSignal): void {
    this.popover = 'manual';
    this.lastMessage = '';
    const stop = ModalSurface.watchLayer(() => {
      // Re-enter the top layer after a new modal, without stealing its focus.
      if (this.matches(':popover-open')) { this.hidePopover(); this.showPopover(); }
    });
    signal.addEventListener('abort', () => {
      stop(); clearTimeout(this.timer); this.animation?.cancel(); this.stack?.abort();
    }, { once: true });
  }
  protected render(): void {
    this.dataset.tone = String(this.values.tone);
    const message = String(this.values.message);
    const code = /^[a-z][a-z0-9]*(?:_[a-z0-9]+)+$/.test(message);
    this.root.querySelector('span')!.textContent = code
      ? (this.ownerDocument.documentElement.lang === 'en-US'
        ? 'The operation could not be completed. Check system diagnostics for details and try again.'
        : '操作未完成，请在系统诊断中查看详情后重试。')
      : message;
    this.setAttribute('role', this.values.tone === 'danger' ? 'alert' : 'status');
    if (message === this.lastMessage) return;
    this.lastMessage = message;
    clearTimeout(this.timer); this.animation?.cancel();
    if (!message) { this.dismiss(); return; }
    this.stack?.abort(); this.stack = new AbortController();
    this.showPopover();
    joinToastStack(this, this.stack.signal);
    this.animation = this.animate([toastHidden, toastShown],
      { duration: this.duration(), easing: 'cubic-bezier(.2,.8,.2,1)' });
    if (this.persistent) return;
    this.timer = setTimeout(() => {
      this.animation = this.animate([toastShown, toastHidden],
        { duration: this.duration(), easing: 'ease-in', fill: 'forwards' });
      void this.animation.finished.then(() => { this.dismiss(); this.emit('nexus-close', { reason: 'programmatic' }); }, () => {});
    }, ['warning', 'danger'].includes(String(this.values.tone)) ? 6000 : 4000);
  }
  private duration(): number {
    if (matchMedia('(prefers-reduced-motion: reduce)').matches) return 0;
    const value = getComputedStyle(this).getPropertyValue('--nx-motion-duration-normal').trim();
    return value ? parseFloat(value) * (value.endsWith('ms') ? 1 : 1000) : 200;
  }
  private dismiss(): void {
    if (this.matches(':popover-open')) this.hidePopover();
    this.stack?.abort();
  }
}
