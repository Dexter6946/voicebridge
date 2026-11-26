package com.yuyin.voicebridge;

import android.content.Context;
import android.content.Intent;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.speech.RecognitionListener;
import android.speech.RecognizerIntent;
import android.speech.SpeechRecognizer;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.util.ArrayList;

final class VoiceCapture {
    interface Listener {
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

    static boolean available(Context context) {
        return (Build.VERSION.SDK_INT >= 31
                        && SpeechRecognizer.isOnDeviceRecognitionAvailable(context))
                || SpeechRecognizer.isRecognitionAvailable(context);
    }

    void startPhone() {
        try {
            speech =
                    Build.VERSION.SDK_INT >= 31
                                    && SpeechRecognizer.isOnDeviceRecognitionAvailable(context)
                            ? SpeechRecognizer.createOnDeviceSpeechRecognizer(context)
                            : SpeechRecognizer.createSpeechRecognizer(context);
            speech.setRecognitionListener(
                    new RecognitionListener() {
                        @Override
                        public void onReadyForSpeech(Bundle args) {}

                        @Override
                        public void onBeginningOfSpeech() {}

                        @Override
                        public void onRmsChanged(float rms) {}

                        @Override
                        public void onBufferReceived(byte[] buffer) {}

                        @Override
                        public void onEvent(int type, Bundle args) {}

                        @Override
                        public void onEndOfSpeech() {
                            if (!cancelled && !completed) {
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

    void startComputer(ReceiverClient receiver) {
        computer = true;
        main.postDelayed(recordingLimit, 60000);
        new Thread(
                        () -> {
                            String text = "", message;
                            boolean complete = false;
                            try {
                                byte[] audio = recordPcm();
                                if (cancelled) return;
                                main.removeCallbacks(recordingLimit);
                                if (audio.length < 3200) throw new IOException("录音太短，请重新听写。");
                                main.post(
                                        () -> {
                                            if (!cancelled && !completed)
                                                listener.processing("正在由电脑离线识别…");
                                        });
                                text = receiver.transcribe(audio);
                                message = text.isEmpty() ? "没有识别到语音。" : "识别完成，可编辑或发送。";
                                complete = true;
                            } catch (Exception e) {
                                message = e.getMessage() == null ? "无法完成电脑离线识别。" : e.getMessage();
                            }
                            final String result = text, status = message;
                            final boolean success = complete;
                            main.post(() -> finishResult(result, status, success));
                        },
                        "voicebridge-recorder")
                .start();
    }

    private byte[] recordPcm() throws IOException {
        if (context.checkSelfPermission(android.Manifest.permission.RECORD_AUDIO)
                != android.content.pm.PackageManager.PERMISSION_GRANTED)
            throw new IOException("请在系统设置中允许使用麦克风。");
        int minimum =
                AudioRecord.getMinBufferSize(
                        16000, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
        if (minimum <= 0) throw new IOException("手机不支持 16 kHz 单声道录音。");
        AudioRecord capture =
                new AudioRecord(
                        MediaRecorder.AudioSource.VOICE_RECOGNITION,
                        16000,
                        AudioFormat.CHANNEL_IN_MONO,
                        AudioFormat.ENCODING_PCM_16BIT,
                        Math.max(minimum * 2, 6400));
        ByteArrayOutputStream pcm = new ByteArrayOutputStream();
        try {
            if (capture.getState() != AudioRecord.STATE_INITIALIZED)
                throw new IOException("麦克风未能初始化。");
            if (cancelled || stopping) return new byte[0];
            capture.startRecording();
            recorder = capture;
            if (capture.getRecordingState() != AudioRecord.RECORDSTATE_RECORDING)
                throw new IOException("无法开始录音。");
            byte[] buffer = new byte[3200];
            while (!cancelled && !stopping && pcm.size() < 1920000) {
                int count = capture.read(buffer, 0, Math.min(buffer.length, 1920000 - pcm.size()));
                if (count <= 0) {
                    if (stopping || cancelled) break;
                    throw new IOException("麦克风读取中断，请重试。");
                }
                pcm.write(buffer, 0, count - count % 2);
            }
        } finally {
            recorder = null;
            try {
                capture.stop();
            } catch (RuntimeException ignored) {
            }
            capture.release();
        }
        return pcm.toByteArray();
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
