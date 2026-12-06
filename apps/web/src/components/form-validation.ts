import type { UiElement } from '@nexuspipeline/extension-sdk';
import { t, locale } from '../app/locale';
import { onMounted, onUpdated, ref, watch, type Ref, type ObjectDirective } from 'vue';

const observed = new WeakSet<HTMLElement>();
let toast: UiElement<'nexus-toast'> | undefined;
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
    control.closest('label')?.textContent?.trim();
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
      if (element.localName === 'nexus-select' && element.getAttribute('aria-required') === 'true') {
        const valid = () => {
          const value = (element as UiElement<'nexus-select'>).value;
          return Array.isArray(value) ? value.length > 0 : !!value;
        };
        mark(element, valid());
        if (!observed.has(element)) {
          observed.add(element);
          element.addEventListener('nexus-change', () => mark(element, valid()));
        }
      }
      if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement || element instanceof HTMLSelectElement) {
        if (element.disabled || 'readOnly' in element && element.readOnly) continue;
        if (element instanceof HTMLInputElement && element.type === 'number')
          element.dispatchEvent(new Event('change', { bubbles: true }));
        mark(element, element.validity.valid);
        if (!element.validity.valid) first ??= element;
        if (!observed.has(element)) {
          observed.add(element);
          element.addEventListener('input', () => mark(element, element.validity.valid));
        }
      }
      if (element.shadowRoot) visit(element.shadowRoot);
      if (element.localName.startsWith('nexus-') && element.getAttribute('aria-invalid') === 'true')
        first ??= element;
    }
  };
  visit(root);
  if (!first) return true;
  first.focus();
  if (!toast?.isConnected) {
    toast = document.createElement('nexus-toast') as UiElement<'nexus-toast'>;
    toast.tone = 'danger';
    toast.addEventListener('nexus-close', () => { toast?.remove(); toast = undefined; }, { once: true });
    document.body.append(toast);
  }
  toast.message = '';
  toast.message = invalidFieldMessage(first);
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
