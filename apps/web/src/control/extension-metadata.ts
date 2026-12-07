import { objectValue, stringValue } from './client';
interface ExtensionText { displayName: string; gameName: string; summary: string }
export interface ExtensionMetadata extends ExtensionText {
  defaultLocale: string;
  author?: string;
  tags: string[];
  locales: Readonly<Record<string, ExtensionText>>;
  createdAt: string | null;
  updatedAt: string | null;
}
const localeName = /^[a-z]{2,3}(?:-[A-Z][a-z]{3})?(?:-[A-Z]{2}|-[0-9]{3})?$/;
export function metadataText(metadata: ExtensionMetadata, locale: string): ExtensionText {
  return metadata.locales[locale] || metadata.locales[metadata.defaultLocale] || metadata;
}
export function titleLocales(value: unknown): Readonly<Record<string, string>> | undefined {
  if (value == null) return undefined;
  const entries = Object.entries(objectValue(value));
  if (entries.length > 16) throw new TypeError('task_locales_invalid');
  return Object.fromEntries(entries.map(([name, value]) => {
    if (!localeName.test(name)) throw new TypeError('task_locale_invalid');
    const title = stringValue(value);
    if (title.length > 256 || !title.trim()) throw new TypeError('extension_text_invalid');
    return [name, title];
  }));
}
export function taskTitle(task: { title: string; titleLocales?: Readonly<Record<string, string>> }, locale: string): string {
  return task.titleLocales?.[locale] || task.title;
}
