import { common } from '@kit.AbilityKit';
import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';

export interface HistoryItem {
  id: string;
  text: string;
  sentAt: number;
  submitted: boolean;
}

export interface PhraseItem {
  id: string;
  text: string;
}

export interface LibrarySnapshot {
  history: HistoryItem[];
  phrases: PhraseItem[];
}

interface LibraryFile extends LibrarySnapshot {
  version: number;
}

export const MAX_PHRASE_LENGTH: number = 1000;
export const MAX_PHRASES: number = 100;
const MAX_HISTORY = 200;
const MAX_PROMPT_LENGTH = 8000;
const MAX_FILE_BYTES = 12 * 1024 * 1024;
const VERSION = 1;
const FILE_NAME = '/local-library.json';
const CORRUPT = '本地记录格式异常，原文件已保留。';
let operations: Promise<void> = Promise.resolve();

function validId(id: string): boolean {
  return typeof id === 'string' && id.length <= 128 && id.trim().length > 0;
}

function validText(text: string, limit: number): boolean {
  return typeof text === 'string' && text.length <= limit && text.trim().length > 0;
}

function validHistory(item: HistoryItem): boolean {
  return !!item && validId(item.id) && validText(item.text, MAX_PROMPT_LENGTH) &&
    Number.isSafeInteger(item.sentAt) && item.sentAt >= 0 && typeof item.submitted === 'boolean';
}

function validPhrase(item: PhraseItem): boolean {
  return !!item && validId(item.id) && validText(item.text, MAX_PHRASE_LENGTH);
}

function copyHistory(item: HistoryItem): HistoryItem {
  return { id: item.id, text: item.text, sentAt: item.sentAt, submitted: item.submitted };
}

function copyPhrase(item: PhraseItem): PhraseItem {
  return { id: item.id, text: item.text };
}

function decode(raw: string): LibrarySnapshot {
  let file: LibraryFile;
  try { file = JSON.parse(raw) as LibraryFile; } catch (_) { throw new Error(CORRUPT); }
  if (!file || !Number.isSafeInteger(file.version)) { throw new Error(CORRUPT); }
  if (file.version !== VERSION) { throw new Error('本地记录版本不兼容，原文件已保留。'); }
  if (!Array.isArray(file.history) || file.history.length > MAX_HISTORY ||
    !Array.isArray(file.phrases) || file.phrases.length > MAX_PHRASES) { throw new Error(CORRUPT); }
  const history: HistoryItem[] = [];
  const phrases: PhraseItem[] = [];
  const ids = new Set<string>();
  for (const item of file.history) {
    if (!validHistory(item) || ids.has(item.id)) { throw new Error(CORRUPT); }
    ids.add(item.id);
    history.push(copyHistory(item));
  }
  ids.clear();
  for (const item of file.phrases) {
    if (!validPhrase(item) || ids.has(item.id)) { throw new Error(CORRUPT); }
    ids.add(item.id);
    phrases.push(copyPhrase(item));
  }
  history.sort((left: HistoryItem, right: HistoryItem): number => right.sentAt - left.sentAt);
  return { history: history, phrases: phrases };
}

function libraryError(error: Error): Error {
  const code = (error as BusinessError).code;
  if (code === 13900025) { return new Error('手机存储空间不足，无法保存本地记录。'); }
  if (code) { return new Error('无法访问本地记录，请重试（' + String(code) + '）。'); }
  return error;
}

export class LocalLibrary {
  private directory: string;
  private path: string;

  constructor(context: common.UIAbilityContext) {
    this.directory = context.filesDir;
    this.path = this.directory + FILE_NAME;
  }

  private async read(): Promise<LibrarySnapshot> {
    let size: number;
    try {
      size = (await fileIo.stat(this.path)).size;
    } catch (error) {
      if ((error as BusinessError).code === 13900002) { return { history: [], phrases: [] }; }
      throw error as Error;
    }
    if (size <= 0 || size > MAX_FILE_BYTES) { throw new Error(CORRUPT); }
    return decode(await fileIo.readText(this.path, { length: size }));
  }

  private async write(snapshot: LibrarySnapshot): Promise<void> {
    const file: LibraryFile = { version: VERSION, history: snapshot.history, phrases: snapshot.phrases };
    const bytes = util.TextEncoder.create('utf-8').encodeInto(JSON.stringify(file));
    const temporary = this.path + '.tmp';
    let renamed = false;
    try {
      const handle = await fileIo.open(temporary, fileIo.OpenMode.WRITE_ONLY | fileIo.OpenMode.CREATE |
        fileIo.OpenMode.TRUNC);
      try {
        let offset = 0;
        while (offset < bytes.length) {
          const chunk = bytes.slice(offset, offset + 256 * 1024);
          const count = await fileIo.write(handle.fd, chunk.buffer as ArrayBuffer, { offset: offset });
          if (count < 1 || count > chunk.length) { throw new Error('本地记录写入不完整，请重试。'); }
          offset += count;
        }
        await fileIo.fsync(handle.fd);
      } finally { await fileIo.close(handle); }
      // Both paths are in filesDir on the same filesystem: readers see the entire old or new document.
      await fileIo.rename(temporary, this.path);
      renamed = true;
      const directory = await fileIo.open(this.directory, fileIo.OpenMode.READ_ONLY | fileIo.OpenMode.DIR);
      try { await fileIo.fsync(directory.fd); } finally { await fileIo.close(directory); }
    } finally {
      if (!renamed) { try { await fileIo.unlink(temporary); } catch (_) {} }
    }
  }

  private transact(change?: (snapshot: LibrarySnapshot) => boolean): Promise<LibrarySnapshot> {
    const next = operations.then(async (): Promise<LibrarySnapshot> => {
      // Keep a stable lock inode separate from the data file, which is replaced on every update.
      const lock = await fileIo.open(this.path + '.lock', fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE);
      try {
        await lock.lock(change !== undefined);
        const snapshot = await this.read();
        if (change && change(snapshot)) { await this.write(snapshot); }
        return snapshot;
      } finally {
        // Closing also releases the system file lock when an operation throws.
        await fileIo.close(lock);
      }
    }).catch((error: Error) => { throw libraryError(error); });
    operations = next.then(() => {}, () => {});
    return next;
  }

  load(): Promise<LibrarySnapshot> {
    return this.transact();
  }

  async record(item: HistoryItem): Promise<LibrarySnapshot> {
    if (!validHistory(item)) { throw new Error('发送记录内容无效。'); }
    const entry = copyHistory(item);
    return this.transact((snapshot: LibrarySnapshot): boolean => {
      const previous = snapshot.history.find((row: HistoryItem): boolean => row.id === entry.id);
      if (previous) {
        if (previous.text !== entry.text || previous.submitted !== entry.submitted) {
          throw new Error('发送记录编号已用于其他内容。');
        }
        return false;
      }
      snapshot.history.unshift(entry);
      snapshot.history.sort((left: HistoryItem, right: HistoryItem): number => right.sentAt - left.sentAt);
      if (snapshot.history.length > MAX_HISTORY) { snapshot.history.pop(); }
      return true;
    });
  }

  removeHistory(id: string): Promise<LibrarySnapshot> {
    return this.transact((snapshot: LibrarySnapshot): boolean => {
      const index = snapshot.history.findIndex((row: HistoryItem): boolean => row.id === id);
      if (index < 0) { return false; }
      snapshot.history.splice(index, 1);
      return true;
    });
  }

  async savePhrase(item: PhraseItem): Promise<LibrarySnapshot> {
    if (!validPhrase(item)) { throw new Error('常用语不能为空，最多 ' + MAX_PHRASE_LENGTH + ' 个字符。'); }
    const entry = copyPhrase(item);
    return this.transact((snapshot: LibrarySnapshot): boolean => {
      const index = snapshot.phrases.findIndex((row: PhraseItem): boolean => row.id === entry.id);
      if (index >= 0) {
        if (snapshot.phrases[index].text === entry.text) { return false; }
        snapshot.phrases[index] = entry;
      } else {
        if (snapshot.phrases.length >= MAX_PHRASES) { throw new Error('最多保存 ' + MAX_PHRASES + ' 条常用语。'); }
        snapshot.phrases.unshift(entry);
      }
      return true;
    });
  }

  removePhrase(id: string): Promise<LibrarySnapshot> {
    return this.transact((snapshot: LibrarySnapshot): boolean => {
      const index = snapshot.phrases.findIndex((row: PhraseItem): boolean => row.id === id);
      if (index < 0) { return false; }
      snapshot.phrases.splice(index, 1);
      return true;
    });
  }
}
