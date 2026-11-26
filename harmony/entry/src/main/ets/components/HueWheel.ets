import { curves } from '@kit.ArkUI';
import { createVoicePalette, DEFAULT_VOICE_HUE, normalizeVoiceHue, VoicePalette, wheelColor } from './VoicePalette';

const SIZE = 174;
const CENTER = SIZE / 2;
const RADIUS = CENTER - 20;
const THUMB = 25;

@Extend(Button)
function hueButtonPress() {
  .stateEffect(false)
  .stateStyles({
    normal: { .scale({ x: 1, y: 1 }) },
    pressed: { .scale({ x: 0.96, y: 0.96 }) }
  })
  .animation({ curve: curves.springMotion(0.22, 1, 0.1) })
}

function angleAt(x: number, y: number, tracking: boolean): number | undefined {
  const dx = x - CENTER;
  const dy = y - CENTER;
  const distance = Math.sqrt(dx * dx + dy * dy);
  // Starting a drag requires the 44vp annulus. Keep Scroll's usual gesture in the middle.
  if (!Number.isFinite(distance) || distance < RADIUS - 22 ||
    (!tracking && (x < 0 || x > SIZE || y < 0 || y > SIZE || distance > RADIUS + 22))) { return undefined; }
  return normalizeVoiceHue(Math.atan2(dy, dx) * 180 / Math.PI);
}

function touchAngle(event: BaseGestureEvent, tracking: boolean): number | undefined {
  const finger = event.fingerList.find((item: FingerInfo): boolean =>
    item !== undefined && Number.isFinite(item.localX) && Number.isFinite(item.localY));
  return finger ? angleAt(finger.localX, finger.localY, tracking) : undefined;
}

@Component
export struct HueWheel {
  @Prop @Watch('syncHue') hue: number = DEFAULT_VOICE_HUE;
  onPreview: (hue: number) => void = () => {};
  onCommit: (hue: number) => void = () => {};
  @State private draft: number = DEFAULT_VOICE_HUE;
  @State private palette: VoicePalette = createVoicePalette(DEFAULT_VOICE_HUE);
  private initial?: number;
  private lastPublished?: number;
  private publishedAt: number = 0;
  private context: CanvasRenderingContext2D = new CanvasRenderingContext2D(new RenderingContextSettings(true));

  aboutToAppear(): void { this.syncHue(); }
  aboutToDisappear(): void { this.cancel(); }

  private syncHue(): void {
    if (this.initial === undefined) {
      this.draft = normalizeVoiceHue(this.hue);
      this.palette = createVoicePalette(this.draft);
    }
  }

  private degrees(): string { return String(Math.round(this.draft * 10) % 3600 / 10) + '°'; }
  private radians(): number { return this.draft * Math.PI / 180; }

  private draw(): void {
    this.context.clearRect(0, 0, SIZE, SIZE);
    this.context.lineWidth = 18;
    this.context.lineCap = 'butt';
    for (let hue = 0; hue < 360; hue += 2) {
      this.context.beginPath();
      this.context.strokeStyle = wheelColor(hue);
      this.context.arc(CENTER, CENTER, RADIUS, (hue - 0.18) * Math.PI / 180, (hue + 2.18) * Math.PI / 180);
      this.context.stroke();
    }
  }

  private preview(hue: number, force: boolean = false): void {
    this.draft = normalizeVoiceHue(hue);
    const now = Date.now();
    if (this.lastPublished !== this.draft && (force || now - this.publishedAt >= 32)) {
      this.lastPublished = this.draft;
      this.publishedAt = now;
      this.palette = createVoicePalette(this.draft);
      this.onPreview(this.draft);
    }
  }

  private begin(event: GestureEvent): void {
    if (this.initial !== undefined) { return; }
    const angle = touchAngle(event, false);
    if (angle === undefined) { return; }
    this.initial = this.draft;
    this.lastPublished = undefined;
    this.preview(angle, true);
  }

  private move(event: GestureEvent): void {
    if (this.initial === undefined) { return; }
    const angle = touchAngle(event, true);
    if (angle !== undefined) { this.preview(angle); }
  }

  private finish(event: GestureEvent): void {
    if (this.initial === undefined) { return; }
    const angle = touchAngle(event, true);
    this.preview(angle === undefined ? this.draft : angle, true);
    this.initial = undefined;
    this.onCommit(this.draft);
  }

  private cancel(): void {
    if (this.initial === undefined) { return; }
    const restored = this.initial;
    this.initial = undefined;
    this.preview(restored, true);
  }

  private choose(hue: number): void {
    if (this.initial !== undefined) { return; }
    this.lastPublished = undefined;
    this.preview(hue, true);
    this.onCommit(this.draft);
  }

  @Builder
  accessibleRange() {
    Slider({ value: this.draft, min: 0, max: 359.9, step: 0.1 })
      .height(44).width(SIZE).accessibilityText('界面色相，' + this.degrees())
      .onChange((value: number): void => { this.choose(value); })
  }

  build() {
    Column({ space: 6 }) {
      Stack() {
        Canvas(this.context).width(SIZE).height(SIZE)
          .onReady((): void => { this.draw(); }).hitTestBehavior(HitTestMode.None)
        Text(this.degrees()).id('hueDegrees').fontSize(22).fontWeight(FontWeight.Medium)
          .fontColor(this.palette.ink).hitTestBehavior(HitTestMode.None)
        Stack() {}.width(THUMB).height(THUMB).borderRadius(THUMB / 2)
          .backgroundColor(wheelColor(this.draft)).border({ width: 3, color: '#FFFFFF' })
          .shadow({ radius: 3, color: '#66000000', offsetY: 1 })
          .position({ x: CENTER + RADIUS * Math.cos(this.radians()) - THUMB / 2,
            y: CENTER + RADIUS * Math.sin(this.radians()) - THUMB / 2 })
          .id('hueThumb').hitTestBehavior(HitTestMode.None)
      }.width(SIZE).height(SIZE).id('hueWheel')
        .accessibilityVirtualNode(this.accessibleRange)
        .priorityGesture(PanGesture({ direction: PanDirection.All, distance: 0, fingers: 1 })
          .onActionStart((event: GestureEvent): void => { this.begin(event); })
          .onActionUpdate((event: GestureEvent): void => { this.move(event); })
          .onActionEnd((event: GestureEvent): void => { this.finish(event); })
          .onActionCancel((): void => { this.cancel(); }))
        .onGestureJudgeBegin((_: GestureInfo, event: BaseGestureEvent): GestureJudgeResult => {
          return touchAngle(event, false) === undefined ? GestureJudgeResult.REJECT : GestureJudgeResult.CONTINUE;
        })
      Row({ space: 8 }) {
        Button('−').id('hueDecrease').hueButtonPress().width(44).height(44).padding(0).fontSize(22)
          .fontColor(this.palette.onSecondary).backgroundColor(this.palette.secondary)
          .accessibilityText('色相减少一度').onClick((): void => { this.choose(this.draft - 1); })
        Button('恢复冰蓝').id('hueReset').hueButtonPress().height(44).padding({ left: 12, right: 12 }).fontSize(14)
          .fontColor(this.palette.onSecondary).backgroundColor(this.palette.secondary)
          .accessibilityText('恢复默认冰蓝色').onClick((): void => { this.choose(DEFAULT_VOICE_HUE); })
        Button('+').id('hueIncrease').hueButtonPress().width(44).height(44).padding(0).fontSize(22)
          .fontColor(this.palette.onSecondary).backgroundColor(this.palette.secondary)
          .accessibilityText('色相增加一度').onClick((): void => { this.choose(this.draft + 1); })
      }
    }.width('100%')
  }
}
