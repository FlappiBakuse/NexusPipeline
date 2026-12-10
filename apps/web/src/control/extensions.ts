import type { ExtensionManifest } from './wire.generated';
import { type ExtensionMetadata } from './extension-metadata';

export interface ExtensionState {
  extensionId: string;
  installedRevision: number;
  isInstalled: boolean;
  desiredEnabled: boolean;
  activationId: string | null;
  unavailableReason: string | null;
  packageVersion?: string;
  kind?: ExtensionManifest['kind'];
  artifactName?: string;
  isUnofficial?: boolean;
  isDevelopmentManaged?: boolean;
  capabilities: string[];
  metadata?: ExtensionMetadata;
}
interface CatalogIdentity {
  channel: 'stable' | 'develop';
  generationId: string;
  sequence: number;
  sha256: string;
}
export interface CatalogEntry {
  extensionId: string;
  artifactName: string;
  packageVersion: string;
  kind: ExtensionManifest['kind'];
  minHostVersion: string;
  sdkVersion: string;
  artifactUrl: string;
  artifactBytes: number;
  artifactSha256: string;
  manifestSha256: string;
  metadata?: ExtensionMetadata;
}
export interface ExtensionCatalog {
  identity: CatalogIdentity;
  publishedAt: string;
  entries: CatalogEntry[];
}
export interface ExtensionDetails {
  extensionId: string;
  packageVersion: string;
  manifest: ExtensionManifest | null;
  documents: Record<string, string>;
  installedRevision?: number;
  artifactSha256?: string;
  metadata?: ExtensionMetadata;
  diagnosticLocales: Readonly<Record<string, Readonly<Record<string, string>>>>;
}
export type ExtensionDirectory = { hasReleaseTrust: boolean; items: ExtensionState[] };

export interface LocalExtensionCandidate {
  candidateId: string;
  canReject?: boolean;
  discoveryId: string;
  extensionId: string;
  name: string;
  summary: string;
  gameName?: string;
  kind: ExtensionManifest['kind'];
  packageVersion: string;
  minHostVersion: string;
  relativePath: string;
  capabilities: string[];
  state: 'pendingApproval' | 'pendingUpdate' | 'awaitingVerification' | 'unavailable';
  reason: string | null;
}

export interface LocalExtensionSnapshot {
  items: LocalExtensionCandidate[];
  scanning: boolean;
  directoryRevision: number;
  notice: { batchId: string; removed: string[]; waiting: string[]; installed: string[] } | null;
}

export function localExtensionSnapshot(value: unknown): LocalExtensionSnapshot {
  const snapshot = value as LocalExtensionSnapshot;
  return { ...snapshot, notice: snapshot.notice ?? null };
}

export const extensionList = (value: unknown): ExtensionDirectory => value as ExtensionDirectory;
export const extensionState = (value: unknown): ExtensionState => value as ExtensionState;
export const extensionCatalog = (value: unknown): ExtensionCatalog | null => value == null ? null : value as ExtensionCatalog;

export function extensionDetails(value: unknown, id: string): ExtensionDetails {
  const details = value as ExtensionDetails;
  if (details.extensionId !== id || (details.manifest === null ? details.installedRevision == null : details.manifest.extensionId !== id))
    throw new TypeError('extension_details_unbound');
  return { ...details, metadata: details.manifest?.metadata as ExtensionMetadata | undefined,
    diagnosticLocales: details.diagnosticLocales ?? {} };
}

export function releaseDocument(
  details: ExtensionDetails | undefined,
  prefix: 'README' | 'CHANGELOG',
  locale: string
): string {
  const docs = details?.documents || {};
  const names =
    locale === 'en-US'
      ? [prefix + '.en.md', prefix + '.md', prefix + '.zh-CN.md']
      : [prefix + '.zh-CN.md', prefix + '.md', prefix + '.en.md'];
  return names.map((name) => docs[name]).find((value) => value !== undefined) || '';
}
export function releaseSummary(details: ExtensionDetails | undefined, locale: string): string {
  return (
    releaseDocument(details, 'README', locale)
      .split(/\n\s*\n/)
      .find((text) => text.trim() && !/^\s*[#<>`|]/.test(text))
      ?.replace(/\[([^\]]+)\]\([^)]*\)/g, '$1')
      .replace(/[*_`]/g, '')
      .replace(/\s+/g, ' ')
      .trim() || ''
  );
}

function versionOrder(left: string, right: string): number | null {
  const pattern = /^(\d+)\.(\d+)\.(\d+)(?:-(beta|rc)\.([1-9]\d*))?$/;
  const first = pattern.exec(left),
    second = pattern.exec(right);
  if (!first || !second) return null;
  for (const index of [1, 2, 3]) {
    const delta = Number(first[index]) - Number(second[index]);
    if (delta) return Math.sign(delta);
  }
  const stage = (value: string | undefined) => (value === 'beta' ? 0 : value === 'rc' ? 1 : 2);
  const delta = stage(first[4]) - stage(second[4]);
  return Math.sign(delta || Number(first[5] || 0) - Number(second[5] || 0));
}

export function upgradeAvailable(
  details: ExtensionDetails | undefined,
  candidate: CatalogEntry | undefined,
  channel: string
): boolean {
  if (!details?.artifactSha256 || !candidate || details.artifactSha256 === candidate.artifactSha256)
    return false;
  const order = versionOrder(candidate.packageVersion, details.packageVersion);
  return order !== null && (order > 0 || (order === 0 && channel === 'develop'));
}

export function newerPluginVersion(installed: string | undefined, candidate: CatalogEntry | undefined): boolean {
  return !!installed && !!candidate && versionOrder(candidate.packageVersion, installed) === 1;
}
