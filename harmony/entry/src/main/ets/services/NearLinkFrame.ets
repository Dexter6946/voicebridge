import { util } from '@kit.ArkTS';
import { isPairingCode } from './PairingCode';

const HEADER = 25;
const MAX_REQUEST = 1928192;
const MAX_REPLY = 131072;
const END = 0xC0;
const ESC = 0xDB;

export interface NearLinkReply {
  status: number;
  body: string;
}

function makeCrcTable(): Uint32Array {
  const table = new Uint32Array(256);
  for (let i = 0; i < table.length; i++) {
    let entry = i;
    for (let bit = 0; bit < 8; bit++) {
      entry = (entry >>> 1) ^ ((entry & 1) === 1 ? 0xEDB88320 : 0);
    }
    table[i] = entry;
  }
  return table;
}
const CRC = makeCrcTable();

function checksum(bytes: Uint8Array, count: number): number {
  let crc = 0xFFFFFFFF;
  for (let i = 0; i < count; i++) {
    crc = CRC[(crc ^ bytes[i]) & 255] ^ (crc >>> 8);
  }
  return (crc ^ 0xFFFFFFFF) >>> 0;
}

export function nearLinkRequestFrame(id: Uint8Array, code: string, path: string,
  payload?: string, pcm?: ArrayBuffer): Uint8Array {
  const isStatus = path === '/v1/status';
  const isAudio = path === '/v1/transcribe';
  if (!isAudio && !isStatus && path !== '/v1/dictation' && path !== '/v1/dictation/submit') {
    throw new Error('不支持此星闪请求。');
  }
  if (id.length !== 16 || !isPairingCode(code) ||
    (isAudio && (!pcm || pcm.byteLength < 2 || pcm.byteLength > 1920000 || pcm.byteLength % 2 !== 0)) ||
    (!isAudio && !!pcm) || (!isStatus && !isAudio && !payload) ||
    ((isAudio || isStatus) && payload !== undefined)) {
    throw new Error('星闪请求内容无效，请重新选择接收器或编辑草稿。');
  }
  const encoder = util.TextEncoder.create('utf-8');
  const body = pcm ? new Uint8Array(pcm) : encoder.encodeInto(payload || '');
  const head = encoder.encodeInto((isStatus ? 'GET ' : 'POST ') + path + ' HTTP/1.1\r\nHost: voice-bridge\r\n' +
    'Authorization: Bearer ' + code + '\r\nContent-Type: ' + (isAudio ? 'application/octet-stream' : 'application/json') +
    '\r\nContent-Length: ' + body.length + '\r\nConnection: close\r\n\r\n');
  const length = head.length + body.length;
  if (length > MAX_REQUEST) { throw new Error('星闪请求过长。'); }
  const raw = new Uint8Array(HEADER + length + 4);
  raw.set([86, 66, 78, 49, 81]); // VBN1, Q
  raw.set(id, 5);
  const view = new DataView(raw.buffer);
  view.setUint32(21, length, false);
  raw.set(head, HEADER);
  raw.set(body, HEADER + head.length);
  view.setUint32(HEADER + length, checksum(raw, HEADER + length), false);
  let escapedLength = raw.length + 2;
  for (let i = 0; i < raw.length; i++) {
    if (raw[i] === END || raw[i] === ESC) { escapedLength++; }
  }
  const escaped = new Uint8Array(escapedLength);
  let offset = 1;
  escaped[0] = END;
  for (let i = 0; i < raw.length; i++) {
    const value = raw[i];
    if (value === END || value === ESC) {
      escaped[offset++] = ESC;
      escaped[offset++] = value === END ? 0xDC : 0xDD;
    } else {
      escaped[offset++] = value;
    }
  }
  escaped[offset] = END;
  return escaped;
}

function httpReply(message: Uint8Array): NearLinkReply {
  let split = -1;
  for (let i = 3; i < Math.min(message.length, 8192); i++) {
    if (message[i - 3] === 13 && message[i - 2] === 10 && message[i - 1] === 13 && message[i] === 10) {
      split = i + 1;
      break;
    }
  }
  if (split === -1) { throw new Error('电脑返回了无效的星闪响应头。'); }
  const decoder = util.TextDecoder.create('utf-8', { fatal: true });
  const lines = decoder.decodeToString(message.subarray(0, split - 4)).split('\r\n');
  const status = /^HTTP\/1\.[01] ([1-5]\d\d)(?: |$)/.exec(lines[0]);
  let length = -1;
  for (let i = 1; i < lines.length; i++) {
    const part = lines[i].indexOf(':');
    if (part <= 0) { throw new Error('电脑返回了无效的星闪响应头。'); }
    const field = lines[i].slice(0, part).trim().toLowerCase();
    if (field === 'transfer-encoding') { throw new Error('星闪接收端返回了不支持的传输格式。'); }
    if (field === 'content-length') {
      const value = lines[i].slice(part + 1).trim();
      if (length !== -1 || !/^\d{1,8}$/.test(value)) { throw new Error('电脑响应长度无效。'); }
      length = Number(value);
    }
  }
  if (!status || length !== message.length - split) { throw new Error('电脑星闪响应不完整。'); }
  return { status: Number(status[1]), body: decoder.decodeToString(message.subarray(split)) };
}

export class NearLinkResponseReader {
  private id: Uint8Array;
  private raw: Uint8Array = new Uint8Array(HEADER + MAX_REPLY + 4);
  private count: number = 0;
  private collecting: boolean = false;
  private escaped: boolean = false;

  constructor(id: Uint8Array) { this.id = id; }

  append(bytes: ArrayBuffer): NearLinkReply | undefined {
    const chunk = new Uint8Array(bytes);
    for (let i = 0; i < chunk.length; i++) {
      let value = chunk[i];
      if (value === END) {
        const reply = this.collecting && !this.escaped ? this.decode() : undefined;
        this.count = 0;
        this.collecting = true;
        this.escaped = false;
        if (reply) { return reply; }
      } else if (this.collecting) {
        if (this.escaped) {
          this.escaped = false;
          if (value !== 0xDC && value !== 0xDD) { this.collecting = false; continue; }
          value = value === 0xDC ? END : ESC;
        } else if (value === ESC) {
          this.escaped = true;
          continue;
        }
        if (this.count === this.raw.length) { this.collecting = false; continue; }
        this.raw[this.count++] = value;
      }
    }
    return undefined;
  }

  private decode(): NearLinkReply | undefined {
    if (this.count < HEADER + 4 || this.raw[0] !== 86 || this.raw[1] !== 66 || this.raw[2] !== 78 ||
      this.raw[3] !== 49 || this.raw[4] !== 82) { return undefined; }
    for (let i = 0; i < 16; i++) {
      if (this.raw[i + 5] !== this.id[i]) { return undefined; }
    }
    const view = new DataView(this.raw.buffer);
    const length = view.getUint32(21, false);
    if (this.count !== HEADER + length + 4 || checksum(this.raw, this.count - 4) !==
      view.getUint32(this.count - 4, false)) {
      throw new Error('星闪响应校验失败，请核对电脑端后重试。');
    }
    return httpReply(this.raw.subarray(HEADER, HEADER + length));
  }
}
