import { deviceInfo } from '@kit.BasicServicesKit';
import type { NearLinkReply } from './NearLinkFrame';

export interface NearLinkPeer {
  id: string;
  name: string;
}

export async function getNearLinkState(): Promise<void> {
  if (deviceInfo.productModel.trim().toLowerCase() === 'emulator') {
    throw new Error('模拟器没有星闪无线电，请在支持星闪的真机上连接。');
  }
  if (deviceInfo.sdkApiVersion < 18 || !canIUse('SystemCapability.Communication.NearLink.Core')) {
    throw new Error('当前设备不支持应用所需的星闪连接与链路加密。');
  }
  // Loading the native Kit only after checking its API keeps Wi-Fi available on API 12.
  const native = await import('./NearLinkNative').catch(() => {
    throw new Error('当前系统没有可用的星闪服务。');
  });
  native.checkRadioState();
}

let scanning: Promise<NearLinkPeer[]> | undefined;

async function scanOnce(): Promise<NearLinkPeer[]> {
  await getNearLinkState();
  const native = await import('./NearLinkNative');
  return native.scanBridges();
}

export async function scanNearLinkReceivers(): Promise<NearLinkPeer[]> {
  if (!scanning) {
    scanning = scanOnce().finally(() => { scanning = undefined; });
  }
  return scanning;
}

let channel: Promise<void> = Promise.resolve();

export function nearLinkRequest(peer: string, code: string, path: string,
  payload?: string, pcm?: ArrayBuffer): Promise<NearLinkReply> {
  const result = channel.then(async (): Promise<NearLinkReply> => {
    await getNearLinkState();
    const native = await import('./NearLinkNative');
    return native.exchange(peer, code, path, payload, pcm);
  });
  channel = result.then(() => {}, () => {});
  return result;
}
