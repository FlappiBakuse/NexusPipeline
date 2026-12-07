import type { AutomationBundle, ControlHostSettingsValues } from './wire.generated';
import type { ControlClient } from './client';

export interface Capabilities {
  instanceId: string;
  capabilities: string[];
  hostVersion: string;
}
export interface AutomationSnapshot {
  catalogRevision: number;
  bundle: AutomationBundle;
  roots: { id: string; revision: number; path: string }[];
  revisions: { kind: string; id: string; revision: number }[];
}
export interface SettingsSnapshot {
  saved: { revision: number; values: ControlHostSettingsValues };
  effective: ControlHostSettingsValues;
  restartReasons: string[];
  startupEffect?: { operationId: string; settingsRevision: number; enable: boolean; state: string } | null;
}
export interface HostStatus {
  instanceId: string;
  processId: number;
  hostVersion: string;
  admission: unknown;
  currentWebPort: number | null;
  pendingOperations: number;
  execution: Record<string, unknown>;
  scheduling: Record<string, unknown>;
  storage?: StorageStatus;
  accessAddresses?: { lan: string[]; public: string[] };
}
export type { RecordRow, RecordPage } from './records';
export { recordPage } from './records';

export const capabilities = (value: unknown): Capabilities => value as Capabilities;
export const automation = (value: unknown): AutomationSnapshot => value as AutomationSnapshot;
export const settings = (value: unknown): SettingsSnapshot => value as SettingsSnapshot;
export const status = (value: unknown): HostStatus => value as HostStatus;

export interface StorageStatus {
  mode: 'ready' | 'repair' | 'recovery';
  localActions: boolean;
  diagnostics: { fileName: string; line: number; code: string }[];
  database: { reason?: string | null; preservedDatabase?: string | null };
}
export const runtimeStorage = (value: unknown): StorageStatus => value as StorageStatus;
const route = '/control/v1/runtime/storage';
export type StorageResource = 'data' | 'config' | 'logs';

export function openStorageResource(client: ControlClient, kind: StorageResource) {
  return client.write(route + '/open', { kind }, value => (value as { opened: boolean }).opened, undefined, client.authoritySignal);
}
