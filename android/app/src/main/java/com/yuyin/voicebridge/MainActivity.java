package com.yuyin.voicebridge;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Insets;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.text.Editable;
import android.text.InputFilter;
import android.text.InputType;
import android.text.TextWatcher;
import android.text.method.PasswordTransformationMethod;
import android.view.Gravity;
import android.view.View;
import android.view.WindowInsets;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputMethodManager;
import android.widget.*;

import java.io.IOException;
import java.text.DateFormat;
import java.util.Date;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private enum Page {
        DRAFT,
        PAIR,
        SETTINGS,
        HISTORY,
        PHRASES
    }

    private final Handler main = new Handler(Looper.getMainLooper());
    private final ExecutorService network = Executors.newSingleThreadExecutor();
    private ScreenStyle ui;
    private LocalStore store;
    private SharedPreferences prefs;
    private FrameLayout root;
    private LinearLayout paper;
    private Page page;
    private EditText editor, addressBox, codeBox;
    private TextView statusView, previewView, pairHint;
    private Button record, send, submit, unlock, connect;
    private ReceiverClient receiver;
    private VoiceCapture capture;
    private String draft = "", status = "", connectionStatus = "", preview = "";
    private LocalStore.Draft pending;
    private boolean supportsSubmit,
            sending,
            checking,
            updating,
            finishing,
            fromBubble,
            bubbleStart,
            waitingOverlay,
            foreground;
    private boolean startAfterPermission;
    private int libraryLimit = 20;
    private int connectionGeneration;
    private Boolean sendAfterVoice;
    private final Runnable saveText =
            () -> {
                if (pending == null && store != null) store.saveDraft(draft);
            };

    @Override
    public void onCreate(Bundle state) {
        super.onCreate(state);
        ui = new ScreenStyle(this);
        store = new LocalStore(this);
        prefs = getSharedPreferences(MicBubble.PREF, MODE_PRIVATE);
        LocalStore.Draft saved = store.draft();
        draft = saved.text;
        pending = saved.pending() ? saved : null;
        if (pending != null) status = "上次发送尚未确认，请向原电脑重试。";
        page = prefs.contains("address") || !draft.isEmpty() ? Page.DRAFT : Page.PAIR;
        if (state != null) {
            try {
                page = Page.valueOf(state.getString("page", page.name()));
            } catch (IllegalArgumentException ignored) {
            }
            fromBubble = state.getBoolean("bubble");
        }
        if (MicBubble.consumeTap(getIntent())) {
            fromBubble = true;
            bubbleStart = true;
            page = Page.DRAFT;
        }
        root = new FrameLayout(this);
        root.setBackground(
                new GradientDrawable(
                        GradientDrawable.Orientation.TL_BR,
                        new int[] {
                            Color.rgb(18, 48, 66), Color.rgb(31, 73, 94), Color.rgb(36, 82, 102)
                        }));
        setContentView(root);
        if (Build.VERSION.SDK_INT >= 30) {
            getWindow().setDecorFitsSystemWindows(false);
            root.setOnApplyWindowInsetsListener(
                    (v, insets) -> {
                        Insets bars =
                                insets.getInsets(
                                        WindowInsets.Type.systemBars()
                                                | WindowInsets.Type.displayCutout());
                        Insets ime = insets.getInsets(WindowInsets.Type.ime());
                        v.setPadding(
                                bars.left, bars.top, bars.right, Math.max(bars.bottom, ime.bottom));
                        return insets;
                    });
            root.requestApplyInsets();
        }
        if (Build.VERSION.SDK_INT >= 33)
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(0, this::back);
        render();
        if (prefs.contains("address"))
            pair(prefs.getString("address", ""), prefs.getString("code", ""), false);
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        if (MicBubble.consumeTap(intent)) {
            fromBubble = true;
            bubbleStart = true;
            page = Page.DRAFT;
            render();
            startBubbleIfReady();
        }
    }

    @Override
    protected void onSaveInstanceState(Bundle out) {
        super.onSaveInstanceState(out);
        out.putString("page", page.name());
        out.putBoolean("bubble", fromBubble);
    }

    @Override
    protected void onResume() {
        super.onResume();
        foreground = true;
        MicBubble.editorVisible(this, true);
        if (pending != null && !sending) refreshPending();
        if (waitingOverlay) {
            waitingOverlay = false;
            if (Settings.canDrawOverlays(this)) enableBubble();
            else {
                status = "尚未允许悬浮显示。";
                if (page == Page.SETTINGS) render();
            }
        } else if (prefs.getBoolean(MicBubble.ENABLED, false) && Settings.canDrawOverlays(this)) {
            try {
                startForegroundService(new Intent(this, MicBubble.class));
            } catch (RuntimeException ignored) {
            }
        }
        startMicAfterPermission();
        startBubbleIfReady();
    }

    @Override
    protected void onPause() {
        foreground = false;
        MicBubble.editorVisible(this, false);
        flushDraft();
        super.onPause();
    }

    @Override
    protected void onStop() {
        if (capture != null) {
            sendAfterVoice = null;
            if (!finishing) capture.finish();
        }
        super.onStop();
    }

    @Override
    protected void onDestroy() {
        if (capture != null) {
            capture.cancel();
            capture = null;
        }
        main.removeCallbacks(saveText);
        network.shutdown();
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
        if (sending) {
            toast("正在等待电脑回执。");
            return;
        }
        if (page != Page.DRAFT) {
            go(Page.DRAFT);
            return;
        }
        if (capture != null) {
            sendAfterVoice = null;
            capture.finish();
        }
        moveTaskToBack(true);
    }

    void closeFromBubble() {
        if (sending) {
            toast("正在等待电脑回执。");
            return;
        }
        sendAfterVoice = null;
        bubbleStart = false;
        startAfterPermission = false;
        fromBubble = false;
        if (capture != null && !finishing) capture.finish();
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
        hideKeyboard();
        flushDraft();
        page = target;
        libraryLimit = 20;
        render();
    }

    private void hideKeyboard() {
        View focus = getCurrentFocus();
        if (focus != null)
            getSystemService(InputMethodManager.class)
                    .hideSoftInputFromWindow(focus.getWindowToken(), 0);
    }

    private void render() {
        editor = null;
        addressBox = null;
        codeBox = null;
        record = null;
        send = null;
        submit = null;
        unlock = null;
        connect = null;
        pairHint = null;
        statusView = null;
        previewView = null;
        root.removeAllViews();
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setClipToPadding(false);
        scroll.setVerticalScrollBarEnabled(false);
        FrameLayout.LayoutParams sp =
                new FrameLayout.LayoutParams(-1, -1, Gravity.TOP | Gravity.CENTER_HORIZONTAL);
        int width = getResources().getConfiguration().screenWidthDp;
        if (width > 660) sp.width = ui.d(660);
        root.addView(scroll, sp);
        paper = ui.column();
        paper.setPadding(ui.d(18), ui.d(20), ui.d(18), ui.d(28));
        paper.setFocusableInTouchMode(true);
        scroll.addView(paper);
        LinearLayout head = ui.row();
        ui.add(paper, head, 0);
        if (page != Page.DRAFT) {
            Button back = ui.button("‹", false, () -> go(Page.DRAFT));
            back.setTextSize(25);
            back.setId(R.id.backButton);
            back.setContentDescription("返回听写");
            head.addView(back, new LinearLayout.LayoutParams(ui.d(48), ui.d(48)));
        }
        String title =
                page == Page.DRAFT
                        ? "语音投递"
                        : page == Page.PAIR
                                ? "连接电脑"
                                : page == Page.SETTINGS
                                        ? "听写设置"
                                        : page == Page.HISTORY ? "发送历史" : "常用语";
        TextView headline = ui.label(title, 28, ScreenStyle.WHITE, true);
        ui.weight(head, headline, page == Page.DRAFT ? 0 : 12);
        if (page == Page.DRAFT) {
            Button settings = ui.button("设置", false, () -> go(Page.SETTINGS));
            settings.setId(R.id.settingsButton);
            head.addView(settings);
            draftPage();
        } else if (page == Page.PAIR) pairPage();
        else if (page == Page.SETTINGS) settingsPage();
        else libraryPage(page == Page.HISTORY);
        sync();
    }

    private void draftPage() {
        Button link =
                ui.button(
                        receiver == null ? "连接电脑" : "已连接 · " + receiver.address(),
                        false,
                        () -> go(Page.PAIR));
        link.setId(R.id.connectionButton);
        ui.add(paper, link, 18);
        LinearLayout c = ui.card(paper);
        ui.add(c, ui.label("提示词草稿", 18, ScreenStyle.INK, true), 0);
        editor = ui.field("说出需求，或在这里输入…");
        editor.setId(R.id.draftText);
        editor.setSingleLine(false);
        editor.setInputType(
                InputType.TYPE_CLASS_TEXT
                        | InputType.TYPE_TEXT_FLAG_MULTI_LINE
                        | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        editor.setGravity(Gravity.TOP | Gravity.START);
        editor.setMinLines(5);
        editor.setMaxLines(12);
        editor.setFilters(
                new InputFilter[] {new InputFilter.LengthFilter(LocalStore.PROMPT_LIMIT)});
        editor.setText(draft);
        editor.setSelection(editor.length());
        ui.add(c, editor, 12);
        editor.addTextChangedListener(
                new TextWatcher() {
                    public void beforeTextChanged(CharSequence s, int st, int count, int after) {}

                    public void onTextChanged(CharSequence s, int st, int before, int count) {
                        if (updating || sending || pending != null) return;
                        draft = s.toString();
                        main.removeCallbacks(saveText);
                        main.postDelayed(saveText, 220);
                        sync();
                    }

                    public void afterTextChanged(Editable e) {}
                });
        previewView = ui.label("", 15, ScreenStyle.MUTED, false);
        previewView.setId(R.id.speechPreview);
        ui.add(c, previewView, 8);
        record = ui.button("开始听写", true, this::mic);
        record.setId(R.id.recordButton);
        record.setCompoundDrawablesRelativeWithIntrinsicBounds(R.drawable.ic_mic, 0, 0, 0);
        ui.add(c, record, 12);
        LinearLayout actions = ui.row();
        ui.add(c, actions, 10);
        send = ui.button("写入电脑", false, () -> send(false));
        send.setId(R.id.sendButton);
        ui.weight(actions, send, 0);
        submit = ui.button("提交给 AI", true, () -> send(true));
        submit.setId(R.id.submitButton);
        ui.weight(actions, submit, 8);
        statusView = ui.label("", 14, ScreenStyle.MUTED, false);
        statusView.setId(R.id.statusText);
        statusView.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        ui.add(c, statusView, 9);
        unlock = ui.button("解除重试锁定", false, this::unlock);
        unlock.setId(R.id.unlockDraft);
        ui.add(c, unlock, 9);
        LinearLayout library = ui.row();
        ui.add(paper, library, 13);
        Button history = ui.button("发送历史", false, () -> go(Page.HISTORY));
        history.setId(R.id.historyButton);
        ui.weight(library, history, 0);
        Button phrases = ui.button("常用语", false, () -> go(Page.PHRASES));
        phrases.setId(R.id.phrasesButton);
        ui.weight(library, phrases, 9);
    }

    private void sync() {
        if (page == Page.DRAFT && editor != null) {
            boolean free = !sending && pending == null;
            editor.setEnabled(free);
            record.setText(finishing ? "正在识别…" : capture != null ? "结束听写" : "开始听写");
            ui.active(record, free && !finishing && !checking);
            boolean ready =
                    receiver != null
                            && !checking
                            && !sending
                            && !finishing
                            && (capture != null || !draft.trim().isEmpty());
            ui.active(send, ready && (pending == null || !pending.submit));
            ui.active(submit, ready && supportsSubmit && (pending == null || pending.submit));
            send.setText(pending != null && !pending.submit ? "重试写入" : "写入电脑");
            submit.setText(pending != null && pending.submit ? "重试提交" : "提交给 AI");
            unlock.setVisibility(pending != null && !sending ? View.VISIBLE : View.GONE);
            statusView.setText(sending ? "正在等待电脑回执…" : status);
            statusView.setVisibility(sending || !status.isEmpty() ? View.VISIBLE : View.GONE);
            previewView.setText(preview);
            previewView.setVisibility(preview.isEmpty() ? View.GONE : View.VISIBLE);
        }
        if (page == Page.PAIR && connect != null) {
            connect.setText(checking ? "正在连接…" : "连接电脑");
            ui.active(connect, !checking);
            addressBox.setEnabled(!checking);
            codeBox.setEnabled(!checking);
            pairHint.setText(connectionStatus);
            pairHint.setVisibility(connectionStatus.isEmpty() ? View.GONE : View.VISIBLE);
        }
    }

    private void pairPage() {
        LinearLayout c = ui.card(paper);
        ui.add(c, ui.label("同一 Wi-Fi 下的电脑", 18, ScreenStyle.INK, true), 0);
        addressBox = ui.field("电脑显示的 IPv4 地址");
        addressBox.setId(R.id.serverAddress);
        addressBox.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        addressBox.setText(prefs.getString("address", ""));
        ui.add(c, addressBox, 13);
        codeBox = ui.field("6 位数字配对码");
        codeBox.setId(R.id.pairingCode);
        // Numeric soft keyboard with a text key listener still accepts pasted legacy hexadecimal
        // tokens.
        codeBox.setRawInputType(
                InputType.TYPE_CLASS_NUMBER | InputType.TYPE_NUMBER_VARIATION_PASSWORD);
        codeBox.setTransformationMethod(PasswordTransformationMethod.getInstance());
        codeBox.setFilters(new InputFilter[] {new InputFilter.LengthFilter(32)});
        codeBox.setText(prefs.getString("code", ""));
        codeBox.setImeOptions(EditorInfo.IME_ACTION_DONE);
        ui.add(c, codeBox, 10);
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
        ui.add(c, connect, 13);
        codeBox.setOnEditorActionListener(
                (v, action, event) -> {
                    if (action == EditorInfo.IME_ACTION_DONE) {
                        connect.performClick();
                        return true;
                    }
                    return false;
                });
        pairHint = ui.label(connectionStatus, 14, ScreenStyle.MUTED, false);
        pairHint.setId(R.id.pairingStatus);
        pairHint.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        ui.add(c, pairHint, 10);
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
                                    prefs.edit()
                                            .putString("address", candidate.address())
                                            .putString("code", candidate.code())
                                            .apply();
                                    status = pending != null ? "上次发送尚未确认，请向原电脑重试。" : "";
                                    connectionStatus = "已连接";
                                    if (show) page = Page.DRAFT;
                                    render();
                                    startBubbleIfReady();
                                });
                    } catch (IOException e) {
                        main.post(
                                () -> {
                                    if (isDestroyed() || generation != connectionGeneration) return;
                                    checking = false;
                                    receiver = null;
                                    supportsSubmit = false;
                                    connectionStatus = message(e);
                                    status = connectionStatus;
                                    if (show || page == Page.PAIR) sync();
                                    else render();
                                    startBubbleIfReady();
                                });
                    }
                });
    }

    private void setDraft(String value) {
        draft = value;
        if (editor != null) {
            updating = true;
            editor.setText(value);
            editor.setSelection(editor.length());
            updating = false;
        }
        flushDraft();
        sync();
    }

    private void appendVoice(String value) {
        if (value.isEmpty()) return;
        String combined = draft;
        if (!draft.isEmpty()
                && Character.isLetterOrDigit(draft.charAt(draft.length() - 1))
                && draft.charAt(draft.length() - 1) < 128
                && value.charAt(0) < 128) combined += " ";
        combined += value;
        if (combined.length() > LocalStore.PROMPT_LIMIT) {
            combined = combined.substring(0, LocalStore.PROMPT_LIMIT);
            if (Character.isHighSurrogate(combined.charAt(combined.length() - 1)))
                combined = combined.substring(0, combined.length() - 1);
            status = "草稿已到 8000 字符上限，请先编辑。";
            sendAfterVoice = null;
        }
        setDraft(combined);
    }

    private static String message(Throwable ex) {
        return ex.getMessage() == null ? "操作未完成，请重试。" : ex.getMessage();
    }

    private void refreshPending() {
        LocalStore.Draft saved = store.draft();
        if (pending != null && !pending.id.equals(saved.id)) {
            pending = saved.pending() ? saved : null;
            draft = saved.text;
            status = pending != null ? "请核对待确认草稿。" : draft.isEmpty() ? "已收到电脑回执。" : "草稿可继续编辑。";
            render();
        }
    }

    private void send(boolean submitAction) {
        if (sending || checking || receiver == null || finishing) return;
        if (capture != null) {
            sendAfterVoice = submitAction;
            capture.finish();
            return;
        }
        String value = draft.trim();
        if (value.isEmpty()) return;
        if (submitAction && !supportsSubmit) {
            status = "请更新电脑接收端后再提交。";
            sync();
            return;
        }
        final boolean uncertain = pending != null;
        final LocalStore.Draft attempt;
        try {
            main.removeCallbacks(saveText);
            attempt =
                    store.prepare(
                            value,
                            receiver.address(),
                            receiver.code(),
                            submitAction,
                            pending == null ? null : pending.id);
        } catch (LocalStore.DraftChanged stale) {
            refreshPending();
            return;
        } catch (RuntimeException e) {
            status = message(e);
            sync();
            return;
        }
        pending = attempt;
        sending = true;
        hideKeyboard();
        sync();
        final ReceiverClient target = receiver;
        network.execute(
                () -> {
                    boolean ok = false, release = false;
                    String result;
                    int statusCode = 0;
                    try {
                        target.send(attempt.id, attempt.text, attempt.submit);
                        ok = true;
                        result = attempt.submit ? "已提交给 AI" : "已写入电脑";
                    } catch (IOException ex) {
                        result = message(ex);
                        if (ex instanceof ReceiverClient.Failure) {
                            statusCode = ((ReceiverClient.Failure) ex).status;
                            release =
                                    statusCode >= 400
                                            && statusCode < 500
                                            && !(uncertain
                                                    && (statusCode == 401 || statusCode == 429));
                        }
                    }
                    // Complete persistence even if Android destroys the activity while waiting for
                    // the receiver.
                    try (LocalStore deliveryStore = new LocalStore(getApplicationContext())) {
                        if (ok) deliveryStore.acknowledge(attempt);
                        else if (release) deliveryStore.unlock(attempt.id);
                    } catch (RuntimeException e) {
                        ok = false;
                        result = "电脑回执已返回，本机未能更新记录，请先核对电脑。";
                    }
                    final boolean confirmed = ok;
                    final int code = statusCode;
                    final String display = result;
                    main.post(
                            () -> {
                                if (isDestroyed()) return;
                                sending = false;
                                status = display;
                                LocalStore.Draft saved = store.draft();
                                draft = saved.text;
                                pending = saved.pending() ? saved : null;
                                if (code == 401) {
                                    receiver = null;
                                    supportsSubmit = false;
                                    connectionStatus = display;
                                }
                                render();
                                if (confirmed && fromBubble && attempt.submit) {
                                    fromBubble = false;
                                    moveTaskToBack(true);
                                }
                            });
                });
    }

    private void unlock() {
        if (pending == null || sending) return;
        new AlertDialog.Builder(this)
                .setTitle("解除重试锁定？")
                .setMessage("请先核对原电脑输入框。解除后再次发送会使用新的请求编号。")
                .setNegativeButton("保留锁定", null)
                .setPositiveButton(
                        "已核对，解除",
                        (d, w) -> {
                            if (pending != null) {
                                store.unlock(pending.id);
                                pending = null;
                                status = "草稿可继续编辑。";
                                sync();
                            }
                        })
                .show();
    }

    private void startBubbleIfReady() {
        if (!bubbleStart || !foreground || checking || isFinishing()) return;
        bubbleStart = false;
        if (pending == null && !sending && draft.trim().isEmpty() && capture == null) mic();
    }

    private void mic() {
        if (capture != null) {
            capture.finish();
            return;
        }
        if (pending != null || sending || checking || !foreground) return;
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO)
                != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] {Manifest.permission.RECORD_AUDIO}, 7);
            return;
        }
        boolean hasPhone = VoiceCapture.available(this);
        boolean pc = prefs.getBoolean("pcRecognition", false) || !hasPhone;
        if (pc && (receiver == null || !receiver.supportsTranscription())) {
            status = receiver == null ? "请先连接支持离线识别的电脑，或在草稿中输入文字。" : "这台电脑不提供离线识别，可用手机语音服务或键盘输入。";
            sync();
            return;
        }
        preview = "";
        finishing = false;
        sendAfterVoice = null;
        status = pc ? "正在录音，结束后发送到已配对电脑离线识别。" : "正在听写…";
        capture =
                new VoiceCapture(
                        this,
                        new VoiceCapture.Listener() {
                            public void partial(String text) {
                                preview = text;
                                sync();
                            }

                            public void processing(String info) {
                                finishing = true;
                                status = info;
                                sync();
                            }

                            public void finished(String text, String info, boolean complete) {
                                capture = null;
                                finishing = false;
                                preview = "";
                                status = info;
                                if (!text.isEmpty()) appendVoice(text);
                                Boolean action = sendAfterVoice;
                                sendAfterVoice = null;
                                sync();
                                if (action != null && complete && !draft.trim().isEmpty())
                                    send(action);
                            }
                        });
        sync();
        if (pc) capture.startComputer(receiver);
        else capture.startPhone();
    }

    @Override
    public void onRequestPermissionsResult(int request, String[] names, int[] grants) {
        super.onRequestPermissionsResult(request, names, grants);
        if (request == 7) {
            if (grants.length > 0 && grants[0] == PackageManager.PERMISSION_GRANTED) {
                startAfterPermission = true;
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

    private void settingsPage() {
        LinearLayout c = ui.card(paper);
        Switch offline = new Switch(this);
        offline.setText("电脑离线识别");
        offline.setTextSize(16);
        offline.setTextColor(ScreenStyle.INK);
        offline.setMinHeight(ui.d(48));
        offline.setId(R.id.offlineRecognition);
        offline.setChecked(prefs.getBoolean("pcRecognition", false));
        ui.add(c, offline, 0);
        offline.setOnCheckedChangeListener(
                (v, on) -> prefs.edit().putBoolean("pcRecognition", on).apply());
        ui.add(c, ui.label("手机麦克风录音，结束后交给已配对的电脑识别，单段最长 60 秒。", 13, ScreenStyle.MUTED, false), 0);
        Switch bubble = new Switch(this);
        bubble.setId(R.id.overlaySwitch);
        bubble.setText("悬浮麦克风");
        bubble.setTextColor(ScreenStyle.INK);
        bubble.setTextSize(16);
        bubble.setMinHeight(ui.d(48));
        bubble.setChecked(
                prefs.getBoolean(MicBubble.ENABLED, false) && Settings.canDrawOverlays(this));
        ui.add(c, bubble, 12);
        ui.add(c, ui.label("点一次打开听写，再点一次返回上个应用。", 13, ScreenStyle.MUTED, false), 0);
        bubble.setOnCheckedChangeListener(
                (v, on) -> {
                    if (!on) {
                        prefs.edit().putBoolean(MicBubble.ENABLED, false).apply();
                        stopService(new Intent(this, MicBubble.class));
                        return;
                    }
                    if (Settings.canDrawOverlays(this)) {
                        enableBubble();
                        return;
                    }
                    waitingOverlay = true;
                    try {
                        startActivity(
                                new Intent(
                                        Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
                                        Uri.parse("package:" + getPackageName())));
                    } catch (RuntimeException e) {
                        waitingOverlay = false;
                        status = "该设备无法打开悬浮窗授权设置。";
                        render();
                    }
                });
        Button link =
                ui.button(
                        receiver == null ? "连接电脑" : "电脑连接 · " + receiver.address(),
                        false,
                        () -> go(Page.PAIR));
        link.setId(R.id.connectionButton);
        ui.add(paper, link, 14);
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
        if (page == Page.SETTINGS) render();
    }

    private void libraryPage(boolean history) {
        List<LocalStore.Item> items = store.items(history);
        if (!history) {
            Button add = ui.button("新增常用语", true, () -> editPhrase(null));
            add.setId(R.id.addPhrase);
            ui.add(paper, add, 14);
        }
        if (items.isEmpty()) {
            LinearLayout c = ui.card(paper);
            ui.add(
                    c,
                    ui.label(history ? "发送成功后会保存在这里。" : "还没有常用语。", 15, ScreenStyle.MUTED, false),
                    0);
        }
        for (LocalStore.Item item : items.subList(0, Math.min(libraryLimit, items.size()))) {
            LinearLayout c = ui.card(paper);
            if (history) {
                String date =
                        DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT)
                                .format(new Date(item.date));
                ui.add(
                        c,
                        ui.label(
                                (item.submitted ? "已提交给 AI" : "已写入电脑") + " · " + date,
                                13,
                                ScreenStyle.MUTED,
                                false),
                        0);
            }
            TextView text = ui.label(item.text, 16, ScreenStyle.INK, false);
            text.setMaxLines(4);
            text.setEllipsize(android.text.TextUtils.TruncateAt.END);
            ui.add(c, text, history ? 7 : 0);
            LinearLayout actions = ui.row();
            ui.add(c, actions, 10);
            Button use = ui.button("用于草稿", false, () -> useItem(item.text));
            ui.active(use, pending == null);
            ui.weight(actions, use, 0);
            if (!history) ui.weight(actions, ui.button("编辑", false, () -> editPhrase(item)), 6);
            ui.weight(
                    actions,
                    ui.button(
                            "删除",
                            false,
                            () ->
                                    new AlertDialog.Builder(this)
                                            .setMessage(history ? "删除这条发送记录？" : "删除这条常用语？")
                                            .setNegativeButton("取消", null)
                                            .setPositiveButton(
                                                    "删除",
                                                    (d, w) -> {
                                                        store.remove(history, item.id);
                                                        render();
                                                    })
                                            .show()),
                    6);
        }
        if (items.size() > libraryLimit) {
            ui.add(
                    paper,
                    ui.button(
                            "查看更多",
                            false,
                            () -> {
                                libraryLimit += 20;
                                int position = ((ScrollView) root.getChildAt(0)).getScrollY();
                                render();
                                ScrollView updated = (ScrollView) root.getChildAt(0);
                                updated.post(() -> updated.scrollTo(0, position));
                            }),
                    10);
        }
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

    private void editPhrase(LocalStore.Item item) {
        EditText input = ui.field("输入常用语");
        input.setId(R.id.phraseText);
        input.setSingleLine(false);
        input.setMinLines(3);
        input.setFilters(new InputFilter[] {new InputFilter.LengthFilter(LocalStore.PHRASE_LIMIT)});
        if (item != null) {
            input.setText(item.text);
            input.setSelection(input.length());
        }
        LinearLayout box = ui.column();
        box.setPadding(ui.d(20), ui.d(10), ui.d(20), 0);
        ui.add(box, input, 0);
        AlertDialog dialog =
                new AlertDialog.Builder(this)
                        .setTitle(item == null ? "新增常用语" : "编辑常用语")
                        .setView(box)
                        .setNegativeButton("取消", null)
                        .setPositiveButton("保存", null)
                        .create();
        dialog.setOnShowListener(
                d ->
                        dialog.getButton(AlertDialog.BUTTON_POSITIVE)
                                .setOnClickListener(
                                        v -> {
                                            try {
                                                store.phrase(
                                                        item == null ? null : item.id,
                                                        input.getText().toString());
                                                dialog.dismiss();
                                                render();
                                            } catch (RuntimeException e) {
                                                input.setError(message(e));
                                            }
                                        }));
        dialog.show();
    }
}
