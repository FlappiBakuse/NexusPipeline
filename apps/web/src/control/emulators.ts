import type { ControlClient } from './client';
import type { ControlEmulatorDiscover, EmulatorCatalogGroup, EmulatorCatalogIdentification } from './wire.generated';

export type EmulatorVendor = EmulatorCatalogGroup['vendor'];
export const emulatorVendors = ['mumu', 'ldplayer', 'bluestacks', 'adb'] as const;
export type EmulatorStatus = 'online' | 'stopped' | 'unknown';

type DiscoveredInstance = { vendor: EmulatorVendor; displayName: string; identification: EmulatorCatalogIdentification;
  status: EmulatorStatus; port?: number | null };
type Discovery = { catalogRevision: number; vendors: { vendor: EmulatorVendor; instances: DiscoveredInstance[];
  diagnostics: { code: string }[] }[] };

function discoveredEmulators(value: unknown, expected: number) {
  const { catalogRevision, vendors } = value as Discovery;
  if (catalogRevision !== expected) throw new TypeError('emulator_discovery_unbound');
  return vendors.map(({ vendor, instances, diagnostics }) => ({
    vendor,
    instances: instances.map(instance => {
      if (instance.vendor !== vendor) throw new TypeError('emulator_discovery_unbound');
      return { ...instance, port: instance.port ?? undefined };
    }),
    diagnostics: diagnostics.map(({ code }) => code)
  }));
}

export function discoverEmulators(client: ControlClient, revision: number, signal: AbortSignal) {
  const body: ControlEmulatorDiscover = {
    format: 'nexus.control.emulator-discover',
    version: 1,
    expectedCatalogRevision: revision
  };
  return client.query('/control/v1/automation/emulators/discover', body, value => discoveredEmulators(value, revision), signal);
}

export type EmulatorInventory = Awaited<ReturnType<typeof discoverEmulators>>;
export function emulatorKey(identity: EmulatorCatalogIdentification): string {
  if (identity.targetId) return [identity.extensionId, identity.providerId, identity.targetId].join('/');
  const endpoint = identity.endpoint ?? '';
  const colon = endpoint.lastIndexOf(':');
  const host = colon > 0 ? URL.parse('http://' + endpoint)?.hostname : undefined;
  return host ? host + ':' + Number(endpoint.slice(colon + 1)) : endpoint;
}
