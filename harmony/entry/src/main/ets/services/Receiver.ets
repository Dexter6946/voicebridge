import { http } from '@kit.NetworkKit';
import { bluetoothRequest, BluetoothReply } from './BluetoothReceiver';
import { nearLinkRequest } from './NearLinkReceiver';
import { pairingCode } from './PairingCode';

export interface Pairing {
  address: string;
  code: string;
  bluetoothPeer?: string;
  nearLinkPeer?: string;
}

interface Dictation {
  id: string;
  text: string;
}

interface ReceiverReply {
  ok: boolean;
  error?: string;
  text?: string;
  supportsSubmit?: boolean;
  submitted?: boolean;
}

export function bluetoothPairing(peer: string, code: string): Pairing {
  if (!peer) {
    throw new Error('请先选择已配对的电脑。');
  }
  return { address: 'bluetooth:' + peer, code: pairingCode(code), bluetoothPeer: peer };
}

export function nearLinkPairing(peer: string, code: string): Pairing {
  const address = peer.trim().toUpperCase();
  if (!/^([0-9A-F]{2}:){5}[0-9A-F]{2}$/.test(address)) {
    throw new Error('请先扫描并选择电脑的星闪接收器。');
  }
  return { address: 'nearlink:' + address, code: pairingCode(code), nearLinkPeer: address };
}

export function pairingFromInput(address: string, code: string): Pairing {
  const raw = address.trim().replace(/^http:\/\//i, '').replace(/\/$/, '');
  const match = /^(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})(?::(\d{1,5}))?$/.exec(raw);
  if (!match || match[1].split('.').some((part: string) => Number(part) > 255 || String(Number(part)) !== part)) {
    throw new Error('请填写电脑接收端显示的 IPv4 地址，可带端口。');
  }
  const octets = match[1].split('.').map((part: string) => Number(part));
  const local = octets[0] === 10 || octets[0] === 127 ||
    (octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31) ||
    (octets[0] === 192 && octets[1] === 168) || (octets[0] === 169 && octets[1] === 254);
  if (!local) {
    throw new Error('请使用电脑在本地网络中的 IPv4 地址。');
  }
  const port = match[2] ? Number(match[2]) : 43821;
  if (port < 1 || port > 65535) {
    throw new Error('端口应在 1 到 65535 之间。');
  }
  return { address: match[1] + ':' + port, code: pairingCode(code) };
}

export class ReceiverError extends Error {
  status: number;

  constructor(message: string, status: number = 0) {
    super(message);
    this.status = status;
  }
}

async function wifiRequest(pair: Pairing, path: string, payload?: string, pcm?: ArrayBuffer): Promise<BluetoothReply> {
  const client = http.createHttp();
  const options: http.HttpRequestOptions = {
    method: payload || pcm ? http.RequestMethod.POST : http.RequestMethod.GET,
    header: { 'Authorization': 'Bearer ' + pair.code, 'Content-Type': pcm ? 'application/octet-stream' : 'application/json' },
    expectDataType: http.HttpDataType.STRING,
    usingCache: false,
    usingProxy: false,
    connectTimeout: 4000,
    readTimeout: pcm ? 70000 : 7000,
    maxRedirects: 0
  };
  if (pcm) {
    options.extraData = pcm;
  } else if (payload) {
    options.extraData = payload;
  }
  let response: http.HttpResponse;
  try {
    response = await client.request('http://' + pair.address + path, options);
  } catch (_) {
    throw new ReceiverError('电脑未应答。请检查同一 Wi-Fi、接收端地址和 Windows 防火墙。');
  } finally {
    client.destroy();
  }
  return { status: response.responseCode, body: response.result as string };
}

async function request(pair: Pairing, path: string, payload?: Dictation, pcm?: ArrayBuffer): Promise<ReceiverReply> {
  const body = payload ? JSON.stringify(payload) : undefined;
  const response = pair.nearLinkPeer ? await nearLinkRequest(pair.nearLinkPeer, pair.code, path, body, pcm) :
    pair.bluetoothPeer ? await bluetoothRequest(pair.bluetoothPeer, pair.code, path, body, pcm) :
    await wifiRequest(pair, path, body, pcm);
  let reply: ReceiverReply;
  try {
    reply = JSON.parse(response.body) as ReceiverReply;
    if (!reply || typeof reply.ok !== 'boolean') {
      throw new Error('invalid reply');
    }
  } catch (_) {
    throw new ReceiverError('所选电脑未返回语音投递接收端的有效响应。');
  }
  if (response.status !== 200 || !reply.ok) {
    const message = typeof reply.error === 'string' ? reply.error : '电脑接收失败，请重试。';
    throw new ReceiverError(message, response.status);
  }
  return reply;
}

export async function checkReceiver(pair: Pairing): Promise<boolean> {
  const reply = await request(pair, '/v1/status');
  return reply.supportsSubmit === true;
}

export async function sendDictation(pair: Pairing, id: string, text: string, submit: boolean = false): Promise<void> {
  if (!submit) {
    await request(pair, '/v1/dictation', { id: id, text: text });
    return;
  }
  // Older receivers ignore unknown JSON fields. A separate route guarantees
  // they reject this action without writing a draft or reporting a false success.
  let reply: ReceiverReply;
  try {
    reply = await request(pair, '/v1/dictation/submit', { id: id, text: text });
  } catch (error) {
    if ((error as ReceiverError).status === 404) {
      throw new ReceiverError('请更新电脑接收端至 0.1.4 或更高版本，再提交草稿。', 404);
    }
    throw error as Error;
  }
  if (reply.submitted !== true) {
    throw new ReceiverError('未收到电脑的提交确认，请先核对 Agent 聊天窗口。');
  }
}

export async function transcribeOnComputer(pair: Pairing, pcm: ArrayBuffer): Promise<string> {
  const reply = await request(pair, '/v1/transcribe', undefined, pcm);
  if (typeof reply.text !== 'string') {
    throw new ReceiverError('接收端未返回识别文字，请更新电脑接收端。');
  }
  return reply.text.trim();
}
