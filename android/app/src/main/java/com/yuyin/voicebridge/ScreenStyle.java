package com.yuyin.voicebridge;

import android.animation.AnimatorSet;
import android.animation.ObjectAnimator;
import android.animation.StateListAnimator;
import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.ColorFilter;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.LayerDrawable;
import android.graphics.drawable.RippleDrawable;
import android.os.Build;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.Switch;
import android.widget.TextView;

final class ScreenStyle {
    static final int INK = 0xFF193E5C, MUTED = 0xFF536F87, BLUE = 0xFF2F709D,
            ICE = 0xC2EAF5FC, WHITE = Color.WHITE, SOFT = 0xA3EAF5FC, EDGE = 0x75A7B9D9;
    static final int EDGE_TOP = 0xE8FFFFFF, WARNING = 0xFF873F30, ON_WARNING = 0xFFFFF5EF;
    enum Glyph { BACK, NEXT, GEAR, WIFI, MIC, STOP, CHECK, PLUS, REFRESH, EYE, EYE_OFF }
    final Context context;
    int canvas, onCanvas, onCanvasMuted, ink, muted, primary, white = WHITE, card, field,
            secondary, divider, edge, chrome, chromeEdge, micGlaze, micShade, micEdge, shadow;
    float motionHue;

    ScreenStyle(Context context) {
        this.context = context;
        useTheme(210, true);
    }

    void useTheme(float hue, boolean ice) {
        canvas = ice ? 0xFF173C65 : hsl(hue, .34f, .22f);
        float[] background = new float[3];
        Color.colorToHSV(canvas, background);
        motionHue = background[0];
        onCanvas = ice ? 0xFFF3F9FF : hsl(hue, .30f, .97f);
        onCanvasMuted = ice ? 0xFFD4E6F5 : hsl(hue, .28f, .87f);
        ink = ice ? INK : hsl(hue, .44f, .20f);
        muted = ice ? MUTED : hsl(hue, .17f, .27f);
        primary = ice ? BLUE : hsl(hue, .40f, .30f);
        int pale = ice ? 0xFFEAF5FC : hsl(hue, .48f, .93f);
        card = alpha(pale, 0xC2);
        secondary = alpha(pale, 0xA3);
        field = alpha(ice ? 0xFFF3FAFF : hsl(hue, .55f, .97f), 0x94);
        divider = alpha(hsl(hue, .30f, .43f), 0x4D);
        edge = alpha(hsl(hue, .36f, .77f), 0x75);
        chrome = alpha(ice ? 0xFFEAF5FF : hsl(hue, .55f, .96f), 0x33);
        chromeEdge = 0xA8FFFFFF;
        shadow = alpha(hsl(hue, .30f, .14f), 0x26);
        micGlaze = ListeningVisual.tint(0x32D7EEFF, hue, ice);
        micShade = ListeningVisual.tint(0x22182E44, hue, ice);
        micEdge = ListeningVisual.tint(0x82CEE9FF, hue, ice);
    }

    static int motionTint(int color, float hue) {
        float[] source = new float[3];
        Color.colorToHSV(color, source);
        // Keep the light and dark stops distinct while bringing their hues close to the canvas.
        float offset = ((source[0] - 206 + 540) % 360 - 180) * .24f;
        return ListeningVisual.tint(color, 206 + hue + offset - source[0], false);
    }

    private static int alpha(int color, int opacity) {
        return (color & 0xFFFFFF) | (opacity << 24);
    }

    private static int hsl(float hue, float saturation, float lightness) {
        float sector = ((hue % 360 + 360) % 360) / 60;
        float chroma = (1 - Math.abs(2 * lightness - 1)) * saturation;
        float middle = chroma * (1 - Math.abs(sector % 2 - 1));
        float r = 0, g = 0, b = 0;
        switch ((int) sector) {
            case 0: r = chroma; g = middle; break;
            case 1: r = middle; g = chroma; break;
            case 2: g = chroma; b = middle; break;
            case 3: g = middle; b = chroma; break;
            case 4: r = middle; b = chroma; break;
            default: r = chroma; b = middle; break;
        }
        float base = lightness - chroma / 2;
        return Color.rgb(Math.round((r + base) * 255), Math.round((g + base) * 255),
                Math.round((b + base) * 255));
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
        t.setIncludeFontPadding(false);
        if (bold) t.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return t;
    }

    void lineHeight(TextView label, int height) {
        if (Build.VERSION.SDK_INT >= 28) label.setFallbackLineSpacing(false);
        label.setLineSpacing(d(height) - label.getPaint().getFontMetricsInt(null), 1f);
    }

    Button button(String title, boolean primary, Runnable action) {
        Button b = new Button(context);
        b.setText(title);
        b.setTextSize(14);
        b.setIncludeFontPadding(false);
        b.setAllCaps(false);
        b.setLetterSpacing(0);
        b.setGravity(Gravity.CENTER);
        b.setTextColor(primary ? white : ink);
        b.setMinHeight(d(44));
        b.setMinimumHeight(d(44));
        b.setMinWidth(0);
        b.setMinimumWidth(0);
        b.setPadding(d(12), 0, d(12), 0);
        b.setTypeface(Typeface.create("sans-serif", Typeface.NORMAL));
        pressScale(b);
        b.setBackground(buttonSurface(primary));
        b.setOnClickListener(v -> action.run());
        return b;
    }

    Drawable buttonSurface(boolean filled) {
        return press(shape(filled ? primary : secondary, 20, filled ? 0 : EDGE_TOP), 20);
    }

    RippleDrawable press(Drawable surface, int radius) {
        return new RippleDrawable(ColorStateList.valueOf(alpha(primary, 0x28)), surface,
                shape(WHITE, radius, 0));
    }

    void pressScale(View view) {
        StateListAnimator states = new StateListAnimator();
        states.addState(new int[] {android.R.attr.state_pressed}, scale(view, .97f, 100));
        states.addState(new int[0], scale(view, 1f, 130));
        view.setStateListAnimator(states);
    }

    private AnimatorSet scale(View view, float value, long duration) {
        AnimatorSet animation = new AnimatorSet();
        animation.playTogether(ObjectAnimator.ofFloat(view, View.SCALE_X, value),
                ObjectAnimator.ofFloat(view, View.SCALE_Y, value));
        animation.setDuration(duration);
        return animation;
    }

    Drawable microphoneSurface() {
        GradientDrawable glaze = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[] {micGlaze, Color.TRANSPARENT, micShade});
        glaze.setCornerRadius(d(20));
        return press(new LayerDrawable(new Drawable[] {shape(primary, 20, micEdge), glaze}), 20);
    }

    EditText field(String hint) {
        EditText e = new EditText(context);
        e.setTextColor(ink);
        e.setHintTextColor(muted);
        e.setTextSize(17);
        e.setIncludeFontPadding(false);
        e.setHint(hint);
        e.setSingleLine();
        e.setPadding(d(14), 0, d(14), 0);
        e.setMinHeight(d(52));
        e.setBackground(shape(field, 16, EDGE_TOP));
        return e;
    }

    void glass(View view) {
        GradientDrawable glaze = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[] {0x85FFFFFF, 0x24FFFFFF, alpha(card, 0x45)});
        glaze.setCornerRadius(d(28));
        glaze.setStroke(d(1), 0x85FFFFFF);
        view.setBackground(new LayerDrawable(new Drawable[] {shape(card, 28, 0), glaze}));
        if (Build.VERSION.SDK_INT >= 28) {
            view.setOutlineSpotShadowColor(shadow);
            view.setOutlineAmbientShadowColor(shadow);
        }
        view.setElevation(d(7));
    }

    Switch toggle(String label, boolean checked) {
        Switch toggle = new Switch(context) {
            private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);

            @Override protected void onDraw(Canvas canvas) {
                float x = (getWidth() - d(36)) / 2f;
                float y = (getHeight() - d(20)) / 2f;
                float r = d(10);
                paint.setColor(isChecked() ? primary : 0xFFD0DBE1);
                canvas.drawRoundRect(x, y, x + d(36), y + d(20), r, r, paint);
                paint.setColor(WHITE);
                canvas.drawCircle(x + d(isChecked() ? 26 : 10), y + r, d(8), paint);
            }
        };
        toggle.setContentDescription(label);
        toggle.setChecked(checked);
        toggle.setBackground(null);
        toggle.setThumbDrawable(null);
        toggle.setTrackDrawable(null);
        toggle.setMinimumWidth(d(36));
        toggle.setMinimumHeight(d(26));
        return toggle;
    }

    LinearLayout card(LinearLayout parent) {
        LinearLayout c = column();
        glass(c);
        c.setPadding(d(18), d(18), d(18), d(18));
        add(parent, c, 14);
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
        lp.setMarginStart(d(gap));
        row.addView(child, lp);
    }

    void active(View v, boolean enabled) {
        if (v != null) {
            v.setEnabled(enabled);
            v.setAlpha(enabled ? 1f : 0.50f);
        }
    }

    void height(LinearLayout parent, View child, int height, int gap) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, d(height));
        lp.topMargin = d(gap);
        parent.addView(child, lp);
    }

    View divider(LinearLayout parent, int inset) {
        View line = new View(context);
        line.setBackgroundColor(divider);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, d(1));
        lp.setMarginStart(d(inset));
        lp.setMarginEnd(d(inset));
        parent.addView(line, lp);
        return line;
    }

    android.widget.ImageButton iconButton(Glyph icon, int color, boolean bordered, Runnable action) {
        android.widget.ImageButton button = new android.widget.ImageButton(context);
        button.setImageDrawable(glyph(icon, color));
        button.setScaleType(android.widget.ImageView.ScaleType.CENTER);
        button.setPadding(0, 0, 0, 0);
        button.setBackground(press(bordered ? shape(chrome, 22, chromeEdge) : null, 22));
        pressScale(button);
        button.setOnClickListener(v -> action.run());
        return button;
    }

    Drawable glyph(Glyph icon, int color) {
        return new Drawable() {
            private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
            private final Path path = new Path();
            private int opacity = 255;

            @Override public int getIntrinsicWidth() { return d(21); }
            @Override public int getIntrinsicHeight() { return d(21); }
            @Override public void setAlpha(int value) { opacity = value; invalidateSelf(); }
            @Override public void setColorFilter(ColorFilter filter) { paint.setColorFilter(filter); }
            @Override public int getOpacity() { return PixelFormat.TRANSLUCENT; }

            @Override public void draw(Canvas canvas) {
                Rect bounds = getBounds();
                canvas.save();
                canvas.translate(bounds.left, bounds.top);
                canvas.scale(bounds.width() / 24f, bounds.height() / 24f);
                paint.setColor(color);
                paint.setAlpha(Color.alpha(color) * opacity / 255);
                paint.setStrokeWidth(2);
                paint.setStrokeJoin(Paint.Join.ROUND);
                paint.setStrokeCap(Paint.Cap.ROUND);
                paint.setStyle(Paint.Style.STROKE);
                path.reset();
                switch (icon) {
                    case BACK: trace(canvas, 14.5f, 5, 8, 12, 14.5f, 19); break;
                    case NEXT: trace(canvas, 9.5f, 5, 16, 12, 9.5f, 19); break;
                    case CHECK: trace(canvas, 5, 12, 10, 17, 19, 7); break;
                    case PLUS:
                        canvas.drawLine(5, 12, 19, 12, paint);
                        canvas.drawLine(12, 5, 12, 19, paint);
                        break;
                    case WIFI:
                        canvas.drawArc(-.6f, 5, 24.6f, 30.2f, 226, 88, false, paint);
                        canvas.drawArc(3.8f, 9, 20.2f, 25.4f, 226, 88, false, paint);
                        canvas.drawArc(7.8f, 13.1f, 16.2f, 22, 227, 86, false, paint);
                        paint.setStyle(Paint.Style.FILL);
                        canvas.drawCircle(12, 19, 1.3f, paint);
                        break;
                    case GEAR:
                        for (int tooth = 0; tooth < 8; tooth++) {
                            for (int point = 0; point < 4; point++) {
                                double angle = (tooth * 45 + point * 10 - 16) * Math.PI / 180;
                                float radius = point == 0 || point == 3 ? 8.4f : 10f;
                                float x = 12 + radius * (float) Math.cos(angle);
                                float y = 12 + radius * (float) Math.sin(angle);
                                if (tooth == 0 && point == 0) path.moveTo(x, y);
                                else path.lineTo(x, y);
                            }
                        }
                        path.close();
                        paint.setStrokeWidth(1.55f);
                        canvas.drawPath(path, paint);
                        canvas.drawCircle(12, 12, 3.45f, paint);
                        break;
                    case MIC:
                        paint.setStyle(Paint.Style.FILL);
                        canvas.drawRoundRect(8.4f, 2, 15.6f, 15.4f, 3.6f, 3.6f, paint);
                        paint.setStyle(Paint.Style.STROKE);
                        canvas.drawArc(5.5f, 4.7f, 18.5f, 18.7f, 0, 180, false, paint);
                        canvas.drawLine(12, 19, 12, 22, paint);
                        break;
                    case STOP:
                        paint.setStyle(Paint.Style.FILL);
                        path.setFillType(Path.FillType.EVEN_ODD);
                        path.addCircle(12, 12, 10, Path.Direction.CW);
                        path.addRoundRect(8, 8, 16, 16, 1.15f, 1.15f, Path.Direction.CW);
                        canvas.drawPath(path, paint);
                        break;
                    case REFRESH:
                        canvas.drawArc(4, 4, 20, 20, -25, 291, false, paint);
                        trace(canvas, 15, 4, 20, 4, 20, 9);
                        break;
                    case EYE:
                    case EYE_OFF:
                        path.moveTo(2, 12);
                        path.cubicTo(8, 3, 16, 3, 22, 12);
                        path.cubicTo(16, 21, 8, 21, 2, 12);
                        path.close();
                        canvas.drawPath(path, paint);
                        canvas.drawCircle(12, 12, 3.3f, paint);
                        if (icon == Glyph.EYE_OFF) {
                            paint.setColor(field | 0xFF000000);
                            paint.setStrokeWidth(4.8f);
                            canvas.drawLine(4, 3.5f, 20, 20.5f, paint);
                            paint.setColor(color);
                            paint.setStrokeWidth(1.8f);
                            canvas.drawLine(4, 3.5f, 20, 20.5f, paint);
                        }
                        break;
                }
                canvas.restore();
            }

            private void trace(Canvas canvas, float x1, float y1, float x2, float y2, float x3, float y3) {
                path.moveTo(x1, y1);
                path.lineTo(x2, y2);
                path.lineTo(x3, y3);
                canvas.drawPath(path, paint);
            }
        };
    }
}
