import { access, connection, constant, socket } from '@kit.ConnectivityKit';
import { util } from '@kit.ArkTS';
import { BusinessError, deviceInfo } from '@kit.BasicServicesKit';
import { isPairingCode } from './PairingCode';

export interface BluetoothPeer {
  id: string;
  name: string;
}

export interface BluetoothReply {
  status: number;
  body: string;
}

const SERVICE_UUID = '27af60aa-a4ea-44ac-9819-f7e554bdec7c';
const PEER_ID = /^([0-9a-f]{2}:){5}[0-9a-f]{2}$/i;
const HEADER_LIMIT = 8192;
const RESPONSE_LIMIT = 128 * 1024;
const CHUNK_BYTES = 8192;

function bluetoothError(error: BusinessError, fallback: string): Error {
  switch (error.code) {
    case 201: return new Error('请在系统设置的应用权限中允许访问蓝牙。');
    case 801: return new Error('当前设备不支持经典蓝牙串口通信。');
    case 2900001: return new Error('系统蓝牙服务未就绪，请稍后刷新。');
    case 2900003: return new Error('蓝牙已关闭，请在系统设置中打开蓝牙。');
    case 2900004: return new Error('所选设备没有可用的经典蓝牙串口服务。');
    default: return new Error(fallback);
  }
}

function requireClassicBluetooth(): void {
  if (deviceInfo.productModel.trim().toLowerCase() === 'emulator') {
    throw new Error('鸿蒙模拟器不支持蓝牙通信，请在真机配对电脑后使用。');
  }
  if (!canIUse('SystemCapability.Communication.Bluetooth.Core')) {
    throw new Error('当前设备没有可用的蓝牙硬件。');
  }
  let supported = true;
  let state = access.BluetoothState.STATE_OFF;
  try {
    if (deviceInfo.sdkApiVersion >= 26) {
      supported = access.isBluetoothSupported();
    }
    if (supported) {
      state = access.getState();
    }
  } catch (error) {
    throw bluetoothError(error as BusinessError, '无法读取蓝牙状态，请检查系统蓝牙设置。');
  }
  if (!supported) {
    throw new Error('当前设备没有可用的蓝牙硬件。');
  }
  if (state !== access.BluetoothState.STATE_ON) {
    throw new Error('请在系统设置中打开蓝牙，等待经典蓝牙就绪后重试。');
  }
}

function checkAdapterError(error: BusinessError): void {
  if (error.code === 201 || error.code === 2900001 || error.code === 2900003) { throw error as Error; }
}

function computerCandidate(id: string, verifiedPeerId: string): boolean {
  let major: number = constant.MajorClass.MAJOR_UNCATEGORIZED;
  try {
    const device = connection.getRemoteDeviceClass(id);
    // Some radios provide only the minor class or the full Bluetooth Class of Device.
    for (const reported of [device.majorClass, device.majorMinorClass, device.classOfDevice]) {
      const value = reported & 0x1F00;
      if (value !== constant.MajorClass.MAJOR_MISC && value !== constant.MajorClass.MAJOR_UNCATEGORIZED) {
        major = value;
        break;
      }
    }
  } catch (error) {
    checkAdapterError(error as BusinessError);
  }
  if (major !== constant.MajorClass.MAJOR_COMPUTER &&
    !(major === constant.MajorClass.MAJOR_UNCATEGORIZED && id.toUpperCase() === verifiedPeerId.toUpperCase())) {
    return false;
  }
  if (deviceInfo.sdkApiVersion >= 20) {
    try {
      if (connection.getRemoteDeviceTransport(id) === connection.BluetoothTransport.TRANSPORT_LE) { return false; }
    } catch (error) {
      checkAdapterError(error as BusinessError);
    }
  }
  return true;
}

export async function listPairedComputers(verifiedPeerId: string = ''): Promise<BluetoothPeer[]> {
  requireClassicBluetooth();
  try {
    return connection.getPairedDevices()
      .filter((id: string) => computerCandidate(id, verifiedPeerId))
      .map((id: string): BluetoothPeer => {
        let name = '';
        try {
          name = connection.getRemoteDeviceName(id);
        } catch (error) {
          checkAdapterError(error as BusinessError);
        }
        return { id: id, name: name || '电脑 ' + id.slice(-5) };
      });
  } catch (error) {
    throw bluetoothError(error as BusinessError, '无法列出已配对设备，请先在系统蓝牙设置中配对电脑。');
  }
}

function closeQuietly(id: number): void {
  try { socket.sppCloseClientSocket(id); } catch (_) {}
}

function connect(peerId: string): Promise<number> {
  return new Promise<number>((resolve, reject) => {
    let expired = false;
    const timer = setTimeout(() => {
      expired = true;
      reject(new Error('连接电脑蓝牙超时，请检查配对状态与电脑接收端。'));
    }, 15000);
    try {
      socket.sppConnect(peerId, { uuid: SERVICE_UUID, secure: true, type: socket.SppType.SPP_RFCOMM },
        (error: BusinessError, id: number) => {
          clearTimeout(timer);
          if (expired) {
            if (!error && id >= 0) {
              closeQuietly(id);
            }
            return;
          }
          if (error) {
            reject(bluetoothError(error, '无法连接蓝牙服务，请打开电脑接收端，并确认已在系统设置中配对。'));
          } else if (id >= 0) {
            resolve(id);
          } else {
            reject(new Error('蓝牙服务没有返回有效的连接。'));
          }
        });
    } catch (error) {
      clearTimeout(timer);
      reject(bluetoothError(error as BusinessError, '无法发起蓝牙连接，请检查设备及配对状态。'));
    }
  });
}

/** Decode only complete byte ranges; UTF-8 code points and CRLF can cross any RFCOMM packet boundary. */
class ResponseReader {
  private head: Uint8Array = new Uint8Array(HEADER_LIMIT);
  private headCount: number = 0;
  private content?: Uint8Array;
  private contentCount: number = 0;
  private status: number = 0;

  append(buffer: ArrayBuffer): BluetoothReply | undefined {
    const bytes = new Uint8Array(buffer);
    if (!bytes.length) {
      throw new Error('电脑已断开蓝牙连接。');
    }
    let offset = 0;
    while (!this.content && offset < bytes.length) {
      if (this.headCount === HEADER_LIMIT) {
        throw new Error('电脑返回的响应头超过限制。');
      }
      this.head[this.headCount++] = bytes[offset++];
      const end = this.headCount;
      if (end >= 4 && this.head[end - 4] === 13 && this.head[end - 3] === 10 &&
        this.head[end - 2] === 13 && this.head[end - 1] === 10) {
        this.readHeader();
      }
    }
    if (!this.content) {
      return undefined;
    }
    if (this.contentCount + bytes.length - offset > this.content.length) {
      throw new Error('电脑返回的蓝牙响应长度不一致。');
    }
    this.content.set(bytes.subarray(offset), this.contentCount);
    this.contentCount += bytes.length - offset;
    if (this.contentCount < this.content.length) {
      return undefined;
    }
    const body = util.TextDecoder.create('utf-8', { fatal: true }).decodeToString(this.content);
    return { status: this.status, body: body };
  }

  private readHeader(): void {
    const header = util.TextDecoder.create('utf-8').decodeToString(this.head.subarray(0, this.headCount - 4));
    const lines = header.split('\r\n');
    const status = /^HTTP\/1\.[01] ([1-5]\d\d)(?: |$)/.exec(lines[0]);
    let size = -1;
    for (let i = 1; i < lines.length; i++) {
      const split = lines[i].indexOf(':');
      if (split < 1) {
        throw new Error('电脑返回了无效的蓝牙响应头。');
      }
      const field = lines[i].slice(0, split).trim().toLowerCase();
      if (field === 'content-length') {
        const raw = lines[i].slice(split + 1).trim();
        if (size >= 0 || !/^\d{1,8}$/.test(raw)) {
          throw new Error('电脑返回了无效的响应长度。');
        }
        size = Number(raw);
      } else if (field === 'transfer-encoding') {
        throw new Error('当前接收端返回了不支持的蓝牙传输格式。');
      }
    }
    if (!status || size < 0 || size > RESPONSE_LIMIT) {
      throw new Error('电脑未返回有效的语音投递响应。');
    }
    this.status = Number(status[1]);
    this.content = new Uint8Array(size);
  }
}

async function writeFrame(id: number, frame: ArrayBuffer): Promise<void> {
  if (deviceInfo.sdkApiVersion >= 18) {
    await socket.sppWriteAsync(id, frame);
  } else {
    socket.sppWrite(id, frame);
    // Let older synchronous transports process callbacks between successive pieces.
    await new Promise<void>((resolve) => { setTimeout(resolve, 0); });
  }
}

function exchange(id: number, head: Uint8Array, data: Uint8Array, responseMs: number): Promise<BluetoothReply> {
  return new Promise<BluetoothReply>((resolve, reject) => {
    const reader = new ResponseReader();
    let done = false;
    let timer = -1;
    let listening = false;
    const cleanup = (): void => {
      done = true;
      clearTimeout(timer);
      if (listening) {
        try { socket.off('sppRead', id, onData); } catch (_) {}
      }
    };
    const onData = (bytes: ArrayBuffer): void => {
      if (done) {
        return;
      }
      try {
        const reply = reader.append(bytes);
        if (reply) {
          cleanup();
          resolve(reply);
        }
      } catch (error) {
        cleanup();
        reject(error as Error);
      }
    };
    const deadline = (ms: number): void => {
      clearTimeout(timer);
      timer = setTimeout(() => {
        cleanup();
        reject(new Error('电脑蓝牙响应超时，请检查距离和接收端状态。'));
      }, ms);
    };
    const writeRequest = async (): Promise<void> => {
      deadline(20000);
      await writeFrame(id, head.slice().buffer as ArrayBuffer);
      for (let offset = 0; !done && offset < data.byteLength; offset += CHUNK_BYTES) {
        deadline(20000);
        const chunk = data.slice(offset, Math.min(offset + CHUNK_BYTES, data.byteLength));
        await writeFrame(id, chunk.buffer as ArrayBuffer);
      }
      if (!done) {
        deadline(responseMs);
      }
    };
    try {
      socket.on('sppRead', id, onData);
      listening = true;
      writeRequest().catch((error: BusinessError) => {
        if (!done) {
          cleanup();
          reject(bluetoothError(error, '向电脑写入蓝牙数据失败，请检查连接后重试。'));
        }
      });
    } catch (error) {
      cleanup();
      reject(bluetoothError(error as BusinessError, '无法通过蓝牙读取电脑响应。'));
    }
  });
}

export async function bluetoothRequest(peerId: string, code: string, path: string,
  payload?: string, pcm?: ArrayBuffer): Promise<BluetoothReply> {
  requireClassicBluetooth();
  if (!PEER_ID.test(peerId) || !isPairingCode(code)) {
    throw new Error('蓝牙设备或配对码无效，请重新选择电脑。');
  }
  const pcmRequest = path === '/v1/transcribe';
  const get = path === '/v1/status';
  if (!get && !pcmRequest && path !== '/v1/dictation' && path !== '/v1/dictation/submit') {
    throw new Error('不支持此蓝牙请求。');
  }
  if ((pcmRequest && (!pcm || pcm.byteLength === 0 || pcm.byteLength > 1920000 || pcm.byteLength % 2 !== 0)) ||
    (!pcmRequest && !!pcm) || (!get && !pcmRequest && !payload) || ((get || pcmRequest) && payload !== undefined)) {
    throw new Error('蓝牙请求的数据无效，请重新听写或编辑草稿。');
  }
  const encoder = util.TextEncoder.create('utf-8');
  const data = pcm ? new Uint8Array(pcm) : encoder.encodeInto(payload || '');
  const method = get ? 'GET' : 'POST';
  const type = pcmRequest ? 'application/octet-stream' : 'application/json';
  const head = encoder.encodeInto(method + ' ' + path + ' HTTP/1.1\r\nHost: voice-bridge\r\n' +
    'Authorization: Bearer ' + code + '\r\nContent-Type: ' + type + '\r\nContent-Length: ' +
    data.byteLength + '\r\nConnection: close\r\n\r\n');
  const id = await connect(peerId);
  try {
    return await exchange(id, head, data, pcmRequest ? 70000 : 10000);
  } finally {
    closeQuietly(id);
  }
}
