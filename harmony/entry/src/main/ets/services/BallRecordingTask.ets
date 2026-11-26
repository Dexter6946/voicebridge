import { common, wantAgent } from '@kit.AbilityKit';
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { deviceInfo } from '@kit.BasicServicesKit';

interface RecordingTask {
  owner: common.UIAbilityContext;
  id?: number;
  stopping: boolean;
  onCancelled: () => void;
  listener: (info: backgroundTaskManager.ContinuousTaskCancelInfo) => void;
}

export class BallRecordingTask {
  private queue: Promise<void> = Promise.resolve();
  private active?: RecordingTask;

  // The previous recording must release its task before another recording can acquire it.
  private enqueue(action: () => Promise<void>): Promise<void> {
    const operation = this.queue.then(action);
    this.queue = operation.catch(() => {});
    return operation;
  }

  start(ctx: common.UIAbilityContext, onCancelled: () => void): Promise<void> {
    return this.enqueue(async () => {
      if (deviceInfo.sdkApiVersion < 20) {
        throw new Error('当前系统不支持悬浮听写后台录音。');
      }
      if (this.active && !this.active.stopping && this.active.owner === ctx) {
        this.active.onCancelled = onCancelled;
        return;
      }
      await this.release();
      const notice = await wantAgent.getWantAgent({
        wants: [{ bundleName: ctx.abilityInfo.bundleName, abilityName: ctx.abilityInfo.name }],
        actionType: wantAgent.OperationType.START_ABILITY,
        requestCode: 0,
        actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
      });
      // The cancellation IPC may arrive before startBackgroundRunning returns its task ID.
      const earlyCancellations = new Set<number>();
      const task: RecordingTask = {
        owner: ctx,
        stopping: false,
        onCancelled: onCancelled,
        listener: (info: backgroundTaskManager.ContinuousTaskCancelInfo) => {
          if (this.active !== task) { return; }
          if (task.id === undefined) {
            earlyCancellations.add(info.id);
          } else if (info.id === task.id) {
            this.cancelled(task);
          }
        }
      };
      this.active = task;
      try {
        backgroundTaskManager.on('continuousTaskCancel', task.listener);
        const result = await backgroundTaskManager.startBackgroundRunning(ctx, ['audioRecording'], notice);
        task.id = result.continuousTaskId;
      } catch (error) {
        this.forget(task);
        throw error as Error;
      }
      if (task.id === undefined) {
        await this.release();
        throw new Error('未能确认后台录音任务，请在当前页面听写。');
      }
      if (earlyCancellations.has(task.id)) {
        this.cancelled(task);
        throw new Error('后台录音任务已取消。');
      }
      earlyCancellations.clear();
    });
  }

  stop(): Promise<void> {
    return this.enqueue(() => this.release());
  }

  private async release(): Promise<void> {
    const task = this.active;
    if (!task) {
      return;
    }
    task.stopping = true;
    try {
      if (deviceInfo.sdkApiVersion >= 21 && task.id !== undefined) {
        await backgroundTaskManager.stopBackgroundRunning(task.owner, task.id);
      } else {
        await backgroundTaskManager.stopBackgroundRunning(task.owner);
      }
    } catch (error) {
      if (this.active !== task) { return; }
      const tasks = await backgroundTaskManager.getAllContinuousTasks(task.owner, true);
      const stillPresent = tasks.some(item => task.id !== undefined ? item.continuousTaskId === task.id :
        item.abilityName === task.owner.abilityInfo.name && item.backgroundModes.includes('audioRecording'));
      if (stillPresent) { throw error as Error; }
    }
    this.forget(task);
  }

  private cancelled(task: RecordingTask): void {
    this.forget(task);
    if (!task.stopping) {
      task.onCancelled();
    }
  }

  private forget(task: RecordingTask): void {
    if (this.active !== task) { return; }
    this.active = undefined;
    try { backgroundTaskManager.off('continuousTaskCancel', task.listener); } catch (_) {}
  }
}
