import type { UiElement } from '@nexuspipeline/extension-sdk';
import { t, locale } from '../app/locale';
import { onMounted, onUpdated, ref, watch, type Ref, type ObjectDirective } from 'vue';

const observed = new WeakSet<HTMLElement>();
const businessErrors = new WeakMap<HTMLElement, AbortController>();
const committingNumbers = new WeakSet<HTMLElement>();
let toast: UiElement<'nexus-toast'> | undefined;
type NativeField = HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement;

function validNativeField(element: NativeField): boolean {
  if (!element.validity.valid) return false;
  const text = element instanceof HTMLTextAreaElement ||
    element instanceof HTMLInputElement && !['checkbox', 'radio', 'file', 'number'].includes(element.type);
  return !text || !element.required || !!element.value.trim();
}

function mark(element: HTMLElement, valid: boolean): void {
  element.setAttribute('aria-invalid', String(!valid));
  const tree = element.getRootNode();
  if (tree instanceof ShadowRoot && ['nexus-text-input', 'nexus-text-area', 'nexus-number-input', 'nexus-path-picker'].includes(tree.host.localName))
    tree.host.setAttribute('aria-invalid', String(!valid));
}

export function invalidFieldMessage(field: HTMLElement): string {
  const tree = field.getRootNode();
  const control = tree instanceof ShadowRoot ? tree.host : field;
  const label = field.getAttribute('aria-label') || control.getAttribute('aria-label') ||
    control.closest('[role="group"][aria-label]')?.getAttribute('aria-label') ||
    control.closest('label')?.textContent?.trim().replace(/\s*\*\s*$/, '') ||
    (field instanceof HTMLInputElement ? field.labels?.[0]?.textContent?.trim() : undefined);
  return label
    ? t('请先修正无效字段「{field}」后再保存。').replace('{field}', () => label)
    : t('请修正无效字段后再保存。');
}

export function validateForm(root: HTMLElement | undefined): boolean {
  if (!root) return true;
  let first: HTMLElement | undefined;
  const visit = (container: HTMLElement | ShadowRoot): void => {
    for (const element of container.querySelectorAll<HTMLElement>('*')) {
      if (element.closest('[inert], [disabled], :disabled') || element.hidden || !element.getClientRects().length) continue;
      if (element.localName === 'nexus-select') {
        const valid = () => {
          const value = (element as UiElement<'nexus-select'>).value;
          return Array.isArray(value) ? value.some(Boolean) : !!value;
        };
        if (element.getAttribute('aria-required') === 'true') mark(element, valid() && !businessErrors.has(element));
        if (element.getAttribute('aria-invalid') === 'true') first ??= element;
        if (element.getAttribute('aria-required') === 'true' && !observed.has(element)) {
          observed.add(element);
          element.addEventListener('nexus-change', () => mark(element, valid() && !businessErrors.has(element)));
        }
        continue;
      }
      if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement) {
        if (element.disabled || 'readOnly' in element && element.readOnly) continue;
        const number = element instanceof HTMLInputElement && element.type === 'number';
        const tree = element.getRootNode();
        const host = tree instanceof ShadowRoot && tree.host instanceof HTMLElement ? tree.host : undefined;
        const wasInvalid = number && host?.getAttribute('aria-invalid') === 'true';
        if (number) {
          if (host) committingNumbers.add(host);
          element.dispatchEvent(new Event('change', { bubbles: true }));
          if (host) committingNumbers.delete(host);
        }
        const businessInvalid = host && (businessErrors.has(host) || number && host.getAttribute('aria-invalid') === 'true');
        const valid = validNativeField(element) && !wasInvalid && !businessInvalid && !businessErrors.has(element);
        mark(element, valid);
        if (!valid) first ??= element;
        if (!observed.has(element)) {
          observed.add(element);
          element.addEventListener('input', () => {
            if (element.getAttribute('aria-invalid') === 'true' && !businessErrors.has(element) &&
                !(host && businessErrors.has(host)))
              mark(element, validNativeField(element));
          });
        }
      }
      if (element.shadowRoot) visit(element.shadowRoot);
      if (element.localName.startsWith('nexus-') && element.getAttribute('aria-invalid') === 'true')
        first ??= element;
    }
  };
  visit(root);
  if (!first) return true;
  return reportInvalidField(first);
}

export function markInvalidField(field: HTMLElement): void {
  mark(field, false);
  if (businessErrors.has(field)) return;
  const controller = new AbortController();
  businessErrors.set(field, controller);
  for (const event of ['input', 'change', 'nexus-input', 'nexus-change'])
    field.addEventListener(event, () => clearInvalidField(field), { signal: controller.signal });
}

export function clearInvalidField(field: HTMLElement): void {
  const controller = businessErrors.get(field);
  if (!controller) return;
  businessErrors.delete(field);
  controller.abort();
  mark(field, true);
}

export function reportInvalidField(field: HTMLElement, message = invalidFieldMessage(field)): false {
  if (committingNumbers.has(field)) return false;
  field.focus();
  if (!toast?.isConnected) {
    toast = document.createElement('nexus-toast') as UiElement<'nexus-toast'>;
    toast.tone = 'danger';
    toast.addEventListener('nexus-close', () => { toast?.remove(); toast = undefined; }, { once: true });
    document.body.append(toast);
  }
  toast.message = '';
  toast.message = message;
  return false;
}

export function useFormLabel(root: Ref<HTMLElement | undefined>, attrs: Record<string, unknown>) {
  const label = ref('');
  function refresh(): void {
    label.value = String(attrs['aria-label'] || root.value?.closest('label')?.textContent?.trim() || '');
  }
  onMounted(refresh);
  onUpdated(refresh);
  watch(locale, refresh, { flush: 'post' });
  return label;
}

const owners = new WeakMap<HTMLElement, UiElement<'nexus-tooltip'>>();

function update(element: HTMLElement, text: string | undefined): void {
  let tooltip = owners.get(element);
  if (!text) {
    tooltip?.remove();
    owners.delete(element);
    return;
  }
  if (!tooltip) {
    tooltip = document.createElement('nexus-tooltip') as UiElement<'nexus-tooltip'>;
    tooltip.anchor = element;
    const caption = element.querySelector(':scope > .field-help-caption');
    if (caption) caption.append(tooltip);
    else element.after(tooltip);
    owners.set(element, tooltip);
  }
  tooltip.content = text;
}

export const fieldHelp: ObjectDirective<HTMLElement, string | undefined> = {
  mounted: (element, binding) => update(element, binding.value),
  updated: (element, binding) => update(element, binding.value),
  beforeUnmount: (element) => update(element, undefined)
};
