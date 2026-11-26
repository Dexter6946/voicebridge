import { speechRecognizer } from '@kit.CoreSpeechKit';
import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';

const MANUAL_LIMIT_MS = 10 * 60 * 1000;

export interface SpeechEvents {
  started: () => void;
  draft: (text: string, confirmedLength: number) => void;
  done: (text: string) => void;
  failed: (message: string) => void;
  unavailable: (message: string) => void;
  held?: () => void;
}

function speechError(code: number): string {
  switch (code) {
    case 1002200001: return '无法启动本机中文离线语音引擎，请检查设备的语音服务。';
    case 1002200006: return '语音引擎正在被占用，请结束其他听写后重试。';
    case 201: return '请在系统设置中允许使用麦克风，再开始听写。';
    default: return '语音识别中断，请重试。' + (code ? '（' + code + '）' : '');
  }
}

export class SpeechInput {
  private engine?: speechRecognizer.SpeechRecognitionEngine;
  private session: string = '';
  private watchdog: number = -1;
  private fail?: (message: string) => void;
  private finishHeld?: () => void;
  private userFinished: boolean = false;
  private awaitingFinal: boolean = false;

  async start(events: SpeechEvents, manual: boolean = false): Promise<void> {
    this.cancel();
    const id = util.generateRandomUUID();
    this.session = id;
    let started = false;
    this.fail = (message: string) => {
      if (this.session === id) {
        this.cancel();
        if (started) {
          events.failed(message);
        } else {
          events.unavailable(message);
        }
      }
    };
    this.timeout(18000, '本机语音引擎启动超时，请重新听写。');
    let confirmed = '';
    let partial = '';
    const complete = () => {
      if (this.session !== id) {
        return;
      }
      if (manual && !started) {
        this.fail?.('本机未能启动长语音听写。');
        return;
      }
      const hold = manual && !this.userFinished;
      const deliver = (): void => {
        if (partial.length > 0) {
          events.failed('仅收到部分识别结果，请检查草稿后发送。');
        } else {
          events.done(confirmed.trim());
        }
      };
      this.release(false);
      if (hold) {
        this.finishHeld = deliver;
        events.held?.();
      } else {
        deliver();
      }
    };
    try {
      let engine = await speechRecognizer.createEngine({
        language: 'zh-CN', online: 1, extraParams: { 'locate': 'CN', 'recognizerMode': manual ? 'long' : 'short' }
      });
      if (this.session !== id) {
        engine.shutdown();
        return;
      }
      this.engine = engine;
      engine.setListener({
        onStart: (key: string, _message: string) => {
          if (key === this.session && !started) {
            started = true;
            if (manual) {
              clearTimeout(this.watchdog);
              this.watchdog = setTimeout(() => this.requestFinal(), MANUAL_LIMIT_MS);
            } else {
              this.timeout(70000, '这一轮未收到结束信号，请检查草稿。');
            }
            events.started();
          }
        },
        onEvent: (_key: string, _code: number, _message: string) => {},
        onResult: (key: string, result: speechRecognizer.SpeechRecognitionResult) => {
          if (key !== this.session) {
            return;
          }
          if (result.isFinal) {
            confirmed += result.result;
            partial = '';
          } else {
            partial = result.result;
          }
          events.draft(confirmed + partial, confirmed.length);
          if (result.isFinal && result.isLast) {
            complete();
          }
        },
        onComplete: (key: string, _message: string) => {
          if (key === this.session) {
            complete();
          }
        },
        onError: (key: string, code: number, _message: string) => {
          if (key === this.session) {
            this.fail?.(speechError(code));
          }
        }
      });
      const options: Record<string, Object> = manual ?
        { 'recognitionMode': 0, 'maxAudioDuration': MANUAL_LIMIT_MS + 15000 } :
        { 'recognitionMode': 0, 'vadBegin': 9000, 'vadEnd': 2000, 'maxAudioDuration': 60000 };
      engine.startListening({
        sessionId: id,
        audioInfo: { audioType: 'pcm', sampleRate: 16000, soundChannel: 1, sampleBit: 16 },
        extraParams: options
      });
    } catch (error) {
      if (this.session === id) {
        this.fail?.(speechError((error as BusinessError).code));
      }
    }
  }

  finish(): void {
    const deliver = this.finishHeld;
    if (deliver) {
      this.finishHeld = undefined;
      deliver();
      return;
    }
    this.userFinished = true;
    this.requestFinal();
  }

  private requestFinal(): void {
    if (this.awaitingFinal || !this.engine || !this.session) {
      return;
    }
    this.awaitingFinal = true;
    try {
      this.timeout(9000, '等待最终识别结果超时，请检查草稿后发送。');
      this.engine.finish(this.session);
    } catch (error) {
      this.fail?.(speechError((error as BusinessError).code));
    }
  }

  cancel(): void {
    this.release(true);
  }

  private release(cancelRecording: boolean): void {
    clearTimeout(this.watchdog);
    const engine = this.engine;
    const id = this.session;
    this.session = '';
    this.engine = undefined;
    this.fail = undefined;
    this.finishHeld = undefined;
    this.userFinished = false;
    this.awaitingFinal = false;
    if (engine) {
      if (cancelRecording && id) {
        try { engine.cancel(id); } catch (_) {}
      }
      try { engine.shutdown(); } catch (_) {}
    }
  }

  private timeout(milliseconds: number, message: string): void {
    clearTimeout(this.watchdog);
    this.watchdog = setTimeout(() => this.fail?.(message), milliseconds);
  }
}
