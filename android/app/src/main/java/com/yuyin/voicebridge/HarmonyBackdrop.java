package com.yuyin.voicebridge;

import android.annotation.TargetApi;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.ColorMatrixColorFilter;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.RecordingCanvas;
import android.graphics.RectF;
import android.graphics.RenderEffect;
import android.graphics.RenderNode;
import android.graphics.Shader;
import android.os.Build;
import android.view.View;
import android.view.ViewTreeObserver;

final class HarmonyBackdrop extends View {
    private final Paint imagePaint = new Paint(Paint.FILTER_BITMAP_FLAG);
    private final Paint edgePaint = new Paint();
    private final RectF bounds = new RectF();
    private final Bitmap diffusion;
    private final float density;
    private final EdgeBlur blur;
    private View[] blurSource = new View[0];
    private final ViewTreeObserver.OnScrollChangedListener scroll = this::refreshBlur;
    private final ViewTreeObserver.OnGlobalLayoutListener layout = this::refreshBlur;
    private boolean ice = true;
    private float hue = 210;
    private boolean tintEnabled = true;
    private boolean settings, keyboardVisible;
    private int topInset, bottomInset, leftInset, rightInset;

    HarmonyBackdrop(Context context) {
        this(context, false);
    }

    HarmonyBackdrop(Context context, boolean tintOnly) {
        super(context);
        density = getResources().getDisplayMetrics().density;
        diffusion = tintOnly ? null : BitmapFactory.decodeResource(getResources(), R.drawable.glass_diffusion);
        blur = tintOnly && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S ? new EdgeBlur(16 * density) : null;
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
    }

    void setBlurSource(View... source) {
        blurSource = source;
        refreshBlur();
    }

    @Override
    protected void onAttachedToWindow() {
        super.onAttachedToWindow();
        if (blur != null) {
            getViewTreeObserver().addOnScrollChangedListener(scroll);
            getViewTreeObserver().addOnGlobalLayoutListener(layout);
        }
    }

    @Override
    protected void onDetachedFromWindow() {
        if (blur != null) {
            getViewTreeObserver().removeOnScrollChangedListener(scroll);
            getViewTreeObserver().removeOnGlobalLayoutListener(layout);
            blur.clear();
        }
        super.onDetachedFromWindow();
    }

    private void refreshBlur() {
        if (blur != null && isShown()) invalidate();
    }

    void setTheme(float hue, boolean ice) {
        if (this.hue == hue && this.ice == ice) return;
        this.hue = hue;
        this.ice = ice;
        if (ice) {
            imagePaint.setColorFilter(null);
        } else {
            double angle = Math.toRadians(hue - 210);
            float c = (float) Math.cos(angle);
            float s = (float) Math.sin(angle);
            imagePaint.setColorFilter(new ColorMatrixColorFilter(new float[]{
                    .213f + .787f * c - .213f * s, .715f - .715f * c - .715f * s, .072f - .072f * c + .928f * s, 0, 0,
                    .213f - .213f * c + .143f * s, .715f + .285f * c + .140f * s, .072f - .072f * c - .283f * s, 0, 0,
                    .213f - .213f * c - .787f * s, .715f - .715f * c + .715f * s, .072f + .928f * c + .072f * s, 0, 0,
                    0, 0, 0, 1, 0
            }));
        }
        updateEdges();
    }

    void setTintEnabled(boolean enabled) {
        if (tintEnabled == enabled) return;
        tintEnabled = enabled;
        invalidate();
    }

    void setAtmosphere(boolean settings, boolean keyboardVisible, int top, int bottom, int left, int right) {
        if (this.settings == settings && this.keyboardVisible == keyboardVisible && topInset == top
                && bottomInset == bottom && leftInset == left && rightInset == right) return;
        this.settings = settings;
        this.keyboardVisible = keyboardVisible;
        topInset = top;
        bottomInset = bottom;
        leftInset = left;
        rightInset = right;
        updateEdges();
    }

    @Override
    protected void onSizeChanged(int width, int height, int previousWidth, int previousHeight) {
        bounds.set(0, 0, width, height);
        updateEdges();
    }

    private void updateEdges() {
        if (getHeight() == 0) return;
        float h = Math.max(120, getHeight() / density);
        float w = getWidth() / density;
        float top = Math.max(0, Math.min(topInset / density, h / 4));
        float bottom = Math.max(0, Math.min(bottomInset / density, h / 4));
        float safeWidth = w - Math.min(leftInset / density, w / 4) - Math.min(rightInset / density, w / 4);
        boolean compact = safeWidth < 360 || h - top - bottom < 360;
        float buttonBottom = h - bottom - (compact ? 12 : 20);
        float buttonTop = buttonBottom - (compact ? 48 : 54);
        float topEnd = Math.min(h / 4, top + 16);
        float full = Math.max(topEnd + 2, Math.min(h - 1, buttonBottom));
        float lead = settings ? Math.min(120, Math.max(16, (h - 320) * .75f)) : 0;
        float start = Math.max(topEnd + 1, Math.min(full - 1, buttonTop - lead));
        int edge = ice ? 0x00eaf5ff : hsl(hue, .55, .96);
        int low = keyboardVisible ? edge : 0x18000000 | edge;
        int bottomColor = keyboardVisible ? edge : 0x26000000 | edge;
        edgePaint.setShader(new LinearGradient(0, 0, 0, getHeight(),
                new int[]{0x33000000 | edge, edge, edge, low, bottomColor},
                new float[]{0, topEnd / h, start / h, full / h, 1}, Shader.TileMode.CLAMP));
        if (blur != null) blur.position(topEnd / h * getHeight(), start / h * getHeight(),
                full / h * getHeight(), keyboardVisible);
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        if (diffusion != null) canvas.drawBitmap(diffusion, null, bounds, imagePaint);
        if (tintEnabled && edgePaint.getShader() != null) {
            if (blur != null && blurSource.length > 0 && canvas.isHardwareAccelerated()) {
                blur.draw(canvas, getWidth(), getHeight(), blurSource);
            }
            canvas.drawRect(bounds, edgePaint);
        }
    }

    static int hsl(float hue, double saturation, double lightness) {
        double chroma = (1 - Math.abs(2 * lightness - 1)) * saturation;
        double sector = ((hue % 360 + 360) % 360) / 60.0;
        double middle = chroma * (1 - Math.abs(sector % 2 - 1));
        double floor = lightness - chroma / 2;
        double red = sector < 1 || sector >= 5 ? chroma : sector < 2 || sector >= 4 ? middle : 0;
        double green = sector >= 1 && sector < 3 ? chroma : sector < 1 || sector < 4 && sector >= 3 ? middle : 0;
        double blue = sector >= 3 && sector < 5 ? chroma : sector >= 2 && sector < 3 || sector >= 5 ? middle : 0;
        return Math.toIntExact(Math.round((red + floor) * 255)) << 16
                | Math.toIntExact(Math.round((green + floor) * 255)) << 8
                | Math.toIntExact(Math.round((blue + floor) * 255));
    }

    /** Both edge strips sample the live page; the gesture viewport remains clear. */
    @TargetApi(Build.VERSION_CODES.S)
    private static final class EdgeBlur {
        private final RenderNode scene = new RenderNode("Atmosphere source");
        private final RenderNode soft = new RenderNode("Atmosphere soft focus");
        private final RenderNode strong = new RenderNode("Atmosphere edge focus");
        private final Paint mask = new Paint();
        private Shader topSoft, topStrong, bottomSoft, bottomStrong;
        private float topEnd, bottomStart, bottomMiddle;
        private boolean showBottom;

        EdgeBlur(float radius) {
            soft.setRenderEffect(RenderEffect.createBlurEffect(radius / 2, radius / 2, Shader.TileMode.CLAMP));
            strong.setRenderEffect(RenderEffect.createBlurEffect(radius, radius, Shader.TileMode.CLAMP));
            mask.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.DST_IN));
        }

        void position(float topEnd, float bottomStart, float bottomFull, boolean keyboard) {
            this.topEnd = topEnd;
            this.bottomStart = bottomStart;
            showBottom = !keyboard;
            topSoft = gradient(topEnd / 2, topEnd);
            topStrong = gradient(0, topEnd / 2);
            bottomMiddle = (bottomStart + bottomFull) / 2;
            bottomSoft = gradient(bottomMiddle, bottomStart);
            bottomStrong = gradient(bottomFull, bottomMiddle);
        }

        private static Shader gradient(float opaque, float clear) {
            return new LinearGradient(0, opaque, 0, clear, 0xffffffff, 0x00ffffff, Shader.TileMode.CLAMP);
        }

        void draw(Canvas canvas, int width, int height, View[] layers) {
            if (width < 1 || height < 1) return;
            scene.setPosition(0, 0, width, height);
            RecordingCanvas captured = scene.beginRecording(width, height);
            for (View layer : layers) layer.draw(captured);
            scene.endRecording();
            recordBlur(soft, width, height);
            recordBlur(strong, width, height);
            strip(canvas, soft, topSoft, width, 0, topEnd);
            strip(canvas, strong, topStrong, width, 0, topEnd / 2);
            if (showBottom) {
                strip(canvas, soft, bottomSoft, width, bottomStart, height);
                strip(canvas, strong, bottomStrong, width, bottomMiddle, height);
            }
        }

        private void recordBlur(RenderNode node, int width, int height) {
            node.setPosition(0, 0, width, height);
            RecordingCanvas recording = node.beginRecording(width, height);
            recording.drawRenderNode(scene);
            node.endRecording();
        }

        private void strip(Canvas canvas, RenderNode node, Shader gradient, float width, float start, float end) {
            int layer = canvas.saveLayer(0, start, width, end, null);
            canvas.clipRect(0, start, width, end);
            canvas.drawRenderNode(node);
            mask.setShader(gradient);
            canvas.drawRect(0, start, width, end, mask);
            canvas.restoreToCount(layer);
        }

        void clear() {
            scene.discardDisplayList();
            soft.discardDisplayList();
            strong.discardDisplayList();
        }
    }
}
