/** Per-recording callbacks. The receiver recognizes PCM without inserting text into any application. */
export interface LiveTranscriptionOptions {
  transcribe: (pcm: ArrayBuffer) => Promise<string>;
  onText: (confirmed: string) => void;
  onError?: (message: string) => void;
}

interface TranscriptionFailure extends Error {
  status?: number;
}

const RATE = 16000;
const FRAME = 320;
const PRE_ROLL = RATE * 0.32;
const HARD_CUT = RATE * 6;
const SOFT_CUT = RATE * 3;
const QUIET = 300 * 300;

function frameEnergy(pcm: Int16Array, offset: number, end: number): number {
  let total = 0;
  for (let i = offset; i < end; i++) { total += pcm[i] * pcm[i]; }
  return total / Math.max(1, end - offset);
}

/** Uses disjoint PCM ranges. The first unconfirmed range stays at the head until acknowledged. */
export class LiveTranscription {
  private options: LiveTranscriptionOptions;
  private frame: Int16Array = new Int16Array(FRAME);
  private frameLength: number = 0;
  private preRoll: Int16Array = new Int16Array(PRE_ROLL);
  private preCount: number = 0;
  private preWrite: number = 0;
  private phrase: Int16Array = new Int16Array(HARD_CUT);
  private length: number = 0;
  private silence: number = 0;
  private queue: ArrayBuffer[] = [];
  private running?: Promise<void>;
  private failure?: Error;
  private retryAfter: number = 0;
  private missedSpeech: boolean = false;
  private confirmed: string = '';
  private frozen: boolean = false;
  private cancelled: boolean = false;
  private result?: Promise<string>;
  private wake?: () => void;
  private cancellation: Promise<void>;

  constructor(options: LiveTranscriptionOptions) {
    this.options = options;
    this.cancellation = new Promise<void>((resolve) => { this.wake = resolve; });
  }

  push(samples: Int16Array): void {
    if (this.frozen || this.cancelled) { return; }
    let pos = 0;
    while (pos < samples.length) {
      const count = Math.min(FRAME - this.frameLength, samples.length - pos);
      this.frame.set(samples.subarray(pos, pos + count), this.frameLength);
      this.frameLength += count;
      pos += count;
      if (this.frameLength === FRAME) {
        this.processFrame(this.frame);
        this.frameLength = 0;
      }
    }
  }

  private processFrame(frame: Int16Array): void {
    const voiced = frameEnergy(frame, 0, frame.length) > QUIET;
    if (!this.length) {
      if (!voiced) {
        const end = Math.min(PRE_ROLL - this.preWrite, frame.length);
        this.preRoll.set(frame.subarray(0, end), this.preWrite);
        this.preRoll.set(frame.subarray(end), 0);
        this.preWrite = (this.preWrite + frame.length) % PRE_ROLL;
        this.preCount = Math.min(PRE_ROLL, this.preCount + frame.length);
        return;
      }
      const oldest = (this.preWrite + PRE_ROLL - this.preCount) % PRE_ROLL;
      const first = Math.min(this.preCount, PRE_ROLL - oldest);
      this.phrase.set(this.preRoll.subarray(oldest, oldest + first));
      this.phrase.set(this.preRoll.subarray(0, this.preCount - first), first);
      this.length = this.preCount;
      this.preWrite = 0;
      this.preCount = 0;
    }
    this.phrase.set(frame, this.length);
    this.length += frame.length;
    this.silence = voiced ? 0 : this.silence + frame.length;
    if (this.silence >= RATE * 0.72 || (this.length >= SOFT_CUT && this.silence >= RATE * 0.20)) {
      this.enqueuePrefix(this.length);
    } else if (this.length === HARD_CUT) {
      let cut = this.length;
      let minimum = Number.MAX_VALUE;
      for (let i = HARD_CUT - RATE; i + FRAME <= HARD_CUT; i += FRAME) {
        const energy = frameEnergy(this.phrase, i, i + FRAME);
        if (energy <= minimum) { minimum = energy; cut = i + FRAME; }
      }
      this.enqueuePrefix(cut);
    }
  }

  private enqueuePrefix(count: number): void {
    if (!count) { return; }
    // After a hard split the residual tail can contain only breath or silence.
    for (let pos = 0; pos < count; pos += FRAME) {
      if (frameEnergy(this.phrase, pos, Math.min(count, pos + FRAME)) > QUIET) {
        this.queue.push(this.phrase.buffer.slice(0, count * 2) as ArrayBuffer);
        break;
      }
    }
    this.phrase.copyWithin(0, count, this.length);
    this.length -= count;
    this.silence = Math.min(this.silence, this.length);
    if (this.failure && !this.frozen && Date.now() >= this.retryAfter) {
      this.failure = undefined;
    }
    this.pump();
  }

  freeze(): void {
    if (this.frozen || this.cancelled) { return; }
    this.frozen = true;
    if (this.frameLength) {
      this.processFrame(this.frame.subarray(0, this.frameLength));
      this.frameLength = 0;
    }
    this.enqueuePrefix(this.length);
  }

  private pump(): Promise<void> {
    if (!this.running && !this.failure && !this.cancelled && this.queue.length) {
      this.running = this.drain().finally(() => {
        this.running = undefined;
        if (!this.failure && !this.cancelled && this.queue.length) { this.pump(); }
      });
    }
    return this.running || Promise.resolve();
  }

  private async drain(): Promise<void> {
    while (!this.cancelled && this.queue.length) {
      let text = '';
      try {
        text = (await this.options.transcribe(this.queue[0])).trim();
      } catch (error) {
        if (this.cancelled) { return; }
        const failure = error as TranscriptionFailure;
        // LocalSpeech explicitly distinguishes a clip with no recognized words from a transport/engine failure.
        if (failure.status !== 422 || !failure.message || !failure.message.includes('没有听清')) {
          this.failure = failure;
          this.retryAfter = Date.now() + 6000;
          this.options.onError?.(failure.message || '与电脑的识别连接中断。');
          return;
        }
      }
      if (this.cancelled) { return; }
      this.queue.shift();
      if (text) {
        if (/[a-zA-Z0-9]$/.test(this.confirmed) && /^[a-zA-Z0-9]/.test(text)) {
          this.confirmed += ' ';
        }
        this.confirmed += text;
        this.options.onText(this.confirmed);
      } else {
        this.missedSpeech = true;
        this.options.onError?.('有一段语音没有听清，其余语音会继续识别。');
      }
    }
  }

  finish(): Promise<string> {
    if (!this.result) {
      this.freeze();
      this.result = this.complete();
    }
    return this.result;
  }

  private async complete(): Promise<string> {
    // A transient failure may be retried once at finish. Confirmed ranges left the queue already.
    for (let attempt = 0; attempt < 2; attempt++) {
      while (!this.cancelled && !this.failure && (this.queue.length || this.running)) {
        await Promise.race<void>([this.pump(), this.cancellation]);
      }
      if (this.cancelled) { throw new Error('听写已取消。'); }
      if (!this.failure) { break; }
      if (attempt === 1) { throw this.failure; }
      this.failure = undefined;
    }
    if (this.missedSpeech) { throw new Error('有一段语音没有听清，请核对已识别的草稿后再发送。'); }
    return this.confirmed;
  }

  cancel(): void {
    this.cancelled = true;
    this.queue = [];
    this.wake?.();
    this.wake = undefined;
  }
}
