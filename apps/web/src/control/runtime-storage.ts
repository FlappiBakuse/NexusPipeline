import { arrayValue, booleanValue, enumValue, integerValue, objectValue, stringValue, type ControlClient } from './client';

const route = '/control/v1/runtime/storage';

export function runtimeStorage(value: unknown) {
  const row = objectValue(value), database = objectValue(row.database);
  return {
    mode: enumValue(row.mode, ['ready', 'repair', 'recovery']),
    localActions: booleanValue(row.localActions),
    diagnostics: arrayValue(row.diagnostics, value => {
      const item = objectValue(value);
      return { fileName: stringValue(item.fileName), line: integerValue(item.line), code: stringValue(item.code) };
    }),
    database: {
      reason: database.reason == null ? undefined : stringValue(database.reason),
      preservedDatabase: database.preservedDatabase == null ? undefined : stringValue(database.preservedDatabase)
    }
  };
}

export type StorageStatus = ReturnType<typeof runtimeStorage>;
export type StorageResource = 'data' | 'config' | 'logs';

export function openStorageResource(client: ControlClient, kind: StorageResource) {
  return client.write(route + '/open', { kind }, value => booleanValue(objectValue(value).opened), undefined, client.authoritySignal);
}
