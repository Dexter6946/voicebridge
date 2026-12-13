package com.yuyin.voicebridge;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.res.ColorStateList;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.RectF;
import android.graphics.SweepGradient;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.net.Uri;
import android.text.Editable;
import android.text.InputFilter;
import android.text.InputType;
import android.text.TextUtils;
import android.text.TextWatcher;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.accessibility.AccessibilityNodeInfo;
import android.view.inputmethod.InputMethodManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.ImageButton;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

import java.util.List;
import java.util.function.Consumer;

import static com.yuyin.voicebridge.ReceiverClient.TaskProvider;
import static com.yuyin.voicebridge.ScreenStyle.Glyph;

final class HarmonyPanels {
    static final String PRIVACY_KEY = "privacyConsentVersion";
    static final int PRIVACY_VERSION = 2;
    static final String DISABLED_AGENT_NOTICE = "当前 Agent 已关闭，请选择发送对象。";
    static final float DEFAULT_HUE = 210;
    private static final int WARNING = 0xFF873F30;
    private static final int ON_WARNING = 0xFFFFF5EF;

    private final Activity activity;
    private final ScreenStyle ui;
    private final SharedPreferences prefs;
    private final LocalStore store;
    private final ThemeChange refreshTheme;
    private final Runnable render;
    private boolean showHue;
    private boolean showAgents;
    private boolean showEffects;
    private int settingsScrollY;
    private String privacyError = "";
    private String editingId, expandedId, removingId;
    private String editText = "";
    private String libraryError = "";
    private boolean focusPhraseEditor;
    private int phrasesScrollY;

    HarmonyPanels(Activity activity, ScreenStyle ui, SharedPreferences prefs, LocalStore store,
            ThemeChange refreshTheme, Runnable render) {
        this.activity = activity;
        this.ui = ui;
        this.prefs = prefs;
        this.store = store;
        this.refreshTheme = refreshTheme;
        this.render = render;
    }

    static boolean isAgentEnabled(SharedPreferences prefs, TaskProvider provider) {
        return provider == null || (ReleasedAgents.providers().contains(provider)
                && prefs.getBoolean("agentEnabled." + provider.key, true));
    }

    static boolean accepted(SharedPreferences prefs) {
        return prefs.getInt(PRIVACY_KEY, 0) == PRIVACY_VERSION;
    }

    void privacyError(String error) {
        privacyError = error;
    }

    void resetPhrases() {
        editingId = null;
        expandedId = null;
        removingId = null;
        editText = "";
        libraryError = "";
        focusPhraseEditor = false;
        phrasesScrollY = 0;
    }

    void resetSettings() {
        showHue = false;
        showAgents = false;
        showEffects = false;
        settingsScrollY = 0;
    }

    void settings(LinearLayout paper, boolean phoneRecognitionAvailable, Runnable faq, Runnable about) {
        LinearLayout card = ui.column();
        card.setPadding(ui.d(19), ui.d(1), ui.d(19), ui.d(1));
        ui.glass(card);
        ui.add(paper, card, 14);
        boolean hold = prefs.getBoolean("holdToTalk", false);
        settingsChoices(card, "听写方式", "点击听写", R.id.dictationTapMode, "按住听写",
                R.id.dictationHoldMode, "holdToTalk", hold);
        settingsDivider(card);
        listeningEffects(card, paper);
        settingsDivider(card);

        float hue = prefs.getFloat("themeHue", DEFAULT_HUE);
        boolean ice = prefs.getBoolean("themeIce", true);
        LinearLayout theme = disclosure("界面颜色", R.id.themePicker, showHue, () -> {
            showHue = !showHue;
            redrawSettings(paper);
        });
        View swatch = new View(activity);
        swatch.setBackground(hueSwatch(hue));
        LinearLayout.LayoutParams swatchSize = new LinearLayout.LayoutParams(ui.d(24), ui.d(24));
        swatchSize.rightMargin = ui.d(10);
        theme.addView(swatch, 1, swatchSize);
        ui.height(card, theme, 56, 0);
        if (showHue) {
            addHueWheel(card, paper, swatch, hue, ice);
        }
        settingsDivider(card);

        if (phoneRecognitionAvailable) {
            ui.height(card, toggle("使用电脑识别录音", R.id.offlineRecognition, "pcRecognition", false), 56, 0);
        } else {
            LinearLayout recognition = ui.row();
            ui.weight(recognition, ui.label("录音识别", 16, ui.ink, false), 0);
            recognition.addView(ui.label("配对电脑", 15, ui.muted, false));
            ui.height(card, recognition, 56, 0);
        }
        settingsDivider(card);

        ui.height(card, disclosure("Agent", R.id.agentSettingsDisclosure, showAgents, () -> {
            showAgents = !showAgents;
            redrawSettings(paper);
        }), 56, 0);
        if (showAgents) {
            TextView help = ui.label("关闭后会隐藏对应的聊天列表。仍可使用「电脑当前输入框」。", 13, ui.muted, false);
            help.setLineSpacing(ui.d(3), 1);
            ui.add(card, help, 0);
            for (TaskProvider provider : ReleasedAgents.providers()) {
                ui.height(card, toggle(provider.title, provider.toggleId, "agentEnabled." + provider.key, true), 50, 2);
            }
        }
        settingsDivider(card);
        ui.height(card, disclosure("常见问题", R.id.openFaq, false, faq), 56, 0);
        settingsDivider(card);
        ui.height(card, disclosure("关于我们", R.id.openAbout, false, about), 56, 0);
        if (settingsScrollY > 0 && paper.getParent() instanceof ScrollView) {
            ScrollView scroll = (ScrollView) paper.getParent();
            scroll.post(() -> scroll.scrollTo(0, settingsScrollY));
        }
    }

    private void listeningEffects(LinearLayout card, LinearLayout paper) {
        ListeningEffect current = ListeningEffect.load(prefs);
        LinearLayout header = disclosure("听写动效", R.id.listeningEffectDisclosure, showEffects, () -> {
            showEffects = !showEffects;
            redrawSettings(paper);
        });
        TextView name = ui.label(current.label, 15, ui.muted, false);
        name.setPadding(0, 0, ui.d(10), 0);
        header.addView(name, 1);
        header.setContentDescription((showEffects ? "收起" : "展开") + "听写动效，当前为" + current.label);
        ui.height(card, header, 56, 0);
        if (!showEffects) return;

        float hue = prefs.getFloat("themeHue", DEFAULT_HUE);
        boolean ice = prefs.getBoolean("themeIce", true);
        ListeningVisual preview = new ListeningVisual(activity);
        preview.setId(R.id.listeningEffectPreview);
        preview.showPreview(current, hue, ice);
        ui.height(card, preview, 80, 0);
        LinearLayout choices = ui.column();
        choices.setPadding(0, 0, 0, ui.d(14));
        ui.add(card, choices, 0);
        Consumer<ListeningEffect> choose = effect -> {
            ListeningEffect previous = ListeningEffect.load(prefs);
            if (previous == effect) return;
            effect.save(prefs);
            name.setText(effect.label);
            header.setContentDescription("收起听写动效，当前为" + effect.label);
            preview.showPreview(effect, hue, ice);
            highlightChoice(choices.findViewById(previous.id), false);
            highlightChoice(choices.findViewById(effect.id), true);
        };
        LinearLayout row = null;
        for (ListeningEffect effect : ListeningEffect.values()) {
            if (row == null) {
                row = ui.row();
                ui.add(choices, row, 8);
            }
            boolean selected = current == effect;
            Button option = addWeightedAction(row, effect.label, effect.id, selected ? ui.primary : ui.secondary,
                    selected ? ui.white : ui.ink, row.getChildCount() == 0 ? 0 : 8, () -> choose.accept(effect), selected);
            option.setTextSize(15);
            if (row.getChildCount() == 2) row = null;
        }
    }

    private void highlightChoice(Button button, boolean selected) {
        button.setSelected(selected);
        button.setTextColor(selected ? ui.white : ui.ink);
        button.setBackground(ui.press(ui.shape(selected ? ui.primary : ui.secondary, 20, 0), 20));
    }

    private void settingsChoices(LinearLayout card, String title, String left, int leftId,
            String right, int rightId, String preference, boolean selectedRight) {
        LinearLayout section = ui.column();
        section.setPadding(0, ui.d(14), 0, ui.d(14));
        TextView heading = ui.label(title, 16, ui.ink, false);
        heading.setGravity(Gravity.CENTER_VERTICAL);
        ui.height(section, heading, 19, 0);
        LinearLayout choices = ui.row();
        Button leftChoice = addWeightedAction(choices, left, leftId, selectedRight ? ui.secondary : ui.primary,
                selectedRight ? ui.ink : ui.white, 0, () -> setChoice(card, preference, false), !selectedRight);
        Button rightChoice = addWeightedAction(choices, right, rightId, selectedRight ? ui.primary : ui.secondary,
                selectedRight ? ui.white : ui.ink, 8, () -> setChoice(card, preference, true), selectedRight);
        leftChoice.setTextSize(15);
        rightChoice.setTextSize(15);
        ui.add(section, choices, 10);
        ui.add(card, section, 0);
    }

    private void setChoice(LinearLayout card, String preference, boolean on) {
        if (prefs.getBoolean(preference, false) == on) return;
        prefs.edit().putBoolean(preference, on).apply();
        redrawSettings((LinearLayout) card.getParent());
    }

    private void redrawSettings(LinearLayout paper) {
        if (paper.getParent() instanceof ScrollView) {
            settingsScrollY = ((ScrollView) paper.getParent()).getScrollY();
        }
        render.run();
    }

    private void settingsDivider(LinearLayout card) {
        View line = new View(activity);
        line.setBackgroundColor(ui.divider);
        card.addView(line, new LinearLayout.LayoutParams(-1, Math.max(1, ui.d(0.35f))));
    }

    private LinearLayout disclosure(String title, int id, boolean expanded, Runnable open) {
        LinearLayout row = ui.row();
        row.setId(id);
        ui.weight(row, ui.label(title, 16, ui.ink, false), 0);
        ImageView indicator = new ImageView(activity);
        indicator.setImageDrawable(ui.glyph(Glyph.NEXT, ui.muted));
        indicator.setRotation(expanded ? 90 : 0);
        indicator.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(indicator, new LinearLayout.LayoutParams(ui.d(16), ui.d(16)));
        row.setBackground(new RippleDrawable(ColorStateList.valueOf(0x227294AA),
                ui.shape(Color.TRANSPARENT, 18, 0), ui.shape(Color.WHITE, 18, 0)));
        row.setFocusable(true);
        row.setContentDescription(title);
        row.setOnClickListener(view -> open.run());
        return row;
    }

    private View toggle(String label, int id, String preference, boolean defaultValue) {
        LinearLayout row = ui.row();
        ui.weight(row, ui.label(label, 16, ui.ink, false), 0);
        Switch control = ui.toggle(label, prefs.getBoolean(preference, defaultValue));
        control.setId(id);
        control.setOnCheckedChangeListener((view, checked) -> prefs.edit().putBoolean(preference, checked).apply());
        row.addView(control, new LinearLayout.LayoutParams(ui.d(36), ui.d(26)));
        row.setOnClickListener(view -> control.toggle());
        return row;
    }

    private void addHueWheel(LinearLayout card, LinearLayout paper, View swatch, float hue, boolean ice) {
        HueWheel wheel = new HueWheel(hue, ice, (value, defaultIce) -> {
            refreshTheme.update(value, defaultIce);
            ui.glass(card);
            swatch.setBackground(hueSwatch(value));
        }, (value, defaultIce) -> {
            prefs.edit().putFloat("themeHue", value).putBoolean("themeIce", defaultIce).apply();
            redrawSettings(paper);
        });
        wheel.setId(R.id.hueWheel);
        LinearLayout.LayoutParams wheelSize = new LinearLayout.LayoutParams(ui.d(174), ui.d(174));
        wheelSize.gravity = Gravity.CENTER_HORIZONTAL;
        card.addView(wheel, wheelSize);
        LinearLayout controls = ui.row();
        controls.setGravity(Gravity.CENTER);
        Button minus = action("−", R.id.hueDecrease, ui.secondary, ui.ink, 22,
                () -> wheel.choose(wheel.hue - 1, false));
        minus.setContentDescription("色相减少一度");
        controls.addView(minus, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        Button reset = action("恢复冰蓝", R.id.hueReset, ui.secondary, ui.ink, 14,
                () -> wheel.choose(DEFAULT_HUE, true));
        reset.setContentDescription("恢复默认冰蓝色");
        LinearLayout.LayoutParams resetSize = new LinearLayout.LayoutParams(-2, ui.d(44));
        resetSize.setMargins(ui.d(8), 0, ui.d(8), 0);
        controls.addView(reset, resetSize);
        Button plus = action("+", R.id.hueIncrease, ui.secondary, ui.ink, 22,
                () -> wheel.choose(wheel.hue + 1, false));
        plus.setContentDescription("色相增加一度");
        controls.addView(plus, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        ui.add(card, controls, 6);
    }

    private GradientDrawable hueSwatch(float hue) {
        GradientDrawable circle = ui.shape(wheelColor(hue), 12, 0);
        circle.setStroke(ui.d(2), 0xF2FFFFFF);
        return circle;
    }

    void consent(LinearLayout paper, Runnable agree, Runnable decline) {
        paper.setPadding(ui.d(20), ui.d(14), ui.d(20), ui.d(18));
        ScrollView scroll = scroll();
        scroll.setId(R.id.privacyConsentScroll);
        paper.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout body = ui.column();
        body.setPadding(0, 0, 0, ui.d(16));
        scroll.addView(body);
        ui.add(body, ui.label(activity.getString(R.string.app_name), 15, ui.onCanvasMuted, false), 0);
        TextView heading = ui.label("隐私政策", 28, ui.onCanvas, true);
        heading.setId(R.id.privacyConsentPolicy);
        ui.add(body, heading, 6);
        TextView overview = ui.label("请阅读下方隐私政策。麦克风权限会在使用听写功能时申请。",
                15, ui.onCanvasMuted, false);
        ui.lineHeight(overview, 23);
        ui.add(body, overview, 6);
        articles(body, HarmonyAboutContent.PRIVACY);
        View rule = new View(activity);
        rule.setBackgroundColor(ui.chromeEdge);
        ui.height(paper, rule, 1, 8);
        showPrivacyError(paper);
        LinearLayout buttons = ui.row();
        Button declineButton = addWeightedAction(buttons, "暂不同意", R.id.privacyConsentDecline,
                ui.secondary, ui.ink, 0, decline, false);
        Button agreeButton = addWeightedAction(buttons, "同意并继续", R.id.privacyConsentAgree,
                ui.secondary, ui.ink, 12, agree, false);
        consentButtonStyle(declineButton);
        consentButtonStyle(agreeButton);
        ui.add(paper, buttons, 10);
    }

    private void consentButtonStyle(Button button) {
        button.setTextSize(15);
        button.getLayoutParams().height = ui.d(48);
        button.setBackground(ui.press(ui.shape(ui.secondary, 14, 0), 14));
    }

    void article(LinearLayout paper, String[][] content, Runnable withdraw) {
        articles(paper, content);
        if (withdraw == null) return;
        showPrivacyError(paper);
        ui.height(paper, action("撤回隐私同意", R.id.withdrawPrivacyConsent, ui.secondary, ui.ink, 15, withdraw),
                46, 12);
    }

    private void showPrivacyError(LinearLayout parent) {
        if (privacyError.isEmpty()) return;
        ui.add(parent, ui.label(privacyError, 14, ui.onCanvas, false), 10);
    }

    private void articles(LinearLayout paper, String[][] content) {
        LinearLayout card = ui.column();
        ui.glass(card);
        ui.add(paper, card, 14);
        for (int i = 0; i < content.length; i++) {
            if (i > 0) ui.divider(card, 20);
            LinearLayout entry = ui.column();
            entry.setPadding(ui.d(20), ui.d(20), ui.d(20), ui.d(20));
            ui.add(entry, ui.label(content[i][0], 17, ui.ink, true), 0);
            TextView body = ui.label(content[i][1], 15, ui.muted, false);
            body.setTextIsSelectable(true);
            ui.lineHeight(body, 24);
            ui.add(entry, body, 10);
            ui.add(card, entry, 0);
        }
    }

    void about(LinearLayout paper, Runnable agreement, Runnable privacy) {
        LinearLayout identity = ui.column();
        identity.setGravity(Gravity.CENTER_HORIZONTAL);
        identity.setPadding(0, ui.d(24), 0, ui.d(32));
        ImageView icon = new ImageView(activity);
        icon.setId(R.id.aboutAppIcon);
        icon.setImageResource(R.drawable.ic_app);
        icon.setScaleType(ImageView.ScaleType.FIT_CENTER);
        icon.setBackground(ui.shape(Color.TRANSPARENT, 22, 0));
        icon.setClipToOutline(true);
        icon.setContentDescription(activity.getString(R.string.app_name) + "应用图标");
        identity.addView(icon, new LinearLayout.LayoutParams(ui.d(94), ui.d(94)));
        TextView app = ui.label(activity.getString(R.string.app_name), 28, ui.onCanvas, true);
        app.setId(R.id.aboutAppName);
        app.setGravity(Gravity.CENTER);
        app.setTypeface(Typeface.DEFAULT_BOLD);
        ui.add(identity, app, 12);
        String version;
        try {
            version = activity.getPackageManager().getPackageInfo(activity.getPackageName(), 0).versionName;
        } catch (android.content.pm.PackageManager.NameNotFoundException error) {
            version = null;
        }
        TextView versionLabel = ui.label(version == null ? "版本信息暂不可用" : "版本 " + version,
                15, ui.onCanvasMuted, false);
        versionLabel.setId(R.id.aboutAppVersion);
        versionLabel.setGravity(Gravity.CENTER);
        ui.add(identity, versionLabel, 12);
        ui.add(paper, identity, 14);
        LinearLayout links = ui.column();
        ui.glass(links);
        addAboutLink(links, "联系我们", R.id.aboutContact, this::contact);
        ui.divider(links, 20);
        addAboutLink(links, "用户协议", R.id.aboutAgreement, agreement);
        ui.divider(links, 20);
        addAboutLink(links, "隐私政策", R.id.aboutPrivacy, privacy);
        ui.add(paper, links, 0);
        TextView developer = ui.label("开发者 " + HarmonyAboutContent.DEVELOPER, 13, ui.onCanvasMuted, false);
        developer.setGravity(Gravity.CENTER);
        developer.setPadding(0, ui.d(28), 0, ui.d(20));
        ui.add(paper, developer, 0);
    }

    private void addAboutLink(LinearLayout links, String title, int id, Runnable open) {
        LinearLayout link = disclosure(title, id, false, open);
        link.setPadding(ui.d(20), 0, ui.d(18), 0);
        ui.height(links, link, 58, 0);
    }

    private void contact() {
        new AlertDialog.Builder(activity)
                .setTitle("联系方式")
                .setMessage(HarmonyAboutContent.EMAIL)
                .setPositiveButton("复制邮箱", (dialog, which) -> {
                    ClipboardManager clipboard = activity.getSystemService(ClipboardManager.class);
                    clipboard.setPrimaryClip(ClipData.newPlainText("邮箱", HarmonyAboutContent.EMAIL));
                    Toast.makeText(activity, "邮箱已复制", Toast.LENGTH_SHORT).show();
                })
                .setNeutralButton("发送邮件", (dialog, which) -> {
                    Uri address = Uri.parse("mailto:" + HarmonyAboutContent.EMAIL + "?subject="
                            + Uri.encode(activity.getString(R.string.app_name) + "使用反馈"));
                    try {
                        activity.startActivity(new Intent(Intent.ACTION_SENDTO, address));
                    } catch (android.content.ActivityNotFoundException error) {
                        Toast.makeText(activity, "无法打开邮件应用，可复制邮箱后联系。", Toast.LENGTH_SHORT).show();
                    }
                }).show();
    }

    void phrases(LinearLayout paper, boolean canInsert, Consumer<String> insert, Runnable back) {
        boolean compact = activity.getResources().getConfiguration().screenHeightDp < 390;
        paper.setPadding(ui.d(20), ui.d(compact ? 6 : 14), ui.d(20), ui.d(compact ? 8 : 18));
        LinearLayout header = ui.row();
        header.setMinimumHeight(ui.d(46));
        ImageButton backButton = ui.iconButton(Glyph.BACK, ui.onCanvas, true, back);
        backButton.setId(R.id.backButton);
        backButton.setContentDescription("返回草稿");
        header.addView(backButton, new LinearLayout.LayoutParams(ui.d(44), ui.d(44)));
        ui.weight(header, ui.label("常用语", 28, ui.onCanvas, true), 12);
        ui.add(paper, header, 0);
        LinearLayout card = ui.column();
        ui.glass(card);
        card.setPadding(ui.d(16), ui.d(4), ui.d(16), ui.d(4));
        LinearLayout.LayoutParams fill = new LinearLayout.LayoutParams(-1, 0, 1);
        fill.topMargin = ui.d(compact ? 8 : 14);
        paper.addView(card, fill);
        if (!libraryError.isEmpty()) {
            TextView error = ui.label(libraryError, 14, WARNING, false);
            error.setId(R.id.libraryError);
            error.setPadding(0, ui.d(12), 0, ui.d(8));
            ui.add(card, error, 0);
        }
        ScrollView scroll = scroll();
        scroll.setId(R.id.phraseList);
        scroll.setVerticalScrollBarEnabled(true);
        card.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        LinearLayout list = ui.column();
        scroll.addView(list);
        List<LocalStore.Phrase> phrases = store.phrases();
        LinearLayout add = ui.column();
        add.setPadding(0, ui.d(12), 0, ui.d(12));
        if ("".equals(editingId)) {
            phraseEditor(add, scroll);
        } else {
            Button addButton = action(phrases.size() >= 100 ? "已存满 100 条" : "添加常用语", R.id.addPhrase,
                    ui.primary, ui.white, 15, () -> beginPhrase(scroll, "", ""));
            addButton.setEnabled(editingId == null && phrases.size() < 100);
            ui.height(add, addButton, 44, 0);
        }
        ui.add(list, add, 0);
        if (phrases.isEmpty() && editingId == null && libraryError.isEmpty()) {
            ui.divider(list, 0);
            TextView empty = ui.label("暂无常用语", 15, ui.muted, false);
            empty.setId(R.id.phrasesEmpty);
            empty.setGravity(Gravity.CENTER);
            empty.setPadding(0, ui.d(32), 0, ui.d(32));
            ui.add(list, empty, 0);
        }
        for (LocalStore.Phrase item : phrases) {
            ui.divider(list, 0);
            LinearLayout entry = ui.column();
            entry.setPadding(0, ui.d(14), 0, ui.d(12));
            if (item.id.equals(editingId)) phraseEditor(entry, scroll);
            else phraseEntry(entry, scroll, item, canInsert, insert);
            ui.add(list, entry, 0);
        }
        if (phrasesScrollY > 0 && !focusPhraseEditor) scroll.post(() -> scroll.scrollTo(0, phrasesScrollY));
    }

    private void phraseEntry(LinearLayout entry, ScrollView scroll, LocalStore.Phrase item,
            boolean canInsert, Consumer<String> insert) {
        boolean isLong = item.text.length() > 95 || item.text.split("\n", 4).length > 3;
        boolean expanded = item.id.equals(expandedId);
        TextView text = ui.label(item.text, 16, ui.ink, false);
        text.setLineSpacing(ui.d(5), 1);
        text.setTextIsSelectable(true);
        if (isLong && !expanded) {
            text.setMaxLines(3);
            text.setEllipsize(TextUtils.TruncateAt.END);
        }
        ui.add(entry, text, 0);
        if (isLong) {
            Button expand = action(expanded ? "收起全文" : "展开全文", R.id.phraseExpand,
                    Color.TRANSPARENT, ui.primary, 14, () -> {
                        expandedId = expanded ? null : item.id;
                        redrawPhrases(scroll);
                    });
            LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(-2, ui.d(40));
            size.topMargin = ui.d(8);
            entry.addView(expand, size);
        }
        LinearLayout actions = ui.row();
        if (item.id.equals(removingId)) {
            addWeightedAction(actions, "取消", R.id.phraseCancelRemove, Color.TRANSPARENT, ui.ink, 0, () -> {
                removingId = null;
                libraryError = "";
                redrawPhrases(scroll);
            }, false);
            addWeightedAction(actions, "确认删除", R.id.phraseConfirmRemove, WARNING, ON_WARNING, 6, () -> {
                try {
                    store.removePhrase(item.id);
                    removingId = null;
                    if (item.id.equals(expandedId)) expandedId = null;
                } catch (RuntimeException error) {
                    libraryError = "未能删除，请重试。";
                }
                redrawPhrases(scroll);
            }, false);
        } else {
            Button insertButton = addWeightedAction(actions, "插入草稿", R.id.phraseInsert, ui.secondary, ui.ink, 0,
                    () -> { resetPhrases(); insert.accept(item.text); }, false);
            insertButton.setEnabled(canInsert && editingId == null);
            Button edit = addWeightedAction(actions, "编辑", R.id.phraseEdit, Color.TRANSPARENT, ui.primary, 6,
                    () -> beginPhrase(scroll, item.id, item.text), false);
            Button remove = addWeightedAction(actions, "删除", R.id.phraseRemove, Color.TRANSPARENT, WARNING, 6,
                    () -> {
                        removingId = item.id;
                        libraryError = "";
                        redrawPhrases(scroll);
                    }, false);
            edit.setEnabled(editingId == null);
            remove.setEnabled(editingId == null);
        }
        ui.add(entry, actions, 8);
    }

    private void phraseEditor(LinearLayout entry, ScrollView scroll) {
        EditText input = ui.field("输入常用语");
        input.setId(R.id.phraseText);
        input.setContentDescription(editingId.isEmpty() ? "新常用语内容" : "编辑常用语内容");
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE);
        input.setSingleLine(false);
        input.setGravity(Gravity.TOP | Gravity.START);
        input.setTextSize(16);
        input.setPadding(ui.d(12), ui.d(12), ui.d(12), ui.d(12));
        input.setFilters(new InputFilter[] {new InputFilter.LengthFilter(LocalStore.PHRASE_LIMIT)});
        input.setText(editText);
        input.setSelection(input.length());
        ui.height(entry, input, 90, 0);
        LinearLayout actions = ui.row();
        addWeightedAction(actions, "取消", R.id.phraseCancelEdit, ui.secondary, ui.ink, 0, () -> {
            endPhrase(input);
            redrawPhrases(scroll);
        }, false);
        Button save = addWeightedAction(actions, "保存", R.id.phraseSave, ui.primary, ui.white, 8, () -> {
            try {
                store.savePhrase(editingId.isEmpty() ? null : editingId, editText);
                endPhrase(input);
            } catch (RuntimeException error) {
                libraryError = "未能保存常用语，请重试。";
                input.setError(libraryError);
                return;
            }
            redrawPhrases(scroll);
        }, false);
        save.setEnabled(!editText.trim().isEmpty());
        input.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                editText = s.toString();
                save.setEnabled(!editText.trim().isEmpty());
            }
            @Override public void afterTextChanged(Editable value) {}
        });
        ui.add(entry, actions, 8);
        if (focusPhraseEditor) {
            focusPhraseEditor = false;
            scroll.post(() -> {
                input.requestFocus();
                activity.getSystemService(InputMethodManager.class).showSoftInput(input, InputMethodManager.SHOW_IMPLICIT);
            });
        }
    }

    private void beginPhrase(ScrollView scroll, String id, String text) {
        removingId = null;
        libraryError = "";
        editText = text;
        editingId = id;
        focusPhraseEditor = true;
        redrawPhrases(scroll);
    }

    private void endPhrase(EditText input) {
        activity.getSystemService(InputMethodManager.class)
                .hideSoftInputFromWindow(input.getWindowToken(), 0);
        editingId = null;
        editText = "";
        libraryError = "";
    }

    private void redrawPhrases(ScrollView scroll) {
        phrasesScrollY = scroll.getScrollY();
        render.run();
    }

    Button action(String label, int id, int fill, int ink, int size, Runnable tap) {
        Button button = ui.button(label, false, tap);
        button.setId(id);
        button.setTextColor(ink);
        button.setTextSize(size);
        button.setMinimumHeight(0);
        button.setMinHeight(0);
        button.setPadding(ui.d(8), 0, ui.d(8), 0);
        button.setBackground(ui.press(ui.shape(fill, 20, 0), 20));
        return button;
    }

    private Button addWeightedAction(LinearLayout row, String label, int id, int fill, int ink,
            int gap, Runnable tap, boolean selected) {
        Button button = action(label, id, fill, ink, 14, tap);
        button.setSelected(selected);
        LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(0, ui.d(44), 1);
        size.setMarginStart(ui.d(gap));
        row.addView(button, size);
        return button;
    }

    private ScrollView scroll() {
        ScrollView scroll = new ScrollView(activity);
        scroll.setClipToPadding(false);
        scroll.setVerticalScrollBarEnabled(false);
        return scroll;
    }

    private static int wheelColor(float hue) {
        return Color.HSVToColor(new float[] {hue, 1, 1});
    }

    @FunctionalInterface
    interface ThemeChange {
        void update(float hue, boolean ice);
    }

    private final class HueWheel extends View {
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final RectF ring = new RectF(20, 20, 154, 154);
        private final SweepGradient spectrum = new SweepGradient(87, 87, new int[] {
            0xFFFF0000, 0xFFFFFF00, 0xFF00FF00, 0xFF00FFFF, 0xFF0000FF, 0xFFFF00FF, 0xFFFF0000
        }, null);
        private final ThemeChange preview;
        private final ThemeChange commit;
        private float hue, initialHue;
        private boolean ice, initialIce, tracking;

        HueWheel(float hue, boolean ice, ThemeChange preview, ThemeChange commit) {
            super(activity);
            this.hue = hue;
            this.ice = ice;
            this.preview = preview;
            this.commit = commit;
            setFocusable(true);
            setContentDescription("界面色相，" + degrees());
        }

        private String degrees() {
            return (hue == (int) hue ? Integer.toString((int) hue) : Float.toString(hue)) + "°";
        }

        @Override protected void onDraw(Canvas canvas) {
            float scale = Math.min(getWidth(), getHeight()) / 174f;
            canvas.save();
            canvas.scale(scale, scale);
            paint.setShader(spectrum);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(18);
            canvas.drawOval(ring, paint);
            paint.setShader(null);
            paint.setStyle(Paint.Style.FILL);
            paint.setColor(ui.ink);
            paint.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            paint.setTextAlign(Paint.Align.CENTER);
            paint.setTextSize(22);
            canvas.drawText(degrees(), 87, 87 - (paint.ascent() + paint.descent()) / 2, paint);
            float x = 87 + 67 * (float) Math.cos(Math.toRadians(hue));
            float y = 87 + 67 * (float) Math.sin(Math.toRadians(hue));
            paint.setColor(0x44000000);
            canvas.drawCircle(x, y + 1.5f, 13.5f, paint);
            paint.setColor(Color.WHITE);
            canvas.drawCircle(x, y, 12.5f, paint);
            paint.setColor(wheelColor(hue));
            canvas.drawCircle(x, y, 9.5f, paint);
            canvas.restore();
        }

        private void setHue(float value, boolean defaultIce) {
            float wrapped = Math.round(((value % 360 + 360) % 360) * 100) / 100f;
            float next = wrapped >= 360 ? 0 : wrapped;
            if (hue == next && ice == defaultIce) return;
            hue = next;
            ice = defaultIce;
            preview.update(hue, ice);
            setContentDescription("界面色相，" + degrees());
            invalidate();
        }

        private void choose(float value, boolean defaultIce) {
            if (tracking || !Float.isFinite(value)) return;
            setHue(value, defaultIce);
            commit.update(hue, ice);
        }

        @Override public boolean onTouchEvent(MotionEvent event) {
            float x = event.getX() * 174 / getWidth() - 87;
            float y = event.getY() * 174 / getHeight() - 87;
            float distance = (float) Math.hypot(x, y);
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    if (distance < 45 || distance > 89) return false;
                    initialHue = hue;
                    initialIce = ice;
                    tracking = true;
                    getParent().requestDisallowInterceptTouchEvent(true);
                    break;
                case MotionEvent.ACTION_UP:
                    if (distance >= 45) setHue((float) Math.toDegrees(Math.atan2(y, x)), false);
                    tracking = false;
                    performClick();
                    commit.update(hue, ice);
                    return true;
                case MotionEvent.ACTION_CANCEL:
                    tracking = false;
                    setHue(initialHue, initialIce);
                    return true;
                case MotionEvent.ACTION_MOVE:
                    if (!tracking) return false;
                    break;
                default:
                    return tracking;
            }
            if (distance >= 45) setHue((float) Math.toDegrees(Math.atan2(y, x)), false);
            return true;
        }

        @Override public boolean performClick() {
            super.performClick();
            return true;
        }

        @Override public void onInitializeAccessibilityNodeInfo(AccessibilityNodeInfo info) {
            super.onInitializeAccessibilityNodeInfo(info);
            info.setClassName("android.widget.SeekBar");
            info.setRangeInfo(AccessibilityNodeInfo.RangeInfo.obtain(
                    AccessibilityNodeInfo.RangeInfo.RANGE_TYPE_FLOAT, 0, 359.99f, hue));
            info.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS);
            info.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_FORWARD);
            info.addAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_SCROLL_BACKWARD);
        }

        @Override public boolean performAccessibilityAction(int action, android.os.Bundle arguments) {
            if (action == AccessibilityNodeInfo.AccessibilityAction.ACTION_SET_PROGRESS.getId() && arguments != null) {
                choose(arguments.getFloat(AccessibilityNodeInfo.ACTION_ARGUMENT_PROGRESS_VALUE, hue), false);
                return true;
            }
            if (action == AccessibilityNodeInfo.ACTION_SCROLL_FORWARD || action == AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD) {
                choose(hue + (action == AccessibilityNodeInfo.ACTION_SCROLL_FORWARD ? 1 : -1), false);
                return true;
            }
            return super.performAccessibilityAction(action, arguments);
        }
    }
}
