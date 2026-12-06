import { shallowRef, type ShallowRef } from 'vue';
import { registerMessages, t } from '../app/locale';
import { emulatorKey, type EmulatorInventory, type EmulatorVendor } from '../control/emulators';
import type { EmulatorCatalogInstance } from '../control/wire.generated';
import type { AutomationStore } from '../app/store';

registerMessages({
  添加模拟器: 'Add emulator',
  暂未添加模拟器: 'No emulators registered',
  '点击“添加模拟器”扫描本机或手动登记 ADB 连接。': 'Select Add emulator to scan this Host or register an ADB connection.',
  自动发现模拟器: 'Discover emulators',
  '扫描本机的 MuMu、雷电和 BlueStacks。': 'Scan this Host for MuMu, LDPlayer, and BlueStacks.',
  '正在发现模拟器…': 'Discovering emulators…',
  '未发现可登记的模拟器。你可以手动添加 ADB 连接。': 'No emulators found. You can add an ADB connection manually.',
  手动添加模拟器: 'Add emulator manually',
  '选择厂商实例或填写通用 ADB 连接。': 'Select a vendor instance or enter a generic ADB connection.',
  '已登记发现的模拟器。': 'Discovered emulators registered.',
  '模拟器已登记，部分厂商有发现诊断。': 'Emulators registered. See discovery diagnostics for affected vendors.',
  '模拟器已登记。': 'Emulator registered.',
  编辑模拟器: 'Edit emulator',
  删除模拟器: 'Delete emulator',
  模拟器名称: 'Emulator name',
  实例名称: 'Instance name',
  识别方式: 'Identification method',
  通用模拟器识别设置: 'Generic emulator identification',
  '模拟器实例': 'Emulator instance',
  '请先在模拟器管理中登记实例': 'Register an instance in Emulators first',
  '请选择已登记的实例': 'Select a registered instance',
  '请选择要登记的厂商实例': 'Select the vendor instance to register',
  '没有可登记的厂商实例。': 'No vendor instances are available to register.',
  '扫描厂商实例': 'Scan for vendor instances',
  '已登记的实例': 'Registered instances',
  '暂未登记实例': 'No registered instances',
  '添加实例': 'Add instance',
  '移除实例': 'Unregister instance',
  '删除「{name}」及其登记实例？': 'Delete “{name}” and its registrations?',
  '从模拟器管理中移除「{name}」？': 'Unregister “{name}” from Emulators?',
  '此操作仅移除枢链中的登记。': 'This removes the registration from NexusPipeline.',
  '模拟器仍被以下脚本引用：{scripts}': 'The following scripts still reference this emulator: {scripts}',
  "模拟器仍被以下脚本及其他 {count} 个脚本引用：{scripts}": "The emulator is still referenced by {scripts} and {count} more scripts.",
  '模拟器仍被脚本引用，请先修改脚本的模拟器实例。': 'Scripts still reference this emulator. Update their selected instance first.',
  '请输入有效的 IP 地址和端口，例如 127.0.0.1:5555。': 'Enter a valid IP address and port, such as 127.0.0.1:5555.',
  'ADB 程序或便携目录': 'ADB executable or portable directory',
  '选填。目录中应包含 adb.exe。': 'Optional. The directory should contain adb.exe.',
  '请输入 Host 上的完整 ADB 程序或目录路径。': 'Enter a full path to the ADB executable or directory on the Host.',
  'ADB 端口未知': 'ADB port unknown',
  '未检测': 'Not checked',
  '运行中': 'Running',
  '已停止': 'Stopped',
  '雷电': 'LDPlayer',
  '通用 ADB': 'Generic ADB',
  厂商: 'Vendor',
  暂未登记多开实例: 'No emulator instances registered',
  点击编辑扫描本机或添加多开: 'Edit to scan this Host or add instances',
  '{n} 个实例': '{n} instances',
  '{n} 运行中': '{n} running',
  识别设置: 'Identification settings',
  厂商实例识别: 'Vendor instance identification',
  '正在扫描…': 'Scanning…',
  '扫描完成：': 'Scan complete: ',
  '扫描失败：': 'Scan failed: ',
  '未检测到本机 {vendor} 实例。': 'No local {vendor} instances detected.',
  '检测到 {n} 个 {vendor} 实例，均已登记（暂无新增可登记实例）。':
    '{n} {vendor} instances detected. All are already registered.',
  '检测到 {n} 个 {vendor} 实例，均已登记。': '{n} {vendor} instances detected. All are already registered.',
  '已检测到 {n} 个 {vendor} 实例，其中 {available} 个可登记。':
    '{n} {vendor} instances detected, including {available} available to register.',
  '发现 {available} 个可登记新实例，已更新下拉列表。':
    '{available} new instances are available to register. The selection list has been updated.'
});

const vendorNames: Record<EmulatorVendor, string> = { mumu: 'MuMu', ldplayer: '雷电', bluestacks: 'BlueStacks', adb: '通用 ADB' };
export const vendorName = (vendor: EmulatorVendor): string => t(vendorNames[vendor]);
type Observed = EmulatorInventory[number]['instances'][number];
export type EmulatorScanSummary = {
  vendor: EmulatorVendor;
  totalFound: number;
  availableCount: number;
  alreadyRegisteredCount: number;
  diagnostics: string[];
};
export type EmulatorScanOutcome = EmulatorScanSummary & { at: string; failed?: boolean };

export function summarizeEmulatorScan(vendor: EmulatorVendor, inventory: EmulatorInventory, registered: ReadonlySet<string>): EmulatorScanSummary {
  const result = inventory.find(group => group.vendor === vendor);
  const totalFound = result?.instances.length ?? 0;
  const alreadyRegisteredCount = result?.instances.filter(item => registered.has(emulatorKey(item.identification))).length ?? 0;
  return { vendor, totalFound, alreadyRegisteredCount, availableCount: totalFound - alreadyRegisteredCount,
    diagnostics: result?.diagnostics ?? [] };
}
type Observations = {
  scope: string;
  items: ReadonlyMap<string, Observed>;
};
const observations = new WeakMap<object, ShallowRef<Observations>>();

export function emulatorScope({ state }: AutomationStore): string {
  return [state.capabilities?.instanceId, state.eventStreamId, state.events?.extensionGeneration].join('/');
}

export function emulatorObservations(store: object): ShallowRef<Observations> {
  let current = observations.get(store);
  if (!current) {
    current = shallowRef<Observations>({ scope: '', items: new Map() });
    observations.set(store, current);
  }
  return current;
}

export function instancePresentation(instance: EmulatorCatalogInstance, observed?: Observed) {
  const status = observed?.status ?? 'unknown';
  const label = t(status === 'online' ? '运行中' : status === 'stopped' ? '已停止' : '未检测');
  const port = observed?.port ?? instance.identification.endpoint?.split(':').at(-1);
  return { label, port: port ? 'ADB ' + port : t('ADB 端口未知'), portNumber: port,
    endpoint: observed?.identification.endpoint ?? instance.identification.endpoint, online: status === 'online' };
}

export function publishEmulatorInventory(store: object, scope: string, groups: EmulatorInventory): void {
  const entries = groups.flatMap(group => group.instances.map(item => [emulatorKey(item.identification), item] as const));
  emulatorObservations(store).value = { scope, items: new Map(entries) };
}
