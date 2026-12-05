import type { RecordPage } from '../control/models';

type Cursor = NonNullable<RecordPage['next']>;
type ReadPage = (cursor: Cursor | undefined) => Promise<RecordPage>;
type CachedPage = { data: RecordPage; serializedLength: number };
const maximumPageLength = 131072;

function validateCursor(next: Cursor | undefined, previous: Cursor | undefined): void {
  if (
    next &&
    (typeof next.endedAt !== 'string' ||
      typeof next.runId !== 'string' ||
      !next.endedAt ||
      !next.runId ||
      (previous && next.endedAt === previous.endedAt && next.runId === previous.runId))
  )
    throw new TypeError('history_cursor_invalid');
}

export class HistoryPageCache {
  private starts = new Map<number, Cursor | undefined>([[1, undefined]]);
  private pages = new Map<number, CachedPage>();
  private scope = '';

  async read(
    target: number,
    fetchPage: ReadPage,
    signal: AbortSignal,
    reset: boolean,
    scope: string
  ): Promise<{ number: number; data: RecordPage }> {
    if (!Number.isSafeInteger(target) || target < 1) throw new RangeError('history_page_invalid');
    reset ||= scope !== this.scope;
    const starts = reset ? new Map<number, Cursor | undefined>([[1, undefined]]) : new Map(this.starts);
    const pages = reset ? new Map<number, CachedPage>() : new Map(this.pages);
    let number = Math.max(...[...starts.keys()].filter((page) => page <= target));
    for (;;) {
      signal.throwIfAborted();
      const cursor = starts.get(number);
      const cached = pages.get(number);
      const data = cached?.data ?? await fetchPage(cursor);
      signal.throwIfAborted();
      const next = data.next;
      validateCursor(next, cursor);
      const known = starts.get(number + 1);
      if (!next || (known && (known.endedAt !== next.endedAt || known.runId !== next.runId))) {
        for (const page of starts.keys()) if (page > number) starts.delete(page);
        for (const page of pages.keys()) if (page > number) pages.delete(page);
      }
      if (next) {
        starts.delete(number + 1);
        starts.set(number + 1, { ...next });
      }
      pages.delete(number);
      const serializedLength = cached?.serializedLength ?? JSON.stringify(data).length;
      if (serializedLength <= maximumPageLength)
        pages.set(number, cached ?? { data: structuredClone(data), serializedLength });
      while (pages.size > 8) pages.delete(pages.keys().next().value!);
      while (starts.size > 32) starts.delete([...starts.keys()].find((page) => page !== 1)!);
      if (number >= target || !next) {
        const result = cached ? structuredClone(data) : data;
        this.starts = starts;
        this.pages = pages;
        this.scope = scope;
        return { number, data: result };
      }
      number++;
    }
  }
}

interface UserPage {
  items: Record<string, unknown>[];
  next: string | null;
}

export class HistoryUserPager {
  private starts = new Map<number, string | undefined>([[1, undefined]]);

  async read(
    target: number,
    fetchPage: (cursor?: string) => Promise<UserPage>,
    signal: AbortSignal
  ): Promise<{ number: number; data: UserPage }> {
    if (!Number.isSafeInteger(target) || target < 1) throw new RangeError('history_page_invalid');
    const starts = new Map(this.starts);
    let number = Math.max(...[...starts.keys()].filter((page) => page <= target));
    for (;;) {
      signal.throwIfAborted();
      const cursor = starts.get(number),
        data = await fetchPage(cursor);
      signal.throwIfAborted();
      if (data.items.length > 200 || (data.next !== null && (!data.next || data.next === cursor)))
        throw new TypeError('history_user_cursor_invalid');
      if (starts.get(number + 1) !== data.next) {
        for (const page of starts.keys()) if (page > number) starts.delete(page);
      }
      if (data.next) starts.set(number + 1, data.next);
      while (starts.size > 32) starts.delete([...starts.keys()].find((page) => page !== 1)!);
      if (number >= target || !data.next) {
        this.starts = starts;
        return { number, data };
      }
      number++;
    }
  }
}
