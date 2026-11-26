export const DEFAULT_VOICE_HUE: number = 206;

export function normalizeVoiceHue(value: number): number {
  if (!Number.isFinite(value)) { return DEFAULT_VOICE_HUE; }
  if (value >= 0 && value < 360) { return value; }
  const wrapped = value % 360;
  return wrapped < 0 ? (wrapped + 360) % 360 : wrapped === 0 ? 0 : wrapped;
}

class Rgb {
  r: number;
  g: number;
  b: number;

  constructor(r: number, g: number, b: number) {
    this.r = r;
    this.g = g;
    this.b = b;
  }
}

function linear(channel: number): number {
  return channel <= 0.04045 ? channel / 12.92 : Math.pow((channel + 0.055) / 1.055, 2.4);
}

function luminance(rgb: Rgb): number {
  return 0.2126 * linear(rgb.r) + 0.7152 * linear(rgb.g) + 0.0722 * linear(rgb.b);
}

function rgbAt(hue: number, saturation: number, lightness: number): Rgb {
  const chroma = (1 - Math.abs(2 * lightness - 1)) * saturation;
  const sector = normalizeVoiceHue(hue) / 60;
  const second = chroma * (1 - Math.abs(sector % 2 - 1));
  const floor = lightness - chroma / 2;
  if (sector < 1) { return new Rgb(chroma + floor, second + floor, floor); }
  if (sector < 2) { return new Rgb(second + floor, chroma + floor, floor); }
  if (sector < 3) { return new Rgb(floor, chroma + floor, second + floor); }
  if (sector < 4) { return new Rgb(floor, second + floor, chroma + floor); }
  if (sector < 5) { return new Rgb(second + floor, floor, chroma + floor); }
  return new Rgb(chroma + floor, floor, second + floor);
}

function hex(channel: number): string {
  return Math.round(channel * 255).toString(16).padStart(2, '0').toUpperCase();
}

export function wheelColor(hue: number): string {
  const rgb = rgbAt(hue, 0.86, 0.53);
  return '#' + hex(rgb.r) + hex(rgb.g) + hex(rgb.b);
}

// Keep each material's original relative luminance while rotating its hue. A direct
// HSL rotation makes the same dark-blue text or button much brighter around yellow.
function turn(color: string, delta: number): string {
  if (delta === 0) { return color; }
  const value = parseInt(color.slice(-6), 16);
  const source = new Rgb(((value >>> 16) & 255) / 255, ((value >>> 8) & 255) / 255, (value & 255) / 255);
  const high = Math.max(source.r, source.g, source.b);
  const low = Math.min(source.r, source.g, source.b);
  const span = high - low;
  if (span === 0) { return color; }
  const light = (high + low) / 2;
  const saturation = span / (1 - Math.abs(2 * light - 1));
  let sector: number;
  if (high === source.r) { sector = (source.g - source.b) / span; }
  else if (high === source.g) { sector = (source.b - source.r) / span + 2; }
  else { sector = (source.r - source.g) / span + 4; }
  const hue = sector * 60 + delta;
  const target = luminance(source);
  let lower = 0;
  let upper = 1;
  for (let i = 0; i < 12; i++) {
    const mid = (lower + upper) / 2;
    if (luminance(rgbAt(hue, saturation, mid)) < target) { lower = mid; } else { upper = mid; }
  }
  const rgb = rgbAt(hue, saturation, (lower + upper) / 2);
  return color.slice(0, -6) + hex(rgb.r) + hex(rgb.g) + hex(rgb.b);
}

export class VoicePalette {
  readonly hue: number;
  readonly canvas: string;
  readonly canvasLight: string;
  readonly onCanvas: string;
  readonly onCanvasMuted: string;
  readonly card: string;
  readonly field: string;
  readonly ink: string;
  readonly muted: string;
  readonly primary: string;
  readonly onPrimary: string;
  readonly secondary: string;
  readonly onSecondary: string;
  readonly divider: string;
  readonly edge: string;
  readonly shadow: string;
  readonly cardGlaze: string;
  readonly chrome: string;
  readonly chromeEdge: string;
  readonly micGlaze: string;
  readonly micShade: string;
  readonly micEdge: string;
  readonly canvasEnd: string;
  readonly sky: string;
  readonly haze: string;
  readonly sideRim: string;
  readonly sideFade: string;
  readonly endRim: string;
  readonly endFade: string;
  readonly edgeTop: string = '#E8FFFFFF';
  readonly edgeLeft: string = '#A8FFFFFF';
  readonly warning: string = '#873F30';
  readonly onWarning: string = '#FFF5EF';

  constructor(hue: number) {
    this.hue = normalizeVoiceHue(hue);
    const delta = this.hue - DEFAULT_VOICE_HUE;
    this.canvas = turn('#123554', delta);
    this.canvasLight = turn('#234E75', delta);
    this.onCanvas = turn('#F3F9FF', delta);
    this.onCanvasMuted = turn('#D6E8F7', delta);
    this.card = turn('#F0DAECF7', delta);
    this.field = turn('#F3F9FF', delta);
    this.ink = turn('#193E5C', delta);
    this.muted = turn('#42647E', delta);
    this.primary = turn('#185380', delta);
    this.onPrimary = turn('#F3F9FF', delta);
    this.secondary = turn('#C5E0F2', delta);
    this.onSecondary = turn('#204C6C', delta);
    this.divider = turn('#507293AA', delta);
    this.edge = turn('#8099BAD0', delta);
    this.shadow = turn('#48102C45', delta);
    this.cardGlaze = turn('#28A2C8E4', delta);
    this.chrome = turn('#38DAECF7', delta);
    this.chromeEdge = turn('#70E4F4FF', delta);
    this.micGlaze = turn('#32D7EEFF', delta);
    this.micShade = turn('#22182E44', delta);
    this.micEdge = turn('#82CEE9FF', delta);
    this.canvasEnd = turn('#193D60', delta);
    this.sky = turn('#7EC7EA', delta);
    this.haze = turn('#62A9C5', delta);
    this.sideRim = turn('#B8E2FA', delta);
    this.sideFade = turn('#BBDDF6', delta);
    this.endRim = turn('#B9E6FD', delta);
    this.endFade = turn('#ACDDF6', delta);
  }
}

// Existing screens can continue reading the default palette directly.
export const VoiceColors: VoicePalette = new VoicePalette(DEFAULT_VOICE_HUE);
let latest: VoicePalette = VoiceColors;

export function createVoicePalette(hue: number): VoicePalette {
  const normalized = normalizeVoiceHue(hue);
  if (normalized === DEFAULT_VOICE_HUE) { return VoiceColors; }
  if (normalized !== latest.hue) { latest = new VoicePalette(normalized); }
  return latest;
}
