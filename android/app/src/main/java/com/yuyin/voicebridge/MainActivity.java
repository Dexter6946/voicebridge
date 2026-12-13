package com.yuyin.voicebridge;

import android.Manifest;
import android.animation.ValueAnimator;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Insets;
import android.graphics.Rect;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.Settings;
import android.text.Editable;
import android.text.InputFilter;
import android.text.InputType;
import android.text.SpannableString;
import android.text.TextUtils;
import android.text.TextWatcher;
import android.text.method.PasswordTransformationMethod;
import android.text.style.ImageSpan;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewConfiguration;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.view.animation.AccelerateDecelerateInterpolator;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputMethodManager;
import android.widget.*;

import com.yuyin.voicebridge.ReceiverClient.TaskProvider;

import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Date;
import java.util.EnumSet;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Objects;
import java.util.Set;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final String CHAT_UNAVAILABLE = "原聊天已删除或不可用，请重新选择发送对象。";
    private static final String DRAFT_HINT = "写下或口述提示词";
    private static final String RELEASES = "https://github.com/Dexter6946/voicebridge/releases";
    private static final long COMPLETION_POLL_MS = 1_800;
    private static final long TASK_PRESENCE_POLL_MS = 2_500;
    private static final long CONNECTION_HEARTBEAT_MS = 5_000;
    private enum Page {
        DRAFT,
        PAIR,
        TASKS,
        SETTINGS,
        PHRASES,
        ABOUT,
        FAQ,
        AGREEMENT,
        PRIVACY,
        CONSENT
    }

    private enum TaskScope { RECENT, PROJECTS, PROJECT }

    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService network = Executors.newSingleThreadExecutor();
    private final ExecutorService taskNetwork = Executors.newFixedThreadPool(2);
    private final ExecutorService heartbeatNetwork = Executors.newSingleThreadExecutor();
    private ScreenStyle ui;
    private HarmonyPanels harmonyPanels;
    private LocalStore store;
    private SharedPreferences prefs;
    private FrameLayout root, pageHost, recordFrame;
    private HarmonyBackdrop backdrop, settingsAtmosphere;
    private DeliveryVisual deliveryVisual;
    private NavigationWaveVisual navigationWave;
    private LinearLayout paper;
    private Page page;
    private EditText editor, addressBox, codeBox;
    private TextView statusView, pairHint, taskTargetValue, completionPreview,
            lastDeliveredView, draftNotice;
    private View taskTargetChevron, taskTargetRule, taskTargetStatus, homeConnection, settingsControl,
            pairingBack, codeVisibility;
    private Button record, send, phrases, unlock, connect, busyNewChat;
    private LinearLayout taskTarget;
    private ScrollView taskList, completionScroll;
    private ReceiverClient receiver;
    private ReceiverClient heartbeatReceiver;
    private int heartbeatGeneration;
    private boolean heartbeatInFlight;
    private final Runnable connectionHeartbeat = this::sendConnectionHeartbeat;
    private VoiceCapture capture;
    private ListeningVisual listeningVisual;
    private long listeningAt, voiceAnimationAt;
    private ValueAnimator recordExpansion;
    private int recordHeight, heldPointer = -1;
    private boolean keyboardVisible;
    private final Rect systemInsets = new Rect();
    private String draft = "", status = "", connectionStatus = "", preview = "", lastDelivered = "";
    private LocalStore.Draft pending;
    private DesktopCompletion.Origin completionOrigin;
    private DesktopCompletion desktopCompletion;
    private ReceiverClient completionReceiver;
    private int completionGeneration;
    private boolean completionInFlight;
    private final Runnable completionPoll = this::pollDesktopCompletion;
    private long completionSubmitAt;
    private final Runnable refreshCompletionSubmit = this::sync;
    private LocalStore.Recipient selectedRecipient;
    private LocalStore.Recipient busyNewTarget;
    private int busyOfferGeneration;
    private TaskProvider taskProvider = TaskProvider.CODEX;
    private EnumSet<TaskProvider> visibleDesktopAgents = EnumSet.noneOf(TaskProvider.class);
    private boolean loadingTasks, taskProviderClosed, probingTaskPresence;
    private TaskScope taskScope = TaskScope.RECENT;
    private ReceiverClient.TaskProject taskProject;
    private ReceiverClient.TaskPage recentTasks, projectTasks;
    private String taskError = "", taskCreateError = "";
    private ReceiverClient observedReceiver, unsupportedStatusReceiver;
    private ReceiverClient unsupportedDeletionReceiver;
    private boolean probingCodexDeletions;
    private String observedTaskId, unsupportedStatusTask;
    private String observedStatus = "";
    private volatile int taskGeneration;
    private boolean supportsSubmit,
            sending,
            checking,
            updating,
            finishing,
            waitingOverlay,
            foreground;
    private boolean startAfterPermission;
    private int connectionGeneration;
    private HeldDelivery heldDelivery;
    private boolean draftNeedsManualSend;

    private static final class HeldDelivery {
        final ReceiverClient receiver;
        final LocalStore.Recipient recipient;
        boolean released, foregroundLost;

        HeldDelivery(ReceiverClient receiver, LocalStore.Recipient recipient) {
            this.receiver = receiver;
            this.recipient = recipient;
        }
    }
    private final Runnable saveText =
            () -> {
                if (pending == null && store != null && store.saveDraft(draft, completionOrigin, draftNeedsManualSend)
                        && draft.isEmpty()) {
                    completionOrigin = null;
                }
            };
    private final Runnable taskPresencePoll = this::pollTaskState;

    @Override
    public void onCreate(Bundle state) {
        super.onCreate(state);
        ui = new ScreenStyle(this);
        store = new LocalStore(this);
        prefs = getSharedPreferences(MicBubble.PREF, MODE_PRIVATE);
        if (prefs.contains("review")) prefs.edit().remove("review").apply();
        selectedRecipient = store.recipient();
        LocalStore.Draft saved = store.draft();
        draft = saved.text;
        pending = saved.pending() ? saved : null;
        completionOrigin = saved.completion;
        draftNeedsManualSend = saved.manualSendRequired;
        if (pending != null) status = "上次发送尚未确认，请向原电脑重试。";
        page = prefs.contains("address") || !draft.isEmpty() ? Page.DRAFT : Page.PAIR;
        if (state != null) {
            if (!draftNeedsManualSend && pending == null && !draft.isEmpty() && state.getBoolean("retryHeldSend")) {
                draftNeedsManualSend = true;
                flushDraft();
            }
            try {
                page = Page.valueOf(state.getString("page", page.name()));
            } catch (IllegalArgumentException ignored) {
            }
            TaskProvider savedProvider = TaskProvider.fromKey(state.getString("taskProvider"));
            if (savedProvider != null) taskProvider = savedProvider;
            else if (state.getBoolean("workBuddy")) taskProvider = TaskProvider.WORKBUDDY;
        }
        if (MicBubble.consumeTap(getIntent())) {
            page = Page.DRAFT;
        }
        if (!privacyAccepted()) page = Page.CONSENT;
        root = new FrameLayout(this);
        backdrop = new HarmonyBackdrop(this);
        root.addView(backdrop, new FrameLayout.LayoutParams(-1, -1));
        pageHost = new FrameLayout(this);
        root.addView(pageHost, new FrameLayout.LayoutParams(-1, -1));
        settingsAtmosphere = new HarmonyBackdrop(this, true);
        settingsAtmosphere.setBlurSource(backdrop, pageHost);
        root.addView(settingsAtmosphere, new FrameLayout.LayoutParams(-1, -1));
        deliveryVisual = new DeliveryVisual(this);
        root.addView(deliveryVisual, new FrameLayout.LayoutParams(-1, -1));
        navigationWave = new NavigationWaveVisual(this);
        root.addView(navigationWave, new FrameLayout.LayoutParams(-1, -1));
        setContentView(root);
        if (Build.VERSION.SDK_INT >= 28) {
            WindowManager.LayoutParams window = getWindow().getAttributes();
            window.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            getWindow().setAttributes(window);
        }
        if (Build.VERSION.SDK_INT >= 30) {
            getWindow().setDecorFitsSystemWindows(false);
            getWindow().setStatusBarContrastEnforced(false);
            getWindow().setNavigationBarContrastEnforced(false);
            root.setOnApplyWindowInsetsListener(
                    (v, insets) -> {
                        Insets bars = insets.getInsets(
                                WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
                        systemInsets.set(bars.left, bars.top, bars.right, bars.bottom);
                        Insets ime = insets.getInsets(WindowInsets.Type.ime());
                        keyboardVisible = insets.isVisible(WindowInsets.Type.ime());
                        pageHost.setPadding(systemInsets.left, systemInsets.top, systemInsets.right,
                                Math.max(systemInsets.bottom, ime.bottom));
                        updateAtmosphere();
                        if (recordFrame != null)
                            recordFrame.setVisibility(keyboardVisible ? View.GONE : View.VISIBLE);
                        return insets;
                    });
            root.requestApplyInsets();
        } else {
            pageHost.getViewTreeObserver().addOnGlobalLayoutListener(() -> {
                Rect visible = new Rect();
                root.getWindowVisibleDisplayFrame(visible);
                int[] location = new int[2];
                root.getLocationOnScreen(location);
                int covered = Math.max(0, location[1] + root.getHeight() - visible.bottom);
                boolean ime = covered > ui.d(130)
                        || root.getRootView().getHeight() - root.getHeight() > ui.d(130);
                int keyboardPadding = ime ? covered : 0;
                if (pageHost.getPaddingBottom() != keyboardPadding) pageHost.setPadding(0, 0, 0, keyboardPadding);
                if (ime == keyboardVisible) return;
                keyboardVisible = ime;
                updateAtmosphere();
                if (recordFrame != null)
                    recordFrame.setVisibility(ime ? View.GONE : View.VISIBLE);
            });
        }
        if (Build.VERSION.SDK_INT >= 33)
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(0, this::back);
        render();
        if (privacyAccepted() && prefs.contains("address"))
            pair(prefs.getString("address", ""), prefs.getString("code", ""), false);
    }

    @Override
    public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (!focused) return;
        boolean immersive = !isInMultiWindowMode();
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController controller = getWindow().getInsetsController();
            if (controller == null) return;
            controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            if (immersive) controller.hide(WindowInsets.Type.systemBars());
            else controller.show(WindowInsets.Type.systemBars());
        } else {
            getWindow().getDecorView().setSystemUiVisibility(immersive
                    ? View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                            | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                            | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                    : 0);
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        if (MicBubble.consumeTap(intent) && privacyAccepted()) {
            if (page == Page.TASKS) resetTaskPicker();
            hideKeyboard();
            page = Page.DRAFT;
            render();
        }
    }

    @Override
    protected void onSaveInstanceState(Bundle out) {
        super.onSaveInstanceState(out);
        out.putString("page", page.name());
        out.putString("taskProvider", taskProvider.key);
    }

    @Override
    protected void onResume() {
        super.onResume();
        foreground = true;
        if (!privacyAccepted()) return;
        MicBubble.editorVisible(this, true);
        if (!sending) refreshPending();
        if (waitingOverlay) {
            waitingOverlay = false;
            if (Settings.canDrawOverlays(this)) enableBubble();
            else {
                status = "尚未允许悬浮显示。";
                if (page == Page.DRAFT) render();
            }
        } else if (prefs.getBoolean(MicBubble.ENABLED, false) && Settings.canDrawOverlays(this)) {
            try {
                startForegroundService(new Intent(this, MicBubble.class));
            } catch (RuntimeException ignored) {
            }
        }
        startMicAfterPermission();
        if (page == Page.TASKS && receiver != null) {
            taskGeneration++;
            loadingTasks = false;
            loadTasks("");
        }
        sync();
        scheduleTaskPresence();
    }

    @Override
    protected void onPause() {
        foreground = false;
        if (heldDelivery != null) heldDelivery.foregroundLost = true;
        main.removeCallbacks(taskPresencePoll);
        syncConnectionHeartbeat();
        navigationWave.clear();
        deliveryVisual.clear();
        syncCompletionPolling();
        if (listeningVisual != null) listeningVisual.setListening(0);
        MicBubble.editorVisible(this, false);
        flushDraft();
        super.onPause();
    }

    @Override
    protected void onStop() {
        heldPointer = -1;
        interruptVoice("听写已停止。");
        super.onStop();
    }

    @Override
    protected void onDestroy() {
        if (capture != null) {
            capture.cancel();
            capture = null;
        }
        main.removeCallbacks(saveText);
        main.removeCallbacks(taskPresencePoll);
        main.removeCallbacks(completionPoll);
        main.removeCallbacks(connectionHeartbeat);
        main.removeCallbacks(refreshCompletionSubmit);
        network.shutdown();
        taskNetwork.shutdownNow();
        heartbeatNetwork.shutdownNow();
        store.close();
        super.onDestroy();
    }

    // API 33+ uses the native OnBackInvokedDispatcher registered in onCreate.
    @android.annotation.SuppressLint("GestureBackNavigation")
    @Override
    public void onBackPressed() {
        back();
    }

    private void back() {
        if (navigationWave.getVisibility() == View.VISIBLE) {
            navigationWave.clear();
            return;
        }
        if (page == Page.PAIR && checking) return;
        if (sending) {
            toast("正在等待电脑回执。");
            return;
        }
        if (page == Page.CONSENT) {
            finish();
            return;
        }
        if (page == Page.AGREEMENT || page == Page.PRIVACY) {
            go(Page.ABOUT);
            return;
        }
        if (page == Page.ABOUT || page == Page.FAQ) {
            go(Page.SETTINGS);
            return;
        }
        if (page == Page.SETTINGS) panels().resetSettings();
        if (page == Page.PHRASES) panels().resetPhrases();
        if (page == Page.TASKS && taskScope == TaskScope.PROJECT) {
            showTaskScope(TaskScope.PROJECTS, null);
            return;
        }
        if (page != Page.DRAFT) {
            go(Page.DRAFT);
            return;
        }
        interruptVoice("听写已停止。");
        moveTaskToBack(true);
    }

    void closeFromBubble() {
        if (sending) {
            toast("正在等待电脑回执。");
            return;
        }
        heldPointer = -1;
        startAfterPermission = false;
        interruptVoice("听写已停止。");
        flushDraft();
        hideKeyboard();
        moveTaskToBack(true);
    }

    private void flushDraft() {
        main.removeCallbacks(saveText);
        saveText.run();
    }

    private void toast(String s) {
        Toast.makeText(this, s, Toast.LENGTH_SHORT).show();
    }

    private void go(Page target) {
        if (sending) return;
        if (capture != null && target != Page.DRAFT) {
            toast("请先结束听写。");
            return;
        }
        if (page == Page.PAIR && checking) {
            connectionGeneration++;
            checking = false;
        }
        if (page == Page.TASKS && target != Page.TASKS) {
            resetTaskPicker();
        }
        hideKeyboard();
        flushDraft();
        deliveryVisual.clear();
        page = target;
        render();
    }

    private void hideKeyboard() {
        View focus = getCurrentFocus();
        if (focus != null)
            getSystemService(InputMethodManager.class)
                    .hideSoftInputFromWindow(focus.getWindowToken(), 0);
    }

    private boolean settingsScreen() {
        return page == Page.SETTINGS || page == Page.FAQ || page == Page.ABOUT
                || page == Page.AGREEMENT || page == Page.PRIVACY;
    }

    private boolean shortScreen() {
        return getResources().getConfiguration().screenHeightDp < 390;
    }

    private void refreshTheme() {
        refreshTheme(prefs.getFloat("themeHue", 210f), prefs.getBoolean("themeIce", true));
    }

    private void refreshTheme(float hue, boolean ice) {
        ui.useTheme(hue, ice);
        backdrop.setTheme(hue, ice);
        settingsAtmosphere.setTheme(hue, ice);
        deliveryVisual.setTheme(ui.motionHue);
        navigationWave.setTheme(ui.motionHue);
        updateAtmosphere();
    }

    private void updateAtmosphere() {
        boolean settings = settingsScreen();
        backdrop.setTintEnabled(!settings);
        backdrop.setAtmosphere(false, false, systemInsets.top, systemInsets.bottom,
                systemInsets.left, systemInsets.right);
        settingsAtmosphere.setVisibility(settings ? View.VISIBLE : View.GONE);
        if (settings) settingsAtmosphere.setAtmosphere(true, keyboardVisible, systemInsets.top,
                systemInsets.bottom, systemInsets.left, systemInsets.right);
    }

    private void render() {
        int previousTaskScroll = taskList == null ? 0 : taskList.getScrollY();
        refreshTheme();
        taskList = null;
        editor = null;
        completionScroll = null;
        addressBox = null;
        codeBox = null;
        record = null;
        recordFrame = null;
        if (recordExpansion != null) recordExpansion.cancel();
        recordHeight = 0;
        listeningVisual = null;
        send = null;
        unlock = null;
        connect = null;
        busyNewChat = null;
        taskTarget = null;
        taskTargetValue = null;
        taskTargetChevron = null;
        taskTargetRule = null;
        pairHint = null;
        statusView = null;
        pageHost.removeAllViews();
        FrameLayout.LayoutParams sp =
                new FrameLayout.LayoutParams(-1, -1, Gravity.TOP | Gravity.CENTER_HORIZONTAL);
        if (page != Page.TASKS && page != Page.CONSENT
                && getResources().getConfiguration().screenWidthDp > 640) sp.width = ui.d(640);
        paper = ui.column();
        paper.setFocusableInTouchMode(true);
        if (page != Page.TASKS && page != Page.PHRASES && page != Page.CONSENT) {
            boolean compact = !settingsScreen() && shortScreen();
            paper.setPadding(ui.d(20), ui.d(compact ? 6 : 14), ui.d(20), ui.d(compact ? 8 : 18));
        }
        if (settingsScreen()) {
            ScrollView scroll = new ScrollView(this);
            scroll.setFillViewport(true);
            scroll.setClipToPadding(false);
            scroll.setVerticalScrollBarEnabled(false);
            pageHost.addView(scroll, sp);
            scroll.addView(paper);
        } else {
            pageHost.addView(paper, sp);
        }
        if (page == Page.CONSENT) secondaryPage();
        else if (page == Page.DRAFT) {
            panelHeader(getString(R.string.app_name));
            draftPage();
        } else if (page == Page.PAIR) {
            panelHeader("电脑连接");
            pairPage();
        } else if (page == Page.TASKS) {
            tasksPage();
            if (previousTaskScroll > 0 && taskList != null) {
                ScrollView list = taskList;
                list.post(() -> list.scrollTo(0, previousTaskScroll));
            }
        } else if (page == Page.PHRASES) phrasesPage();
        else {
            panelHeader(pageTitle());
            secondaryPage();
        }
        sync();
        scheduleTaskPresence();
    }

    private void panelHeader(String title) {
        LinearLayout header = ui.row();
        ui.height(paper, header, 46, 0);
        boolean home = page == Page.DRAFT;
        settingsControl = null;
        pairingBack = null;
        if (!home) {
            View back = ui.iconButton(ScreenStyle.Glyph.BACK, ui.onCanvas, true, this::back);
            back.setId(R.id.backButton);
            back.setContentDescription(page == Page.PAIR ? "返回听写" : "返回");
            if (page == Page.PAIR) pairingBack = back;
            header.addView(back, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        }
        int size = home ? 32 : 28;
        TextView caption = ui.label(title, size, ui.onCanvas, true);
        caption.setLetterSpacing(1.4f / size);
        caption.setSingleLine(true);
        caption.setEllipsize(TextUtils.TruncateAt.END);
        ui.weight(header, caption, home ? 0 : 12);
        if (home) {
            settingsControl = ui.iconButton(ScreenStyle.Glyph.GEAR, ui.onCanvas, true, this::openSettings);
            settingsControl.setId(R.id.settingsButton);
            settingsControl.setContentDescription("听写设置");
            header.addView(settingsControl, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        }
    }

    private void openSettings() {
        if (keyboardVisible) go(Page.SETTINGS);
        else navigationWave.navigateFrom(root, settingsControl, () -> go(Page.SETTINGS));
    }

    private void draftPage() {
        LinearLayout card = ui.column();
        ui.glass(card);
        LinearLayout.LayoutParams cardParams = new LinearLayout.LayoutParams(-1, 0, 1);
        cardParams.topMargin = ui.d(shortScreen() ? 8 : 14);
        paper.addView(card, cardParams);
        LinearLayout connection = ui.row();
        homeConnection = connection;
        connection.setId(R.id.connectionButton);
        connection.setPadding(ui.d(16), 0, ui.d(14), 0);
        connection.setBackground(ui.press(null, 21));
        connection.setOnClickListener(v -> go(Page.PAIR));
        connection.setFocusable(true);
        ui.pressScale(connection);
        boolean paired = receiver != null;
        String address = paired ? receiver.address() : "";
        connection.setContentDescription(paired ? "Wi-Fi 已连接，" + address + "，更换电脑" : "连接电脑");
        addGlyph(connection, ScreenStyle.Glyph.WIFI, paired ? ui.primary : ui.muted, 19, 0);
        TextView connectionLabel = ui.label(paired ? "Wi-Fi 已连接" : "连接电脑", 15, ui.ink, false);
        LinearLayout.LayoutParams labelParams = new LinearLayout.LayoutParams(-2, -2);
        labelParams.setMarginStart(ui.d(10));
        connection.addView(connectionLabel, labelParams);
        TextView endpoint = ui.label(address, 14, ui.muted, false);
        endpoint.setGravity(Gravity.END | Gravity.CENTER_VERTICAL);
        endpoint.setSingleLine(true);
        endpoint.setEllipsize(TextUtils.TruncateAt.END);
        ui.weight(connection, endpoint, 10);
        addGlyph(connection, ScreenStyle.Glyph.NEXT, ui.muted, 14, 10);
        ui.height(card, connection, 50, 0);
        ui.divider(card, 16);

        LinearLayout floating = ui.row();
        floating.setPadding(ui.d(16), 0, ui.d(16), 0);
        ui.weight(floating, ui.label("悬浮听写", 16, ui.ink, false), 0);
        Switch bubble = ui.toggle("悬浮听写", prefs.getBoolean(MicBubble.ENABLED, false));
        bubble.setId(R.id.overlaySwitch);
        bubble.setOnCheckedChangeListener((v, enabled) -> changeHomeBubble(enabled));
        floating.addView(bubble, new LinearLayout.LayoutParams(ui.d(36), ui.d(26)));
        ui.height(card, floating, 54, 0);
        ui.divider(card, 16);

        taskTarget = ui.row();
        taskTarget.setId(R.id.taskTarget);
        taskTarget.setPadding(ui.d(16), 0, ui.d(14), 0);
        taskTarget.setBackground(ui.press(recipient().creating() ? ui.shape(ui.secondary, 18, 0) : null, 18));
        taskTarget.setOnClickListener(v -> openTasks());
        ui.pressScale(taskTarget);
        taskTarget.addView(ui.label("发送到", 14, ui.muted, false));
        taskTargetValue = ui.label("", 15, ui.ink, true);
        taskTargetValue.setMaxLines(2);
        taskTargetValue.setEllipsize(TextUtils.TruncateAt.END);
        ui.weight(taskTarget, taskTargetValue, 10);
        taskTargetStatus = new View(this);
        taskTargetStatus.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams statusDot = new LinearLayout.LayoutParams(ui.d(10), ui.d(10));
        statusDot.setMarginStart(ui.d(10));
        taskTarget.addView(taskTargetStatus, statusDot);
        taskTargetChevron = addGlyph(taskTarget, ScreenStyle.Glyph.NEXT, ui.muted, 14, 10);
        ui.height(card, taskTarget, 46, 0);
        taskTargetRule = ui.divider(card, 16);

        LinearLayout draftPanel = ui.column();
        draftPanel.setPadding(ui.d(18), ui.d(14), ui.d(18), ui.d(8));
        card.addView(draftPanel, new LinearLayout.LayoutParams(-1, 0, 1));
        FrameLayout textLayer = new FrameLayout(this);
        draftPanel.addView(textLayer, new LinearLayout.LayoutParams(-1, 0, 1));
        editor = ui.field(DRAFT_HINT);
        editor.setId(R.id.draftText);
        editor.setTextSize(19);
        editor.setLineSpacing(ui.d(4), 1f);
        editor.setBackgroundColor(Color.TRANSPARENT);
        editor.setPadding(0, ui.d(6), 0, ui.d(6));
        editor.setSingleLine(false);
        editor.setInputType(
                InputType.TYPE_CLASS_TEXT
                        | InputType.TYPE_TEXT_FLAG_MULTI_LINE
                        | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        editor.setGravity(Gravity.TOP | Gravity.START);
        editor.setFilters(
                new InputFilter[] {new InputFilter.LengthFilter(LocalStore.PROMPT_LIMIT)});
        editor.setText(draft);
        editor.setSelection(editor.length());
        textLayer.addView(editor, new FrameLayout.LayoutParams(-1, -1));
        completionPreview = ui.label("", 19, 0xC2000000 | (ui.muted & 0xFFFFFF), false);
        completionPreview.setGravity(Gravity.TOP | Gravity.START);
        completionPreview.setLineSpacing(ui.d(4), 1f);
        completionPreview.setPadding(0, ui.d(6), 0, ui.d(6));
        completionPreview.setId(R.id.desktopCompletionPreview);
        completionPreview.setOnClickListener(v -> {
            editor.requestFocus();
            getSystemService(InputMethodManager.class).showSoftInput(editor, InputMethodManager.SHOW_IMPLICIT);
        });
        completionScroll = new ScrollView(this);
        completionScroll.setId(R.id.desktopCompletionScroll);
        completionScroll.setVerticalScrollBarEnabled(false);
        completionScroll.addView(completionPreview, new ScrollView.LayoutParams(-1, -2));
        textLayer.addView(completionScroll, new FrameLayout.LayoutParams(-1, -1));
        editor.addTextChangedListener(
                new TextWatcher() {
                    public void beforeTextChanged(CharSequence s, int st, int count, int after) {}

                    public void onTextChanged(CharSequence s, int st, int before, int count) {
                        if (updating || sending || pending != null) return;
                        draft = s.toString();
                        if (draft.trim().isEmpty()) draftNeedsManualSend = false;
                        if (!lastDelivered.isEmpty()) {
                            lastDelivered = "";
                            status = "";
                        }
                        main.removeCallbacks(saveText);
                        if (draft.isEmpty() && completionOrigin != null) saveText.run();
                        else main.postDelayed(saveText, 220);
                        sync();
                    }

                    public void afterTextChanged(Editable e) {}
                });
        draftNotice = ui.label("", 13, ui.muted, false);
        draftNotice.setLineSpacing(ui.d(3), 1f);
        ui.add(draftPanel, draftNotice, 8);
        busyNewChat = ui.button("改发新聊天", false, this::chooseBusyNewChat);
        busyNewChat.setId(R.id.busyNewChat);
        draftPanel.addView(busyNewChat, startActionParams());
        unlock = ui.button("已核对，解锁", false, this::unlock);
        unlock.setId(R.id.unlockDraft);
        draftPanel.addView(unlock, startActionParams());

        LinearLayout footer = ui.column();
        footer.setPadding(ui.d(12), 0, ui.d(12), ui.d(12));
        ui.add(card, footer, 0);
        statusView = ui.label("", 14, ui.ink, false);
        statusView.setLineSpacing(ui.d(3), 1f);
        statusView.setId(R.id.statusText);
        statusView.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        LinearLayout.LayoutParams statusParams = new LinearLayout.LayoutParams(-1, -2);
        statusParams.bottomMargin = ui.d(8);
        footer.addView(statusView, statusParams);
        lastDeliveredView = ui.label("", 15, ui.muted, false);
        lastDeliveredView.setMaxLines(2);
        lastDeliveredView.setEllipsize(TextUtils.TruncateAt.END);
        footer.addView(lastDeliveredView, new LinearLayout.LayoutParams(statusParams));

        LinearLayout actions = ui.row();
        ui.height(footer, actions, 44, 0);
        phrases = ui.button("常用语", false, () -> go(Page.PHRASES));
        phrases.setId(R.id.phrasesButton);
        ui.weight(actions, phrases, 0);
        send = ui.button("发送", true, this::sendOrAcceptCompletion);
        send.setId(R.id.sendButton);
        send.setPadding(ui.d(4), 0, ui.d(4), 0);
        send.setSingleLine(true);
        LinearLayout.LayoutParams sendParams = new LinearLayout.LayoutParams(ui.d(70), ui.d(44));
        sendParams.setMarginStart(ui.d(8));
        actions.addView(send, sendParams);

        recordFrame = new FrameLayout(this);
        recordFrame.setBackground(ui.microphoneSurface());
        recordFrame.setClipToOutline(true);
        recordFrame.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        recordFrame.setOnClickListener(v -> {
            if (record.isEnabled() && !prefs.getBoolean("holdToTalk", false)) mic();
        });
        recordFrame.setOnTouchListener(this::onRecordTouch);
        if (Build.VERSION.SDK_INT >= 28) recordFrame.setOutlineSpotShadowColor(ui.shadow);
        recordFrame.setElevation(ui.d(6));
        ui.height(footer, recordFrame, 56, 8);
        recordHeight = 56;
        recordFrame.setVisibility(keyboardVisible ? View.GONE : View.VISIBLE);
        listeningVisual = new ListeningVisual(this);
        listeningVisual.setStyle(ListeningEffect.load(prefs), false, shortScreen(),
                prefs.getFloat("themeHue", 210f), prefs.getBoolean("themeIce", true));
        recordFrame.addView(listeningVisual, new FrameLayout.LayoutParams(-1, -1));
        record = ui.button("开始听写", true, () -> {
            if (!prefs.getBoolean("holdToTalk", false)) mic();
        });
        record.setId(R.id.recordButton);
        record.setTextSize(18);
        record.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        record.setBackground(ui.press(null, 18));
        record.setOnTouchListener(this::onRecordTouch);
        FrameLayout.LayoutParams recordParams = new FrameLayout.LayoutParams(-1, ui.d(52), Gravity.BOTTOM);
        recordParams.setMargins(ui.d(2), 0, ui.d(2), ui.d(2));
        recordFrame.addView(record, recordParams);
    }

    private LinearLayout.LayoutParams startActionParams() {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-2, ui.d(44));
        params.topMargin = ui.d(8);
        return params;
    }

    private ImageView addGlyph(LinearLayout row, ScreenStyle.Glyph glyph, int color, int size, int gap) {
        ImageView icon = new ImageView(this);
        icon.setImageDrawable(ui.glyph(glyph, color));
        icon.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(ui.d(size), ui.d(size));
        params.setMarginStart(ui.d(gap));
        row.addView(icon, params);
        return icon;
    }

    private LocalStore.Recipient recipient() {
        return pending == null ? selectedRecipient : pending.recipient;
    }

    private static String taskTitle(LocalStore.Recipient target) {
        String title = target.title;
        return title == null || title.isEmpty() ? "所选任务" : title;
    }

    private String taskRecipient() {
        if (selectedRecipient.needsSelection) return "请重新选择发送对象";
        LocalStore.Recipient target = recipient();
        if (!target.isTask()) return "电脑当前输入框";
        TaskProvider provider = target.taskProvider();
        if (provider != null && recipientAgentDisabled()) return provider.title + " · 已关闭";
        return provider == null ? taskTitle(target) : provider.title + " · " + taskTitle(target);
    }

    private void selectRecipient(LocalStore.Recipient target) {
        store.selectRecipient(target);
        selectedRecipient = target;
        if (!Objects.equals(target.taskId, observedTaskId)) observedStatus = "";
        clearBusyOffer();
    }

    private void openTasks() {
        if (receiver == null || (!receiver.supportsTasks() && !selectedRecipient.needsSelection)
                || pending != null || capture != null) return;
        TaskProvider selected = selectedRecipient.taskProvider();
        if (selected != null && isAgentEnabled(selected)) taskProvider = selected;
        if (!isAgentEnabled(taskProvider)) {
            TaskProvider enabled = enabledTaskProvider();
            if (enabled != null) taskProvider = enabled;
        }
        visibleDesktopAgents.clear();
        go(Page.TASKS);
        refreshDesktopAgents();
    }

    private void refreshDesktopAgents() {
        if (receiver != null && !receiver.supportsTaskPresence()) {
            taskError = "请更新电脑接收端后查看聊天目录。";
            render();
        } else if (visibleDesktopAgents.contains(taskProvider) && !taskProviderClosed) {
            loadTasks("");
        } else {
            probeTaskPresence();
        }
    }

    private void resetTaskPicker() {
        taskGeneration++;
        taskScope = TaskScope.RECENT;
        taskProject = null;
        recentTasks = null;
        projectTasks = null;
        loadingTasks = false;
        taskProviderClosed = false;
        taskError = "";
        taskCreateError = "";
    }

    private boolean canProbeTaskPresence() {
        return foreground && page == Page.TASKS && !checking && receiver != null && isAgentEnabled(taskProvider)
                && receiver.supportsTasks() && receiver.supportsTaskPresence();
    }

    private void scheduleTaskPresence() {
        main.removeCallbacks(taskPresencePoll);
        if ((!probingTaskPresence && (canProbeTaskPresence() || canObserveRecipient()))
                || (!probingCodexDeletions && canProbeCodexDeletions())) {
            main.postDelayed(taskPresencePoll, TASK_PRESENCE_POLL_MS);
        }
    }

    private void pollTaskState() {
        if (page == Page.TASKS) probeTaskPresence();
        else probeRecipientStatus();
        probeCodexDeletions();
    }

    private boolean canProbeCodexDeletions() {
        if (!foreground || receiver == null || receiver == unsupportedDeletionReceiver || !receiver.supportsTasks()
                || checking || sending || capture != null || pending != null || !isAgentEnabled(TaskProvider.CODEX)) {
            return false;
        }
        if (page == Page.DRAFT) {
            return selectedRecipient.taskId != null && selectedRecipient.taskProvider() == TaskProvider.CODEX;
        }
        return page == Page.TASKS && taskProvider == TaskProvider.CODEX && !loadingTasks
                && (recentTasks != null || projectTasks != null);
    }

    private void probeCodexDeletions() {
        if (probingCodexDeletions || !canProbeCodexDeletions()) return;
        Set<String> visibleIds = new LinkedHashSet<>();
        if (selectedRecipient.taskId != null && selectedRecipient.taskProvider() == TaskProvider.CODEX) {
            visibleIds.add(selectedRecipient.taskId);
        }
        if (page == Page.TASKS) {
            if (recentTasks != null) for (ReceiverClient.Task task : recentTasks.tasks) visibleIds.add(task.id);
            if (projectTasks != null) for (ReceiverClient.Task task : projectTasks.tasks) visibleIds.add(task.id);
        }
        if (visibleIds.isEmpty()) return;

        List<String> ids = new ArrayList<>(visibleIds);
        ReceiverClient source = receiver;
        Page sourcePage = page;
        int generation = taskGeneration;
        probingCodexDeletions = true;
        taskNetwork.execute(() -> {
            Set<String> deleted = new LinkedHashSet<>();
            boolean unsupported = false;
            String pairingError = "";
            try {
                for (int offset = 0; offset < ids.size() && generation == taskGeneration;
                        offset += ReceiverClient.TASK_DELETION_BATCH_SIZE) {
                    int end = Math.min(offset + ReceiverClient.TASK_DELETION_BATCH_SIZE, ids.size());
                    Set<String> batch = source.readDeletedCodexTasks(ids.subList(offset, end));
                    if (batch == null) {
                        unsupported = true;
                        break;
                    }
                    deleted.addAll(batch);
                }
            } catch (ReceiverClient.Failure failure) {
                unsupported = failure.status == 400 || failure.status == 404;
                if (failure.status == 401) pairingError = message(failure);
            } catch (IOException ignored) {
                // Keep the current list until the receiver can verify deletions again.
            }
            boolean unsupportedResponse = unsupported;
            String expired = pairingError;
            main.post(() -> {
                probingCodexDeletions = false;
                if (isDestroyed()) return;
                if (source == receiver && sourcePage == page && generation == taskGeneration && canProbeCodexDeletions()) {
                    if (unsupportedResponse) unsupportedDeletionReceiver = source;
                    if (!expired.isEmpty()) {
                        showExpiredPairing(expired);
                        render();
                    } else if (applyDeletedChats(deleted)) {
                        render();
                    }
                }
                scheduleTaskPresence();
            });
        });
    }

    private boolean applyDeletedChats(Set<String> deleted) {
        boolean changed = false;
        for (String id : deleted) {
            if (id.equals(selectedRecipient.taskId)) {
                if (!removeUnavailableRecipient(id)) continue;
                changed = true;
            }
            if (recentTasks != null && recentTasks.tasks.removeIf(task -> id.equals(task.id))) changed = true;
            if (projectTasks != null && projectTasks.tasks.removeIf(task -> id.equals(task.id))) changed = true;
        }
        return changed;
    }

    private boolean canObserveRecipient() {
        return foreground && page == Page.DRAFT && receiver != null && receiver.supportsTasks()
                && selectedRecipient.taskId != null && !recipientAgentDisabled()
                && !(receiver == unsupportedStatusReceiver && selectedRecipient.taskId.equals(unsupportedStatusTask));
    }

    private void probeRecipientStatus() {
        if (!canObserveRecipient() || probingTaskPresence) return;
        if (checking || sending || capture != null || pending != null) {
            scheduleTaskPresence();
            return;
        }
        ReceiverClient source = receiver;
        String taskId = selectedRecipient.taskId;
        TaskProvider provider = selectedRecipient.taskProvider();
        if (provider == null) return;
        probingTaskPresence = true;
        taskNetwork.execute(() -> {
            try {
                ReceiverClient.TaskPage result = source.listTasks(provider, "", "", taskId);
                main.post(() -> {
                    probingTaskPresence = false;
                    if (isDestroyed()) return;
                    if (canObserveRecipient() && receiver == source && taskId.equals(selectedRecipient.taskId)
                            && !checking && !sending && capture == null && pending == null) {
                        if (taskId.equals(result.unavailableTaskId)) removeUnavailableRecipient(taskId);
                        rememberTaskStatus(source, taskId, result.selectedStatus);
                        sync();
                    }
                    scheduleTaskPresence();
                });
            } catch (IOException error) {
                main.post(() -> {
                    probingTaskPresence = false;
                    if (isDestroyed()) return;
                    if (error instanceof ReceiverClient.Failure) {
                        int code = ((ReceiverClient.Failure) error).status;
                        if (code == 400 || code == 404) {
                            unsupportedStatusReceiver = source;
                            unsupportedStatusTask = taskId;
                        }
                    }
                    scheduleTaskPresence();
                });
            }
        });
    }

    private void rememberTaskStatus(ReceiverClient source, String taskId, String rawStatus) {
        if (!taskId.equals(selectedRecipient.taskId)) return;
        observedReceiver = source;
        observedTaskId = taskId;
        observedStatus = rawStatus;
    }

    private String currentRecipientStatus() {
        return receiver != null && receiver == observedReceiver && !recipientAgentDisabled()
                && Objects.equals(recipient().taskId, observedTaskId) ? observedStatus : "";
    }

    private void probeTaskPresence() {
        if (!canProbeTaskPresence() || probingTaskPresence) return;
        ReceiverClient target = receiver;
        TaskProvider provider = taskProvider;
        int generation = taskGeneration;
        probingTaskPresence = true;
        taskNetwork.execute(() -> {
            EnumSet<TaskProvider> running = null;
            try {
                running = target.runningAgents();
            } catch (IOException ignored) {
                // Manual refresh and message delivery still show connection errors.
            }
            EnumSet<TaskProvider> confirmed = running;
            main.post(() -> {
                probingTaskPresence = false;
                if (isDestroyed()) return;
                if (canProbeTaskPresence() && receiver == target && taskProvider == provider
                        && generation == taskGeneration) {
                    if (confirmed == null) {
                        if (visibleDesktopAgents.isEmpty() && taskError.isEmpty()) {
                            taskError = "暂时无法确认电脑上的应用是否已打开。";
                            render();
                        }
                    } else {
                        confirmed.removeIf(item -> !isAgentEnabled(item));
                        boolean changed = !confirmed.equals(visibleDesktopAgents);
                        visibleDesktopAgents = confirmed;
                        if (confirmed.isEmpty()) {
                            if (!taskProviderClosed || changed) {
                                hideStoppedTaskDirectory();
                                render();
                            }
                        } else if (!confirmed.contains(provider) || taskProviderClosed
                                || (recentTasks == null && !loadingTasks && changed)) {
                            // Browsing another app does not redirect an existing recipient.
                            resetTaskPicker();
                            if (!confirmed.contains(provider)) taskProvider = confirmed.iterator().next();
                            loadTasks("");
                        } else if (changed) {
                            render();
                        }
                    }
                }
                scheduleTaskPresence();
            });
        });
    }

    private void hideStoppedTaskDirectory() {
        resetTaskPicker();
        taskProviderClosed = true;
    }

    private void showTaskScope(TaskScope scope, ReceiverClient.TaskProject project) {
        if (scope == taskScope && project == taskProject) return;
        taskGeneration++;
        taskScope = scope;
        taskProject = project;
        projectTasks = null;
        loadingTasks = false;
        taskError = "";
        taskCreateError = "";
        if (taskList != null) taskList.scrollTo(0, 0);
        if (scope == TaskScope.PROJECT || recentTasks == null) loadTasks("");
        else render();
    }

    private void loadTasks(String cursor) {
        final ReceiverClient target = receiver;
        if (page != Page.TASKS || target == null || !target.supportsTasks() || loadingTasks
                || !isAgentEnabled(taskProvider)) return;
        final int generation = ++taskGeneration;
        final TaskProvider provider = taskProvider;
        final boolean inProject = taskScope == TaskScope.PROJECT;
        final String projectId = inProject ? taskProject.id : "";
        final ReceiverClient.TaskPage previous = inProject ? projectTasks : recentTasks;
        final String selected = pending == null ? selectedRecipient.taskId : null;
        loadingTasks = true;
        taskError = "";
        taskCreateError = "";
        // A companion may have restarted or lost session support since the
        // last refresh. Do not keep its old Send/New controls actionable.
        if (cursor.isEmpty() && provider.hasDesktopSessions()) {
            if (inProject) projectTasks = null;
            else recentTasks = null;
        }
        if (cursor.isEmpty() && taskList != null) taskList.scrollTo(0, 0);
        render();
        taskNetwork.execute(() -> {
            if (generation != taskGeneration) return;
            ReceiverClient.TaskPage result = null;
            String error = "";
            try {
                result = target.listTasks(provider, projectId, cursor, selected);
            } catch (IOException ex) {
                error = message(ex);
            }
            final ReceiverClient.TaskPage loaded = result;
            final String display = error;
            main.post(() -> {
                if (isDestroyed() || page != Page.TASKS || generation != taskGeneration || receiver != target) return;
                loadingTasks = false;
                if (loaded != null) {
                    if (!loaded.agentRunning) {
                        hideStoppedTaskDirectory();
                        render();
                        return;
                    }
                    taskProviderClosed = false;
                    if (selected != null) {
                        if (selected.equals(loaded.unavailableTaskId)) removeUnavailableRecipient(selected);
                        else if (!loaded.selectedStatus.isEmpty()) rememberTaskStatus(target, selected, loaded.selectedStatus);
                    }
                    ReceiverClient.TaskPage nextPage = loaded;
                    if (!cursor.isEmpty() && previous != null) {
                        LinkedHashMap<String, ReceiverClient.Task> rows = new LinkedHashMap<>();
                        for (ReceiverClient.Task row : previous.tasks) rows.put(row.id, row);
                        for (ReceiverClient.Task row : loaded.tasks) rows.put(row.id, row);
                        nextPage = new ReceiverClient.TaskPage(new ArrayList<>(rows.values()),
                                loaded.projects == null ? previous.projects : loaded.projects,
                                cursor.equals(loaded.nextCursor) ? "" : loaded.nextCursor,
                                loaded.source.isEmpty() ? previous.source : loaded.source,
                                loaded.canCreateChat, loaded.unavailableTaskId, true);
                    }
                    if (inProject) {
                        projectTasks = nextPage;
                    } else {
                        recentTasks = nextPage;
                        if (taskScope == TaskScope.PROJECTS && (recentTasks.projects == null || windowOnly())) taskScope = TaskScope.RECENT;
                    }
                }
                taskError = display;
                render();
            });
        });
    }

    private boolean removeUnavailableRecipient(String taskId) {
        if (!taskId.equals(selectedRecipient.taskId) || !store.markRecipientUnavailable(taskId)) return false;
        selectedRecipient = LocalStore.Recipient.NEEDS_SELECTION;
        observedStatus = "";
        clearBusyOffer();
        status = CHAT_UNAVAILABLE;
        if (recentTasks != null) recentTasks.tasks.removeIf(task -> taskId.equals(task.id));
        if (projectTasks != null) projectTasks.tasks.removeIf(task -> taskId.equals(task.id));
        if (!draft.trim().isEmpty()) {
            draftNeedsManualSend = true;
            flushDraft();
        }
        return true;
    }

    private void tasksPage() {
        boolean compact = shortScreen();
        int width = getResources().getConfiguration().screenWidthDp > 640 ? ui.d(640) : -1;
        LinearLayout top = ui.column();
        top.setPadding(ui.d(18), ui.d(compact ? 7 : 14), ui.d(18), ui.d(compact ? 8 : 12));
        LinearLayout.LayoutParams topSize = new LinearLayout.LayoutParams(width, -2);
        topSize.gravity = Gravity.CENTER_HORIZONTAL;
        paper.addView(top, topSize);

        LinearLayout header = ui.row();
        ImageButton back = ui.iconButton(ScreenStyle.Glyph.BACK, ui.onCanvas, false, this::back);
        back.setBackground(ui.press(ui.shape(ui.chrome, 22, 0), 22));
        back.setId(R.id.backButton);
        back.setContentDescription(taskScope == TaskScope.PROJECT ? "返回项目" : "返回草稿");
        header.addView(back, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        TextView title = ui.label(taskScope == TaskScope.PROJECT ? taskProject.title : "选择发送对象",
                compact ? 21 : 25, ui.onCanvas, true);
        title.setId(taskScope == TaskScope.PROJECT ? R.id.taskProjectName : R.id.agentTaskTitle);
        title.setSingleLine(true);
        title.setEllipsize(TextUtils.TruncateAt.END);
        ui.weight(header, title, 10);
        boolean enabled = enabledTaskProvider() != null;
        if (enabled) {
            Button refresh = panels().action("刷新", R.id.refreshTasks, ui.chrome, ui.onCanvas, 14, this::refreshDesktopAgents);
            refresh.setPadding(ui.d(12), 0, ui.d(12), 0);
            refresh.setEnabled(!loadingTasks && receiver != null);
            LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(-2, ui.d(40));
            size.setMarginStart(ui.d(10));
            header.addView(refresh, size);
        }
        ui.add(top, header, 0);

        boolean useForeground = !selectedRecipient.isTask() && !selectedRecipient.needsSelection;
        LinearLayout current = ui.row();
        current.setId(R.id.taskChooseForeground);
        current.setPadding(ui.d(13), 0, ui.d(11), 0);
        ui.weight(current, ui.label("电脑当前输入框", 15, ui.ink, false), 0);
        taskMarker(current, useForeground, true);
        styleTaskChoice(current, useForeground, "电脑当前输入框",
                useForeground ? ui.secondary : ui.card, 16, () -> {
            selectRecipient(LocalStore.Recipient.CURRENT_INPUT);
            go(Page.DRAFT);
        });
        if (!compact) ui.height(top, current, 46, 10);

        taskList = new ScrollView(this);
        taskList.setId(R.id.agentTaskPanel);
        taskList.setVerticalScrollBarEnabled(false);
        taskList.setClipToPadding(false);
        paper.addView(taskList, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout content = ui.column();
        content.setPadding(ui.d(18), 0, ui.d(18), ui.d(compact ? 8 : 22));
        taskList.addView(content, new android.widget.FrameLayout.LayoutParams(width, -2, Gravity.CENTER_HORIZONTAL));
        if (compact) ui.height(content, current, 46, 0);

        boolean directoryReady = enabled && !taskProviderClosed && (recentTasks != null || projectTasks != null);
        int gap = compact ? 8 : 12;
        if (directoryReady && !windowOnly() && (canCreateFromPicker() || !taskCreateError.isEmpty())) {
            boolean canCreate = canCreateFromPicker();
            Button create = panels().action("新建聊天", R.id.newTaskChat, canCreate ? ui.primary : ui.secondary,
                    canCreate ? ui.white : ui.ink, 15, this::chooseNewChat);
            create.setEnabled(canCreate || !loadingTasks);
            create.setContentDescription(taskScope == TaskScope.PROJECT
                    ? "新建聊天，在 " + taskProject.title + " 新建"
                    : taskProvider == TaskProvider.QWEN || taskProvider == TaskProvider.CLAUDE
                            ? "新建聊天，在 " + taskProvider.title + " 当前工作区新建" : "新建聊天，新建独立聊天");
            ui.height(content, create, 44, compact ? gap : 0);
            if (!taskCreateError.isEmpty()) {
                TextView problem = ui.label(taskCreateError, 13, ui.onCanvas, false);
                problem.setId(R.id.newAgentChatError);
                ui.add(content, problem, gap);
            }
        }

        LinearLayout navigation = ui.column();
        boolean showTabs = enabled && !visibleDesktopAgents.isEmpty() && taskScope != TaskScope.PROJECT;
        if (showTabs) {
            LinearLayout tabs = ui.column();
            tabs.setPadding(ui.d(4), ui.d(4), ui.d(4), ui.d(4));
            tabs.setBackground(ui.shape(ui.chrome, 17, 0));
            LinearLayout row = null;
            for (TaskProvider item : visibleDesktopAgents) {
                if (row == null || row.getChildCount() == 2) {
                    row = ui.row();
                    ui.add(tabs, row, tabs.getChildCount() > 0 ? 4 : 0);
                }
                addTaskTab(row, item.title, taskProvider == item, item.tabId, true,
                        row.getChildCount() > 0 ? 4 : 0, () -> changeProvider(item));
            }
            ui.add(navigation, tabs, 0);
            if (!windowOnly() && recentTasks != null && !"desktopTasks".equals(recentTasks.source) && recentTasks.projects != null) {
                LinearLayout scopes = ui.row();
                scopes.setPadding(ui.d(4), ui.d(4), ui.d(4), ui.d(4));
                scopes.setBackground(ui.shape(ui.chrome, 16, 0));
                addTaskTab(scopes, "最近", taskScope == TaskScope.RECENT, R.id.tasksRecent, false, 0,
                        () -> showTaskScope(TaskScope.RECENT, null));
                addTaskTab(scopes, "项目", taskScope != TaskScope.RECENT, R.id.tasksProjects, false, 4,
                        () -> showTaskScope(TaskScope.PROJECTS, null));
                ui.add(navigation, scopes, compact ? 6 : 9);
            }
        }
        TaskProvider previous = selectedRecipient.taskProvider();
        boolean unavailable = selectedRecipient.needsSelection || (previous != null && !visibleDesktopAgents.isEmpty()
                && !visibleDesktopAgents.contains(previous));
        String targetSummary = recipientAgentDisabled() ? HarmonyPanels.DISABLED_AGENT_NOTICE
                : selectedRecipient.needsSelection ? "原聊天已不可用，请选择发送对象。"
                : unavailable ? "原应用暂不可用，请在电脑打开或重新选择。"
                : selectedRecipient.isTask() ? "已选 " + taskRecipient() : "";
        if (!targetSummary.isEmpty()) {
            TextView summary = ui.label(targetSummary, 13, ui.onCanvas, false);
            summary.setId(recipientAgentDisabled() ? R.id.disabledAgentSummary
                    : unavailable ? R.id.unavailableTaskSummary : R.id.selectedTaskSummary);
            summary.setMaxLines(1);
            summary.setEllipsize(TextUtils.TruncateAt.END);
            ui.add(navigation, summary, showTabs ? compact ? 6 : 9 : 0);
        }
        if (navigation.getChildCount() > 0) ui.add(content, navigation, content.getChildCount() > 0 ? gap : 0);

        if (!enabled) {
            TextView notice = ui.label("全部 Agent 已关闭。可在听写设置中重新开启。", 14, ui.muted, false);
            notice.setId(R.id.agentsAllDisabled);
            notice.setPadding(ui.d(11), ui.d(11), ui.d(11), ui.d(11));
            ui.add(content, notice, content.getChildCount() > 0 ? gap : 0);
        } else if (directoryReady) {
            taskRows(content, gap);
        } else {
            String message = taskProviderClosed ? "请在电脑上打开已启用的 Agent 桌面应用。"
                    : !taskError.isEmpty() ? taskError
                    : receiver == null || !receiver.supportsTasks() ? "请更新电脑接收端后查看聊天目录。"
                    : "正在检查电脑上的应用…";
            TextView notice = ui.label(message, 14, ui.muted, false);
            notice.setId(R.id.agentTaskDirectoryNotice);
            notice.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            notice.setPadding(ui.d(14), ui.d(14), ui.d(14), ui.d(14));
            notice.setBackground(ui.shape(ui.card, 19, 0));
            ui.add(content, notice, content.getChildCount() > 0 ? gap : 0);
        }
    }

    private void taskRows(LinearLayout content, int gap) {
        LinearLayout card = ui.column();
        card.setPadding(ui.d(7), ui.d(7), ui.d(7), ui.d(7));
        card.setBackground(ui.shape(ui.card, 19, 0));
        ui.add(content, card, content.getChildCount() > 0 ? gap : 0);
        boolean listProjects = taskScope == TaskScope.PROJECTS;
        if (recentTasks != null && (windowOnly() || "desktopTasks".equals(recentTasks.source)) && !recentTasks.windowNote.isEmpty()) {
            TextView notice = ui.label(recentTasks.windowNote, 13, ui.muted, false);
            notice.setPadding(ui.d(11), ui.d(6), ui.d(11), ui.d(6));
            ui.add(card, notice, 0);
        }
        if (windowOnly()) {
            TextView help = ui.label("在电脑上打开 " + taskProvider.title +
                    "，选好聊天并点击空白输入框。发送时请保持该窗口在前台。", 13, ui.muted, false);
            help.setPadding(ui.d(11), ui.d(6), ui.d(11), ui.d(6));
            ui.add(card, help, 0);
        }
        ReceiverClient.TaskPage pageData = taskScope == TaskScope.PROJECT ? projectTasks : recentTasks;
        List<ReceiverClient.Task> rows = pageData == null ? Collections.emptyList() : pageData.tasks;
        List<ReceiverClient.TaskProject> projects = listProjects && pageData != null && pageData.projects != null
                ? pageData.projects : Collections.emptyList();
        if (!listProjects && pageData != null && "saved".equals(pageData.source) && !rows.isEmpty()) {
            TextView saved = ui.label("部分状态为上次保存", 12, ui.muted, false);
            saved.setPadding(ui.d(11), ui.d(6), ui.d(11), ui.d(6));
            ui.add(card, saved, 0);
        }
        int count = listProjects ? projects.size() : rows.size();
        for (int index = 0; index < count; index++) {
            if (index > 0) {
                View rule = new View(this);
                rule.setBackgroundColor(ui.divider);
                LinearLayout.LayoutParams geometry = new LinearLayout.LayoutParams(-1, ui.d(1));
                geometry.setMargins(ui.d(13), ui.d(3), ui.d(13), 0);
                card.addView(rule, geometry);
            }
            ui.add(card, listProjects ? projectRow(projects.get(index)) : taskRow(rows.get(index)),
                    card.getChildCount() == 0 ? 0 : 3);
        }
        String listing = listProjects ? "项目" : "聊天";
        boolean hasNext = !listProjects && pageData != null && !pageData.nextCursor.isEmpty();
        String feedback = loadingTasks || checking ? (count == 0 ? "正在读取" + listing + "…" : "正在更新…")
                : !taskError.isEmpty() ? taskError : count == 0 && !hasNext ? "暂无" + listing : "";
        if (!feedback.isEmpty()) {
            TextView label = ui.label(feedback, 14, ui.muted, false);
            label.setId(R.id.agentTaskStatus);
            label.setPadding(ui.d(11), ui.d(14), ui.d(11), ui.d(14));
            label.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
            ui.add(card, label, card.getChildCount() == 0 ? 0 : 3);
        }
        if (!windowOnly() && taskScope != TaskScope.PROJECT && recentTasks != null && recentTasks.projects == null) {
            TextView unavailable = ui.label("更新电脑接收端后可按项目查看。", 12, ui.muted, false);
            unavailable.setId(R.id.taskProjectsUnavailable);
            unavailable.setPadding(ui.d(11), ui.d(6), ui.d(11), ui.d(7));
            ui.add(card, unavailable, 3);
        }
        if (hasNext && !loadingTasks) {
            String cursor = pageData.nextCursor;
            Button next = panels().action(rows.isEmpty() ? "继续查找" : "加载更多", R.id.nextTasks,
                    ui.secondary, ui.ink, 14, () -> loadTasks(cursor));
            ui.height(card, next, 44, 3);
        }
    }

    private boolean windowOnly() {
        return taskProvider.foregroundOnly || (recentTasks != null && "foreground".equals(recentTasks.source));
    }

    private boolean canCreateFromPicker() {
        ReceiverClient.TaskPage listing = taskScope == TaskScope.PROJECT ? projectTasks : recentTasks;
        return !taskProviderClosed && listing != null && listing.canCreateChat;
    }

    private void chooseNewChat() {
        if (page != Page.TASKS || receiver == null || pending != null || !isAgentEnabled(taskProvider)) return;
        if (!canCreateFromPicker()) {
            if (loadingTasks) return;
            taskCreateError = taskScope == TaskScope.PROJECT ? "这个项目暂时无法新建聊天。"
                    : taskError.isEmpty() ? "当前接收端或 Agent 暂未启用新建聊天。" : taskError;
            render();
            return;
        }
        ReceiverClient.TaskProject project = taskScope == TaskScope.PROJECT ? taskProject : null;
        if ((taskProvider == TaskProvider.QWEN || taskProvider == TaskProvider.CLAUDE) && project == null) {
            if (recentTasks == null || recentTasks.projects == null || recentTasks.projects.size() != 1) {
                taskCreateError = "请先在 " + taskProvider.title + " 桌面版打开本地项目，再刷新列表。";
                render();
                return;
            }
            project = recentTasks.projects.get(0);
        }
        announceNewChat(newChatRecipient(taskProvider, project == null ? "" : project.id,
                project == null ? "" : project.title));
        go(Page.DRAFT);
    }

    private static LocalStore.Recipient newChatRecipient(TaskProvider provider, String projectId, String projectTitle) {
        String title = projectId.isEmpty() ? "新建聊天"
                : "新建聊天 · " + (projectTitle.isEmpty() ? "原项目" : projectTitle);
        return new LocalStore.Recipient(null, title, provider.key,
                projectId.isEmpty() ? null : projectId);
    }

    private void announceNewChat(LocalStore.Recipient target) {
        selectRecipient(target);
        status = "发送首条消息后创建。";
        toast("已选择新建聊天");
    }

    private void clearBusyOffer() {
        busyOfferGeneration++;
        busyNewTarget = null;
    }

    private void chooseBusyNewChat() {
        if (page != Page.DRAFT || busyNewTarget == null || sending || checking || finishing
                || capture != null || pending != null || receiver == null || draft.trim().isEmpty()) return;
        announceNewChat(busyNewTarget);
        sync();
    }

    private void addTaskTab(LinearLayout row, String title, boolean selected, int id,
            boolean provider, int gap, Runnable action) {
        Button tab = ui.button(title, false, action);
        tab.setId(id);
        tab.setSelected(selected);
        tab.setTextColor(selected ? provider ? ui.white : ui.ink : ui.onCanvas);
        tab.setTextSize(provider ? shortScreen() ? 13 : 15 : 14);
        tab.setTypeface(Typeface.create(selected ? "sans-serif-medium" : "sans-serif", Typeface.NORMAL));
        tab.setMaxLines(2);
        tab.setPadding(ui.d(4), ui.d(4), ui.d(4), ui.d(4));
        tab.setMinimumHeight(0);
        tab.setMinHeight(0);
        tab.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33FFFFFF),
                ui.shape(selected ? provider ? ui.primary : ui.secondary : Color.TRANSPARENT, provider ? 13 : 12, 0),
                ui.shape(Color.WHITE, provider ? 13 : 12, 0)));
        LinearLayout.LayoutParams size =
                new LinearLayout.LayoutParams(0, ui.d(provider ? 42 : shortScreen() ? 34 : 38), 1);
        size.setMarginStart(ui.d(gap));
        row.addView(tab, size);
    }

    private View projectRow(ReceiverClient.TaskProject project) {
        LinearLayout row = ui.row();
        row.setId(R.id.taskProjectRow);
        row.setMinimumHeight(ui.d(shortScreen() ? 46 : 54));
        row.setPadding(ui.d(12), 0, ui.d(13), 0);
        ImageView folder = new ImageView(this);
        folder.setImageResource(R.drawable.ic_folder);
        folder.setImageTintList(ColorStateList.valueOf(ui.primary));
        folder.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(folder, new LinearLayout.LayoutParams(ui.d(17), ui.d(17)));
        TextView title = ui.label(project.title, 16, ui.ink, false);
        title.setMaxLines(2);
        title.setEllipsize(TextUtils.TruncateAt.END);
        ui.weight(row, title, 12);
        ImageView next = new ImageView(this);
        next.setImageDrawable(ui.glyph(ScreenStyle.Glyph.NEXT, ui.muted));
        next.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams nextSize = new LinearLayout.LayoutParams(ui.d(14), ui.d(14));
        nextSize.setMarginStart(ui.d(12));
        row.addView(next, nextSize);
        styleTaskChoice(row, false, project.title, Color.TRANSPARENT, 13,
                () -> showTaskScope(TaskScope.PROJECT, project));
        return row;
    }

    private View taskRow(ReceiverClient.Task task) {
        boolean selected = task.id.equals(selectedRecipient.taskId);
        int accent = taskStatusColor(task.status);
        String state = taskStatus(task.status);
        LinearLayout row = ui.row();
        row.setId(R.id.agentTaskRow);
        row.setPadding(ui.d(11), ui.d(8), ui.d(9), ui.d(8));
        row.setMinimumHeight(ui.d(shortScreen() ? 48 : 60));
        View dot = new View(this);
        dot.setBackground(ui.shape(accent, 4, 0));
        row.addView(dot, new LinearLayout.LayoutParams(ui.d(8), ui.d(8)));

        LinearLayout title = ui.column();
        TextView name = ui.label(task.title, 16, ui.ink, selected);
        name.setMaxLines(2);
        name.setEllipsize(TextUtils.TruncateAt.END);
        ui.add(title, name, 0);
        String metadata = taskScope == TaskScope.RECENT ? taskProjectName(task) : "";
        if (task.id.equals("opencode:foreground")) metadata = "仅打开一个窗口，选中本机聊天";
        if (task.id.equals("claude:foreground")) metadata = "本地 Code 聊天，保持窗口和侧栏展开";
        if (task.id.equals("kimi:foreground")) metadata = "在桌面选中已保存的本机聊天";
        if (task.id.equals("trae:foreground") || task.id.equals("doubaowork:foreground")) {
            metadata = task.canSend ? "发送到电脑当前选中的任务" : "当前任务运行中，请稍后刷新";
        }
        if (task.id.equals("qwen:foreground")) metadata = "保持前台，点击空白聊天框";
        if (task.updatedAt > 0) {
            String time = new java.text.SimpleDateFormat("M/d HH:mm", java.util.Locale.ROOT).format(new Date(task.updatedAt));
            metadata = metadata.isEmpty() ? time : metadata + " · " + time;
        }
        if (!metadata.isEmpty()) {
            TextView secondary = ui.label(metadata, 12, ui.muted, false);
            secondary.setMaxLines(1);
            secondary.setEllipsize(TextUtils.TruncateAt.END);
            ui.add(title, secondary, 3);
        }
        LinearLayout.LayoutParams titleWidth = new LinearLayout.LayoutParams(0, -2, 1);
        titleWidth.setMargins(ui.d(10), 0, ui.d(10), 0);
        row.addView(title, titleWidth);

        LinearLayout detail = ui.column();
        detail.setGravity(Gravity.END);
        detail.addView(ui.label(state, 13, accent, true));
        if (!task.canSend) ui.add(detail, ui.label("暂不可发", 11, ui.muted, false), 3);
        row.addView(detail);
        taskMarker(row, selected, task.canSend);
        styleTaskChoice(row, selected, task.title + "，" + state,
                selected ? ui.secondary : Color.TRANSPARENT, 13, task.canSend ? () -> {
            selectRecipient(new LocalStore.Recipient(task.id, task.title, null, null));
            rememberTaskStatus(receiver, task.id, task.status);
            status = "";
            go(Page.DRAFT);
        } : null);
        return row;
    }

    private String taskProjectName(ReceiverClient.Task task) {
        if (!task.projectTitle.isEmpty() || task.projectId.isEmpty() || recentTasks == null || recentTasks.projects == null) {
            return task.projectTitle;
        }
        for (ReceiverClient.TaskProject project : recentTasks.projects) {
            if (project.id.equals(task.projectId)) return project.title;
        }
        return "";
    }

    private void taskMarker(LinearLayout row, boolean selected, boolean selectable) {
        FrameLayout mark = new FrameLayout(this);
        mark.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        if (selected) {
            TextView check = ui.label("✓", 19, ui.primary, true);
            check.setGravity(Gravity.CENTER);
            mark.addView(check, new FrameLayout.LayoutParams(-1, -1));
        } else if (selectable) {
            View circle = new View(this);
            circle.setBackground(ui.shape(Color.TRANSPARENT, 7, ui.muted));
            mark.addView(circle, new FrameLayout.LayoutParams(ui.d(12), ui.d(12), Gravity.CENTER));
        }
        LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(ui.d(22), ui.d(22));
        size.setMarginStart(ui.d(10));
        row.addView(mark, size);
    }

    private void styleTaskChoice(LinearLayout row, boolean selected, String label, int fill, int radius, Runnable choice) {
        GradientDrawable shape = ui.shape(fill, radius, selected ? ui.primary : 0);
        row.setBackground(choice == null ? shape : new RippleDrawable(ColorStateList.valueOf(0x253F789C),
                shape, ui.shape(Color.WHITE, radius, 0)));
        row.setEnabled(choice != null);
        row.setSelected(selected);
        row.setFocusable(choice != null);
        row.setContentDescription(label + (selected ? "，已选" : "") + (choice == null ? "，暂不可发" : ""));
        if (choice != null) row.setOnClickListener(v -> choice.run());
    }

    private void changeProvider(TaskProvider provider) {
        if (taskProvider == provider || !isAgentEnabled(provider)) return;
        resetTaskPicker();
        taskProvider = provider;
        if (taskList != null) taskList.scrollTo(0, 0);
        loadTasks("");
    }

    private TaskProvider enabledTaskProvider() {
        for (TaskProvider provider : ReleasedAgents.providers()) {
            if (isAgentEnabled(provider)) return provider;
        }
        return null;
    }

    private static String taskStatus(String status) {
        if ("foreground".equals(status)) return "当前窗口";
        if ("unknown".equals(status)) return "状态未知";
        if ("waiting".equals(status)) return "待处理";
        if ("savedRunning".equals(status)) return "上次运行中";
        return "running".equals(status) ? "运行中" : "空闲";
    }

    private static int taskStatusColor(String status) {
        if ("foreground".equals(status) || "unknown".equals(status) || "waiting".equals(status)
                || "savedRunning".equals(status)) return 0xFF536780;
        return "running".equals(status) ? 0xFFB42333 : 0xFF17654C;
    }

    private void syncConnectionHeartbeat() {
        ReceiverClient eligible = foreground && !checking && privacyAccepted() ? receiver : null;
        if (eligible == heartbeatReceiver) return;
        heartbeatReceiver = eligible;
        heartbeatGeneration++;
        main.removeCallbacks(connectionHeartbeat);
        if (eligible != null && !heartbeatInFlight) main.post(connectionHeartbeat);
    }

    private void sendConnectionHeartbeat() {
        ReceiverClient target = heartbeatReceiver;
        if (target == null || heartbeatInFlight) return;
        int generation = heartbeatGeneration;
        heartbeatInFlight = true;
        heartbeatNetwork.execute(() -> {
            String expired = null;
            try {
                target.heartbeat();
            } catch (ReceiverClient.Failure failure) {
                if (failure.status == 401) expired = message(failure);
            } catch (IOException ignored) {
                // An offline or slow computer does not invalidate the verified pairing.
            }
            final String rejection = expired;
            main.post(() -> {
                heartbeatInFlight = false;
                if (isDestroyed()) return;
                boolean current = generation == heartbeatGeneration && target == heartbeatReceiver;
                if (current && rejection != null && !sending && capture == null && !finishing) {
                    boolean pairingOpen = page == Page.PAIR;
                    showExpiredPairing(rejection);
                    if (pairingOpen) sync();
                    else render();
                }
                if (heartbeatReceiver != null) {
                    main.postDelayed(connectionHeartbeat, current ? CONNECTION_HEARTBEAT_MS : 0);
                }
            });
        });
    }

    private boolean canObserveCompletion() {
        return foreground && page == Page.DRAFT && isAgentEnabled(TaskProvider.CODEX)
                && receiver != null && receiver.supportsCompletion()
                && !checking && !sending && !finishing && capture == null && pending == null
                && draft.isEmpty() && completionOrigin == null
                && LocalStore.Recipient.CURRENT_INPUT.sameTarget(selectedRecipient);
    }

    private void syncCompletionPolling() {
        ReceiverClient eligible = canObserveCompletion() ? receiver : null;
        if (eligible == completionReceiver) return;
        completionReceiver = eligible;
        completionGeneration++;
        desktopCompletion = null;
        main.removeCallbacks(completionPoll);
        if (eligible != null && !completionInFlight) main.post(completionPoll);
    }

    private void pollDesktopCompletion() {
        ReceiverClient target = completionReceiver;
        if (target == null || completionInFlight || !canObserveCompletion()) return;
        int generation = completionGeneration;
        completionInFlight = true;
        taskNetwork.execute(() -> {
            DesktopCompletion suggestion = null;
            String pairingError = "";
            try {
                suggestion = target.readDesktopCompletion();
            } catch (ReceiverClient.Failure failure) {
                if (failure.status == 401) pairingError = message(failure);
            } catch (IOException ignored) {
                // Wait for the next poll after a disconnected or unsupported desktop window.
            }
            final DesktopCompletion observed = suggestion;
            final String disconnect = pairingError;
            main.post(() -> {
                completionInFlight = false;
                if (isDestroyed()) return;
                boolean current = generation == completionGeneration && target == completionReceiver
                        && canObserveCompletion();
                if (current) {
                    desktopCompletion = observed;
                    if (!disconnect.isEmpty()) {
                        showExpiredPairing(disconnect);
                        render();
                    } else {
                        sync();
                    }
                }
                if (completionReceiver != null) main.postDelayed(completionPoll, current ? COMPLETION_POLL_MS : 0);
            });
        });
    }

    private DesktopCompletion visibleCompletion() {
        return canObserveCompletion() && completionReceiver == receiver ? desktopCompletion : null;
    }

    private void sendOrAcceptCompletion() {
        DesktopCompletion suggestion = visibleCompletion();
        if (suggestion == null) {
            if (!holdToTalk() || canSubmitAcceptedCompletion() || canManuallySendHeldDraft()) send(submitsDraft());
            return;
        }
        DesktopCompletion.Origin origin = new DesktopCompletion.Origin(
                receiver.address(), receiver.code(), suggestion.token);
        flushDraft();
        if (!store.acceptCompletion(suggestion.text, origin)) {
            refreshPending();
            return;
        }
        completionOrigin = origin;
        // Tab and Submit use the same button. A second tap in a double tap still belongs to Tab.
        completionSubmitAt = SystemClock.uptimeMillis() + ViewConfiguration.getDoubleTapTimeout();
        main.removeCallbacks(refreshCompletionSubmit);
        main.postAtTime(refreshCompletionSubmit, completionSubmitAt);
        status = "";
        setDraft(suggestion.text);
    }

    private String completionNotice(LocalStore.Recipient recipient) {
        if (completionOrigin == null) return "";
        if (!DesktopCompletion.validToken(completionOrigin.token)) {
            return "无法确认补全来源。可以复制草稿，再清空并重新输入。";
        }
        if (!LocalStore.Recipient.CURRENT_INPUT.sameTarget(recipient)) {
            return "草稿含 Codex 补全。请切回「电脑当前输入框」，并打开电脑上的原聊天。";
        }
        if (receiver != null && !completionOrigin.belongsTo(receiver.address(), receiver.code())) {
            return "补全草稿需要原来的电脑连接。可以恢复连接，或复制后清空草稿。";
        }
        if (receiver != null && !receiver.supportsCompletion()) {
            return "接收端暂不支持核对补全来源，请更新后重试。";
        }
        return "";
    }

    private void sync() {
        syncConnectionHeartbeat();
        syncCompletionPolling();
        if (page == Page.DRAFT && editor != null) {
            boolean free = !sending && pending == null;
            boolean idle = free && capture == null && !finishing && !checking;
            editor.setEnabled(free && capture == null && !finishing);
            homeConnection.setEnabled(idle || pending != null && !checking && !sending);
            settingsControl.setEnabled(idle || pending != null && !checking && !sending);
            ui.active(phrases, idle || pending != null && !checking && !sending);
            syncRecord();
            LocalStore.Recipient current = recipient();
            boolean task = current.isTask();
            boolean needsSelection = selectedRecipient.needsSelection;
            boolean supportsTasks = receiver != null && receiver.supportsTasks();
            boolean showTarget = task || needsSelection || supportsTasks;
            taskTarget.setVisibility(showTarget ? View.VISIBLE : View.GONE);
            taskTargetRule.setVisibility(showTarget ? View.VISIBLE : View.GONE);
            String recipient = taskRecipient();
            taskTargetValue.setText(recipient);
            String agentStatus = currentRecipientStatus();
            taskTarget.setContentDescription("发送到 " + recipient
                    + (agentStatus.isEmpty() ? "" : "，" + taskStatus(agentStatus)));
            boolean canPick = (supportsTasks || needsSelection && receiver != null) && idle;
            taskTarget.setEnabled(canPick);
            taskTarget.setFocusable(canPick);
            taskTargetChevron.setVisibility(pending == null ? View.VISIBLE : View.GONE);
            if (!agentStatus.isEmpty()) taskTargetStatus.setBackground(ui.shape(taskStatusColor(agentStatus), 5, 0));
            taskTargetStatus.setVisibility(agentStatus.isEmpty() ? View.GONE : View.VISIBLE);
            DesktopCompletion suggestion = visibleCompletion();
            boolean scoped = completionOrigin != null;
            String completionProblem = completionNotice(current);
            boolean tab = suggestion != null;
            boolean directHold = holdToTalk();
            boolean scopedAction = directHold && canSubmitAcceptedCompletion();
            boolean retainedAction = directHold && !scoped && canManuallySendHeldDraft();
            String visibleHint = tab ? "" : DRAFT_HINT;
            if (!TextUtils.equals(editor.getHint(), visibleHint)) editor.setHint(visibleHint);
            String suggestionText = tab ? suggestion.text : "";
            if (!TextUtils.equals(completionPreview.getText(), suggestionText)) {
                completionPreview.setText(suggestionText);
                completionScroll.scrollTo(0, 0);
            }
            completionScroll.setVisibility(tab ? View.VISIBLE : View.GONE);
            boolean writeOnly = receiver != null && !task && !needsSelection && !scoped && !submitsDraft();
            send.setVisibility(tab || !directHold || scopedAction || retainedAction ? View.VISIBLE : View.GONE);
            send.setId(tab ? R.id.applyDesktopCompletion : scopedAction ? R.id.submitDesktopCompletion
                    : retainedAction ? R.id.retryVoiceDelivery : R.id.sendButton);
            int actionWidth = ui.d(scopedAction || retainedAction ? 90 : 70);
            if (send.getLayoutParams().width != actionWidth) {
                android.view.ViewGroup.LayoutParams params = send.getLayoutParams();
                params.width = actionWidth;
                send.setLayoutParams(params);
            }
            send.setContentDescription(tab ? "Tab，将补全填入手机草稿" : null);
            if (!Objects.equals(send.getTag(), tab)) {
                send.setTag(tab);
                send.setBackground(ui.buttonSurface(!tab));
                send.setTextColor(tab ? ui.ink : ui.white);
            }
            send.setText(tab ? "Tab" : scopedAction ? "提交补全" : retainedAction
                    ? pending != null ? "重试发送" : "发送草稿" : writeOnly ? "写入电脑" : "发送");
            boolean ready = receiver != null && !checking && !sending && !finishing && capture == null
                    && !draft.trim().isEmpty() && !needsSelection && !recipientAgentDisabled()
                    && completionProblem.isEmpty() && (!task || supportsTasks);
            ui.active(send, tab || ready && (!scoped || SystemClock.uptimeMillis() >= completionSubmitAt));
            unlock.setVisibility(pending != null && !sending ? View.VISIBLE : View.GONE);
            String notice = recipientAgentDisabled() ? "当前 Agent 已关闭，请选择发送对象。"
                    : !completionProblem.isEmpty() ? completionProblem
                    : pending != null && !sending ? "请先核对电脑是否已收到。重试会沿用原文。" : "";
            draftNotice.setText(notice);
            draftNotice.setVisibility(notice.isEmpty() ? View.GONE : View.VISIBLE);
            statusView.setText(sending ? (current.creating() ? "正在新建聊天…" : "正在等待电脑回执…")
                    : status.isEmpty() && needsSelection ? CHAT_UNAVAILABLE : status);
            statusView.setVisibility(statusView.length() == 0 ? View.GONE : View.VISIBLE);
            lastDeliveredView.setText(lastDelivered);
            lastDeliveredView.setVisibility(draft.isEmpty() && !lastDelivered.isEmpty() ? View.VISIBLE : View.GONE);
            busyNewChat.setVisibility(busyNewTarget != null && free && receiver != null && !draft.trim().isEmpty()
                    ? View.VISIBLE : View.GONE);
            ui.active(busyNewChat, !checking && capture == null && !finishing);
            showVoiceDraft();
        }
        if (page == Page.PAIR && connect != null) {
            connect.setText(checking ? "连接中…" : "连接电脑");
            ui.active(connect, !checking);
            addressBox.setEnabled(!checking);
            codeBox.setEnabled(!checking);
            codeVisibility.setEnabled(!checking);
            pairingBack.setEnabled(!checking);
            pairHint.setText(connectionStatus);
            pairHint.setVisibility(connectionStatus.isEmpty() ? View.GONE : View.VISIBLE);
        }
    }

    private boolean submitsDraft() {
        if (pending != null) return pending.submit;
        return completionOrigin != null || recipient().isTask() || supportsSubmit;
    }

    private boolean holdToTalk() {
        return prefs.getBoolean("holdToTalk", false);
    }

    private boolean canManuallySendHeldDraft() {
        return !sending && completionOrigin == null && !draft.trim().isEmpty() && (pending != null || draftNeedsManualSend);
    }

    private boolean canSubmitAcceptedCompletion() {
        return completionOrigin != null && DesktopCompletion.validToken(completionOrigin.token);
    }

    private void syncRecord() {
        boolean open = capture != null && !finishing;
        boolean dots = listeningVisual.usesDots();
        boolean hold = prefs.getBoolean("holdToTalk", false);
        String label = sending ? "正在发送…" : finishing ? "正在整理…"
                : open ? listeningAt == 0 ? "正在准备…" : hold ? "松手结束" : "结束听写"
                : hold ? "按住听写" : draft.isEmpty() ? "开始听写" : "继续听写";
        int color = open && dots ? ui.ink : ui.white;
        if (!TextUtils.equals(record.getContentDescription(), label) || record.getCurrentTextColor() != color) {
            record.setTextColor(color);
            ScreenStyle.Glyph glyph = open && listeningAt != 0 ? ScreenStyle.Glyph.STOP : ScreenStyle.Glyph.MIC;
            Drawable icon = ui.glyph(glyph, color);
            int iconSize = ui.d(22);
            icon.setBounds(0, 0, iconSize, iconSize);
            SpannableString title = new SpannableString("  \u2002" + label);
            int alignment = Build.VERSION.SDK_INT >= 29 ? ImageSpan.ALIGN_CENTER : ImageSpan.ALIGN_BOTTOM;
            title.setSpan(new ImageSpan(icon, alignment), 0, 1, 0);
            record.setText(title);
            record.setContentDescription(label);
        }
        record.setEnabled(!sending && pending == null && (!finishing || heldPointer != -1) && !checking);
        recordFrame.setAlpha(record.isEnabled() ? 1f : .5f);
        recordFrame.setVisibility(keyboardVisible ? View.GONE : View.VISIBLE);
        listeningVisual.setListening(foreground && open ? voiceAnimationAt : 0);
        int height = 56 + (open ? dots ? (shortScreen() ? 40 : 64) : (shortScreen() ? 48 : 86) : 0);
        if (height == recordHeight) return;
        recordFrame.setBackground(open ? listeningVisual.frameSurface() : ui.microphoneSurface());
        boolean animated = recordFrame.isLaidOut() && !keyboardVisible;
        recordHeight = height;
        if (recordExpansion != null) recordExpansion.cancel();
        FrameLayout frame = recordFrame;
        if (!animated) {
            frame.getLayoutParams().height = ui.d(height);
            frame.requestLayout();
            return;
        }
        recordExpansion = ValueAnimator.ofInt(frame.getHeight(), ui.d(height));
        recordExpansion.setDuration(240);
        recordExpansion.setInterpolator(new AccelerateDecelerateInterpolator());
        recordExpansion.addUpdateListener(animation -> {
            frame.getLayoutParams().height = (int) animation.getAnimatedValue();
            frame.requestLayout();
        });
        recordExpansion.start();
    }

    private void pairPage() {
        ScrollView scroll = new ScrollView(this);
        scroll.setVerticalScrollBarEnabled(false);
        scroll.setClipToPadding(false);
        scroll.setOverScrollMode(View.OVER_SCROLL_IF_CONTENT_SCROLLS);
        LinearLayout.LayoutParams scrollParams = new LinearLayout.LayoutParams(-1, 0, 1);
        scrollParams.topMargin = ui.d(shortScreen() ? 8 : 14);
        paper.addView(scroll, scrollParams);
        LinearLayout c = ui.column();
        ui.glass(c);
        c.setPadding(ui.d(19), ui.d(19), ui.d(19), ui.d(19));
        scroll.addView(c, new ScrollView.LayoutParams(-1, -2));
        receiverDownloads(c);
        TextView guide = ui.label("让手机和电脑连接同一 Wi-Fi，填写电脑接收端显示的地址（含端口）和 6 位配对码。",
                14, ui.muted, false);
        ui.lineHeight(guide, 20);
        ui.add(c, guide, 16);
        addressBox = ui.field("电脑地址");
        addressBox.setId(R.id.serverAddress);
        addressBox.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        addressBox.setText(prefs.getString("address", ""));
        addressBox.setPadding(ui.d(18), 0, ui.d(18), 0);
        ui.height(c, addressBox, 52, 16);
        codeBox = ui.field("电脑接收端的 6 位配对码");
        codeBox.setId(R.id.pairingCode);
        // Numeric soft keyboard with a text key listener still accepts pasted legacy hexadecimal
        // tokens.
        codeBox.setRawInputType(
                InputType.TYPE_CLASS_NUMBER | InputType.TYPE_NUMBER_VARIATION_PASSWORD);
        codeBox.setTransformationMethod(PasswordTransformationMethod.getInstance());
        codeBox.setFilters(new InputFilter[] {new InputFilter.LengthFilter(32)});
        codeBox.setText(prefs.getString("code", ""));
        codeBox.setImeOptions(EditorInfo.IME_ACTION_DONE);
        codeBox.setPadding(ui.d(18), 0, ui.d(48), 0);
        FrameLayout codeField = new FrameLayout(this);
        codeField.addView(codeBox, new FrameLayout.LayoutParams(-1, -1));
        ImageButton eye = ui.iconButton(ScreenStyle.Glyph.EYE_OFF, Color.rgb(22, 27, 30), false, () -> {});
        codeVisibility = eye;
        eye.setContentDescription("显示配对码");
        eye.setOnClickListener(v -> {
            boolean reveal = codeBox.getTransformationMethod() != null;
            codeBox.setTransformationMethod(reveal ? null : PasswordTransformationMethod.getInstance());
            codeBox.setSelection(codeBox.length());
            eye.setImageDrawable(ui.glyph(reveal ? ScreenStyle.Glyph.EYE : ScreenStyle.Glyph.EYE_OFF,
                    Color.rgb(22, 27, 30)));
            eye.setContentDescription(reveal ? "隐藏配对码" : "显示配对码");
        });
        FrameLayout.LayoutParams eyeParams = new FrameLayout.LayoutParams(ui.d(40), ui.d(48),
                Gravity.END | Gravity.CENTER_VERTICAL);
        codeField.addView(eye, eyeParams);
        ui.height(c, codeField, 52, 16);
        connect =
                ui.button(
                        "连接电脑",
                        true,
                        () ->
                                pair(
                                        addressBox.getText().toString(),
                                        codeBox.getText().toString(),
                                        true));
        connect.setId(R.id.connectButton);
        connect.setTextSize(16);
        connect.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        ui.height(c, connect, 50, 16);
        codeBox.setOnEditorActionListener(
                (v, action, event) -> {
                    if (action == EditorInfo.IME_ACTION_DONE) {
                        connect.performClick();
                        return true;
                    }
                    return false;
                });
        pairHint = ui.label(connectionStatus, 14, ScreenStyle.ON_WARNING, false);
        pairHint.setId(R.id.pairingStatus);
        ui.lineHeight(pairHint, 21);
        pairHint.setPadding(ui.d(12), ui.d(12), ui.d(12), ui.d(12));
        pairHint.setBackground(ui.shape(ScreenStyle.WARNING, 14, 0));
        pairHint.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        ui.add(c, pairHint, 16);
        TextWatcher clearError = new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                connectionStatus = "";
                pairHint.setVisibility(View.GONE);
            }
            @Override public void afterTextChanged(Editable text) {}
        };
        addressBox.addTextChangedListener(clearError);
        codeBox.addTextChangedListener(clearError);
    }

    private void receiverDownloads(LinearLayout form) {
        LinearLayout panel = ui.column();
        panel.setPadding(ui.d(12), ui.d(12), ui.d(12), ui.d(12));
        panel.setBackground(ui.shape(ui.field, 16, 0));
        ui.add(form, panel, 0);
        ui.add(panel, ui.label("获取电脑接收端", 16, ui.ink, true), 0);
        TextView copyGuide = ui.label("把链接发到电脑上打开，按发布页说明下载并运行 Windows 或 macOS 版本。",
                13, ui.muted, false);
        ui.lineHeight(copyGuide, 20);
        ui.add(panel, copyGuide, 8);
        LinearLayout actions = ui.row();
        ui.height(panel, actions, 44, 8);
        TextView feedback = ui.label("", 13, ui.ink, false);
        ui.lineHeight(feedback, 20);
        feedback.setVisibility(View.GONE);
        ui.add(panel, feedback, 8);
        Button release = ui.button("打开下载页", true, () -> {
            try {
                startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(RELEASES)));
            } catch (RuntimeException error) {
                feedback.setText("无法打开下载页，请复制链接到电脑上打开。");
                feedback.setVisibility(View.VISIBLE);
            }
        });
        release.setId(R.id.receiverDownloads);
        release.setContentDescription("打开电脑接收端下载页");
        ui.weight(actions, release, 0);
        Button copy = ui.button("复制链接", false, () -> {
            try {
                getSystemService(ClipboardManager.class).setPrimaryClip(ClipData.newPlainText("电脑接收端下载页", RELEASES));
                feedback.setText("已复制下载页链接，可发到电脑上打开。");
            } catch (RuntimeException error) {
                feedback.setText("无法复制链接，可以先打开下载页。");
            }
            feedback.setVisibility(View.VISIBLE);
        });
        copy.setId(R.id.receiverDownloadCopy);
        copy.setContentDescription("复制电脑接收端下载页链接");
        copy.setBackground(ui.press(ui.shape(ui.secondary, 20, 0), 20));
        ui.weight(actions, copy, 8);
    }

    private void pair(String address, String code, boolean show) {
        if (checking || sending) return;
        final ReceiverClient candidate;
        try {
            candidate = new ReceiverClient(address, code);
        } catch (IllegalArgumentException e) {
            connectionStatus = e.getMessage();
            status = connectionStatus;
            sync();
            return;
        }
        clearBusyOffer();
        checking = true;
        connectionStatus = "";
        if (show) hideKeyboard();
        sync();
        int generation = ++connectionGeneration;
        network.execute(
                () -> {
                    try {
                        boolean capability = candidate.check();
                        main.post(
                                () -> {
                                    if (isDestroyed() || generation != connectionGeneration) return;
                                    checking = false;
                                    receiver = candidate;
                                    supportsSubmit = capability;
                                    if (!selectedRecipient.needsSelection
                                            && (!Objects.equals(prefs.getString("address", null), candidate.address())
                                                || !Objects.equals(prefs.getString("code", null), candidate.code()))) {
                                        selectRecipient(LocalStore.Recipient.CURRENT_INPUT);
                                    }
                                    prefs.edit()
                                            .putString("address", candidate.address())
                                            .putString("code", candidate.code())
                                            .apply();
                                    status = pending != null ? "上次发送尚未确认，请向原电脑重试。" : "";
                                    connectionStatus = "";
                                    if (show || page == Page.TASKS && !candidate.supportsTasks()) page = Page.DRAFT;
                                    render();
                                    if (page == Page.TASKS) loadTasks("");
                                });
                    } catch (IOException e) {
                        main.post(
                                () -> {
                                    if (isDestroyed() || generation != connectionGeneration) return;
                                    checking = false;
                                    receiver = null;
                                    supportsSubmit = false;
                                    if (page == Page.TASKS) page = Page.DRAFT;
                                    connectionStatus = message(e);
                                    status = connectionStatus;
                                    if (show || page == Page.PAIR) sync();
                                    else render();
                                });
                    }
                });
    }

    private void setDraft(String value) {
        draft = value;
        if (draft.trim().isEmpty()) draftNeedsManualSend = false;
        flushDraft();
        sync();
    }

    private void showVoiceDraft() {
        String shown = combinedVoiceText(preview);
        if (shown.length() > LocalStore.PROMPT_LIMIT) {
            int end = LocalStore.PROMPT_LIMIT;
            if (Character.isHighSurrogate(shown.charAt(end - 1))) end--;
            shown = shown.substring(0, end);
        }
        if (TextUtils.equals(editor.getText(), shown)) return;
        updating = true;
        editor.setText(shown);
        editor.setSelection(editor.length());
        updating = false;
    }

    private String combinedVoiceText(String voice) {
        if (voice.isEmpty()) return draft;
        if (!draft.isEmpty()
                && Character.isLetterOrDigit(draft.charAt(draft.length() - 1))
                && draft.charAt(draft.length() - 1) < 128
                && voice.charAt(0) < 128) return draft + " " + voice;
        return draft + voice;
    }

    private boolean appendVoice(String value) {
        if (value.isEmpty()) return false;
        String combined = combinedVoiceText(value);
        boolean fits = combined.length() <= LocalStore.PROMPT_LIMIT;
        if (!fits) {
            combined = combined.substring(0, LocalStore.PROMPT_LIMIT);
            if (Character.isHighSurrogate(combined.charAt(combined.length() - 1)))
                combined = combined.substring(0, combined.length() - 1);
            status = "草稿已到 8000 字符上限，请先编辑。";
        }
        setDraft(combined);
        return fits;
    }

    private static String message(Throwable ex) {
        return ex.getMessage() == null ? "操作未完成，请重试。" : ex.getMessage();
    }

    private void refreshPending() {
        LocalStore.Draft saved = store.draft();
        LocalStore.Recipient savedRecipient = store.recipient();
        boolean draftChanged = !Objects.equals(pending == null ? null : pending.id, saved.id)
                || !Objects.equals(completionOrigin, saved.completion) || !draft.equals(saved.text)
                || draftNeedsManualSend != saved.manualSendRequired;
        if (draftChanged || !selectedRecipient.sameTarget(savedRecipient)) {
            clearBusyOffer();
            selectedRecipient = savedRecipient;
            if (draftChanged) {
                pending = saved.pending() ? saved : null;
                draft = saved.text;
                completionOrigin = saved.completion;
                draftNeedsManualSend = saved.manualSendRequired;
            }
            status = savedRecipient.needsSelection && pending == null ? CHAT_UNAVAILABLE
                    : pending != null ? "请核对待确认草稿。" : draft.isEmpty() ? "已收到电脑回执。" : "草稿可继续编辑。";
            render();
        }
    }

    private void loadBusyOffer(ReceiverClient target, LocalStore.Recipient original, ReceiverClient.Failure conflict) {
        TaskProvider provider = original.taskProvider();
        if (provider == null || receiver != target || pending != null || !original.taskId.equals(selectedRecipient.taskId)
                || !conflict.projectScopeKnown || conflict.projectId.isEmpty() && !conflict.projectTitle.isEmpty()) {
            return;
        }
        int generation = busyOfferGeneration;
        taskNetwork.execute(() -> {
            try {
                if (!target.listTasks(provider, conflict.projectId, "").canCreateChat) return;
            } catch (IOException ignored) {
                return;
            }
            main.post(() -> {
                if (isDestroyed() || generation != busyOfferGeneration || receiver != target || pending != null
                        || !original.taskId.equals(selectedRecipient.taskId)) return;
                busyNewTarget = newChatRecipient(provider, conflict.projectId, conflict.projectTitle);
                sync();
            });
        });
    }

    private void send(boolean submitAction) {
        if (sending || checking || receiver == null || capture != null || finishing || selectedRecipient.needsSelection
                || recipientAgentDisabled() || !privacyAccepted()) return;
        final LocalStore.Recipient recipient = recipient();
        boolean scoped = completionOrigin != null;
        if (scoped) {
            if (SystemClock.uptimeMillis() < completionSubmitAt) return;
            String notice = completionNotice(recipient);
            if (!submitAction || !notice.isEmpty()) {
                status = !notice.isEmpty() ? notice : "请使用提交按钮，将补全草稿发回原聊天。";
                sync();
                return;
            }
        }
        if (recipient.isTask() && (!submitAction || !receiver.supportsTasks())) return;
        String value = draft.trim();
        if (value.isEmpty()) return;
        if (!scoped && !recipient.isTask() && submitAction && !supportsSubmit) {
            status = "请更新电脑接收端后再提交。";
            sync();
            return;
        }
        final boolean uncertain = pending != null;
        final LocalStore.Draft attempt;
        try {
            flushDraft();
            attempt =
                    store.prepare(
                            value,
                            receiver.address(),
                            receiver.code(),
                            submitAction,
                            recipient,
                            pending == null ? null : pending.id,
                            completionOrigin);
        } catch (LocalStore.DraftChanged stale) {
            refreshPending();
            return;
        } catch (RuntimeException e) {
            status = message(e);
            sync();
            return;
        }
        pending = attempt;
        clearBusyOffer();
        if (foreground && page == Page.DRAFT) deliveryVisual.start(root);
        sending = true;
        hideKeyboard();
        sync();
        final ReceiverClient target = receiver;
        network.execute(
                () -> {
                    boolean ok = false, release = false, unavailable = false, desktopPending = false;
                    String result;
                    int statusCode = 0;
                    LocalStore.Recipient created = null;
                    ReceiverClient.Failure writerConflict = null;
                    try {
                        LocalStore.Recipient destination = attempt.recipient;
                        if (attempt.completion != null) {
                            target.submitDesktopCompletion(attempt.id, attempt.text, attempt.completion.token);
                            result = "已提交给原 Codex 聊天";
                        } else if (destination.creating()) {
                            ReceiverClient.CreatedChat chat = target.createChat(
                                    attempt.id, attempt.text, destination.createProvider, destination.projectId);
                            created = new LocalStore.Recipient(chat.id, chat.title, null, null);
                            result = "已创建 " + chat.title + (chat.queued ? "，等待处理" : "");
                        } else if (destination.taskId != null) {
                            boolean queued = target.sendTask(attempt.id, attempt.text, destination.taskId);
                            result = queued ? "已交给 " + destination.taskProvider().title + "，等待处理"
                                    : destination.taskId.endsWith(":foreground") ? "已发给 " + destination.taskProvider().title + " 的当前聊天"
                                    : "已发给 " + taskTitle(destination);
                        } else {
                            target.send(attempt.id, attempt.text, attempt.submit);
                            result = attempt.submit ? "已提交给 AI" : "已写入电脑";
                        }
                        ok = true;
                    } catch (IOException ex) {
                        result = attempt.recipient.creating() ? "新建聊天未确认。" + message(ex) : message(ex);
                        if (ex instanceof ReceiverClient.Failure) {
                            ReceiverClient.Failure failure = (ReceiverClient.Failure) ex;
                            statusCode = failure.status;
                            desktopPending = attempt.submit && attempt.completion == null
                                    && !attempt.recipient.isTask() && statusCode == 502
                                    && ("submit_pending".equals(failure.errorCode)
                                        || "请在电脑核对聊天和待确认操作。接收端未确认本次草稿已被提交。"
                                            .equals(failure.getMessage()));
                            if (desktopPending) {
                                result = "已交给电脑处理";
                                ok = true;
                            }
                            if (statusCode == 409 && "task_writer_conflict".equals(failure.errorCode)
                                    && attempt.recipient.taskId != null && attempt.recipient.taskId.equals(failure.taskId)) {
                                writerConflict = failure;
                                result = "原聊天被占用，草稿已保留。";
                            }
                            unavailable = (statusCode == 409 || statusCode == 404)
                                    && "task_unavailable".equals(failure.errorCode)
                                    && attempt.recipient.taskId != null && attempt.recipient.taskId.equals(failure.taskId);
                            if (unavailable) result = uncertain ? "原聊天已删除或不可用，请先核对上次发送结果。" : CHAT_UNAVAILABLE;
                            boolean refusedBeforeLookup = statusCode == 401 || statusCode == 429;
                            if (attempt.recipient.creating()) {
                                release = !uncertain && (refusedBeforeLookup || "new_chat_not_started".equals(failure.errorCode));
                                if (release) result = message(failure);
                            } else {
                                release = statusCode >= 400 && statusCode < 500
                                        && !(uncertain && (attempt.completion != null || attempt.recipient.isTask()
                                                || refusedBeforeLookup));
                            }
                            if (attempt.completion != null && statusCode == 404) {
                                result = "请更新 Windows 接收端后再发送补全草稿。草稿已保留。";
                            }
                        }
                    }
                    // Complete persistence even if Android destroys the activity while waiting for
                    // the receiver.
                    try (LocalStore deliveryStore = new LocalStore(getApplicationContext())) {
                        if (ok) deliveryStore.acknowledge(attempt, created);
                        else if (unavailable) {
                            boolean changed = deliveryStore.rejectUnavailable(attempt, release);
                            if (release && !changed) result = "这条聊天暂未确认。草稿已保留，请稍后重试。";
                        }
                        else if (release) deliveryStore.unlock(attempt.id);
                    } catch (RuntimeException e) {
                        ok = false;
                        result = "电脑回执已返回，本机未能更新记录，请先核对电脑。";
                    }
                    final boolean accepted = ok;
                    final boolean confirmed = ok && !desktopPending;
                    final int code = statusCode;
                    final String display = result;
                    final ReceiverClient.Failure busy = writerConflict;
                    main.post(
                            () -> {
                                if (isDestroyed()) return;
                                sending = false;
                                status = display;
                                LocalStore.Draft saved = store.draft();
                                selectedRecipient = store.recipient();
                                draft = saved.text;
                                pending = saved.pending() ? saved : null;
                                completionOrigin = saved.completion;
                                draftNeedsManualSend = saved.manualSendRequired;
                                if (code == 401) showExpiredPairing(display);
                                if (accepted) lastDelivered = attempt.text;
                                render();
                                if (busy != null) loadBusyOffer(target, attempt.recipient, busy);
                                if (confirmed && foreground) deliveryVisual.confirm();
                                else deliveryVisual.clear();
                            });
                });
    }

    private void showExpiredPairing(String error) {
        receiver = null;
        supportsSubmit = false;
        status = error;
        connectionStatus = error;
        page = Page.PAIR;
    }

    private void unlock() {
        if (pending == null || sending) return;
        String destination = pending.recipient.creating() ? "电脑上是否已创建聊天"
                : pending.recipient.isTask() ? "电脑上的所选任务" : "原电脑输入框";
        new AlertDialog.Builder(this)
                .setTitle("解除重试锁定？")
                .setMessage("请先核对" + destination + "。解除后再次发送会使用新的请求编号。")
                .setNegativeButton("保留锁定", null)
                .setPositiveButton(
                        "已核对，解除",
                        (d, w) -> {
                            if (pending != null) {
                                store.unlock(pending.id);
                                pending = null;
                                draftNeedsManualSend = !draft.trim().isEmpty();
                                status = selectedRecipient.needsSelection ? CHAT_UNAVAILABLE : "草稿可继续编辑。";
                                sync();
                            }
                        })
                .show();
    }

    private boolean onRecordTouch(View button, MotionEvent event) {
        if (!holdToTalk()) return false;
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_DOWN:
                if (heldPointer != -1 || !button.isEnabled() || capture != null) return true;
                heldPointer = event.getPointerId(0);
                button.setPressed(true);
                mic(true);
                break;
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_POINTER_UP:
                if (heldPointer != event.getPointerId(event.getActionIndex())) break;
                heldPointer = -1;
                button.setPressed(false);
                if (capture == null) break;
                if (listeningAt == 0 && !finishing) {
                    interruptVoice("麦克风尚未就绪，请再次按住听写。");
                } else {
                    if (heldDelivery != null) heldDelivery.released = true;
                    if (!finishing) capture.finish();
                }
                break;
            case MotionEvent.ACTION_CANCEL:
                heldPointer = -1;
                button.setPressed(false);
                interruptVoice("听写已停止。");
                break;
        }
        return true;
    }

    private void interruptVoice(String message) {
        if (capture == null) return;
        String retained = preview;
        boolean held = heldDelivery != null;
        capture.cancel();
        capture = null;
        heldDelivery = null;
        listeningAt = 0;
        voiceAnimationAt = 0;
        finishing = false;
        preview = "";
        if (retained.trim().isEmpty()) {
            status = message;
            sync();
        } else {
            draftNeedsManualSend |= held;
            status = "听写已停止，已保留识别文字。";
            appendVoice(retained);
        }
    }

    private void changeHomeBubble(boolean enabled) {
        if (!enabled) {
            prefs.edit().putBoolean(MicBubble.ENABLED, false).apply();
            stopService(new Intent(this, MicBubble.class));
        } else if (Settings.canDrawOverlays(this)) {
            enableBubble();
        } else {
            waitingOverlay = true;
            try {
                startActivity(new Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
                        Uri.parse("package:" + getPackageName())));
            } catch (RuntimeException unavailable) {
                waitingOverlay = false;
                status = "该设备无法打开悬浮窗授权设置。";
                render();
            }
        }
    }

    private void mic() {
        mic(false);
    }

    private void mic(boolean held) {
        if (capture != null) {
            if (listeningAt == 0) interruptVoice("听写已停止。");
            else capture.finish();
            return;
        }
        if (pending != null || sending || checking || !foreground) return;
        boolean hasPhone = VoiceCapture.available(this);
        boolean pc = prefs.getBoolean("pcRecognition", false) || !hasPhone;
        if (pc && (receiver == null || !receiver.supportsTranscription())) {
            if (receiver == null) {
                status = hasPhone ? "请先连接支持离线识别的电脑，或在草稿中输入文字。"
                        : "手机没有可用的语音识别服务。请点「连接电脑」，使用电脑离线听写。";
            } else {
                status = hasPhone ? "这台电脑不提供离线识别，可用手机语音服务或键盘输入。"
                        : "这台电脑不支持离线听写。请连接支持识别的电脑，或用键盘输入。";
            }
            sync();
            return;
        }
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO)
                != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {Manifest.permission.RECORD_AUDIO}, 7);
            return;
        }
        preview = "";
        finishing = false;
        heldDelivery = held ? new HeldDelivery(receiver, recipient()) : null;
        voiceAnimationAt = SystemClock.uptimeMillis();
        lastDelivered = "";
        status = "";
        capture =
                new VoiceCapture(
                        this,
                        new VoiceCapture.Listener() {
                            public void started() {
                                listeningAt = SystemClock.uptimeMillis();
                                sync();
                            }

                            public void level(float value) {
                                if (listeningVisual != null && foreground) listeningVisual.setLevel(value);
                            }

                            public void partial(String text) {
                                preview = text;
                                sync();
                            }

                            public void processing(String info) {
                                listeningAt = 0;
                                finishing = true;
                                status = pc ? info : "";
                                sync();
                            }

                            public void finished(String text, String info, boolean complete) {
                                listeningAt = 0;
                                voiceAnimationAt = 0;
                                capture = null;
                                finishing = false;
                                preview = "";
                                status = !text.isEmpty() && complete
                                        ? receiver == null ? "草稿已保留，连接电脑后可发送。" : "" : info;
                                HeldDelivery delivery = heldDelivery;
                                heldDelivery = null;
                                boolean hasVoice = !text.trim().isEmpty();
                                boolean alreadyRetained = draftNeedsManualSend;
                                if (delivery != null && hasVoice) {
                                    alreadyRetained |= store.draft().manualSendRequired;
                                    draftNeedsManualSend = true;
                                }
                                boolean fits = appendVoice(text);
                                sync();
                                if (complete && fits && hasVoice && !alreadyRetained) {
                                    sendHeldDraft(delivery);
                                }
                            }
                        });
        sync();
        if (pc) capture.startComputer(receiver);
        else capture.startPhone();
    }

    private void sendHeldDraft(HeldDelivery delivery) {
        if (delivery == null || !delivery.released || delivery.foregroundLost || !holdToTalk() || !foreground
                || page != Page.DRAFT || receiver == null || completionOrigin != null) return;
        if (delivery.receiver != receiver || !delivery.recipient.sameTarget(recipient())) {
            status = "听写期间发送对象已变更。草稿已保留，请核对后发送。";
            sync();
            return;
        }
        send(submitsDraft());
    }

    @Override
    public void onRequestPermissionsResult(int request, String[] names, int[] grants) {
        super.onRequestPermissionsResult(request, names, grants);
        if (request == 7) {
            if (grants.length > 0 && grants[0] == PackageManager.PERMISSION_GRANTED) {
                startAfterPermission = !prefs.getBoolean("holdToTalk", false);
                main.post(this::startMicAfterPermission);
            } else {
                status = "麦克风权限未开启，仍可编辑和发送草稿。";
                sync();
            }
        }
    }

    private void startMicAfterPermission() {
        if (!startAfterPermission || !foreground) return;
        startAfterPermission = false;
        if (capture == null && pending == null && page == Page.DRAFT) mic();
    }

    private HarmonyPanels panels() {
        if (harmonyPanels == null) {
            harmonyPanels = new HarmonyPanels(this, ui, prefs, store, this::refreshTheme, this::render);
        }
        return harmonyPanels;
    }

    private String pageTitle() {
        switch (page) {
            case ABOUT: return "关于我们";
            case FAQ: return "常见问题";
            case AGREEMENT: return "用户协议";
            case PRIVACY:
            case CONSENT: return "隐私政策";
            default: return "听写设置";
        }
    }

    private void secondaryPage() {
        HarmonyPanels panels = panels();
        switch (page) {
            case CONSENT:
                panels.consent(paper, this::agreePrivacy, this::finish);
                break;
            case ABOUT:
                panels.about(paper, () -> go(Page.AGREEMENT), () -> go(Page.PRIVACY));
                break;
            case FAQ:
                panels.article(paper, HarmonyAboutContent.FAQ, null);
                break;
            case AGREEMENT:
                panels.article(paper, HarmonyAboutContent.AGREEMENT, null);
                break;
            case PRIVACY:
                panels.article(paper, HarmonyAboutContent.PRIVACY, this::withdrawPrivacy);
                break;
            default:
                panels.settings(paper, VoiceCapture.available(this), () -> go(Page.FAQ), () -> go(Page.ABOUT));
        }
    }

    private boolean privacyAccepted() {
        return HarmonyPanels.accepted(prefs);
    }

    private void agreePrivacy() {
        if (privacyAccepted()) return;
        if (!prefs.edit().putInt(HarmonyPanels.PRIVACY_KEY, HarmonyPanels.PRIVACY_VERSION).commit()) {
            panels().privacyError("同意记录暂时无法保存，请重试。");
            render();
            return;
        }
        panels().privacyError("");
        boolean hasPair = prefs.contains("address");
        go(hasPair ? Page.DRAFT : Page.PAIR);
        if (hasPair) pair(prefs.getString("address", ""), prefs.getString("code", ""), false);
    }

    private void withdrawPrivacy() {
        if (!privacyAccepted() || checking || sending || capture != null) return;
        flushDraft();
        if (!prefs.edit().remove(HarmonyPanels.PRIVACY_KEY).putBoolean(MicBubble.ENABLED, false).commit()) {
            panels().privacyError("暂时无法撤回隐私同意，请重试。");
            render();
            return;
        }
        panels().privacyError("");
        panels().resetSettings();
        connectionGeneration++;
        resetTaskPicker();
        receiver = null;
        supportsSubmit = false;
        waitingOverlay = false;
        startAfterPermission = false;
        stopService(new Intent(this, MicBubble.class));
        go(Page.CONSENT);
    }

    private boolean isAgentEnabled(TaskProvider provider) {
        return HarmonyPanels.isAgentEnabled(prefs, provider);
    }

    private boolean recipientAgentDisabled() {
        LocalStore.Recipient target = recipient();
        TaskProvider provider = target.taskProvider();
        return target.isTask() && (provider == null || !isAgentEnabled(provider));
    }

    private void enableBubble() {
        prefs.edit().putBoolean(MicBubble.ENABLED, true).apply();
        try {
            startForegroundService(new Intent(this, MicBubble.class));
            if (Build.VERSION.SDK_INT >= 33
                    && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS)
                            != PackageManager.PERMISSION_GRANTED
                    && !prefs.getBoolean("notificationAsked", false)) {
                prefs.edit().putBoolean("notificationAsked", true).apply();
                requestPermissions(new String[] {Manifest.permission.POST_NOTIFICATIONS}, 8);
            }
        } catch (RuntimeException e) {
            prefs.edit().putBoolean(MicBubble.ENABLED, false).apply();
            toast("系统未允许启动悬浮麦克风。");
        }
        if (page == Page.DRAFT) render();
    }

    private void phrasesPage() {
        panels().phrases(paper, pending == null && !checking, this::useItem, this::back);
    }

    private void useItem(String text) {
        if (pending != null) {
            toast("请先处理待确认的草稿。");
            return;
        }
        if (draft.length() + text.length() + (draft.isEmpty() ? 0 : 1) > LocalStore.PROMPT_LIMIT) {
            toast("加入后会超过 8000 字符，请先缩短草稿。");
            return;
        }
        setDraft(draft.isEmpty() ? text : draft + "\n" + text);
        status = "已加入草稿。";
        go(Page.DRAFT);
    }

}
