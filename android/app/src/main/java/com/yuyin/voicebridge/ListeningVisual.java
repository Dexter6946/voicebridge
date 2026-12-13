package com.yuyin.voicebridge;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BlurMaskFilter;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.ColorFilter;
import android.graphics.LinearGradient;
import android.graphics.Matrix;
import android.graphics.Outline;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PathMeasure;
import android.graphics.PixelFormat;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.RadialGradient;
import android.graphics.Rect;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.drawable.Drawable;
import android.os.SystemClock;
import android.view.View;

final class ListeningVisual extends View {
    private static final int FRAME_MS = 33, RIPPLE_MS = 760, LAP_MS = 3400;
    private static final int WAVE_SEGMENTS = 14;
    static final int SURFACE = 0xff090813;
    private static final int SHADOW = 0xff291267, AURA = 0xff4c37e5, VIOLET = 0xff7953f0;
    private static final int LILAC = 0xffaa8cf0, CORE = 0xfff8e9ff;
    private static final int DOT_FADE_MS = 260;
    private static final int[] DOT_COLORS = {
            0xff008ba9, 0xff1676ce, 0xff6959da, 0xffad3fc2, 0xffcc467c, 0xffaf680c,
            0xff008ba9, 0xff1676ce, 0xff6959da, 0xffad3fc2, 0xffcc467c, 0xffaf680c, 0xff008ba9
    };

    private static final class GlowLayer {
        final LinearGradient gradient;
        final BlurMaskFilter blur;
        final float phase, floor, crest, rise, spread, opacity;

        GlowLayer(int w, float h, int shadow, int mid, int peak, float blurScale, float phase, float floor,
                  float crest, float rise, float spread, float opacity) {
            gradient = new LinearGradient(0, 0, w, 0, new int[]{shadow, mid, peak, mid, shadow},
                    new float[]{0, 0.25f, 0.53f, 0.80f, 1}, Shader.TileMode.CLAMP);
            blur = new BlurMaskFilter(h * blurScale, BlurMaskFilter.Blur.NORMAL);
            this.phase = phase;
            this.floor = floor;
            this.crest = crest;
            this.rise = rise;
            this.spread = spread;
            this.opacity = opacity;
        }
    }

    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint glowPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint corePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint composite = new Paint(Paint.FILTER_BITMAP_FLAG);
    private final Paint fadePaint = new Paint();
    private final Paint dotPaint = new Paint();
    private final Paint dotBackground = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Matrix dotOffset = new Matrix();
    private final Path frame = new Path(), trail = new Path(), wave = new Path();
    private final PathMeasure perimeter = new PathMeasure();
    private final RectF bounds = new RectF();
    private final float[] points = new float[WAVE_SEGMENTS + 1];
    private final float density;
    private final Runnable redrawAfterSilence = this::invalidate;
    private Bitmap light;
    private Canvas lightCanvas;
    private GlowLayer[] layers;
    private LinearGradient dotGradient;
    private float waveHeight;
    private boolean animated;
    private ListeningEffect effect = ListeningEffect.LIGHT;
    private ListeningScenes scenes;
    private boolean preview, compact, shortViewport;
    private long startedAt, stoppedAt, lastFrame, lastLevelAt;
    private float level, smoothed;
    private int surface = SURFACE, shadow = SHADOW, aura = AURA, violet = VIOLET, lilac = LILAC, core = CORE;
    private float hue = 210;
    private boolean ice = true;

    boolean usesDots() {
        return effect == ListeningEffect.DOTS;
    }

    Drawable frameSurface() {
        return new RecordSurface(density, usesDots(), surface);
    }

    private static final class RecordSurface extends Drawable {
        private final Paint fill = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final RectF bounds = new RectF();
        private final float density;
        private final boolean dots;

        RecordSurface(float density, boolean dots, int base) {
            this.density = density;
            this.dots = dots;
            fill.setColor(base);
        }

        @Override
        protected void onBoundsChange(Rect value) {
            bounds.set(value);
            if (!dots || bounds.isEmpty()) return;
            // ArkUI measures 150° clockwise from the upward gradient direction.
            float dx = .5f, dy = .8660254f;
            float span = dx * bounds.width() / 2 + dy * bounds.height() / 2;
            float x = bounds.centerX(), y = bounds.centerY();
            fill.setShader(new LinearGradient(x - dx * span, y - dy * span, x + dx * span, y + dy * span,
                    new int[]{0xff60d9e8, 0xff9d8ef2, 0xffe096cf, 0xfff8cc8b},
                    new float[]{0, .40f, .72f, 1}, Shader.TileMode.CLAMP));
        }

        @Override
        public void draw(Canvas canvas) {
            float radius = 20 * density;
            canvas.drawRoundRect(bounds, radius, radius, fill);
        }

        @Override
        public void getOutline(Outline outline) {
            outline.setRoundRect(getBounds(), 20 * density);
        }

        @Override
        public void setAlpha(int alpha) {
            fill.setAlpha(alpha);
            invalidateSelf();
        }

        @Override
        public void setColorFilter(ColorFilter filter) {
            fill.setColorFilter(filter);
            invalidateSelf();
        }

        @Override
        public int getOpacity() {
            return PixelFormat.TRANSLUCENT;
        }
    }

    ListeningVisual(Context context) {
        super(context);
        density = getResources().getDisplayMetrics().density;
        paint.setStrokeCap(Paint.Cap.ROUND);
        paint.setStrokeJoin(Paint.Join.ROUND);
        PorterDuffXfermode addition = new PorterDuffXfermode(PorterDuff.Mode.ADD);
        glowPaint.setXfermode(addition);
        corePaint.setXfermode(addition);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        setVisibility(GONE);
    }

    void showPreview(ListeningEffect effect, float hue, boolean ice) {
        preview = true;
        setStyle(effect, false, false, hue, ice);
        setBackground(frameSurface());
        setClipToOutline(true);
        setListening(SystemClock.uptimeMillis());
    }

    void setStyle(ListeningEffect effect, boolean compact, boolean shortViewport, float hue, boolean ice) {
        if (this.effect == effect && this.compact == compact && this.shortViewport == shortViewport
                && this.hue == hue && this.ice == ice) return;
        this.effect = effect;
        scenes = effect == ListeningEffect.LIGHT || usesDots() ? null : new ListeningScenes(hue, ice);
        this.compact = compact;
        this.shortViewport = shortViewport;
        this.hue = hue;
        this.ice = ice;
        dotBackground.setColor(ice ? 0x94f3faff : 0x94000000 | HarmonyBackdrop.hsl(hue, .55, .97));
        surface = tint(SURFACE, hue, ice);
        shadow = tint(SHADOW, hue, ice);
        aura = tint(AURA, hue, ice);
        violet = tint(VIOLET, hue, ice);
        lilac = tint(LILAC, hue, ice);
        core = tint(CORE, hue, ice);
        updatePaint();
        invalidate();
    }

    static int tint(int color, float hue, boolean ice) {
        if (ice || hue == 206 || !Float.isFinite(hue)) return color;
        float[] hsl = new float[2];
        toHsl(color, hsl);
        if (hsl[1] == 0) return color;
        double target = luminance(Color.red(color) / 255.0, Color.green(color) / 255.0, Color.blue(color) / 255.0);
        double sector = ((hsl[0] + hue - 206) % 360 + 360) % 360 / 60;
        double lower = 0;
        double upper = 1;
        for (int i = 0; i < 12; i++) {
            double light = (lower + upper) / 2;
            double luma = turnAt(sector, hsl[1], light, null);
            if (luma < target) lower = light;
            else upper = light;
        }
        float[] rgb = new float[3];
        turnAt(sector, hsl[1], (lower + upper) / 2, rgb);
        return Color.argb(Color.alpha(color), Math.round(255 * rgb[0]), Math.round(255 * rgb[1]),
                Math.round(255 * rgb[2]));
    }

    private static void toHsl(int color, float[] hsl) {
        double red = Color.red(color) / 255.0;
        double green = Color.green(color) / 255.0;
        double blue = Color.blue(color) / 255.0;
        double high = Math.max(red, Math.max(green, blue));
        double low = Math.min(red, Math.min(green, blue));
        double span = high - low;
        if (span == 0) return;
        double light = (high + low) / 2;
        double sector = high == red ? (green - blue) / span
                : high == green ? (blue - red) / span + 2 : (red - green) / span + 4;
        hsl[0] = (float) (sector * 60);
        hsl[1] = (float) (span / (1 - Math.abs(2 * light - 1)));
    }

    private static double turnAt(double sector, double sat, double light, float[] rgb) {
        double chroma = (1 - Math.abs(2 * light - 1)) * sat;
        double middle = chroma * (1 - Math.abs(sector % 2 - 1));
        double floor = light - chroma / 2;
        double red = sector < 1 || sector >= 5 ? chroma : sector < 2 || sector >= 4 ? middle : 0;
        double green = sector >= 1 && sector < 3 ? chroma : sector < 1 || sector < 4 && sector >= 3 ? middle : 0;
        double blue = sector >= 3 && sector < 5 ? chroma : sector >= 2 && sector < 3 || sector >= 5 ? middle : 0;
        if (rgb != null) {
            rgb[0] = (float) (red + floor);
            rgb[1] = (float) (green + floor);
            rgb[2] = (float) (blue + floor);
        }
        return luminance(red + floor, green + floor, blue + floor);
    }

    private static double luminance(double red, double green, double blue) {
        return .2126 * linear(red) + .7152 * linear(green) + .0722 * linear(blue);
    }

    private static double linear(double value) {
        return value <= .04045 ? value / 12.92 : Math.pow((value + .055) / 1.055, 2.4);
    }

    void setListening(long start) {
        if (start == 0 && usesDots() && animated && startedAt > 0) {
            if (stoppedAt == 0) stoppedAt = SystemClock.uptimeMillis();
            invalidate();
            return;
        }
        if (start == startedAt) return;
        startedAt = start;
        stoppedAt = 0;
        lastFrame = 0;
        lastLevelAt = 0;
        level = 0;
        smoothed = 0;
        if (scenes != null) scenes.reset();
        removeCallbacks(redrawAfterSilence);
        animated = ValueAnimator.areAnimatorsEnabled();
        setVisibility(start == 0 ? GONE : VISIBLE);
        invalidate();
    }

    void setLevel(float value) {
        level = Float.isFinite(value) ? value : 0;
        lastLevelAt = SystemClock.uptimeMillis();
        if (startedAt != 0 && !animated) {
            invalidate();
            removeCallbacks(redrawAfterSilence);
            if (value > 0) postDelayed(redrawAfterSilence, 400);
        }
    }

    @Override
    protected void onDetachedFromWindow() {
        removeCallbacks(redrawAfterSilence);
        super.onDetachedFromWindow();
    }

    @Override
    protected void onSizeChanged(int w, int h, int oldW, int oldH) {
        super.onSizeChanged(w, h, oldW, oldH);
        float inset = 2 * density;
        bounds.set(inset, inset, w - inset, h - inset);
        frame.rewind();
        if (bounds.isEmpty()) return;
        float radius = Math.min(17 * density, Math.min(bounds.width(), bounds.height()) / 2);
        frame.moveTo(bounds.left + radius, bounds.top);
        frame.lineTo(bounds.right - radius, bounds.top);
        frame.arcTo(bounds.right - 2 * radius, bounds.top, bounds.right, bounds.top + 2 * radius, 270, 90, false);
        frame.lineTo(bounds.right, bounds.bottom - radius);
        frame.arcTo(bounds.right - 2 * radius, bounds.bottom - 2 * radius, bounds.right, bounds.bottom, 0, 90, false);
        frame.lineTo(bounds.left + radius, bounds.bottom);
        frame.arcTo(bounds.left, bounds.bottom - 2 * radius, bounds.left + 2 * radius, bounds.bottom, 90, 90, false);
        frame.lineTo(bounds.left, bounds.top + radius);
        frame.arcTo(bounds.left, bounds.top, bounds.left + 2 * radius, bounds.top + 2 * radius, 180, 90, false);
        frame.close();
        perimeter.setPath(frame, true);
        dotGradient = new LinearGradient(0, 0, 2 * w / density, 0, DOT_COLORS, null, Shader.TileMode.CLAMP);
        updatePaint();
    }

    private void updatePaint() {
        if (getWidth() <= 0 || getHeight() <= 0 || effect != ListeningEffect.LIGHT) return;
        // The content frame is clipped at 2 vp and the label remains on the pocket of unlit surface.
        int textureWidth = Math.min(getWidth(), 384);
        int textureHeight = Math.max(1, Math.round(getHeight() * (float) textureWidth / getWidth()));
        if (light == null || light.getWidth() != textureWidth || light.getHeight() != textureHeight) {
            light = Bitmap.createBitmap(textureWidth, textureHeight, Bitmap.Config.ARGB_8888);
            lightCanvas = new Canvas(light);
        }
        float scale = (float) textureWidth / getWidth();
        waveHeight = textureHeight - labelHeight() * density * scale;
        if (waveHeight < 12 * density * scale) {
            layers = null;
            return;
        }
        float fadeTop = waveHeight - 3 * density * scale;
        fadePaint.setShader(new LinearGradient(0, fadeTop, 0, waveHeight + 11 * density * scale,
                surface & 0x00ffffff, surface, Shader.TileMode.CLAMP));
        corePaint.setShader(new RadialGradient(0, 0, 1, new int[]{0xffffffff, core, 0x3bf2e6ff, 0x00f2e6ff},
                new float[]{0, 0.26f, 0.69f, 1}, Shader.TileMode.CLAMP));
        layers = new GlowLayer[] {
            new GlowLayer(textureWidth, waveHeight, shadow, aura, violet, 0.16f, -0.65f,
                    0.026f, 0.048f, 0.65f, 0.31f, 0.18f),
            new GlowLayer(textureWidth, waveHeight, shadow, violet, aura, 0.115f, 1.2f,
                    0.025f, 0.04f, 0.54f, 0.26f, 0.23f),
            new GlowLayer(textureWidth, waveHeight, shadow, lilac, core, 0.082f, 0.05f,
                    0.011f, 0.025f, 0.41f, 0.17f, 0.12f)
        };
    }

    private int labelHeight() {
        return preview ? 0 : compact ? 46 : 52;
    }

    @Override
    protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        if (startedAt == 0 || bounds.isEmpty()) return;
        long now = SystemClock.uptimeMillis();
        long time = animated ? now - startedAt : 0;
        long dt = lastFrame == 0 ? FRAME_MS : Math.min(100, now - lastFrame);
        lastFrame = now;
        float target = preview ? ListeningEffect.previewLevel(time) : now - lastLevelAt < 400 ? level : 0f;
        if (usesDots()) {
            drawDots(canvas, now, time, dt, stoppedAt == 0 ? target : 0);
            if (startedAt != 0 && animated && isShown() && getWindowVisibility() == VISIBLE) postInvalidateDelayed(FRAME_MS);
            return;
        }
        double smoothing = animated ? 1 - Math.exp(-dt / (target > smoothed ? 34.0 : 112.0)) : 1;
        smoothed += (target - smoothed) * smoothing;
        float opening = Math.min(1, time / (float) RIPPLE_MS);
        float bloom = animated ? (float) Math.sin(Math.PI * opening) * (1 - opening) : 0;
        float voice = (float) Math.pow(Math.max(0, (smoothed - 0.045f) / 0.955f), 0.70);
        float glow = Math.min(1, voice + bloom * 0.48f);
        canvas.save();
        canvas.clipPath(frame);
        if (scenes != null) {
            float height = getHeight() / density - labelHeight();
            if (height >= 12) {
                canvas.scale(density, density);
                canvas.clipRect(0, 0, getWidth() / density, height);
                scenes.draw(canvas, effect, getWidth() / density, height, time / 1000.0, glow);
            }
        } else if (lightCanvas != null) {
            double sweep = time / 875.0;
            lightCanvas.drawColor(surface, PorterDuff.Mode.SRC);
            if (layers != null) {
                for (GlowLayer layer : layers) drawWave(sweep, glow, bloom, layer);
                drawLightCore(sweep, glow, bloom);
                lightCanvas.drawRect(0, 0, light.getWidth(), light.getHeight(), fadePaint);
            }
            canvas.scale((float) getWidth() / light.getWidth(), (float) getHeight() / light.getHeight());
            canvas.drawBitmap(light, 0, 0, composite);
        }
        canvas.restore();

        if (scenes != null) {
            canvas.save();
            canvas.scale(density, density);
            scenes.drawFrame(canvas, effect, getWidth() / density, getHeight() / density, time / 1000.0, glow);
            canvas.restore();
        } else {
            stroke(lilac, 1, 0.23f);
            canvas.drawPath(frame, paint);
            if (animated) {
                float length = perimeter.getLength();
                float position = length * (time % LAP_MS) / LAP_MS;
                float segment = Math.min(length * 0.15f, 76 * density);
                traceTrail(position, segment, length);
                stroke(core, 1.2f, 0.35f + glow * 0.26f);
                canvas.drawPath(trail, paint);
            }
        }
        if (animated && isShown() && getWindowVisibility() == VISIBLE) postInvalidateDelayed(FRAME_MS);
    }

    private void stroke(int color, float width, float alpha) {
        paint.setStyle(Paint.Style.STROKE);
        paint.setColor(color);
        paint.setStrokeWidth(width * density);
        paint.setAlpha(Math.round(255 * alpha));
    }

    private void drawWave(double sweep, float level, float bloom, GlowLayer layer) {
        float w = light.getWidth(), h = waveHeight;
        double center = 0.53 + (0.033 + 0.046 * level) * Math.sin(sweep + layer.phase);
        double spread = layer.spread + 0.04 * level + 0.15 * bloom;
        double shoulder = 0.20 + 0.08 * Math.cos(sweep * 0.72 + layer.phase);
        float left = -0.16f * w;
        float step = 1.32f * w / WAVE_SEGMENTS;
        for (int i = 0; i <= WAVE_SEGMENTS; i++) {
            double x = (left + i * step) / w;
            double main = (x - center) / spread;
            double side = (x - shoulder) / 0.16;
            double rise = layer.floor + (layer.crest + layer.rise * level) * Math.exp(-main * main)
                    + (0.008 + 0.095 * level) * Math.exp(-side * side);
            points[i] = (float) (h * (1 - rise));
        }
        wave.rewind();
        wave.moveTo(left, points[0]);
        for (int i = 0; i < WAVE_SEGMENTS; i++) {
            float x = left + i * step;
            float y = points[i], next = points[i + 1];
            float previous = points[Math.max(0, i - 1)];
            float after = points[Math.min(WAVE_SEGMENTS, i + 2)];
            wave.cubicTo(x + step / 3, y + (next - previous) / 6,
                    x + 2 * step / 3, next - (after - y) / 6, x + step, next);
        }
        wave.lineTo(left + WAVE_SEGMENTS * step, h * 1.4f);
        wave.lineTo(left, h * 1.4f);
        wave.close();
        glowPaint.setShader(layer.gradient);
        glowPaint.setMaskFilter(layer.blur);
        glowPaint.setAlpha(Math.round(255 * (layer.opacity + (1 - layer.opacity) * level * 0.86f)));
        lightCanvas.drawPath(wave, glowPaint);
    }

    private void drawLightCore(double sweep, float level, float bloom) {
        float w = light.getWidth(), h = waveHeight;
        float center = (float) (0.53 + (0.033 + 0.046 * level) * Math.sin(sweep + 0.05));
        lightCanvas.save();
        lightCanvas.translate(w * center, h * (1.025f - level * 0.038f));
        lightCanvas.scale(w * (0.17f + level * 0.15f + bloom * 0.07f), h * (0.06f + level * 0.54f));
        corePaint.setAlpha(Math.round(255 * (0.06f + level * 0.87f)));
        lightCanvas.drawRect(-1, -1, 1, 1, corePaint);
        lightCanvas.restore();
    }

    private void traceTrail(float start, float size, float length) {
        trail.rewind();
        float end = start + size;
        perimeter.getSegment(start, Math.min(end, length), trail, true);
        if (end > length) perimeter.getSegment(0, end - length, trail, true);
    }

    private void drawDots(Canvas canvas, long now, long time, long dt, float target) {
        double fade = stoppedAt == 0 ? 1 : unit(1 - (now - stoppedAt) / (double) DOT_FADE_MS);
        if (fade == 0) {
            startedAt = 0;
            stoppedAt = 0;
            setVisibility(GONE);
            return;
        }
        float width = getWidth() / density;
        boolean small = compact || shortViewport;
        float height = Math.min(small ? 38 : 62, getHeight() / density - labelHeight());
        if (width < 12 || height < 12) return;
        smoothed += (target - smoothed) * (animated ? 1 - Math.exp(-dt / (target > smoothed ? 35.0 : 105.0)) : 1);
        double elapsed = time / 1000.0;
        double voice = Math.pow(unit((smoothed - .025) / .975), .72);
        double center = .5 + Math.sin(elapsed * 1.55) * .22;
        double shoulder = .82 - (center - .28) * .93;
        double spread = .125 + voice * .09;
        double inset = 4;
        int columns = Math.min(112, Math.max(3, (int) ((width - 2 * inset) / 3.9)));
        double stepX = (width - 2 * inset) / (columns - 1);
        double stepY = small ? 3.3 : 3.8;
        double maxRows = (height - 2 * inset - 2.2) / stepY;
        double opacity = fade * fade;
        int save = canvas.save();
        canvas.clipPath(frame);
        if (stoppedAt == 0) canvas.drawRect(bounds, dotBackground);
        canvas.translate(0, preview ? (getHeight() - height * density) / 2 :
                getHeight() - (height + labelHeight()) * density);
        canvas.scale(density, density);
        dotOffset.setTranslate((float) (-(elapsed * .14 % 1) * width), 0);
        dotGradient.setLocalMatrix(dotOffset);
        dotPaint.setShader(dotGradient);
        for (int column = 0; column < columns; column++) {
            double x = column / (double) (columns - 1);
            double edge = unit(Math.min(x, 1 - x) / .14);
            double crestDistance = (x - center) / spread;
            double shoulderDistance = (x - shoulder) / .18;
            double crest = Math.exp(-crestDistance * crestDistance);
            double side = Math.exp(-shoulderDistance * shoulderDistance);
            double contour = (.74 + .12 * Math.sin(elapsed * 2.45 + x * 8)) * crest + .22 * side;
            double rows = Math.min(maxRows, height * (.047 + voice * (.12 + .87 * contour) * edge) / stepY);
            for (int row = 0; row < rows; row++) {
                double fringe = unit((rows - row) * 1.25);
                double presence = (.20 + voice * (.52 + .21 * crest)) * fringe * edge;
                int seed = (column + 5) * 15485863 ^ (row + 11) * 32452843;
                double grain = Integer.toUnsignedLong((seed ^ seed >>> 16) * 0x45d9f3b) / 4294967296.0;
                if (grain >= presence) continue;
                double texture = grain * 11 % 1;
                float size = (float) ((small ? 1.05 : 1.22) + .56 * texture + .34 * voice);
                float left = (float) (inset + column * stepX) - size / 2;
                float top = (float) (height - inset - row * stepY) - size;
                double alpha = opacity * fringe * edge * (.40 + .37 * texture + .20 * voice);
                if (voice > .1) {
                    dotPaint.setAlpha((int) Math.round(255 * alpha * .18 * voice));
                    canvas.drawRect(left - .6f, top - .6f, left + size + .6f, top + size + .6f, dotPaint);
                }
                dotPaint.setAlpha((int) Math.round(255 * alpha));
                canvas.drawRect(left, top, left + size, top + size, dotPaint);
            }
        }
        canvas.restoreToCount(save);
    }

    private static double unit(double value) {
        return Math.min(1, Math.max(0, value));
    }
}
