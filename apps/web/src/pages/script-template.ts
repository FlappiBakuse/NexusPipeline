import { createIdentity } from '../control/identity';
import type { AutomationStore } from '../app/store';
import type {
  AutomationBundle,
  ControlAutomationChange,
  ControlAutomationImport
} from '../control/wire.generated';
import { ControlFailure, objectValue } from '../control/client';
import { argumentText, type ScriptPaths } from './script-paths';
import { copyDraft } from '../app/editor-drafts';

type Script = AutomationBundle['scripts'][number];
export const templateKey = (id: string): string => 'script-template/' + id;

function scriptPathsReadable(script: Script): boolean {
  const path = (value: Script['executable'] | undefined) =>
    !!value && typeof value.rootId === 'string' && typeof value.relative === 'string';
  return typeof script.name === 'string' && typeof script.rootId === 'string' && path(script.executable) &&
    !!script.limits && !!script.judgement && Array.isArray(script.judgement.successKeywords) &&
    Array.isArray(script.judgement.failureKeywords) && Array.isArray(script.adapterResources) &&
    Array.isArray(script.arguments) && script.arguments.every(value => typeof value === 'string') &&
    Array.isArray(script.configurationPaths) && script.configurationPaths.every(path) &&
    Array.isArray(script.logPaths) && script.logPaths.every(path);
}

export async function loadTemplate(
  store: AutomationStore,
  file: File,
  id: string
): Promise<{
  bundle: AutomationBundle;
  value: Script;
  paths: ScriptPaths;
}> {
  if (file.size > 16 * 1024 * 1024) throw new Error('导入文件超过 16 MiB。');
  let data: unknown;
  try {
    data = JSON.parse(await file.text());
  } catch {
    throw new Error('导入文件无法解析。');
  }
  const bundle = data as AutomationBundle | null;
  const source = bundle?.scripts?.[0];
  if (bundle?.format !== 'nexus.automation.bundle' || bundle.version !== 1 || bundle.exportKind !== 'scriptTemplate' ||
      !Array.isArray(bundle.scripts) || bundle.scripts.length !== 1 || source?.kind !== 'generic' ||
      ![bundle.users, bundle.bindings, bundle.queues, bundle.schedules].every(rows => Array.isArray(rows) && !rows.length) ||
      !Array.isArray(bundle.roots) || !Array.isArray(bundle.attachments) || !scriptPathsReadable(source))
    throw new Error('????????????');
  const script = copyDraft(source);
  const roots = store.state.automation?.roots || [];
  const absolute = (path: Script['executable'] | undefined): string => {
    if (!path) return '';
    const root = roots.find((item) => item.id === path.rootId)?.path;
    return root
      ? root.replace(/[\\/]$/, '') + '\\' + path.relative.replace(/\//g, '\\')
      : path.rootId === script.rootId
        ? path.relative
        : '';
  };
  const names = new Set(store.state.automation?.bundle.scripts.map((item) => item.name) || []);
  let name = script.name;
  for (let suffix = 2; names.has(name); suffix++) name = script.name.slice(0, 110) + ' (' + suffix + ')';
  return {
    bundle,
    value: { ...script, id, name, order: store.state.automation?.bundle.scripts.length || 0 },
    paths: {
      root: roots.find((item) => item.id === script.rootId)?.path || '',
      executable: absolute(script.executable),
      arguments: argumentText(script.arguments),
      configuration: script.configurationPaths.map(absolute).join('\n'),
      logs: script.logPaths.map(absolute).join('\n'),
      gamePath: absolute(script.target?.pc?.launchExecutable),
      gameArguments: argumentText(script.target?.pc?.arguments || [])
    }
  };
}

export async function previewTemplate(
  store: AutomationStore,
  script: Script,
  preparedRoots: ControlAutomationChange['roots'],
  template: AutomationBundle,
  expectedRevision: number
): Promise<{ body: ControlAutomationImport; requestDigest: string }> {
  const used = new Set([
    script.rootId,
    script.executable.rootId,
    ...script.configurationPaths.map((path) => path.rootId),
    ...script.logPaths.map((path) => path.rootId)
  ]);
  const target = script.target;
  if (target?.pc) {
    used.add(target.pc.launchExecutable.rootId);
    used.add(target.pc.readyExecutable.rootId);
  }
  const catalog = store.state.automation!;
  const roots = [...used].map((id) => {
    const definition =
      preparedRoots.find((item) => item.id === id) || catalog.bundle.roots.find((item) => item.id === id);
    const path =
      preparedRoots.find((item) => item.id === id)?.path ||
      catalog.roots.find((item) => item.id === id)?.path;
    if (!definition || !path) throw new Error('导入路径核对未通过，请检查路径。');
    return { definition: { id, name: definition.name, kind: definition.kind }, path };
  });
  const instanceId = target?.android?.emulatorInstanceId;
  const instance = template.emulatorInstances.find(item => item.id === instanceId) ??
    catalog.bundle.emulatorInstances.find(item => item.id === instanceId);
  const group = template.emulatorGroups.find(item => item.id === instance?.groupId) ??
    catalog.bundle.emulatorGroups.find(item => item.id === instance?.groupId);
  const command: ControlAutomationImport = {
    format: 'nexus.control.automation-import',
    version: 1,
    action: 'preview',
    operationId: createIdentity(),
    expectedRevision,
    previewDigest: '0'.repeat(64),
    bundle: { ...copyDraft(template), scripts: [script], roots: roots.map((item) => item.definition),
      emulatorInstances: instance ? [instance] : [], emulatorGroups: group ? [group] : [] },
    roots: roots.map((item) => ({ id: item.definition.id, path: item.path })),
    attachments: []
  };
  let result: Record<string, unknown>;
  try {
    result = await store.client.write(
      '/control/v1/automation/import/preview',
      command,
      objectValue,
      command.operationId
    );
  } catch (reason) {
    if (reason instanceof ControlFailure && reason.uncertain) throw new Error('导入预览未完成，请重试。');
    throw reason;
  }
  if (
    result.operationId !== command.operationId ||
    result.expectedRevision !== expectedRevision ||
    typeof result.previewDigest !== 'string' ||
    !/^[a-f0-9]{64}$/.test(result.previewDigest) || typeof result.requestDigest !== 'string' ||
    !/^[a-f0-9]{64}$/.test(result.requestDigest)
  )
    throw new Error('导入预览与当前草稿不匹配。');
  if (result.canApply !== true) throw new Error('导入路径核对未通过，请检查路径。');
  return { body: { ...command, action: 'apply', previewDigest: result.previewDigest }, requestDigest: result.requestDigest };
}
