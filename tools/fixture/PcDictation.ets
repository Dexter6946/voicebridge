import { application } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { LiveTranscription, LiveTranscriptionOptions } from '../services/LiveTranscription';

// Only the explicitly requested emulator fixture build stages this capture source.
// The production page still sends the resulting PCM through the paired receiver.
const MAX_PCM_BYTES = 60 * 16000 * 2;

export class PcDictation {
  private recording?: ArrayBuffer;
  private timer: number = -1;
  private playback: number = -1;
  private started: number = 0;
  private consumed: number = 0;
  private live?: LiveTranscription;

  private reset(): void {
    clearTimeout(this.timer);
    clearInterval(this.playback);
    this.timer = -1;
    this.playback = -1;
    this.consumed = 0;
    this.recording = undefined;
    this.live?.cancel();
    this.live = undefined;
  }

  async start(onLimit: () => void, manual: boolean = false, onHold?: () => void,
    options?: LiveTranscriptionOptions): Promise<void> {
    this.reset();
    const cache = application.getApplicationContext().cacheDir;
    const path = cache + '/fixture.pcm';
    const marker = cache + '/fixture.ready';
    if (!fileIo.accessSync(marker)) {
      throw new Error('模拟器验收音频未就绪，请投放音频并完成校验后再开始。');
    }
    fileIo.unlinkSync(marker);
    try {
      fileIo.renameSync(cache + '/fixture.pending', path);
    } catch (_) {
      throw new Error('无法读取已校验的 fixture.pending，请重新投放验收音频。');
    }
    const file = fileIo.openSync(path, fileIo.OpenMode.READ_ONLY);
    try {
      // The open descriptor stays readable after unlink. A second start cannot replay the file.
      fileIo.unlinkSync(path);
      const stat = fileIo.statSync(file.fd);
      if (!stat.isFile() || stat.size < 2 || stat.size > MAX_PCM_BYTES || stat.size % 2 !== 0) {
        throw new Error('验收音频须为 60 秒以内的单声道 16 kHz、16 位小端原始 PCM。');
      }
      const buffer = new ArrayBuffer(stat.size);
      if (fileIo.readSync(file.fd, buffer) !== stat.size) {
        throw new Error('验收音频不完整，请重新投放 fixture.pcm。');
      }
      this.recording = buffer;
    } finally {
      fileIo.closeSync(file);
    }
    if (options) {
      this.live = new LiveTranscription(options);
      this.started = Date.now();
      this.playback = setInterval(() => this.feedElapsed(), 80);
    }
    // Leave the same interaction interval as the 16 kHz, 16-bit mono recording.
    if (manual) {
      // The fixture represents the voiced part. The remaining time simulates quiet microphone input.
      this.timer = setTimeout(() => {
        this.feedElapsed();
        this.live?.freeze();
        onHold?.();
      }, 10 * 60 * 1000);
    } else {
      this.timer = setTimeout(onLimit, Math.max(100, Math.ceil(this.recording.byteLength / 32)));
    }
  }

  private feedElapsed(): void {
    const data = this.recording;
    const live = this.live;
    if (!data || !live) { return; }
    const samples = data.byteLength / 2;
    // Simulate the quiet microphone after the recording so the last phrase appears before the second tap.
    const end = Math.min(samples + 16000, Math.max(0, Math.floor((Date.now() - this.started) * 16)));
    const voicedEnd = Math.min(samples, end);
    if (this.consumed < voicedEnd) {
      live.push(new Int16Array(data, this.consumed * 2, voicedEnd - this.consumed));
      this.consumed = voicedEnd;
    }
    if (end > this.consumed) {
      live.push(new Int16Array(end - this.consumed));
      this.consumed = end;
    }
    if (end === samples + 16000) { clearInterval(this.playback); }
  }

  async finish(): Promise<ArrayBuffer> {
    if (this.live) { throw new Error('请通过实时识别获取本轮文字。'); }
    const data = this.recording;
    this.reset();
    if (!data) {
      throw new Error('本轮没有加载验收音频。');
    }
    return data;
  }

  async finishSegments(): Promise<ArrayBuffer[]> {
    return [await this.finish()];
  }

  async finishTranscript(): Promise<string> {
    const live = this.live;
    if (!live) { throw new Error('本轮未启用实时识别。'); }
    clearTimeout(this.timer);
    clearInterval(this.playback);
    this.feedElapsed();
    return live.finish();
  }

  async cancel(): Promise<void> {
    this.reset();
  }
}
