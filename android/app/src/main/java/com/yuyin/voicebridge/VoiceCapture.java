package com.yuyin.voicebridge;

import android.content.Context;
import android.content.Intent;
import android.content.pm.ResolveInfo;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.speech.RecognitionListener;
import android.speech.RecognitionService;
import android.speech.RecognizerIntent;
import android.speech.SpeechRecognizer;

import java.io.IOException;
import java.util.ArrayList;
import java.util.List;

final class VoiceCapture {
    private static final String HUAWEI_PLACEHOLDER =
            "com.huawei.vassistant.voiceui.service.FakeRecognitionService";

    interface Listener {
        void started();

        void level(float value);

        void partial(String text);

        void processing(String status);

        void finished(String text, String status, boolean complete);
    }

    private final Context context;
    private final Listener listener;
    private final Handler main = new Handler(Looper.getMainLooper());
    private SpeechRecognizer speech;
    private volatile AudioRecord recorder;
    private volatile boolean cancelled, stopping;
    private boolean completed, computer;
    private boolean started, speechEnded, nativeRmsSeen;
    private String partial = "";
    private final Runnable timeout =
            () ->
                    finishResult(
                            partial,
                            partial.isEmpty() ? "未收到手机识别结果，请重试。" : "已保留临时识别文字，请核对。",
                            false);
    private final Runnable recordingLimit = this::finish;

    VoiceCapture(Context context, Listener listener) {
        this.context = context.getApplicationContext();
        this.listener = listener;
    }

    private static boolean onDeviceAvailable(Context context) {
        return Build.VERSION.SDK_INT >= 31 && SpeechRecognizer.isOnDeviceRecognitionAvailable(context);
    }

    static boolean available(Context context) {
        if (onDeviceAvailable(context)) return true;
        // Some Huawei builds advertise only this placeholder. It accepts startListening
        // without sending any callbacks, including onReadyForSpeech and onError.
        Intent intent = new Intent(RecognitionService.SERVICE_INTERFACE);
        for (ResolveInfo provider : context.getPackageManager().queryIntentServices(intent, 0)) {
            if (provider.serviceInfo != null && !HUAWEI_PLACEHOLDER.equals(provider.serviceInfo.name)) {
                return true;
            }
        }
        return false;
    }

    void startPhone() {
        try {
            speech =
                    onDeviceAvailable(context)
                            ? SpeechRecognizer.createOnDeviceSpeechRecognizer(context)
                            : SpeechRecognizer.createSpeechRecognizer(context);
            speech.setRecognitionListener(
                    new RecognitionListener() {
                        @Override
                        public void onReadyForSpeech(Bundle args) {
                            notifyStarted();
                        }

                        @Override
                        public void onBeginningOfSpeech() {
                            if (notifyStarted() && !nativeRmsSeen) listener.level(0.52f);
                        }

                        @Override
                        public void onRmsChanged(float rms) {
                            if (Float.isFinite(rms) && notifyStarted()) {
                                nativeRmsSeen = true;
                                listener.level(clampLevel((rms + 2f) / 12f));
                            }
                        }

                        @Override
                        public void onBufferReceived(byte[] buffer) {}

                        @Override
                        public void onEvent(int type, Bundle args) {}

                        @Override
                        public void onEndOfSpeech() {
                            if (!cancelled && !completed) {
                                speechEnded = true;
                                listener.processing("正在整理识别结果…");
                                main.removeCallbacks(timeout);
                                main.postDelayed(timeout, 9000);
                            }
                        }

                        @Override
                        public void onPartialResults(Bundle args) {
                            if (!cancelled && !completed) {
                                String value = first(args);
                                if (!value.isEmpty()) {
                                    if (!nativeRmsSeen && !value.equals(partial) && notifyStarted()) {
                                        listener.level(0.55f);
                                    }
                                    partial = value;
                                    listener.partial(partial);
                                }
                            }
                        }

                        @Override
                        public void onResults(Bundle args) {
                            String result = first(args);
                            if (result.isEmpty())
                                finishResult(
                                        partial,
                                        partial.isEmpty() ? "没有识别到语音。" : "已保留临时识别文字，请核对。",
                                        partial.isEmpty());
                            else finishResult(result, "识别完成，可编辑或发送。", true);
                        }

                        @Override
                        public void onError(int code) {
                            String message;
                            switch (code) {
                                case SpeechRecognizer.ERROR_INSUFFICIENT_PERMISSIONS:
                                    message = "请在系统设置中允许麦克风权限。";
                                    break;
                                case SpeechRecognizer.ERROR_NO_MATCH:
                                case SpeechRecognizer.ERROR_SPEECH_TIMEOUT:
                                    message = "没有听清，请重试。";
                                    break;
                                case SpeechRecognizer.ERROR_NETWORK:
                                case SpeechRecognizer.ERROR_NETWORK_TIMEOUT:
                                    message = "手机语音服务无法联网，可切换为电脑离线识别。";
                                    break;
                                default:
                                    message = "手机语音服务暂不可用，可在设置中切换为电脑离线识别。";
                            }
                            finishResult(
                                    partial,
                                    partial.isEmpty() ? message : "已保留临时识别文字，请核对。",
                                    partial.isEmpty()
                                            && code == SpeechRecognizer.ERROR_SPEECH_TIMEOUT);
                        }
                    });
            Intent recognizer =
                    new Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
                            .putExtra(
                                    RecognizerIntent.EXTRA_LANGUAGE_MODEL,
                                    RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
                            .putExtra(RecognizerIntent.EXTRA_LANGUAGE, "zh-CN")
                            .putExtra(RecognizerIntent.EXTRA_PARTIAL_RESULTS, true)
                            .putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1);
            speech.startListening(recognizer);
            main.postDelayed(timeout, 70000);
        } catch (RuntimeException e) {
            finishResult("", "无法启动手机语音识别，请检查系统语音服务。", false);
        }
    }

    private static String first(Bundle b) {
        ArrayList<String> list =
                b == null ? null : b.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION);
        return list == null || list.isEmpty() || list.get(0) == null ? "" : list.get(0).trim();
    }

    private boolean notifyStarted() {
        if (cancelled || completed || stopping || speechEnded) return false;
        if (!started) {
            started = true;
            listener.started();
        }
        return true;
    }

    private static float clampLevel(float value) {
        return Math.max(0f, Math.min(1f, value));
    }

    private static float pcmLevel(byte[] buffer, int count) {
        long total = 0;
        for (int i = 0; i + 1 < count; i += 2) {
            short sample = (short) ((buffer[i] & 0xff) | (buffer[i + 1] << 8));
            total += sample * sample;
        }
        if (total == 0) return 0f;
        double db = 10 * Math.log10(total / ((count / 2) * 1073741824.0));
        return clampLevel((float) ((db + 53) / 34));
    }

    void startComputer(ReceiverClient receiver) {
        computer = true;
        main.postDelayed(recordingLimit, PcmSpeechSegments.SECONDS_LIMIT * 1000L);
        new Thread(() -> transcribeRecording(receiver), "voicebridge-recorder").start();
    }

    private void transcribeRecording(ReceiverClient receiver) {
        StringBuilder text = new StringBuilder();
        String message;
        boolean complete = false;
        try {
            PcmSpeechSegments pcm = recordPcm();
            if (cancelled) return;
            main.removeCallbacks(recordingLimit);
            if (pcm.size() < 3200) throw new IOException("录音太短，请重新听写。");
            List<byte[]> segments = pcm.finish();
            for (int i = 0; i < segments.size(); i++) {
                if (cancelled) return;
                String progress = segments.size() == 1 ? "电脑正在识别录音…"
                        : "电脑正在识别录音（" + (i + 1) + "/" + segments.size() + "）…";
                main.post(() -> {
                    if (!cancelled && !completed) listener.processing(progress);
                });
                String phrase = receiver.transcribe(segments.get(i));
                if (cancelled) return;
                if (!phrase.isEmpty()) {
                    String draft = text.append(phrase).toString();
                    main.post(() -> {
                        if (!cancelled && !completed) listener.partial(draft);
                    });
                }
            }
            message = text.length() == 0 ? "没有识别到语音。" : "识别完成，可编辑或发送。";
            complete = true;
        } catch (Exception e) {
            message = e.getMessage() == null ? "无法完成电脑离线识别。" : e.getMessage();
            if (text.length() > 0) message += " 已保留识别成功的部分，请核对后发送。";
        }
        String result = text.toString();
        String status = message;
        boolean success = complete;
        main.post(() -> finishResult(result, status, success));
    }

    private PcmSpeechSegments recordPcm() throws IOException {
        if (context.checkSelfPermission(android.Manifest.permission.RECORD_AUDIO)
                != android.content.pm.PackageManager.PERMISSION_GRANTED)
            throw new IOException("请在系统设置中允许使用麦克风。");
        int minimum =
                AudioRecord.getMinBufferSize(
                        PcmSpeechSegments.SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        if (minimum <= 0) throw new IOException("手机不支持 16 kHz 单声道录音。");
        AudioRecord capture =
                new AudioRecord(
                        MediaRecorder.AudioSource.VOICE_RECOGNITION,
                        PcmSpeechSegments.SAMPLE_RATE,
                        AudioFormat.CHANNEL_IN_MONO,
                        AudioFormat.ENCODING_PCM_16BIT,
                        Math.max(minimum * 2, 6400));
        PcmSpeechSegments pcm = new PcmSpeechSegments();
        try {
            if (capture.getState() != AudioRecord.STATE_INITIALIZED)
                throw new IOException("麦克风未能初始化。");
            if (cancelled || stopping) return pcm;
            capture.startRecording();
            recorder = capture;
            if (capture.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING)
                throw new IOException("无法开始录音。");
            main.post(this::notifyStarted);
            byte[] buffer = new byte[3200];
            while (!cancelled && !stopping && pcm.remaining() > 0) {
                int count = capture.read(buffer, 0, Math.min(buffer.length, pcm.remaining()));
                if (count <= 0) {
                    if (stopping || cancelled) break;
                    throw new IOException("麦克风读取中断，请重试。");
                }
                pcm.append(buffer, count);
                float level = pcmLevel(buffer, count);
                main.post(() -> {
                    if (!cancelled && !completed && !stopping) listener.level(level);
                });
            }
        } finally {
            recorder = null;
            try {
                capture.stop();
            } catch (RuntimeException ignored) {
            }
            capture.release();
        }
        return pcm;
    }

    void finish() {
        if (cancelled || completed || stopping) return;
        stopping = true;
        listener.processing(computer ? "正在结束录音…" : "正在整理识别结果…");
        if (computer) {
            AudioRecord active = recorder;
            if (active != null)
                try {
                    active.stop();
                } catch (RuntimeException ignored) {
                }
        } else if (speech != null) {
            try {
                speech.stopListening();
            } catch (RuntimeException ignored) {
            }
            main.removeCallbacks(timeout);
            main.postDelayed(timeout, 9000);
        }
    }

    void cancel() {
        cancelled = true;
        main.removeCallbacks(timeout);
        main.removeCallbacks(recordingLimit);
        AudioRecord active = recorder;
        if (active != null)
            try {
                active.stop();
            } catch (RuntimeException ignored) {
            }
        clearSpeech();
    }

    private void clearSpeech() {
        if (speech != null) {
            try {
                speech.cancel();
            } catch (RuntimeException ignored) {
            }
            speech.destroy();
            speech = null;
        }
    }

    private void finishResult(String result, String message, boolean complete) {
        if (cancelled || completed) return;
        completed = true;
        main.removeCallbacks(timeout);
        main.removeCallbacks(recordingLimit);
        clearSpeech();
        listener.finished(result, message, complete);
    }
}
