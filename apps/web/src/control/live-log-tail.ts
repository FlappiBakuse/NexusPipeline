const maximumLines = 500;
const maximumUnits = 256 * 1024;

export class LiveLogTail {
  text = '';
  omitted = false;
  private breaks: number[] = [];
  private firstBreak = 0;
  private offset = 0;

  append(chunk: string): void {
    if (!chunk) return;
    const chunkOffset = this.offset + this.text.length;
    for (let index = chunk.indexOf('\n'); index >= 0; index = chunk.indexOf('\n', index + 1))
      this.breaks.push(chunkOffset + index);

    const joined = this.text + chunk;
    const excessBreaks = this.breaks.length - this.firstBreak - (maximumLines - 1);
    const lineStart = excessBreaks > 0 ? this.breaks[this.firstBreak + excessBreaks - 1]! + 1 : this.offset;
    let trim = Math.max(lineStart - this.offset, joined.length - maximumUnits);
    if (trim > 0) {
      const first = joined.charCodeAt(trim);
      const previous = joined.charCodeAt(trim - 1);
      if (first >= 0xdc00 && first <= 0xdfff && previous >= 0xd800 && previous <= 0xdbff) trim++;
      this.offset += trim;
      this.omitted = true;
      while (this.firstBreak < this.breaks.length && this.breaks[this.firstBreak]! < this.offset)
        this.firstBreak++;
      if (this.firstBreak >= maximumLines) {
        this.breaks = this.breaks.slice(this.firstBreak);
        this.firstBreak = 0;
      }
    }
    this.text = joined.slice(trim);
  }
}

export class LiveLogSearch {
  private term = '';
  private matches = new Map<string, boolean>();

  filter(text: string, query: string): string {
    const term = query.trim().toLowerCase();
    if (this.term !== term) {
      this.matches.clear();
      this.term = term;
    }
    if (!term) return text;
    // Retain only the current window. Changed partial lines are new keys.
    const next = new Map<string, boolean>();
    const result: string[] = [];
    for (const line of text.split('\n')) {
      const match = this.matches.get(line) ?? line.toLowerCase().includes(term);
      next.set(line, match);
      if (match) result.push(line);
    }
    this.matches = next;
    return result.join('\n');
  }
}

export const scriptLogRoles = ['preHook', 'main', 'postHook'] as const;
export type ScriptLogRole = typeof scriptLogRoles[number];
export type ScriptLogSelection = 'all' | ScriptLogRole;
export const scriptLogRoleLabels = { all: '全部', preHook: '前置', main: '主任务', postHook: '后置' } as const;

export function needsLogSeparator(previous: string, next: string): boolean {
  return previous.length > 0 && next.length > 0 && !previous.endsWith('\n') && !next.startsWith('\n');
}
