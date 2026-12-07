export type DashboardCard = string;
export type InterfaceCategory = 'service' | 'remote' | 'proxy' | 'advanced' | 'updates' | 'diagnostics' | 'debug' | `extension:${string}:${string}`;
export interface InterfaceValues {
  theme: 'dark' | 'light' | 'system';
  locale: 'zh-CN' | 'en-US';
  dashboardCards: DashboardCard[];
  dashboardAvailableCards?: DashboardCard[];
  pinnedSettings: InterfaceCategory[];
  collapsedSettings: InterfaceCategory[];
}
export interface InterfaceSnapshot {
  revision: number;
  values: InterfaceValues;
  operationId: string;
}
export const dashboardDefaults: DashboardCard[] = ['status', 'running', 'history-duration'];
export function dashboardCards(values: readonly DashboardCard[]): DashboardCard[] {
  // Both stored chart identifiers share one visible unit; proof checks still need the original wire values.
  return [
    ...new Set(values.map((value) => (value === 'history-counts' ? ('history-duration' as const) : value)))
  ];
}
export const interfaceSnapshot = (value: unknown): InterfaceSnapshot => value as InterfaceSnapshot;
