package com.yuyin.voicebridge;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.graphics.Color;
import android.graphics.PixelFormat;
import android.graphics.drawable.GradientDrawable;
import android.os.IBinder;
import android.provider.Settings;
import android.util.DisplayMetrics;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.WindowManager;
import android.widget.ImageButton;

import java.util.UUID;

/** Only the shortcut lives outside the app. Microphone capture belongs to the visible editor. */
public final class MicBubble extends Service {
    static final String PREF = "voicebridge";
    static final String ENABLED = "overlayEnabled";
    private static final String STOP = "voicebridge.stopBubble";
    private static final String NONCE = "voicebridge.tap";
    private static String nextTap;
    private static java.lang.ref.WeakReference<MainActivity> foreground =
            new java.lang.ref.WeakReference<>(null);
    private static java.lang.ref.WeakReference<MicBubble> running =
            new java.lang.ref.WeakReference<>(null);

    private WindowManager windows;
    private ImageButton button;
    private WindowManager.LayoutParams position;

    static boolean consumeTap(Intent intent) {
        String value = intent == null ? null : intent.getStringExtra(NONCE);
        if (value == null || !value.equals(nextTap)) return false;
        nextTap = null;
        intent.removeExtra(NONCE);
        return true;
    }

    static void editorVisible(MainActivity activity, boolean visible) {
        if (visible) foreground = new java.lang.ref.WeakReference<>(activity);
        else if (foreground.get() == activity) foreground.clear();
        MicBubble service = running.get();
        if (service != null && service.button != null) service.updateLabel();
    }

    private void updateLabel() {
        String appName = getString(R.string.app_name);
        button.setContentDescription(
                foreground.get() == null ? "打开 " + appName + " 听写" : "收起 " + appName + "，返回上个应用");
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int id) {
        if (intent != null && STOP.equals(intent.getAction())) {
            getSharedPreferences(PREF, MODE_PRIVATE).edit().putBoolean(ENABLED, false).apply();
            stopSelf();
            return START_NOT_STICKY;
        }
        if (!Settings.canDrawOverlays(this)
                || !getSharedPreferences(PREF, MODE_PRIVATE).getBoolean(ENABLED, false)) {
            stopSelf();
            return START_NOT_STICKY;
        }
        try {
            NotificationManager manager = getSystemService(NotificationManager.class);
            manager.createNotificationChannel(
                    new NotificationChannel(
                            "voice_shortcut", "悬浮麦克风", NotificationManager.IMPORTANCE_LOW));
            PendingIntent open =
                    PendingIntent.getActivity(
                            this,
                            1,
                            new Intent(this, MainActivity.class),
                            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
            PendingIntent stop =
                    PendingIntent.getService(
                            this,
                            2,
                            new Intent(this, MicBubble.class).setAction(STOP),
                            PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
            Notification note =
                    new Notification.Builder(this, "voice_shortcut")
                            .setSmallIcon(R.drawable.ic_mic)
                            .setContentTitle(getString(R.string.app_name))
                            .setContentText("悬浮麦克风已开启")
                            .setContentIntent(open)
                            .addAction(new Notification.Action.Builder(null, "关闭", stop).build())
                            .setOnlyAlertOnce(true)
                            .setOngoing(true)
                            .build();
            startForeground(43821, note);
            if (button == null) attach();
            running = new java.lang.ref.WeakReference<>(this);
        } catch (RuntimeException unavailable) {
            getSharedPreferences(PREF, MODE_PRIVATE).edit().putBoolean(ENABLED, false).apply();
            stopSelf();
        }
        return START_NOT_STICKY;
    }

    private int dp(float v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    // Drag coordinates use the physical left edge. Taps dispatch through ImageButton.performClick
    // for accessibility.
    @android.annotation.SuppressLint({"RtlHardcoded", "ClickableViewAccessibility"})
    private void attach() {
        windows = getSystemService(WindowManager.class);
        int size = dp(54);
        position =
                new WindowManager.LayoutParams(
                        size,
                        size,
                        WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
                        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE
                                | WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL,
                        PixelFormat.TRANSLUCENT);
        position.gravity = Gravity.TOP | Gravity.LEFT;
        DisplayMetrics metrics = getResources().getDisplayMetrics();
        position.x =
                Math.max(
                        0,
                        Math.min(
                                metrics.widthPixels - size,
                                getSharedPreferences(PREF, MODE_PRIVATE).getInt("bubbleX", 4)));
        position.y =
                Math.max(
                        0,
                        Math.min(
                                metrics.heightPixels - size,
                                getSharedPreferences(PREF, MODE_PRIVATE)
                                        .getInt("bubbleY", metrics.heightPixels / 3)));
        button = new ImageButton(this);
        GradientDrawable shape = new GradientDrawable();
        shape.setShape(GradientDrawable.OVAL);
        shape.setColor(Color.rgb(29, 81, 105));
        shape.setStroke(dp(2), Color.rgb(188, 228, 239));
        button.setBackground(shape);
        button.setImageResource(R.drawable.ic_mic);
        button.setPadding(dp(12), dp(12), dp(12), dp(12));
        updateLabel();
        button.setOnClickListener(
                v -> {
                    MainActivity editor = foreground.get();
                    if (editor != null) {
                        editor.closeFromBubble();
                        return;
                    }
                    nextTap = UUID.randomUUID().toString();
                    Intent open =
                            new Intent(this, MainActivity.class)
                                    .putExtra(NONCE, nextTap)
                                    .addFlags(
                                            Intent.FLAG_ACTIVITY_NEW_TASK
                                                    | Intent.FLAG_ACTIVITY_CLEAR_TOP
                                                    | Intent.FLAG_ACTIVITY_SINGLE_TOP);
                    try {
                        startActivity(open);
                    } catch (RuntimeException ignored) {
                        nextTap = null;
                    }
                });
        button.setOnTouchListener(
                new View.OnTouchListener() {
                    private float downX, downY;
                    private int startX, startY;
                    private boolean dragged;

                    @Override
                    public boolean onTouch(View v, MotionEvent e) {
                        switch (e.getActionMasked()) {
                            case MotionEvent.ACTION_DOWN:
                                downX = e.getRawX();
                                downY = e.getRawY();
                                startX = position.x;
                                startY = position.y;
                                dragged = false;
                                return true;
                            case MotionEvent.ACTION_MOVE:
                                float x = e.getRawX() - downX, y = e.getRawY() - downY;
                                if (Math.hypot(x, y) > dp(7)) dragged = true;
                                if (dragged) {
                                    DisplayMetrics bounds = getResources().getDisplayMetrics();
                                    position.x =
                                            Math.max(
                                                    0,
                                                    Math.min(
                                                            bounds.widthPixels - size,
                                                            startX + Math.round(x)));
                                    position.y =
                                            Math.max(
                                                    0,
                                                    Math.min(
                                                            bounds.heightPixels - size,
                                                            startY + Math.round(y)));
                                    windows.updateViewLayout(button, position);
                                }
                                return true;
                            case MotionEvent.ACTION_UP:
                                if (dragged) {
                                    DisplayMetrics bounds = getResources().getDisplayMetrics();
                                    position.x =
                                            position.x + size / 2 < bounds.widthPixels / 2
                                                    ? 3
                                                    : Math.max(0, bounds.widthPixels - size - 3);
                                    windows.updateViewLayout(button, position);
                                    getSharedPreferences(PREF, MODE_PRIVATE)
                                            .edit()
                                            .putInt("bubbleX", position.x)
                                            .putInt("bubbleY", position.y)
                                            .apply();
                                } else {
                                    v.performClick();
                                }
                                return true;
                            default:
                                return true;
                        }
                    }
                });
        windows.addView(button, position);
    }

    @Override
    public void onDestroy() {
        if (running.get() == this) running.clear();
        if (button != null && button.getParent() != null) {
            try {
                windows.removeView(button);
            } catch (RuntimeException ignored) {
            }
        }
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }
}
