import { beforeAll, expect, test } from 'vitest';
import { createApp, h, nextTick, ref } from 'vue';
import type { UiElement } from '@nexuspipeline/extension-sdk';
import FormNumber from '../../apps/web/src/components/FormNumber.vue';
import FormSelect from '../../apps/web/src/components/FormSelect';
import { validateForm } from '../../apps/web/src/components/form-validation';
import { registerElements } from '../../apps/web/src/ui/register-elements';

beforeAll(() => registerElements(customElements));

test('rejects whitespace and empty searchable selections in form order', async () => {
  const form = document.createElement('form');
  document.body.append(form);
  const selected = ref('');
  const nameValue = ref('   '), notesValue = ref('\n   ');
  const app = createApp(() => [
    h('label', ['Name', h('input', { required: true, value: nameValue.value,
      onInput: event => { nameValue.value = (event.target as HTMLInputElement).value; } })]),
    h('label', ['Notes', h('textarea', { required: true, value: notesValue.value,
      onInput: event => { notesValue.value = (event.target as HTMLTextAreaElement).value; } })]),
    h(FormSelect, {
      required: true, modelValue: selected.value, 'aria-label': 'Item',
      'onUpdate:modelValue': (value: string) => { selected.value = value; }
    }, () => Array.from({ length: 81 }, (_, index) => h('option', { value: 'item-' + index }, 'Item ' + index)))
  ]);
  app.mount(form);
  try {
    await nextTick();
    const name = form.querySelector('input')!;
    const notes = form.querySelector('textarea')!;
    const select = form.querySelector<UiElement<'nexus-select'>>('nexus-select')!;
    const search = select.shadowRoot!.querySelector('input')!;
    expect(select.searchable).toBe(true);
    expect(validateForm(form)).toBe(false);
    expect(document.activeElement).toBe(name);
    for (const field of [name, notes, select, search]) expect(field.getAttribute('aria-invalid')).toBe('true');
    name.value = 'First';
    name.dispatchEvent(new Event('input', { bubbles: true }));
    notes.value = 'Corrected';
    notes.dispatchEvent(new Event('input', { bubbles: true }));
    expect(name.getAttribute('aria-invalid')).toBe('false');
    expect(notes.getAttribute('aria-invalid')).toBe('false');
    expect(validateForm(form)).toBe(false);
    expect(select.shadowRoot!.activeElement).toBe(search);
    search.click();
    select.shadowRoot!.querySelector<HTMLButtonElement>('.option')!.click();
    await nextTick();
    expect(selected.value).toBe('item-0');
    expect(search.getAttribute('aria-invalid')).toBe('false');
    expect(validateForm(form)).toBe(true);
  } finally { app.unmount(); form.remove(); }
});

test('keeps numeric business errors through submit and preserves the entered value', async () => {
  const form = document.createElement('form');
  document.body.append(form);
  const port = ref(8080);
  const app = createApp(() => h(FormNumber, { modelValue: port.value, min: 0, max: 65535, 'aria-label': 'Web port',
    validate: value => value === 0 || (value !== null && value >= 1024),
    'onUpdate:modelValue': value => { if (value !== null) port.value = value; } }));
  app.mount(form);
  try {
    const control = form.querySelector('nexus-number-input')!;
    const input = control.shadowRoot!.querySelector('input')!;
    input.focus();
    input.value = '80';
    expect(validateForm(form)).toBe(false);
    await nextTick();
    expect(control.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.value).toBe('80');
    expect(port.value).toBe(8080);
    expect(validateForm(form)).toBe(false);
    input.value = '8181';
    input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
    await nextTick();
    expect(validateForm(form)).toBe(true);
    expect(port.value).toBe(8181);
  } finally { app.unmount(); form.remove(); }
});
