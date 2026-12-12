export type ExitReadiness = 'ready' | 'pending-writes';
export interface ExitState { stage: 'preparing' | 'authorizing' | 'idle'; code?: string }

interface DesktopChannel {
  version: number;
  presented?(): Promise<void>;
  preparation?(value: { stage: string; done: number; total: number }): Promise<void>;
  connect(): Promise<{ instanceId: string; route: string }>;
  setLocale(locale: 'zh-CN' | 'en-US'): Promise<void>;
  setTheme(theme: 'dark' | 'light' | 'system'): Promise<void>;
  bindFrontend(clientId: string, token: string): Promise<unknown>;
  retireFrontend(clientId: string): Promise<void>;
  prepareExit(callback: (reason: 'close' | 'maintenance') => Promise<ExitReadiness>): void;
  prepareReclaim(capture: () => string | undefined, release: () => void, sensitive: () => boolean): void;
  reclaimChanged(): Promise<void>;
  takeTrayDraft(): Promise<string | undefined>;
  onExitState(callback: (state: ExitState) => void): () => void;
  chooseFile(pickerId: string): Promise<{ canceled: boolean; paths: string[] }>;
  chooseFolder(pickerId: string): Promise<{ canceled: boolean; paths: string[] }>;
  releasePathPicker(pickerId: string): Promise<void>;
  openExternal(url: string): Promise<void>;
  hide(): Promise<void>;
  show(): Promise<void>;
  quit(): Promise<void>;
  minimize(): Promise<void>;
  toggleMaximize(): Promise<void>;
  close(): Promise<void>;
  windowState(): Promise<{ maximized: boolean }>;
  onWindowState(callback: (state: { maximized: boolean }) => void): () => void;
}
declare global {
  interface Window {
    nexusDesktopChannel?: DesktopChannel;
  }
}
export const desktop = window.nexusDesktopChannel;
