export type DashboardCard = string;
export type DashboardSize = 'auto' | 'small' | 'medium' | 'large' | 'extra';
export type DashboardSizes = Record<DashboardCard, DashboardSize>;
export type InterfaceCategory = 'service' | 'remote' | 'proxy' | 'advanced' | 'updates' | 'diagnostics' | 'debug' | `extension:${string}:${string}`;
export interface InterfaceValues {
  theme: 'dark' | 'light' | 'system';
  locale: 'zh-CN' | 'en-US';
  dashboardCards: DashboardCard[];
  dashboardAvailableCards?: DashboardCard[];
  dashboardSizes?: DashboardSizes;
  pinnedSettings: InterfaceCategory[];
  collapsedSettings: InterfaceCategory[];
}
export interface InterfaceSnapshot {
  revision: number;
  values: InterfaceValues;
  operationId: string;
}
export const dashboardDefaults = ['orbit-rings', 'rhythm-dial', 'quick-memo', 'time-saved', 'heatmap-90d'] as const;
export const dashboardBuiltins = [...dashboardDefaults, 'weekly-wave'] as const;
export type DashboardBuiltin = typeof dashboardBuiltins[number];
export const retiredDashboardCards = ['status', 'running', 'history-duration', 'history-counts'];
export function dashboardCards(values: readonly DashboardCard[]): DashboardCard[] {
  return [...new Set(values)].filter(id => !retiredDashboardCards.includes(id));
}

export function dashboardSelection(values: InterfaceValues, contributions: readonly DashboardCard[] = []): DashboardCard[] {
  const selected = dashboardCards(values.dashboardCards);
  const available = values.dashboardAvailableCards ?? [];
  const configured = [...values.dashboardCards, ...available];
  const newContributions = contributions.filter(id => !configured.includes(id));
  const hasRetired = configured.some(id => retiredDashboardCards.includes(id));
  const hasNew = configured.some(id => dashboardBuiltins.some(builtin => builtin === id));
  return [...newContributions, ...selected, ...(hasRetired && !hasNew ? dashboardDefaults : [])];
}
export const interfaceSnapshot = (value: unknown): InterfaceSnapshot => value as InterfaceSnapshot;
