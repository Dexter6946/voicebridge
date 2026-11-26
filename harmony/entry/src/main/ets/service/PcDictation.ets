import { audio } from '@kit.AudioKit';
import { LiveTranscription, LiveTranscriptionOptions } from '../services/LiveTranscription';

const BYTES_PER_SECOND = 32000;
const MAX_BYTES = 60 * BYTES_PER_SECOND;
const MANUAL_SECONDS = 10 * 60;
const SAMPLE_RATE = BYTES_PER_SECOND / 2;
const VOICE_ENERGY = 300 * 300;

function energyAt(samples: Int16Array, start: number, end: number): number {
  let total = 0;
  for (let i = start; i < end; i++) {
    total += samples[i] * samples[i];
  }
  return total / Math.max(1, end - start);
}

/** Keep a second on each side of speech and pack complete phrases into the receiver's 60-second requests. */
function speechSegments(pcm: ArrayBuffer): ArrayBuffer[] {
  const samples = new Int16Array(pcm);
  const window = SAMPLE_RATE / 50;
  const maxSamples = MAX_BYTES / 2;
  const result: ArrayBuffer[] = [];
  let parts: Int16Array[] = [];
  let count = 0;
  const flush = (): void => {
    if (!count) { return; }
    const merged = new Int16Array(count);
    let offset = 0;
    for (const part of parts) {
      merged.set(part, offset);
      offset += part.length;
    }
    result.push(merged.buffer as ArrayBuffer);
    parts = [];
    count = 0;
  };
  const addPhrase = (start: number, end: number): void => {
    if (count + end - start > maxSamples) { flush(); }
    let pos = start;
    while (end - pos > maxSamples) {
      // Prefer a low-energy boundary rather than cutting a syllable at exactly 60 seconds.
      let cut = pos + maxSamples;
      let quietest = Number.MAX_VALUE;
      for (let i = cut - 4 * SAMPLE_RATE; i + window <= pos + maxSamples; i += window) {
        const energy = energyAt(samples, i, i + window);
        if (energy <= quietest) {
          quietest = energy;
          cut = i + window;
        }
      }
      result.push(pcm.slice(pos * 2, cut * 2));
      pos = cut;
    }
    parts.push(samples.subarray(pos, end));
    count += end - pos;
  };

  let phraseStart = -1;
  let lastVoiceEnd = 0;
  for (let pos = 0; pos < samples.length; pos += window) {
    const end = Math.min(pos + window, samples.length);
    if (energyAt(samples, pos, end) <= VOICE_ENERGY) { continue; }
    if (phraseStart < 0 || pos - lastVoiceEnd >= 3 * SAMPLE_RATE) {
      if (phraseStart >= 0) { addPhrase(phraseStart, lastVoiceEnd + SAMPLE_RATE); }
      phraseStart = Math.max(0, pos - SAMPLE_RATE);
    }
    lastVoiceEnd = end;
  }
  if (phraseStart >= 0) {
    addPhrase(phraseStart, Math.min(samples.length, lastVoiceEnd + SAMPLE_RATE));
    flush();
  }
  return result;
}

/** Captures 16 kHz mono S16LE for the paired computer's offline recognizer. */
export class PcDictation {
  private capturer?: audio.AudioCapturer;
  private chunks: Uint8Array[] = [];
  private size: number = 0;
  private lastVoice: number = 0;
  private heardVoice: boolean = false;
  private generation: number = 0;
  private accepting: boolean = false;
  private limitTimer: number = -1;
  private silenceTimer: number = -1;
  private manual: boolean = false;
  private closing: Promise<void> = Promise.resolve();
  private live?: LiveTranscription;

  async start(onLimit: () => void, manual: boolean = false, onHold?: () => void,
    options?: LiveTranscriptionOptions): Promise<void> {
    const previous = this.cancel();
    const session = this.generation;
    await previous;
    if (session !== this.generation) { return; }
    this.manual = manual;
    this.live = options ? new LiveTranscription(options) : undefined;
    const maxBytes = manual ? MANUAL_SECONDS * BYTES_PER_SECOND : MAX_BYTES;
    const mic = await audio.createAudioCapturer({
      streamInfo: {
        samplingRate: audio.AudioSamplingRate.SAMPLE_RATE_16000,
        channels: audio.AudioChannel.CHANNEL_1,
        sampleFormat: audio.AudioSampleFormat.SAMPLE_FORMAT_S16LE,
        encodingType: audio.AudioEncodingType.ENCODING_TYPE_RAW
      },
      capturerInfo: { source: audio.SourceType.SOURCE_TYPE_MIC, capturerFlags: 0 }
    });
    if (session !== this.generation) {
      await mic.release();
      return;
    }
    this.capturer = mic;
    this.accepting = true;
    const endCapture = (): void => {
      if (session !== this.generation || !this.accepting) {
        return;
      }
      this.accepting = false;
      clearTimeout(this.limitTimer);
      clearTimeout(this.silenceTimer);
      this.live?.freeze();
      if (manual) {
        this.closeMic().then(() => {
          if (session === this.generation) { onHold?.(); }
        });
        return;
      }
      setTimeout(() => {
        if (session === this.generation) {
          onLimit();
        }
      }, 0);
    };
    try {
      mic.on('readData', (buffer: ArrayBuffer) => {
        if (!this.accepting || session !== this.generation) {
          return;
        }
        const length = Math.min(buffer.byteLength, maxBytes - this.size);
        if (length > 0) {
          const bytes = length - length % 2;
          const samples = new Int16Array(buffer, 0, bytes / 2);
          // Both paths copy the samples they retain before AudioKit reuses the callback buffer.
          if (this.live) {
            this.live.push(samples);
          } else {
            this.chunks.push(new Uint8Array(buffer.slice(0, bytes)));
          }
          this.size += bytes;
          if (energyAt(samples, 0, samples.length) > VOICE_ENERGY) {
            this.heardVoice = true;
            this.lastVoice = this.size;
          }
        }
        const silence = this.heardVoice ? this.size - this.lastVoice >= 1.8 * BYTES_PER_SECOND :
          this.size >= 10 * BYTES_PER_SECOND;
        if (this.size >= maxBytes || (!manual && silence)) {
          endCapture();
        }
      });
      await mic.start();
      if (session === this.generation) {
        if (!manual) {
          this.silenceTimer = setTimeout(() => {
            if (!this.heardVoice) { endCapture(); }
          }, 10000);
        }
        this.limitTimer = setTimeout(endCapture, (manual ? MANUAL_SECONDS : 60) * 1000);
      }
    } catch (err) {
      if (session === this.generation) {
        await this.cancel();
      }
      throw new Error('手机麦克风无法启动，请确认录音权限后重试。');
    }
  }

  async finish(): Promise<ArrayBuffer> {
    if (this.live) { throw new Error('请通过实时识别获取本轮文字。'); }
    const heardVoice = this.heardVoice;
    const manual = this.manual;
    const data = new Uint8Array(this.size);
    let offset = 0;
    for (const frame of this.chunks) {
      data.set(frame, offset);
      offset += frame.byteLength;
    }
    await this.cancel();
    if ((!manual && !heardVoice) || data.byteLength === 0) {
      throw new Error('没有检测到麦克风声音，请靠近麦克风再试一次。使用模拟器时，请检查 Windows 的录音设备。');
    }
    return data.buffer as ArrayBuffer;
  }

  async finishSegments(): Promise<ArrayBuffer[]> {
    const manual = this.manual;
    const data = await this.finish();
    if (!manual) { return [data]; }
    const segments = speechSegments(data);
    if (!segments.length) { throw new Error('没有检测到语音，请再试一次。'); }
    return segments;
  }

  async finishTranscript(): Promise<string> {
    const live = this.live;
    if (!live) { throw new Error('本轮未启用实时识别。'); }
    this.accepting = false;
    clearTimeout(this.limitTimer);
    clearTimeout(this.silenceTimer);
    live.freeze();
    await this.closeMic();
    return live.finish();
  }

  async cancel(): Promise<void> {
    this.generation++;
    this.accepting = false;
    clearTimeout(this.limitTimer);
    clearTimeout(this.silenceTimer);
    this.limitTimer = -1;
    this.chunks = [];
    this.size = 0;
    this.lastVoice = 0;
    this.heardVoice = false;
    this.live?.cancel();
    this.live = undefined;
    await this.closeMic();
  }

  private closeMic(): Promise<void> {
    const mic = this.capturer;
    this.capturer = undefined;
    if (mic) {
      try { mic.off('readData'); } catch (_) {}
      this.closing = this.releaseMic(mic);
    }
    return this.closing;
  }

  private async releaseMic(mic: audio.AudioCapturer): Promise<void> {
    try { await mic.stop(); } catch (_) {}
    try { await mic.release(); } catch (_) {}
  }
}
