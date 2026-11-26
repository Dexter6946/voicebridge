import { window } from '@kit.ArkUI';
import { deviceInfo } from '@kit.BasicServicesKit';

/** Window-relative content padding in vp. The backdrop uses the whole window. */
export interface DictationInsets {
  top: number;
  right: number;
  bottom: number;
  left: number;
}

function emptyInsets(): DictationInsets {
  return { top: 0, right: 0, bottom: 0, left: 0 };
}

export class DictationWindowInsets {
  private main?: window.Window;
  private receive?: (insets: DictationInsets) => void;
  private last?: DictationInsets;
  private generation: number = 0;
  private applying: boolean = false;
  private immersive: boolean = false;
  private floating: boolean = false;
  private areaListener?: (value: window.AvoidAreaOptions) => void;
  private sizeListener?: (value: window.Size) => void;
  private statusListener?: (value: window.WindowStatusType) => void;
  private keyboardListener?: (height: number) => void;

  bind(main: window.Window, receive: (insets: DictationInsets) => void): void {
    if (this.main === main) {
      this.receive = receive;
      this.last = undefined;
      this.refresh();
      return;
    }
    this.unbind();
    this.main = main;
    this.receive = receive;
    const generation = this.generation;
    this.areaListener = (event: window.AvoidAreaOptions): void => {
      if (generation !== this.generation) { return; }
      this.measure(event.type === window.AvoidAreaType.TYPE_KEYBOARD ? event.area.bottomRect.height : undefined);
    };
    this.sizeListener = (): void => {
      if (generation === this.generation) { this.refresh(); }
    };
    this.statusListener = (mode: window.WindowStatusType): void => {
      if (generation === this.generation) { this.updateMode(mode); }
    };
    this.keyboardListener = (height: number): void => {
      if (generation === this.generation) { this.measure(height); }
    };
    try { main.on('avoidAreaChange', this.areaListener); } catch (_) {}
    try { main.on('windowSizeChange', this.sizeListener); } catch (_) {}
    try { main.on('windowStatusChange', this.statusListener); } catch (_) {}
    try { main.on('keyboardHeightChange', this.keyboardListener); } catch (_) {}
    this.refresh();
  }

  refresh(): void {
    if (!this.main) { return; }
    let mode: window.WindowStatusType = window.WindowStatusType.UNDEFINED;
    try { mode = this.main.getWindowStatus(); } catch (_) {}
    this.updateMode(mode);
  }

  private updateMode(mode: window.WindowStatusType): void {
    if (!this.main) { return; }
    if (mode !== window.WindowStatusType.UNDEFINED) {
      this.floating = mode === window.WindowStatusType.FLOATING;
    }
    if (this.floating) {
      this.immersive = false;
      this.publish(emptyInsets());
    } else if (this.immersive) {
      this.measure();
    } else if (!this.applying) {
      this.configure(this.main, this.generation);
    }
  }

  private async configure(main: window.Window, generation: number): Promise<void> {
    this.applying = true;
    try {
      await main.setWindowLayoutFullScreen(true);
      if (generation !== this.generation || this.floating) { return; }
      this.immersive = main.getWindowProperties().isLayoutFullScreen;
      await main.setWindowSystemBarProperties({
        statusBarColor: '#00000000', navigationBarColor: '#00000000',
        statusBarContentColor: '#FFFFFF', navigationBarContentColor: '#FFFFFF'
      });
      if (generation !== this.generation || this.floating) { return; }
      // API 26 can expose the user-selected three-button navigation bar separately.
      if (deviceInfo.sdkApiVersion >= 26 && canIUse('SystemCapability.Window.SessionManager')) {
        await main.setFloatNavigationAvoidAreaEnabled(true);
      }
    } catch (_) {
      // The system can independently decline immersive layout or optional bar settings.
      // An onPageShow/window change can retry layout if it was not applied.
    } finally {
      if (generation === this.generation) {
        this.applying = false;
        this.measure();
      }
    }
  }

  private measure(keyboardPx?: number): void {
    const main = this.main;
    if (!main) { return; }
    if (!this.immersive || this.floating) {
      this.publish(emptyInsets());
      return;
    }
    const result = emptyInsets();
    const types: window.AvoidAreaType[] = [window.AvoidAreaType.TYPE_SYSTEM, window.AvoidAreaType.TYPE_CUTOUT,
      window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR];
    if (deviceInfo.sdkApiVersion >= 26 && canIUse('SystemCapability.Window.SessionManager')) {
      types.push(window.AvoidAreaType.TYPE_FLOAT_NAVIGATION);
    }
    try {
      const ui = main.getUIContext();
      for (const type of types) {
        try {
          const area = main.getWindowAvoidArea(type);
          // The status bar, cutout and navigation rectangles can cover the same pixels.
          result.top = Math.max(result.top, ui.px2vp(area.topRect.height));
          result.right = Math.max(result.right, ui.px2vp(area.rightRect.width));
          result.bottom = Math.max(result.bottom, ui.px2vp(area.bottomRect.height));
          result.left = Math.max(result.left, ui.px2vp(area.leftRect.width));
        } catch (_) {}
      }
      if (keyboardPx === undefined) {
        try { keyboardPx = main.getWindowAvoidArea(window.AvoidAreaType.TYPE_KEYBOARD).bottomRect.height; } catch (_) {}
      }
      // ArkUI RESIZE already ends the viewport above a docked keyboard and the indicator beneath it.
      if (keyboardPx !== undefined && keyboardPx > 0) { result.bottom = 0; }
      this.publish(result);
    } catch (_) {}
  }

  private publish(value: DictationInsets): void {
    const old = this.last;
    if (old && old.top === value.top && old.right === value.right && old.bottom === value.bottom && old.left === value.left) { return; }
    this.last = value;
    this.receive?.(value);
  }

  unbind(): void {
    const main = this.main;
    this.generation++;
    this.main = undefined;
    this.receive = undefined;
    this.last = undefined;
    this.applying = false;
    this.immersive = false;
    this.floating = false;
    if (!main) { return; }
    try { if (this.areaListener) { main.off('avoidAreaChange', this.areaListener); } } catch (_) {}
    try { if (this.sizeListener) { main.off('windowSizeChange', this.sizeListener); } } catch (_) {}
    try { if (this.statusListener) { main.off('windowStatusChange', this.statusListener); } } catch (_) {}
    try { if (this.keyboardListener) { main.off('keyboardHeightChange', this.keyboardListener); } } catch (_) {}
  }
}
