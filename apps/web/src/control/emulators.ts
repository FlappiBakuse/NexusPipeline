import { emulatorIdentification } from './automation';
import { arrayValue, boundedInteger, enumValue, integerValue, objectValue, stringValue, type ControlClient } from './client';
import type { ControlEmulatorDiscover, EmulatorCatalogGroup, EmulatorCatalogIdentification } from './wire.generated';

export type EmulatorVendor = EmulatorCatalogGroup['vendor'];
export const emulatorVendors = ['mumu', 'ldplayer', 'bluestacks', 'adb'] as const;
export type EmulatorStatus = 'online' | 'stopped' | 'unknown';

function discoveredEmulators(value: unknown, expected: number) {
  const row = objectValue(value);
  if (integerValue(row.catalogRevision) !== expected) throw new TypeError('emulator_discovery_unbound');
  return arrayValue(row.vendors, value => {
    const group = objectValue(value);
    const vendor = enumValue(group.vendor, emulatorVendors);
    const instances = arrayValue(group.instances, value => {
      const instance = objectValue(value);
      if (instance.vendor !== vendor) throw new TypeError('emulator_discovery_unbound');
      return {
        displayName: stringValue(instance.displayName),
        identification: emulatorIdentification(instance.identification),
        status: enumValue(instance.status, ['online', 'stopped', 'unknown'] as const),
        port: instance.port == null ? undefined : boundedInteger(instance.port, 1, 65535)
      };
    });
    const diagnostics = arrayValue(group.diagnostics, value => stringValue(objectValue(value).code));
    return { vendor, instances, diagnostics };
  });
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
  return identity.targetId
    ? [identity.extensionId, identity.providerId, identity.targetId].join('/')
    : identity.endpoint ?? '';
}
