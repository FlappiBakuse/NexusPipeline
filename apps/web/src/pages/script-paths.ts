import { createIdentity } from '../control/identity';
import type { AutomationStore } from '../app/store';
import type { AutomationBundle, ControlAutomationChange } from '../control/wire.generated';

type Script = AutomationBundle['scripts'][number];
export type ScriptPaths = {
  root: string;
  executable: string;
  configuration: string;
  logs: string;
  arguments: string;
  gamePath: string;
  gameArguments: string;
  judgeLanguage?: 'javascript' | 'python';
};
export const scriptPathKey = (id: string): string => 'script-paths/' + id;
const normalized = (path: string): string => path.trim().replace(/\\/g, '/').replace(/\/+$/, '');

export function argumentText(values: readonly string[]): string {
  return values
    .map((value) =>
      !value || /[\s"]/u.test(value)
        ? '"' + value.replace(/(\\*)"/g, '$1$1\\"').replace(/(\\+)$/g, '$1$1') + '"'
        : value
    )
    .join(' ');
}

class ScriptFieldError extends Error {
  constructor(readonly fields: readonly string[], message: string) { super(message); }
}

export function scriptErrorFields(error: unknown): readonly string[] {
  return error instanceof ScriptFieldError ? error.fields : [];
}

function argumentValues(text: string): string[] | undefined {
  const values: string[] = [];
  let value = '',
    quoted = false,
    started = false;
  for (let index = 0; index < text.length; index++) {
    const char = text[index]!;
    if (char === '\\') {
      let end = index;
      while (text[end] === '\\') end++;
      const count = end - index;
      if (text[end] === '"') {
        value += '\\'.repeat(Math.floor(count / 2));
        if (count % 2) value += '"';
        else quoted = !quoted;
        index = end;
        started = true;
        continue;
      }
      value += '\\'.repeat(count);
      index = end - 1;
      started = true;
      continue;
    }
    if (char === '"') {
      quoted = !quoted;
      started = true;
      continue;
    }
    if (/\s/u.test(char) && !quoted) {
      if (started) values.push(value);
      value = '';
      started = false;
    } else {
      value += char;
      started = true;
    }
  }
  if (quoted) return;
  if (started) values.push(value);
  return values;
}

export function scriptRootValid(value: string): boolean {
  const path = value.trim().replace(/\\/g, '/');
  return /^(?:[a-z]:\/|\/\/[^/]+\/[^/]+(?:\/|$))/i.test(path) &&
    !/[\u0000-\u001f<>"|?*]/.test(path) && !path.slice(2).includes(':') &&
    !path.split('/').some(part => part === '.' || part === '..');
}

export function initialScriptPaths(store: AutomationStore, script: Script): ScriptPaths {
  const roots = store.state.automation?.roots || [];
  const absolute = (path: Script['executable']): string => {
    const root = roots.find((item) => item.id === path.rootId)?.path;
    return root ? root.replace(/[\\/]$/, '') + '\\' + path.relative.replace(/\//g, '\\') : path.relative;
  };
  return {
    root: roots.find((item) => item.id === script.rootId)?.path || '',
    executable: absolute(script.executable),
    configuration: script.configurationPaths.map(absolute).join('\n'),
    logs: script.logPaths.map(absolute).join('\n'),
    arguments: argumentText(script.arguments),
    gamePath: script.target?.pc ? absolute(script.target.pc.launchExecutable) : '',
    gameArguments: argumentText(script.target?.pc?.arguments || [])
  };
}

export function readScriptPaths(store: AutomationStore, script: Script): ScriptPaths {
  return store.drafts.get(scriptPathKey(script.id)) as ScriptPaths | undefined ?? initialScriptPaths(store, script);
}

export function scriptPaths(store: AutomationStore, script: Script): ScriptPaths {
  const key = scriptPathKey(script.id);
  if (!store.drafts.has(key)) store.drafts.set(key, initialScriptPaths(store, script));
  return store.drafts.get(key) as ScriptPaths;
}

export function prepareScript(
  store: AutomationStore,
  value: Script
): { value: Script; roots: ControlAutomationChange['roots'] } {
  const state = store.drafts.get(scriptPathKey(value.id)) as ScriptPaths | undefined;
  const catalog = store.state.automation!;
  let target = value.target;
  const scriptArguments = state ? argumentValues(state.arguments) : [];
  const gameArguments = target?.pc && state ? argumentValues(state.gameArguments) : [];
  const invalid = [...(!scriptArguments ? ['script-arguments'] : []), ...(!gameArguments ? ['game-arguments'] : [])];
  let message = '启动参数的引号未闭合。';
  if (target?.android) {
    const { emulatorInstanceId, waitSeconds, package: packageName } = target.android;
    if (!catalog.bundle.emulatorInstances.some(instance => instance.id === emulatorInstanceId))
      throw new Error('请选择已登记的实例');
    const cleanPackage = packageName?.trim();
    if (cleanPackage && (cleanPackage.length > 256 || !/^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+$/.test(cleanPackage))) {
      if (!invalid.length) message = '请输入有效的安卓游戏包名。';
      invalid.push('game-package');
    }
    target = { ...target, android: { emulatorInstanceId, waitSeconds, ...(cleanPackage ? { package: cleanPackage } : {}) } };
  }
  if (invalid.length) throw new ScriptFieldError(invalid, message);
  if (!state) return { value: target === value.target ? value : { ...value, target }, roots: [] };
  const roots: ControlAutomationChange['roots'][number][] = [];
  function root(path: string, kind: 'script' | 'external'): string {
    const clean = normalized(path);
    if (!/^(?:[a-z]:\/|\/\/[^/]+\/[^/]+)/i.test(clean)) throw new Error('请输入 Host 上的完整路径。');
    const existing = catalog.roots.find(
      (item) =>
        normalized(item.path).toLowerCase() === clean.toLowerCase() &&
        catalog.bundle.roots.some((value) => value.id === item.id && value.kind === kind)
    );
    if (existing) return existing.id;
    const prepared = roots.find(
      (item) => normalized(item.path).toLowerCase() === clean.toLowerCase() && item.kind === kind
    );
    if (prepared) return prepared.id;
    const id = createIdentity();
    roots.push({
      id,
      name: (value.name || '脚本') + (kind === 'script' ? ' · 根目录' : ' · 外部目录'),
      kind,
      path: clean.replace(/\//g, '\\'),
      expectedRevision: 0
    });
    return id;
  }
  const rootPath = normalized(state.root),
    rootId = root(rootPath, 'script');
  function portable(path: string): Script['executable'] {
    let clean = normalized(path);
    if (!clean) throw new Error('请填写主程序路径。');
    if (!/^(?:[a-z]:\/|\/\/)/i.test(clean)) return { rootId, relative: clean };
    if (clean.toLowerCase().startsWith(rootPath.toLowerCase() + '/'))
      return { rootId, relative: clean.slice(rootPath.length + 1) };
    const split = clean.lastIndexOf('/');
    return { rootId: root(clean.slice(0, split), 'external'), relative: clean.slice(split + 1) };
  }
  const paths = (text: string) =>
    text
      .split(/\r?\n/)
      .filter((item) => item.trim())
      .map(portable);
  if (target?.pc && !state.gamePath.trim() && !target.launchByHost && !target.forceCloseAtEnd)
    target = undefined;
  if (target?.pc)
    target = {
      ...target,
      pc: {
        ...target.pc,
        launchExecutable: portable(state.gamePath),
        readyExecutable: portable(state.gamePath),
        arguments: gameArguments!
      }
    };
  const { target: omitted, ...ordinary } = value;
  return {
    roots,
    value: {
      ...ordinary,
      ...(target ? { target } : {}),
      rootId,
      executable: portable(state.executable),
      arguments: scriptArguments!,
      configurationPaths: paths(state.configuration),
      logPaths: paths(state.logs)
    }
  };
}
