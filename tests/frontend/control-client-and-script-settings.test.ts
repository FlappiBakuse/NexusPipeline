import { expect, test, vi } from 'vitest';
import { createApp, nextTick, ref, type ComputedRef } from 'vue';
import { errorMessage, locale } from '../../apps/web/src/app/locale';
import { SettingsWrites } from '../../apps/web/src/app/settings-writes';
import { createStore } from '../../apps/web/src/app/store';
import { ControlClient, objectValue } from '../../apps/web/src/control/client';
import { useScriptRoot } from '../../apps/web/src/pages/script-root';

test('localizes emulator discovery diagnostics in Chinese and English', () => {
  const codes = [
    'bluestacks_adb_mapping_invalid',
    'bluestacks_config_line_invalid',
    'bluestacks_config_missing',
    'bluestacks_instance_ambiguous',
    'bluestacks_instance_invalid',
    'bluestacks_mapping_duplicate',
    'emulator_adb_mapping_missing',
    'emulator_bundled_adb_missing',
    'emulator_bundled_adb_required',
    'emulator_cli_encoding_invalid',
    'emulator_command_limit',
    'emulator_config_changed',
    'emulator_config_depth_limit',
    'emulator_config_encoding_invalid',
    'emulator_config_entry_limit',
    'emulator_config_identity_invalid',
    'emulator_config_set_changed',
    'emulator_config_set_invalid',
    'emulator_config_unbound',
    'emulator_desktop_endpoint_invalid',
    'emulator_desktop_listener_unbound',
    'emulator_desktop_not_running',
    'emulator_endpoint_ambiguous',
    'emulator_endpoint_invalid',
    'emulator_endpoint_mismatch',
    'emulator_endpoint_unavailable',
    'emulator_enumeration_exit',
    'emulator_enumeration_failed',
    'emulator_enumeration_timeout',
    'emulator_enumeration_unbound',
    'emulator_installation_identity_invalid',
    'emulator_installation_limit',
    'emulator_installation_unbound',
    'emulator_installations_ambiguous',
    'emulator_instance_ambiguous',
    'emulator_instance_deleted',
    'emulator_instance_directory_unavailable',
    'emulator_instance_list_empty',
    'emulator_instance_location_limit',
    'emulator_inventory_path_invalid',
    'emulator_inventory_size_limit',
    'emulator_inventory_timeout',
    'emulator_inventory_unavailable',
    'emulator_no_bindable_instances',
    'emulator_output_invalid',
    'emulator_root_replaced',
    'emulator_root_unbound',
    'emulator_script_android_unsupported',
    'emulator_target_missing',
    'emulator_target_source_unbound',
    'emulator_target_unavailable',
    'emulator_tool_identity_invalid',
    'emulator_tool_location_invalid',
    'emulator_vendor_not_installed',
    'ldplayer_list_ambiguous',
    'ldplayer_list_invalid',
    'ldplayer_selector_invalid',
  ];
  const previous = locale.value;
  try {
    locale.value = 'zh-CN';
    const chinese = codes.map(code => errorMessage(code));
    locale.value = 'en-US';
    const english = codes.map(code => errorMessage(code));
    const generic = errorMessage('request_failed');
    codes.forEach((code, index) => {
      expect(chinese[index], code).toMatch(/\p{Script=Han}/u);
      expect(english[index], code).toMatch(/[a-z]+ [a-z]+/i);
      expect(english[index], code).not.toBe(generic);
      expect(chinese[index], code).not.toMatch(/\b[a-z]+(?:_[a-z0-9]+)+\b/i);
      expect(english[index], code).not.toMatch(/\b[a-z]+(?:_[a-z0-9]+)+\b/i);
    });
  } finally {
    locale.value = previous;
  }
});

test('preserves validated script roots across unrelated script edits', async () => {
  const requests: string[] = [];
  const store = createStore(new ControlClient(location.origin, (input, init) => {
    if (new URL(String(input)).pathname === '/control/v1/automation/scripts/root')
      requests.push(JSON.parse(String(init?.body)).rootPath);
    return fetch(input, init);
  }));
  store.state.capabilities = { instanceId: 'script-root', hostVersion: 'test', capabilities: ['automation.read'] };
  const originalRoot = 'D:\\Fixtures\\Script';
  const updatedRoot = 'D:\\Fixtures\\OtherScript';
  const model = ref({ id: 'script', name: 'Script', rootPath: originalRoot });
  const field = document.createElement('div');
  const input = document.createElement('input');
  field.attachShadow({ mode: 'open' }).append(input);
  let rootReady!: ComputedRef<boolean>;
  const app = createApp({
    setup() {
      ({ rootReady } = useScriptRoot(store, () => model.value.id, () => model.value.rootPath, ref(field)));
      return () => null;
    }
  });
  app.mount(document.createElement('div'));
  try {
    await vi.waitFor(() => expect(rootReady.value).toBe(true));
    expect(requests).toEqual([originalRoot]);

    model.value = { ...model.value, name: 'Renamed script' };
    await nextTick();
    expect(rootReady.value).toBe(true);
    expect(input.validity.valid).toBe(true);
    expect(input.validationMessage).toBe('');
    await new Promise(resolve => setTimeout(resolve, 250));
    expect(requests).toEqual([originalRoot]);

    model.value = { ...model.value, rootPath: updatedRoot };
    await nextTick();
    expect(rootReady.value).toBe(false);
    expect(input.validity.valid).toBe(false);
    await vi.waitFor(() => expect(rootReady.value).toBe(true));
    expect(requests).toEqual([originalRoot, updatedRoot]);
    expect(input.validity.valid).toBe(true);
    expect(input.validationMessage).toBe('');
  } finally {
    app.unmount();
    store.dispose();
  }
});

test.each([
  ['mutationSequence', 2, 1, false],
  ['mutationSequence', 2, 1, true],
  ['extensionGeneration', 'generation-2', 2, false]
] as const)('handles in-flight %s=%s with %s request(s), prepared=%s', async (field, value, expectedRequests, prepared) => {
  const signal = new AbortController().signal;
  const key = crypto.randomUUID();
  const store = createStore(new ControlClient(location.origin, (input, init) => {
    const url = new URL(String(input));
    url.searchParams.set('directory', key);
    return fetch(url, init);
  }));
  store.state.capabilities = { instanceId: key, hostVersion: 'test', capabilities: ['extensions.read'] };
  store.state.events = { mutationSequence: 1, extensionGeneration: 'generation-1' };
  store.state.visible = true;
  try {
    const first = prepared ? store.prepareEditorDirectory('extensions', objectValue, signal)
      : store.readEditorDirectory('extensions', objectValue, signal);
    const started = await fetch('/fixtures/editor-directory/' + key + '/started');
    expect(started.ok).toBe(true);
    store.state.events = { ...store.state.events, [field]: value };
    if (prepared) store.client.invalidateSnapshotPreparations();
    const read = prepared ? store.readEditorDirectory('extensions', objectValue, signal) : first;
    await fetch('/fixtures/editor-directory/' + key + '/release', { method: 'POST' });
    await expect(read).resolves.toEqual({ request: expectedRequests });
    if (prepared) await expect(first).resolves.toEqual({ request: 1 });
  } finally {
    store.dispose();
  }
});

test.each([['resource_conflict', 1, 0], ['revision_conflict', 2, 1]] as const)(
  'handles %s using the appropriate settings write policy', async (code, writes, reads) => {
    const client = new ControlClient(location.origin, (input, init) => fetch(input, init));
    const saved = { revision: 1, values: { enabled: false } };
    const signal = new AbortController().signal;
    let submissions = 0;
    let refreshes = 0;
    const writer = new SettingsWrites({
      signal,
      current: () => saved,
      write: async submission => {
        await client.write('/control/v1/fixtures/settings/' + code + '/' + ++submissions,
          submission, objectValue, submission.id, signal);
        return { revision: submission.revision + 1, values: submission.values };
      },
      read: async () => { refreshes++; return saved; },
      inspect: async () => undefined
    });
    const result = await writer.patch({ enabled: true });
    expect(result.revision).toBe(code === 'resource_conflict' ? 1 : 2);
    expect(result.values.enabled).toBe(code === 'revision_conflict');
    expect(submissions).toBe(writes);
    expect(refreshes).toBe(reads);
    expect(writer.state.error).toBe(code === 'resource_conflict' ? code : '');
  }
);
