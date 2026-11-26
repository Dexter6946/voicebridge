package com.yuyin.voicebridge;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.TextView;

final class ScreenStyle {
    static final int INK = Color.rgb(23, 55, 72),
            MUTED = Color.rgb(65, 92, 109),
            BLUE = Color.rgb(28, 78, 108),
            ICE = Color.rgb(225, 240, 248),
            WHITE = Color.rgb(249, 253, 255),
            SOFT = Color.rgb(202, 226, 238),
            EDGE = Color.rgb(169, 199, 215);
    final Context context;

    ScreenStyle(Context context) {
        this.context = context;
    }

    int d(float value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }

    GradientDrawable shape(int color, int radius, int edge) {
        GradientDrawable g = new GradientDrawable();
        g.setColor(color);
        g.setCornerRadius(d(radius));
        if (edge != 0) g.setStroke(d(1), edge);
        return g;
    }

    LinearLayout column() {
        LinearLayout v = new LinearLayout(context);
        v.setOrientation(LinearLayout.VERTICAL);
        return v;
    }

    LinearLayout row() {
        LinearLayout v = new LinearLayout(context);
        v.setGravity(Gravity.CENTER_VERTICAL);
        return v;
    }

    TextView label(String value, float size, int color, boolean bold) {
        TextView t = new TextView(context);
        t.setText(value);
        t.setTextSize(size);
        t.setTextColor(color);
        if (bold) t.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return t;
    }

    Button button(String title, boolean primary, Runnable action) {
        Button b = new Button(context);
        b.setText(title);
        b.setTextSize(15);
        b.setAllCaps(false);
        b.setLetterSpacing(0);
        b.setGravity(Gravity.CENTER);
        b.setTextColor(primary ? WHITE : BLUE);
        b.setMinHeight(d(48));
        b.setMinimumHeight(d(48));
        b.setMinWidth(0);
        b.setMinimumWidth(0);
        b.setPadding(d(12), d(2), d(12), d(2));
        b.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        b.setBackground(
                new RippleDrawable(
                        ColorStateList.valueOf(0x263F789C),
                        shape(primary ? BLUE : SOFT, 15, primary ? 0 : EDGE),
                        null));
        b.setOnClickListener(v -> action.run());
        return b;
    }

    EditText field(String hint) {
        EditText e = new EditText(context);
        e.setTextColor(INK);
        e.setHintTextColor(MUTED);
        e.setTextSize(17);
        e.setHint(hint);
        e.setSingleLine();
        e.setPadding(d(14), d(10), d(14), d(10));
        e.setMinHeight(d(51));
        e.setBackground(shape(WHITE, 14, EDGE));
        return e;
    }

    LinearLayout card(LinearLayout parent) {
        LinearLayout c = column();
        c.setBackground(shape(ICE, 23, 0xC4FFFFFF));
        c.setPadding(d(18), d(17), d(18), d(17));
        add(parent, c, 12);
        return c;
    }

    void add(LinearLayout parent, View child, int top) {
        LinearLayout.LayoutParams lp =
                new LinearLayout.LayoutParams(
                        ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.topMargin = d(top);
        parent.addView(child, lp);
    }

    void weight(LinearLayout row, View child, int gap) {
        LinearLayout.LayoutParams lp =
                new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f);
        lp.leftMargin = d(gap);
        row.addView(child, lp);
    }

    void active(View v, boolean enabled) {
        if (v != null) {
            v.setEnabled(enabled);
            v.setAlpha(enabled ? 1f : 0.50f);
        }
    }
}
