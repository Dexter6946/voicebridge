import { util } from '@kit.ArkTS';
import { BusinessError, deviceInfo } from '@kit.BasicServicesKit';
import { constant, manager, remoteDevice, scan, ssap } from '@kit.NearLinkKit';
import { nearLinkRequestFrame, NearLinkReply, NearLinkResponseReader } from './NearLinkFrame';
import type { NearLinkPeer } from './NearLinkReceiver';

const BRIDGE_NAME = 'VoiceBridge';
const SERVICE = '7236C029-4133-48EE-ABAB-385EBD8C79E8';
const PROPERTY = '3B57783F-868E-4528-8C58-D0113C73BEE3';
const ADDRESS = /^([0-9A-F]{2}:){5}[0-9A-F]{2}$/;
const NO_ENCRYPTION = '星闪链路尚未加密，请在手机上完成与接收器的配对后重试。';

function explain(error: Error, label: string): Error {
  const code = (error as BusinessError).code;
  switch (code) {
    case 201: return new Error('请在应用权限中允许访问星闪，再重新连接。');
    case 801: return new Error('当前设备不支持所需的星闪功能。');
    case 1009700003: return new Error('请在系统“星闪和蓝牙”设置中打开星闪。');
    default: return code ? new Error(label + '失败（' + code + '）。') : error;
  }
}

export function checkRadioState(): void {
  try {
    if (deviceInfo.sdkApiVersion >= 23 && !manager.isNearLinkSupported()) {
      throw new Error('当前手机没有可用的星闪无线电。');
    }
    if (manager.getState() !== manager.NearlinkState.STATE_ON) {
      throw new Error('请在系统设置中打开星闪，再扫描电脑接收器。');
    }
  } catch (error) { throw explain(error as Error, '读取星闪状态'); }
}

function delay(ms: number): Promise<void> {
  return new Promise<void>((resolve) => { setTimeout(resolve, ms); });
}

async function bounded<T>(operation: Promise<T>, ms: number, message: string): Promise<T> {
  let timer = -1;
  try {
    return await Promise.race<T>([operation, new Promise<T>((_, reject) => {
      timer = setTimeout(() => reject(new Error(message)), ms);
    })]);
  } finally {
    clearTimeout(timer);
  }
}

export async function scanBridges(): Promise<NearLinkPeer[]> {
  const peers: Map<string, NearLinkPeer> = new Map();
  let active = true;
  const found = (reports: scan.ScanResults[]): void => {
    if (!active) { return; }
    for (const report of reports) {
      const address = report.address.toUpperCase();
      if (report.deviceName === BRIDGE_NAME && ADDRESS.test(address)) {
        peers.set(address, { id: address, name: report.deviceName });
      }
    }
  };
  // The API returns only the paired devices' current, app-scoped NearLink addresses.
  try {
    for (const address of manager.getPairedDevices()) {
      const id = address.toUpperCase();
      if (!ADDRESS.test(id)) { continue; }
      try {
        if (remoteDevice.createRemoteDevice(id).getDeviceName() === BRIDGE_NAME) {
          peers.set(id, { id: id, name: BRIDGE_NAME });
        }
      } catch (_) {}
    }
    scan.on('deviceFound', found);
    await bounded(scan.startScan([{ deviceName: BRIDGE_NAME }],
      { scanMode: scan.ScanMode.SCAN_MODE_BALANCED, duration: 10 }), 4000, '启动星闪扫描超时。');
    await delay(5500);
    checkRadioState();
    return Array.from(peers.values());
  } catch (error) {
    throw explain(error as Error, '扫描星闪接收器');
  } finally {
    active = false;
    try { scan.off('deviceFound', found); } catch (_) {}
    try { await bounded(scan.stopScan(), 2000, '停止扫描超时。'); } catch (_) {}
  }
}

function bridgeProperty(services: ssap.Service[]): ssap.Property {
  const service = services.find((item: ssap.Service) => item.serviceUuid.toUpperCase() === SERVICE);
  const property = service?.properties.find((item: ssap.Property) =>
    item.serviceUuid.toUpperCase() === SERVICE && item.propertyUuid.toUpperCase() === PROPERTY);
  if (!property) { throw new Error('所选设备没有语音投递的星闪服务，请检查接收器固件。'); }
  const needed = ssap.Operation.WRITE_WITH_RESPONSE | ssap.Operation.NOTIFY;
  if ((property.operation !== undefined && (property.operation & needed) !== needed) ||
    (property.descriptors !== undefined && !property.descriptors.some((item: ssap.PropertyDescriptor) =>
      item.descriptorType === ssap.PropertyDescriptorType.CLIENT_PROPERTY_CONFIG))) {
    throw new Error('接收器固件未提供有响应写入和通知，请更新语音投递桥接固件。');
  }
  return property;
}

class BridgeSession {
  private device: remoteDevice.RemoteDevice;
  private client: ssap.Client;
  private id: Uint8Array = util.generateRandomBinaryUUID();
  private reader: NearLinkResponseReader = new NearLinkResponseReader(this.id);
  private connected: boolean = false;
  private secured: boolean = false;
  private failure?: Error;
  private mtu: number = 22;
  private reply?: NearLinkReply;
  private wake?: () => void;
  private signal: Promise<void> = new Promise<void>((resolve) => { this.wake = resolve; });
  private address: string;

  constructor(address: string) {
    this.address = address;
    this.device = remoteDevice.createRemoteDevice(address);
    this.client = ssap.createClient(address);
  }

  private abort(message: string): void {
    this.failure = new Error(message);
    this.wake?.();
  }

  private check(): void {
    if (this.failure) { throw this.failure; }
    if (this.secured && this.device.getAcbState() !== constant.AcbState.ENCRYPTED) {
      throw new Error(NO_ENCRYPTION);
    }
  }

  private onConnection = (event: ssap.ConnectionChangeState): void => {
    if (event.address.toUpperCase() !== this.address) { return; }
    if (event.state === constant.ConnectionState.STATE_CONNECTED) { this.connected = true; }
    if (event.state === constant.ConnectionState.STATE_DISCONNECTED) { this.abort('星闪接收器已断开连接。'); }
  };

  private onSecurity = (event: manager.AcbStateParam): void => {
    if (event.address.toUpperCase() === this.address && this.secured && event.state !== constant.AcbState.ENCRYPTED) {
      this.abort(NO_ENCRYPTION);
    }
  };

  private onPair = (event: manager.PairingStateParam): void => {
    if (event.address.toUpperCase() === this.address && event.state === constant.PairingState.PAIRING_STATE_NONE &&
      event.preState === constant.PairingState.PAIRING_STATE_PAIRING) {
      this.abort('星闪配对未完成，请重新连接并确认手机上的配对提示。');
    }
  };

  private onMtu = (mtu: number): void => {
    if (mtu >= 22 && mtu <= 512) { this.mtu = mtu; }
  };

  private onData = (property: ssap.Property): void => {
    if (this.failure || this.reply || !this.secured || property.serviceUuid.toUpperCase() !== SERVICE ||
      property.propertyUuid.toUpperCase() !== PROPERTY) { return; }
    try {
      this.check();
      this.reply = this.reader.append(property.value);
      if (this.reply) { this.wake?.(); }
    } catch (error) { this.abort((error as Error).message); }
  };

  private async until(predicate: () => boolean, timeout: number, message: string): Promise<void> {
    const end = Date.now() + timeout;
    while (true) {
      this.check();
      if (predicate()) { return; }
      if (Date.now() >= end) { throw new Error(message); }
      await delay(100);
    }
  }

  private async secure(): Promise<void> {
    await bounded(this.client.connect(), 15000, '未能连接星闪接收器，请重新扫描。');
    await this.until(() => this.connected, 12000, '连接星闪接收器超时。');
    if (this.device.getPairingState() === constant.PairingState.PAIRING_STATE_NONE) {
      await bounded(this.device.startPairing(), 45000, '配对超时，请确认手机上的星闪配对提示。');
    }
    await this.until(() => this.device.getPairingState() === constant.PairingState.PAIRING_STATE_PAIRED,
      45000, '请先在手机上完成星闪接收器配对。');
    await this.until(() => this.device.getAcbState() === constant.AcbState.ENCRYPTED, 12000, NO_ENCRYPTION);
    this.secured = true;
  }

  async run(code: string, path: string, payload?: string, pcm?: ArrayBuffer): Promise<NearLinkReply> {
    try {
      const frame = nearLinkRequestFrame(this.id, code, path, payload, pcm);
      this.client.on('connectionStateChange', this.onConnection);
      this.client.on('mtuChange', this.onMtu);
      manager.on('acbStateChange', this.onSecurity);
      manager.on('pairingStateChange', this.onPair);
      await this.secure();
      // Exchange MTU before service discovery; keep the 22-byte SLE minimum until the negotiated event.
      await bounded(this.client.requestMtuSize(512), 4000, '协商星闪 MTU 超时。').catch(() => {});
      this.check();
      const property = bridgeProperty(await bounded(this.client.getServices(), 10000, '读取星闪服务超时。'));
      this.client.on('propertyChange', this.onData);
      await bounded(this.client.setPropertyNotification(property, true), 10000, '订阅电脑星闪回执超时。');
      const end = Date.now() + 690000;
      let offset = 0;
      while (offset < frame.length) {
        this.check();
        if (Date.now() >= end) { throw new Error('星闪串口发送超时。'); }
        const started = Date.now();
        const chunk = frame.slice(offset, offset + this.mtu - 8);
        property.value = chunk.buffer as ArrayBuffer;
        await bounded(this.client.writeProperty(property, ssap.PropertyWriteType.WRITE), 10000,
          '星闪接收器未确认写入，请检查电脑与桥接板。');
        offset += chunk.length;
        // UART1 is 115200 8N1. Pace bytes that were actually escaped and transmitted.
        const pause = Math.ceil(chunk.length / 10.5) - (Date.now() - started);
        if (pause > 0 && offset < frame.length) { await delay(pause); }
      }
      await bounded(this.signal, pcm ? 75000 : 20000, '未收到电脑的星闪回执，请检查电脑接收端和串口选择。');
      if (this.reply) { return this.reply; }
      this.check();
      throw new Error('电脑未返回有效的星闪回执。');
    } finally {
      this.secured = false;
      try { this.client.off('propertyChange', this.onData); } catch (_) {}
      try { this.client.off('connectionStateChange', this.onConnection); } catch (_) {}
      try { this.client.off('mtuChange', this.onMtu); } catch (_) {}
      try { manager.off('pairingStateChange', this.onPair); } catch (_) {}
      try { manager.off('acbStateChange', this.onSecurity); } catch (_) {}
      try { await bounded(this.client.disconnect(), 2000, '断开星闪连接超时。'); } catch (_) {}
      try { this.client.close(); } catch (_) {}
    }
  }
}

export async function exchange(address: string, code: string, path: string,
  payload?: string, pcm?: ArrayBuffer): Promise<NearLinkReply> {
  const id = address.toUpperCase();
  if (!ADDRESS.test(id)) { throw new Error('星闪接收器地址无效，请重新扫描。'); }
  try {
    return await new BridgeSession(id).run(code, path, payload, pcm);
  } catch (error) { throw explain(error as Error, '与星闪接收器通信'); }
}
