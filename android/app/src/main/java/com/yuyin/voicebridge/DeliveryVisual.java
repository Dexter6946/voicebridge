package com.yuyin.voicebridge;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.BlurMaskFilter;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.ColorMatrixColorFilter;
import android.graphics.LinearGradient;
import android.graphics.Matrix;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PorterDuff;
import android.graphics.RadialGradient;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.SweepGradient;
import android.os.Build;
import android.os.SystemClock;
import android.view.View;

final class DeliveryVisual extends View {
    private static final int FLIGHT_MS = 805;
    private static final int AFTERGLOW_MS = 190;
    private static final int RIM_START_MS = FLIGHT_MS - 20;
    private static final int RIM_DURATION_MS = 2820;
    private static final int RIM_END_MS = RIM_START_MS + RIM_DURATION_MS;
    private static final int RECEIPT_REVEAL_MS = RIM_START_MS + 60;
    private static final int RECEIPT_MS = 640;
    private static final int STATIC_RECEIPT_MS = 450;
    private static final int SCENE_MS = 1380;

    private static final int[] CREST_COLORS = {
            0x00483eb6, 0x335d4edc, 0x8a8c8bf7, 0xbdc1c9ff, 0x80ffcdb4, 0x6b5fe6df, 0x2452cbf3, 0x005fb2f3
    };
    private static final float[] CREST_STOPS = {0, .19f, .39f, .51f, .63f, .77f, .89f, 1};
    private static final int[] EDGE_COLORS = {
            0xff80dbff, 0xffe7feff, 0xff9da5ff, 0xff7064d9, 0xff7875ea, 0xffcaabfc,
            0xfffff2ff, 0xffc7b4ff, 0xff8074e1, 0xff547bef, 0xff80dbff
    };
    private static final float[] EDGE_STOPS = {0, .055f, .12f, .25f, .36f, .49f, .57f, .66f, .78f, .89f, 1};
    private static final float[] EDGE_WIDTHS = {13, 9.2f, 6.5f, 3.8f, 2, 1};
    private static final float[] EDGE_ALPHA = {.05f, .095f, .16f, .29f, .51f, 1};
    private static final int[] FLIGHT_SHADE = {0x001b192c, 0x29221e3a, 0xa31a1a33, 0xcc151a36};
    private static final int[] LENS_COLORS = {0x0085e6ff, 0xffa0daff, 0xffbf9bff, 0x00bb8cff};
    private static final int[] FLIGHT_SPILL = {0xa578d7, 0x55a4d3, 0x7871e9, 0xe99eff, 0x8fc2ff, 0xa792f9};
    private static final int[] RECEIPT_COLORS = {0xfff8f3ff, 0xffd2f5ff, 0xff80ddf5};

    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final Paint line = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final RectF rect = new RectF();
    private final Path path = new Path();
    private final Matrix matrix = new Matrix();
    private final float density;
    private final Runnable endStatic = this::clear;
    private long sendTime, confirmationTime;
    private boolean animated;
    private Bitmap scene, texture, mark;
    private Canvas markCanvas;
    private float themeHue = Float.NaN;
    private int[] crestColors, edgeColors, flightShade, lensColors, flightSpill, receiptColors;
    private int receiptShadow, receiptShimmer;
    private ColorMatrixColorFilter textureTint;

    DeliveryVisual(Context context) {
        super(context);
        density = getResources().getDisplayMetrics().density;
        line.setStyle(Paint.Style.STROKE);
        line.setStrokeCap(Paint.Cap.ROUND);
        line.setStrokeJoin(Paint.Join.ROUND);
        // The emulator's GLES renderer can lose color buffers during the lens's clipped texture draws.
        if ("ranchu".equals(Build.HARDWARE) || "goldfish".equals(Build.HARDWARE)) {
            setLayerType(LAYER_TYPE_SOFTWARE, null);
        }
        setTheme(212);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        setVisibility(GONE);
    }

    void setTheme(float hue) {
        if (themeHue == hue) return;
        themeHue = hue;
        crestColors = tintPalette(CREST_COLORS, hue);
        edgeColors = tintPalette(EDGE_COLORS, hue);
        flightShade = tintPalette(FLIGHT_SHADE, hue);
        lensColors = tintPalette(LENS_COLORS, hue);
        flightSpill = tintPalette(FLIGHT_SPILL, hue);
        receiptColors = tintPalette(RECEIPT_COLORS, hue);
        receiptShadow = ScreenStyle.motionTint(0x13203d, hue);
        receiptShimmer = ScreenStyle.motionTint(0x81ccff, hue);
        int hot = HarmonyBackdrop.hsl(hue, .94, .70);
        // Tint the luminous texture without changing its shape, opacity, or pale highlights.
        float r = .80f + .20f * Color.red(hot) / 255f;
        float g = .80f + .20f * Color.green(hot) / 255f;
        float b = .80f + .20f * Color.blue(hot) / 255f;
        textureTint = new ColorMatrixColorFilter(new float[]{
                r * .2126f, r * .7152f, r * .0722f, 0, 0,
                g * .2126f, g * .7152f, g * .0722f, 0, 0,
                b * .2126f, b * .7152f, b * .0722f, 0, 0,
                0, 0, 0, 1, 0
        });
        invalidate();
    }

    private static int[] tintPalette(int[] colors, float hue) {
        int[] tinted = new int[colors.length];
        for (int i = 0; i < colors.length; i++) tinted[i] = ScreenStyle.motionTint(colors[i], hue);
        return tinted;
    }

    void start(View sceneView) {
        clear();
        animated = ValueAnimator.areAnimatorsEnabled();
        sendTime = SystemClock.uptimeMillis();
        if (animated) {
            if (texture == null) texture = BitmapFactory.decodeResource(getResources(), R.drawable.send_light);
            scene = capture(sceneView, .58f, 1024);
        }
        setVisibility(VISIBLE);
        invalidate();
    }

    void confirm() {
        if (sendTime == 0 || confirmationTime != 0) return;
        confirmationTime = SystemClock.uptimeMillis();
        if (!animated) postDelayed(endStatic, STATIC_RECEIPT_MS);
        invalidate();
    }

    void clear() {
        sendTime = 0;
        confirmationTime = 0;
        scene = null;
        removeCallbacks(endStatic);
        setVisibility(GONE);
    }

    @Override
    protected void onDetachedFromWindow() {
        clear();
        super.onDetachedFromWindow();
    }

    /** Downsample the actual outgoing app surface before it changes. */
    static Bitmap capture(View source, float maxScale, int maxEdge) {
        if (source == null || source.getWidth() < 12 || source.getHeight() < 12) return null;
        int width = source.getWidth();
        int height = source.getHeight();
        float scale = Math.min(maxScale, (float) maxEdge / Math.max(width, height));
        Bitmap bitmap = Bitmap.createBitmap(Math.max(1, Math.round(width * scale)),
                Math.max(1, Math.round(height * scale)), Bitmap.Config.ARGB_8888);
        Canvas canvas = new Canvas(bitmap);
        canvas.scale((float) bitmap.getWidth() / width, (float) bitmap.getHeight() / height);
        try {
            source.draw(canvas);
            return bitmap;
        } catch (RuntimeException ignored) {
            // Some GPU-only child surfaces cannot draw into a bitmap.
            return null;
        }
    }

    @Override
    protected void onDraw(Canvas canvas) {
        if (sendTime == 0 || getWidth() < 12 || getHeight() < 12) return;
        long now = SystemClock.uptimeMillis();
        long elapsed = now - sendTime;
        if (elapsed >= SCENE_MS) scene = null;
        long receiptStart = Math.max(confirmationTime, sendTime + (animated ? RECEIPT_REVEAL_MS : 0));
        long receiptTime = now - receiptStart;
        long duration = animated ? Math.max(RECEIPT_MS, sendTime + RIM_END_MS - receiptStart) : STATIC_RECEIPT_MS;
        boolean acknowledged = confirmationTime >= sendTime;
        if (acknowledged && receiptTime >= duration) {
            post(endStatic);
            return;
        }
        boolean flight = animated && elapsed < FLIGHT_MS + AFTERGLOW_MS;
        boolean rim = animated && elapsed >= RIM_START_MS && elapsed < RIM_END_MS;
        float w = getWidth() / density;
        float h = getHeight() / density;
        int save = canvas.save();
        canvas.scale(density, density);
        if (flight) flight(canvas, w, h, elapsed);
        if (rim) rim(canvas, w, h, elapsed - RIM_START_MS);
        if (acknowledged && receiptTime >= 0) receipt(canvas, w, h, receiptTime, duration);
        canvas.restoreToCount(save);
        if (animated && elapsed < RIM_END_MS || animated && acknowledged) postInvalidateOnAnimation();
    }

    private static float markY(float w, float h) {
        return h * (h >= w ? .38f : .43f);
    }

    static float unit(float value) {
        return Math.max(0, Math.min(1, value));
    }

    static float ramp(float start, float end, float time) {
        float t = unit((time - start) / (end - start));
        return t * t * (3 - 2 * t);
    }

    static float ease(float progress, float x1, float y1, float x2, float y2) {
        if (progress <= 0 || progress >= 1) return unit(progress);
        float low = 0, high = 1;
        for (int i = 0; i < 16; i++) {
            float middle = (low + high) * .5f;
            if (cubic(middle, x1, x2) < progress) low = middle;
            else high = middle;
        }
        return cubic((low + high) * .5f, y1, y2);
    }

    private static float cubic(float t, float first, float second) {
        float rest = 1 - t;
        return 3 * rest * rest * t * first + 3 * rest * t * t * second + t * t * t;
    }

    private static int alpha(float value) {
        return Math.round(255 * unit(value));
    }

    private void drawImage(Canvas canvas, Bitmap image, float x, float y, float w, float h, float opacity) {
        paint.setShader(null);
        paint.setAlpha(alpha(opacity));
        rect.set(x, y, x + w, y + h);
        canvas.drawBitmap(image, null, rect, paint);
    }

    private void spill(Canvas canvas, float x, float y, float rx, float ry, float turn, int rgb, float opacity) {
        if (opacity < .005f) return;
        int save = canvas.save();
        canvas.translate(x, y);
        canvas.rotate((float) Math.toDegrees(turn));
        canvas.scale(rx, ry);
        paint.setShader(new RadialGradient(0, 0, 1,
                new int[]{0xff000000 | rgb, 0xad000000 | rgb, 0x29000000 | rgb, rgb},
                new float[]{0, .36f, .70f, 1}, Shader.TileMode.CLAMP));
        paint.setAlpha(alpha(opacity));
        canvas.drawRect(-1, -1, 1, 1, paint);
        canvas.restoreToCount(save);
    }

    private void flight(Canvas canvas, float w, float h, long t) {
        float flightTime = Math.max(0, t - 100);
        float near = 1 - (float) Math.exp(-flightTime / 64);
        float far = 1 - (float) Math.exp(-flightTime / 320);
        float recede = ramp(150, 680, flightTime);
        float energy = ramp(0, 155, t) * (1 - ramp(640, FLIGHT_MS + AFTERGLOW_MS, t));
        float x = w / 2;
        float launchY = h * .99f;
        float landingY = markY(w, h) + h * .015f;
        float y = launchY - (launchY - landingY) * (.62f * near + .38f * far);
        float span = Math.min(w, h * 1.24f);
        float width = span * (.83f - .42f * recede);
        float height = width * (620f / 768) * (1.08f - .11f * near + .15f * recede);
        if (scene != null && t < FLIGHT_MS) {
            lens(canvas, w, h, x, y - height * .04f, width * .35f,
                    energy * ramp(90, 260, t) * (1 - ramp(670, FLIGHT_MS, t)));
        }
        paint.setShader(new LinearGradient(0, y - h * .42f, 0, h,
                flightShade,
                new float[]{0, .30f, .63f, 1}, Shader.TileMode.CLAMP));
        paint.setAlpha(alpha(energy));
        canvas.drawRect(0, 0, w, h, paint);
        float plume = ramp(30, 230, t) * (1 - ramp(625, FLIGHT_MS + AFTERGLOW_MS, t));
        spill(canvas, x - w * .24f, y + height * .28f, w * .25f, h * .44f, .29f, flightSpill[0], .47f * plume);
        spill(canvas, x + w * .24f, y + height * .19f, w * .29f, h * .46f, -.26f, flightSpill[1], .42f * plume);
        spill(canvas, x + w * .04f, y + height * .60f, w * .38f, h * .41f, -.12f, flightSpill[2], .42f * plume);
        float bounce = ramp(82, 205, t) * (1 - ramp(395, 845, t));
        spill(canvas, x - width * .072f, y + height * .21f, width * .33f, height * .56f, -.12f, flightSpill[3], .63f * bounce);
        spill(canvas, x + width * .065f, y + height * .29f, width * .25f, height * .46f, .16f, flightSpill[4], .62f * bounce);
        spill(canvas, x, h * .966f, w * .39f, h * .064f, .015f, flightSpill[5], .38f * bounce);
        float core = ramp(96, 145, t) * (1 - ramp(677, 786, t));
        if (texture != null && core > 0) {
            paint.setColorFilter(textureTint);
            drawImage(canvas, texture, x - width / 2, y - height * .30f, width, height, core);
            paint.setColorFilter(null);
        }
    }

    private void lens(Canvas canvas, float w, float h, float x, float y, float radius, float amount) {
        float dw = Math.min(radius * 1.43f, w * .39f);
        float dh = Math.min(radius * .43f, h * .14f);
        if (amount < .015f || dw < 8 || dh < 4) return;
        int save = canvas.save();
        path.rewind();
        path.addOval(x - dw, y - dh, x + dw, y + dh, Path.Direction.CW);
        canvas.clipPath(path);
        float step = 2 * dh / 9;
        for (int row = 0; row < 9; row++) {
            float offset = (2 * row + 1) / 9f - 1;
            float profile = (1 - offset * offset) * (1 - offset * offset);
            float stretch = 1 + .042f * profile * amount;
            float dx = dw * .05f * offset * profile * amount;
            float dy = -dh * (.20f + offset * .33f) * profile * amount;
            int stripe = canvas.save();
            canvas.clipRect(x - dw, y - dh + row * step, x + dw, y - dh + (row + 1) * step);
            drawImage(canvas, scene, x * (1 - stretch) + dx, dy, w * stretch, h, amount * profile * .19f);
            canvas.restoreToCount(stripe);
        }
        line.setShader(new LinearGradient(x - dw, y, x + dw, y,
                lensColors,
                new float[]{0, .30f, .73f, 1}, Shader.TileMode.CLAMP));
        line.setAlpha(alpha(amount * .21f));
        line.setStrokeWidth(1.2f);
        path.rewind();
        path.moveTo(x - dw, y + dh * .25f);
        path.quadTo(x, y - dh * .65f, x + dw, y + dh * .25f);
        canvas.drawPath(path, line);
        canvas.restoreToCount(save);
    }

    private void rim(Canvas canvas, float w, float h, long elapsed) {
        float shortEdge = Math.min(w, h);
        float cx = w / 2, cy = markY(w, h);
        float squash = h >= w ? .95f : .87f;
        float farthest = (float) Math.hypot(cx, Math.max(cy, h - cy) / squash);
        float travel = ease(Math.min(1, elapsed / 1180f), .22f, 1, .36f, 1);
        float radius = shortEdge * .048f + (farthest + shortEdge * .17f) * travel;
        float softness = Math.min(66, shortEdge * .157f) * (.63f + .37f * travel);
        float inset = Math.min(3.5f, shortEdge * .015f);
        float firstContact = Math.min(cx - inset, Math.min((cy - inset) / squash, (h - inset - cy) / squash));
        float crestAlpha = ramp(0, 95, elapsed) * (1 - ramp(.72f, .99f, travel));
        if (crestAlpha > .005f) {
            if (scene != null) reflect(canvas, w, h, cx, cy, radius, softness, squash, crestAlpha);
            int save = canvas.save();
            canvas.translate(cx, cy);
            canvas.scale(1, squash);
            float inner = Math.max(0, radius - softness * 1.30f);
            float outer = radius + softness;
            float[] stops = new float[CREST_STOPS.length];
            for (int i = 0; i < stops.length; i++) stops[i] = (inner + (outer - inner) * CREST_STOPS[i]) / outer;
            paint.setShader(new RadialGradient(0, 0, outer, crestColors, stops, Shader.TileMode.CLAMP));
            paint.setAlpha(alpha(crestAlpha));
            canvas.drawRect(-outer, -outer, outer, outer, paint);
            canvas.restoreToCount(save);
        }
        float edgeReach = radius + softness * .28f;
        if (edgeReach <= firstContact) return;
        int edgeSave = canvas.save();
        if (edgeReach < farthest) {
            path.rewind();
            path.addOval(cx - edgeReach, cy - edgeReach * squash, cx + edgeReach, cy + edgeReach * squash, Path.Direction.CW);
            canvas.clipPath(path);
        }
        float intensity = ramp(firstContact, firstContact + softness * .9f, edgeReach)
                * (1 - ramp(RIM_DURATION_MS - 720, RIM_DURATION_MS, elapsed));
        float corner = Math.min(30, shortEdge * .075f);
        SweepGradient gradient = new SweepGradient(cx, h * .5f, edgeColors, EDGE_STOPS);
        matrix.setRotate((float) Math.toDegrees(3.27 - 2 * Math.PI * (elapsed - 360) / 2340), cx, h * .5f);
        gradient.setLocalMatrix(matrix);
        line.setShader(gradient);
        float core = Math.max(1.4f, Math.min(3.9f, shortEdge * .010f));
        for (int i = 0; i < EDGE_WIDTHS.length; i++) {
            line.setStrokeWidth(core * EDGE_WIDTHS[i]);
            line.setAlpha(alpha(intensity * EDGE_ALPHA[i]));
            canvas.drawRoundRect(inset, inset, w - inset, h - inset, corner, corner, line);
        }
        canvas.restoreToCount(edgeSave);
    }

    private void reflect(Canvas canvas, float w, float h, float x, float y, float radius, float width, float squash, float opacity) {
        if (opacity < .015f) return;
        float inner = Math.max(1, radius - width * .52f);
        float outer = radius + width * .45f;
        float stretch = 1 + opacity * .055f;
        int save = canvas.save();
        path.rewind();
        path.addOval(x - outer, y - outer * squash, x + outer, y + outer * squash, Path.Direction.CW);
        path.addOval(x - inner, y - inner * squash, x + inner, y + inner * squash, Path.Direction.CCW);
        canvas.clipPath(path);
        drawImage(canvas, scene, x * (1 - stretch), y * (1 - stretch), w * stretch, h * stretch, opacity * .56f);
        canvas.restoreToCount(save);
    }

    private void receipt(Canvas canvas, float w, float h, long t, long duration) {
        float progress = animated ? ramp(18, 146, t) : 1;
        float opacity = animated ? ramp(0, 82, t) * (1 - ramp(duration - 365, duration, t)) : 1;
        float size = Math.min(Math.min(w * .168f, h * .23f), 68);
        float x = w / 2, y = markY(w, h);
        spill(canvas, x, y, size * 1.32f, size * .98f, 0, receiptShadow, opacity * .27f);
        if (animated) {
            float shimmer = opacity * (1 - ramp(70, RECEIPT_MS, t));
            spill(canvas, x + size * .28f, y - size * .16f, size * .92f, size * .66f, -.32f, receiptShimmer, shimmer * .31f);
        }
        if (progress <= 0) return;
        if (mark == null) {
            int dimension = Math.round(96 * density);
            mark = Bitmap.createBitmap(dimension, dimension, Bitmap.Config.ARGB_8888);
            markCanvas = new Canvas(mark);
        }
        markCanvas.drawColor(0, PorterDuff.Mode.CLEAR);
        float scale = density * size * (animated ? .94f + .06f * ramp(0, 153, t) : 1);
        float middle = mark.getWidth() / 2f;
        path.rewind();
        path.moveTo(middle - .46f * scale, middle - .017f * scale);
        float leg = unit(progress / .33f);
        path.lineTo(middle + (-.46f + leg * .31f) * scale, middle + (-.017f + leg * .30f) * scale);
        if (progress > .33f) {
            float tail = (progress - .33f) / .67f;
            path.lineTo(middle + (-.15f + tail * .61f) * scale, middle + (.283f - tail * .62f) * scale);
        }
        line.setShader(new LinearGradient(middle - .45f * scale, middle + .15f * scale,
                middle + .54f * scale, middle - .33f * scale, receiptColors,
                new float[]{0, .46f, 1}, Shader.TileMode.CLAMP));
        line.setStrokeWidth(.145f * scale);
        line.setMaskFilter(new BlurMaskFilter(size * density * .058f, BlurMaskFilter.Blur.NORMAL));
        line.setAlpha(alpha(opacity * .36f));
        markCanvas.drawPath(path, line);
        line.setMaskFilter(new BlurMaskFilter(size * density * .021f, BlurMaskFilter.Blur.NORMAL));
        line.setAlpha(alpha(opacity));
        markCanvas.drawPath(path, line);
        line.setMaskFilter(null);
        float width = mark.getWidth() / density;
        drawImage(canvas, mark, x - width / 2, y - width / 2, width, width, 1);
    }
}
