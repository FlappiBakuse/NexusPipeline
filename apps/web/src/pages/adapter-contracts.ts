import { arrayValue, integerValue, objectValue } from '../control/client';
import { titleLocales } from '../control/extension-metadata';

type AdapterAction = 'discover' | 'propose' | 'previewRepair' | 'applyRepair';
interface AdapterCandidate {
  index: number;
  resourceId: string;
  editCount: number;
}
export interface AdapterTask {
  taskId: string;
  title: string;
  titleLocales?: Readonly<Record<string, string>>;
  isSelected: boolean;
  isEnabled: boolean;
}
export function adapterTasks(value: unknown): AdapterTask[] {
  return arrayValue(value, item => objectValue(item) as unknown as AdapterTask)
    .map(task => ({ ...task, titleLocales: titleLocales(task.titleLocales) }));
}
export interface AdapterResult {
  coverage?: { selected: number; projected: number; retrySafe: number; isComplete: boolean; hasBlockingDiagnostics: boolean };
  gamePathCheck?: string;
  tasks: AdapterTask[];
  candidates: AdapterCandidate[];
  diagnostics: { code: string; severity: string }[];
  proposalDigest: string;
  hasChanges: boolean | null;
}
export interface AdapterSource {
  overview: ConfigurationOverview;
  installedRevision: number;
}

export function adapterSelection({ overview, installedRevision }: AdapterSource, operationId: string) {
  return {
    operationId,
    bindingId: overview.bindingId,
    expectedBindingRevision: overview.bindingRevision,
    extensionId: overview.extensionId,
    expectedInstalledRevision: installedRevision,
    resources: overview.resources.map(item => ({
      resourceId: item.resourceId, expectedRevision: item.revision, relativePath: item.relativePath
    }))
  };
}

export function adapterCommand(action: AdapterAction, selection: ReturnType<typeof adapterSelection>, candidate?: AdapterCandidate, proposalDigest?: string) {
  return {
    format: 'nexus.control.adapter-command', version: 1, action, selection,
    ...(candidate ? { candidateIndex: candidate.index, proposalDigest } : {})
  };
}

export function adapterResult(
  value: unknown,
  action: AdapterAction,
  request: Record<string, unknown>,
  candidate: AdapterCandidate | undefined,
  digest: string,
  scriptRevision: number
): AdapterResult {
  const row = objectValue(value);
  const result: AdapterResult = {
    tasks: [],
    candidates: [],
    diagnostics: [],
    proposalDigest: '',
    hasChanges: null
  };
  if (action === 'applyRepair') {
    if (
      row.operationId !== request.operationId ||
      row.bindingId !== request.bindingId ||
      row.resourceId !== candidate?.resourceId
    )
      throw new Error('adapter_result_unbound');
    integerValue(row.revision);
  } else requireSource(objectValue(row.source), request, scriptRevision);
  if (action === 'previewRepair' || action === 'applyRepair') {
    if (typeof row.hasChanges !== 'boolean') throw new Error('configuration_response_invalid');
    if (
      action === 'previewRepair' &&
      (row.candidateIndex !== candidate?.index || row.proposalDigest !== digest)
    )
      throw new Error('adapter_result_unbound');
    result.hasChanges = row.hasChanges;
    return result;
  }
  result.diagnostics = row.diagnostics as AdapterResult['diagnostics'];
  if (action === 'discover') {
    result.coverage = row.coverage as AdapterResult['coverage'];
    result.gamePathCheck = row.gamePathCheck as string;
    result.tasks = adapterTasks(row.tasks);
  } else {
    result.proposalDigest = row.proposalDigest as string;
    result.candidates = row.candidates as AdapterCandidate[];
  }
  return result;
}

function requireSource(source: Record<string, unknown>, request: Record<string, unknown>, scriptRevision: number): void {
  if (
    source.bindingId !== request.bindingId ||
    source.bindingRevision !== request.expectedBindingRevision ||
    source.extensionId !== request.extensionId ||
    source.installedRevision !== request.expectedInstalledRevision ||
    source.scriptRevision !== scriptRevision
  )
    throw new Error('adapter_source_unbound');
  const expected = arrayValue(request.resources, objectValue),
    resources = arrayValue(source.resources, objectValue);
  if (
    resources.length !== expected.length ||
    new Set(resources.map((item) => item.resourceId)).size !== resources.length ||
    expected.some(
      (item) =>
        !resources.some(
          (value) =>
            value.resourceId === item.resourceId &&
            value.revision === item.expectedRevision &&
            value.relativePath === item.relativePath
        )
    )
  )
    throw new Error('adapter_source_unbound');
}

interface ConfigurationResource {
  resourceId: string;
  declarationIndex: number;
  label: string;
  revision: number;
  isSaved: boolean;
  shape: 'missing' | 'file' | 'directory';
  fileCount: number;
  relativePath: string;
  syntax?: 'json' | 'jsonWithComments' | 'yaml' | 'opaque' | null;
}
export interface ConfigurationOverview {
  bindingId: string;
  bindingRevision: number;
  scriptId: string;
  scriptRevision: number;
  kind: 'generic' | 'specialized';
  extensionId?: string | null;
  resources: ConfigurationResource[];
}
export function configurationOverview(value: unknown): ConfigurationOverview {
  return objectValue(value) as unknown as ConfigurationOverview;
}
