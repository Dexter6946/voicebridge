import { abilityAccessCtrl, common } from '@kit.AbilityKit';
import type floatingBall from '@ohos.window.floatingBall';
import { BusinessError, deviceInfo } from '@kit.BasicServicesKit';
import { image } from '@kit.ImageKit';

const PERMISSION_MESSAGE = '当前安装包未获系统闪控球授权。你仍可在应用内或智慧多窗中听写。';
const UNSUPPORTED_MESSAGE = '当前设备不支持系统闪控球，可在应用内或智慧多窗中听写。';

interface BallSession {
  controller?: floatingBall.FloatingBallController;
  icon?: image.PixelMap;
  template?: floatingBall.FloatingBallTemplate;
  recording: boolean;
  update: Promise<void>;
  tapped: boolean;
  started: boolean;
  stopping?: Promise<void>;
  cancelStart?: () => void;
  click: () => void;
  stateChange?: (state: floatingBall.FloatingBallState) => void;
  onStopped: () => void;
}

function explain(error: Error, operation: string): Error {
  const code = (error as BusinessError).code;
  switch (code) {
    case 201: return new Error(PERMISSION_MESSAGE);
    case 801: return new Error(UNSUPPORTED_MESSAGE);
    case 1300020: return new Error('系统未能创建闪控球，请回到语音投递主界面再试。');
    case 1300021:
    case 1300034: return new Error('已有其他悬浮窗口，请先关闭后再试。');
    case 1300025: return new Error('当前窗口状态无法执行此操作，请回到语音投递主界面重试。');
    case 1300026: return new Error('未能恢复语音投递主窗口，请重新点一下闪控球。');
    default: return code ? new Error(operation + '失败（' + code + '）。') : error;
  }
}

async function loadIcon(context: common.UIAbilityContext): Promise<image.PixelMap> {
  const media = await context.resourceManager.getMediaContent($r('app.media.dictation_ball_mic').id);
  const source = image.createImageSource(media.buffer.slice(media.byteOffset, media.byteOffset + media.byteLength));
  try {
    return await source.createPixelMap({
      desiredSize: { width: 128, height: 128 },
      desiredPixelFormat: image.PixelMapFormat.RGBA_8888
    });
  } finally {
    await source.release().catch(() => {});
  }
}

async function bounded(operation: Promise<void>, message: string): Promise<void> {
  let timer = -1;
  try {
    await Promise.race<void>([operation, new Promise<void>((_, reject) => {
      timer = setTimeout(() => reject(new Error(message)), 10000);
    })]);
  } finally {
    clearTimeout(timer);
  }
}

export class DictationBall {
  private active?: BallSession;
  private idleTint: string = '#DAECF7';

  async start(context: common.UIAbilityContext, onTap: () => void, onStopped: () => void): Promise<void> {
    if (this.active) {
      throw new Error('闪控球已开启或正在启动。');
    }
    if (deviceInfo.sdkApiVersion < 20 || !canIUse('SystemCapability.Window.SessionManager')) {
      throw new Error(UNSUPPORTED_MESSAGE);
    }
    const session: BallSession = {
      tapped: false,
      started: false,
      recording: false,
      update: Promise.resolve(),
      click: () => {
        if (this.active === session && !session.stopping) {
          session.tapped = true;
          onTap();
        }
      },
      onStopped: onStopped
    };
    this.active = session;
    const cancelled = new Promise<void>((_, reject) => {
      session.cancelStart = () => reject(new Error('闪控球启动已取消。'));
    });
    try {
      await bounded(Promise.race<void>([this.open(context, session), cancelled]), '启动闪控球超时，请重试。');
    } catch (error) {
      if (this.active === session) {
        this.release(session, false);
        this.stopQuietly(session.controller);
      }
      throw explain(error as Error, '启动闪控球');
    } finally {
      session.cancelStart = undefined;
    }
  }

  private async open(context: common.UIAbilityContext, session: BallSession): Promise<void> {
    const ballModule = await import('@ohos.window.floatingBall').catch(() => {
      throw new Error(UNSUPPORTED_MESSAGE);
    });
    if (this.active !== session) {
      return;
    }
    let supported = false;
    try {
      supported = ballModule.default.isFloatingBallEnabled();
    } catch (_) {
      throw new Error(UNSUPPORTED_MESSAGE);
    }
    if (!supported) {
      throw new Error(UNSUPPORTED_MESSAGE);
    }
    let granted = false;
    try {
      granted = abilityAccessCtrl.createAtManager().checkAccessTokenSync(
        context.applicationInfo.accessTokenId, 'ohos.permission.USE_FLOAT_BALL') ===
        abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED;
    } catch (_) {
      throw new Error('系统未能核验闪控球授权，请重新打开语音投递后重试。');
    }
    if (!granted) {
      throw new Error(PERMISSION_MESSAGE);
    }
    const icon = await loadIcon(context);
    if (this.active !== session) {
      await icon.release();
      return;
    }
    session.icon = icon;
    const controller = await ballModule.default.create({ context: context });
    if (this.active !== session) {
      this.stopQuietly(controller);
      return;
    }
    session.controller = controller;
    session.stateChange = (state: floatingBall.FloatingBallState) => {
      if (state === ballModule.default.FloatingBallState.STOPPED) {
        this.release(session, true);
      }
    };
    controller.on('stateChange', session.stateChange);
    controller.on('click', session.click);
    session.template = ballModule.default.FloatingBallTemplate.STATIC;
    const initialTint = this.idleTint;
    await controller.startFloatingBall({
      template: session.template,
      title: '听',
      backgroundColor: initialTint,
      icon: icon
    });
    if (this.active !== session) {
      // A cancelled or timed-out start can still be acknowledged by the window manager later.
      this.stopQuietly(controller);
      return;
    }
    session.started = true;
    if (this.idleTint !== initialTint) { this.updateAppearance(session); }
  }

  async restore(context: common.UIAbilityContext): Promise<void> {
    const session = this.active;
    if (!session || !session.controller || !session.tapped || session.stopping) {
      throw new Error('请先点击闪控球，再恢复听写窗口。');
    }
    session.tapped = false;
    try {
      await bounded(session.controller.restoreMainWindow({
        bundleName: context.abilityInfo.bundleName,
        moduleName: context.abilityInfo.moduleName,
        abilityName: context.abilityInfo.name
      }), '恢复窗口超时，请重新点击闪控球。');
    } catch (error) {
      throw explain(error as Error, '恢复听写窗口');
    }
  }

  setRecording(recording: boolean): void {
    const session = this.active;
    if (!session || !session.started || session.recording === recording) { return; }
    session.recording = recording;
    this.updateAppearance(session);
  }

  setIdleTint(color: string): void {
    if (this.idleTint === color) { return; }
    this.idleTint = color;
    const session = this.active;
    if (session?.started && !session.recording) { this.updateAppearance(session); }
  }

  private updateAppearance(session: BallSession): void {
    const recording = session.recording;
    const color = recording ? '#F4AEA1' : this.idleTint;
    session.update = session.update.then(async () => {
      if (this.active !== session || !session.controller || session.stopping ||
        session.template === undefined || session.recording !== recording ||
        (!recording && this.idleTint !== color)) { return; }
      await session.controller.updateFloatingBall({
        template: session.template, title: '听', icon: session.icon,
        backgroundColor: color
      });
    }).catch(() => {});
  }

  async stop(): Promise<void> {
    const session = this.active;
    if (!session) {
      return;
    }
    if (!session.started || !session.controller) {
      this.release(session, true);
      this.stopQuietly(session.controller);
      return;
    }
    if (!session.stopping) {
      session.stopping = this.close(session, session.controller);
    }
    try {
      await session.stopping;
    } finally {
      session.stopping = undefined;
    }
  }

  private async close(session: BallSession, controller: floatingBall.FloatingBallController): Promise<void> {
    try {
      await bounded(controller.stopFloatingBall(), '关闭闪控球超时，可长按闪控球将它移除。');
    } catch (error) {
      if (this.active === session) {
        // Keep the click and STOPPED listeners while the window may still be on screen.
        throw explain(error as Error, '关闭闪控球');
      }
      return;
    }
    this.release(session, true);
  }

  private stopQuietly(controller?: floatingBall.FloatingBallController): void {
    try {
      controller?.stopFloatingBall().catch(() => {});
    } catch (_) {
      // The system may already have removed this window.
    }
  }

  private release(session: BallSession, notify: boolean): void {
    if (this.active !== session) {
      return;
    }
    this.active = undefined;
    session.cancelStart?.();
    const controller = session.controller;
    if (controller) {
      try { controller.off('click', session.click); } catch (_) {}
      try { controller.off('stateChange', session.stateChange); } catch (_) {}
    }
    if (session.icon) {
      session.icon.release().catch(() => {});
      session.icon = undefined;
    }
    if (notify) {
      session.onStopped();
    }
  }
}
