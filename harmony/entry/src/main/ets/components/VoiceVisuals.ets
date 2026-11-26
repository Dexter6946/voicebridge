import { createVoicePalette, DEFAULT_VOICE_HUE, VoicePalette } from './VoicePalette';

export { createVoicePalette, DEFAULT_VOICE_HUE, VoicePalette, VoiceColors, normalizeVoiceHue } from './VoicePalette';

function tint(color: string, alpha: string): string {
  return '#' + alpha + color.slice(-6);
}

@Component
export struct VoiceBackdrop {
  @Prop compact: boolean = false;
  @Prop @Watch('syncHue') hue: number = DEFAULT_VOICE_HUE;
  @State private palette: VoicePalette = createVoicePalette(DEFAULT_VOICE_HUE);

  aboutToAppear(): void { this.syncHue(); }

  private syncHue(): void { this.palette = createVoicePalette(this.hue); }

  build() {
    Stack() {
      Column() {}
        .width('100%').height('100%')
        .hitTestBehavior(HitTestMode.None)
        .radialGradient({
          center: ['91%', '5%'], radius: this.compact ? '85%' : '69%',
          colors: [[tint(this.palette.sky, '38'), 0], [tint(this.palette.sky, '16'), 0.53],
            [tint(this.palette.sky, '00'), 1]]
        })
      if (!this.compact) {
        Column() {}
          .width('100%').height('100%')
          .hitTestBehavior(HitTestMode.None)
          .radialGradient({
            center: ['0%', '87%'], radius: '66%',
            colors: [[tint(this.palette.haze, '2E'), 0], [tint(this.palette.haze, '12'), 0.55],
              [tint(this.palette.haze, '00'), 1]]
          })
        Column() {}
          .width('100%').height('100%')
          .hitTestBehavior(HitTestMode.None)
          .linearGradient({
            angle: 90,
            colors: [[tint(this.palette.sideRim, '6F'), 0], [tint(this.palette.sideFade, '24'), 0.035],
              [tint(this.palette.sideFade, '00'), 0.14], [tint(this.palette.sideFade, '00'), 0.86],
              [tint(this.palette.sideFade, '24'), 0.965], [tint(this.palette.sideRim, '6F'), 1]]
          })
        Column() {}
          .width('100%').height('100%')
          .hitTestBehavior(HitTestMode.None)
          .linearGradient({
            angle: 180,
            colors: [[tint(this.palette.endRim, '45'), 0], [tint(this.palette.endFade, '10'), 0.08],
              [tint(this.palette.endFade, '00'), 0.25], [tint(this.palette.endFade, '00'), 0.79],
              [tint(this.palette.endFade, '16'), 0.95], [tint(this.palette.endRim, '55'), 1]]
          })
      }
    }
    .width('100%').height('100%')
    .backgroundColor(this.palette.canvas)
    .linearGradient({
      angle: 150,
      colors: [[this.palette.canvas, 0], [this.palette.canvasLight, 0.63], [this.palette.canvasEnd, 1]]
    })
    .hitTestBehavior(HitTestMode.None)
    .accessibilityLevel('no-hide-descendants')
  }
}
