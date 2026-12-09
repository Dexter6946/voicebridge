package com.yuyin.voicebridge;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.ColorMatrixColorFilter;
import android.graphics.Paint;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.RectF;
import android.os.Build;
import android.os.SystemClock;
import android.provider.Settings;
import android.view.MotionEvent;
import android.view.View;

/** The settings gear's outward lens and returning page reveal. */
final class NavigationWaveVisual extends View {
    private static final int EXPAND_MS = 1248;
    private static final int CHARGE_MS = 220;
    private static final int RETURN_MS = 1250;
    private static final float[][] SPECTRUM = {
            {.571f, 0, 0}, {.343f, .206f, 0}, {.086f, .588f, .086f}, {0, .206f, .343f}, {0, 0, .571f}
    };
    private static final int[] BAND_COLORS = {
            0xffffc915, 0xff7ec4ff, 0xffb428e6, 0xffeb64a0,
            0xffffb07a, 0xff9aa0ff, 0xff7fd9ee
    };

    private final Paint texture = new Paint(Paint.FILTER_BITMAP_FLAG);
    private final Paint flat = new Paint();
    private final Paint mask = new Paint();
    private final Paint[] channels = new Paint[SPECTRUM.length];
    private final float density;
    private final Runnable switchPage = this::switchPage;
    private View sceneView;
    private Bitmap snapshot, soft, diffuse;
    private Mesh mesh;
    private WavePalette palette;
    private Runnable destination;
    private long startedAt, returningAt;
    private boolean switching;

    NavigationWaveVisual(Context context) {
        super(context);
        density = getResources().getDisplayMetrics().density;
        PorterDuffXfermode add = new PorterDuffXfermode(PorterDuff.Mode.ADD);
        for (int i = 0; i < channels.length; i++) {
            float[] weight = SPECTRUM[i];
            channels[i] = new Paint(Paint.FILTER_BITMAP_FLAG);
            channels[i].setColorFilter(new ColorMatrixColorFilter(new float[]{
                    weight[0], 0, 0, 0, 0, 0, weight[1], 0, 0, 0, 0, 0, weight[2], 0, 0, 0, 0, 0, 1, 0
            }));
            channels[i].setXfermode(add);
        }
        mask.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.DST_IN));
        setTheme(212);
        // The hardware renderer gained Canvas triangle drawing in Android 10.
        if (Build.VERSION.SDK_INT < 29) setLayerType(LAYER_TYPE_SOFTWARE, null);
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        setVisibility(GONE);
    }

    void setTheme(float hue) {
        if (palette != null && palette.hue == hue) return;
        palette = new WavePalette(hue);
        invalidate();
    }

    void navigateFrom(View scene, View emitter, Runnable action) {
        if (startedAt != 0) return;
        float scale = Settings.Global.getFloat(getContext().getContentResolver(),
                Settings.Global.TRANSITION_ANIMATION_SCALE, 1);
        if (!ValueAnimator.areAnimatorsEnabled() || scale == 0 || scene == null || emitter == null
                || scene.getWidth() < 12 || scene.getHeight() < 12 || emitter.getWidth() == 0 || emitter.getHeight() == 0) {
            action.run();
            return;
        }
        int[] scenePosition = new int[2];
        int[] source = new int[2];
        scene.getLocationInWindow(scenePosition);
        emitter.getLocationInWindow(source);
        float x = (source[0] - scenePosition[0] + emitter.getWidth() / 2f) / density;
        float y = (source[1] - scenePosition[1] + emitter.getHeight() / 2f) / density;
        float radius = Math.min(emitter.getWidth(), emitter.getHeight()) / (2 * density);
        mesh = new Mesh(scene.getWidth() / density, scene.getHeight() / density, x, y, radius);
        sceneView = scene;
        destination = action;
        captureScene();
        startedAt = SystemClock.uptimeMillis();
        setVisibility(VISIBLE);
        postInvalidateOnAnimation();
    }

    void clear() {
        startedAt = 0;
        returningAt = 0;
        switching = false;
        sceneView = null;
        destination = null;
        snapshot = null;
        soft = null;
        diffuse = null;
        mesh = null;
        removeCallbacks(switchPage);
        setVisibility(GONE);
    }

    @Override
    protected void onDetachedFromWindow() {
        clear();
        super.onDetachedFromWindow();
    }

    @Override
    public boolean onTouchEvent(MotionEvent event) {
        return startedAt != 0;
    }

    private void captureScene() {
        snapshot = DeliveryVisual.capture(sceneView, 1, 1600);
        if (snapshot == null) return;
        soft = scaledScene(2.7f);
        diffuse = scaledScene(7.8f);
    }

    private Bitmap scaledScene(float softness) {
        float factor = snapshot.getWidth() / (mesh.width * softness);
        return Bitmap.createScaledBitmap(snapshot, Math.max(1, Math.round(mesh.width * factor)),
                Math.max(1, Math.round(mesh.height * factor)), true);
    }

    private void switchPage() {
        if (startedAt == 0 || destination == null) return;
        setVisibility(INVISIBLE);
        captureScene();
        setVisibility(VISIBLE);
        Runnable action = destination;
        destination = null;
        returningAt = SystemClock.uptimeMillis();
        action.run();
        invalidate();
    }

    @Override
    protected void onDraw(Canvas canvas) {
        if (mesh == null || startedAt == 0) return;
        long now = SystemClock.uptimeMillis();
        float progress = unit((now - startedAt) / (float) EXPAND_MS);
        float charge = 0;
        if (returningAt != 0) {
            long elapsed = now - returningAt;
            if (elapsed >= CHARGE_MS + RETURN_MS) {
                post(this::clear);
                return;
            }
            progress = 1 - unit((elapsed - CHARGE_MS) / (float) RETURN_MS);
            if (elapsed < CHARGE_MS) charge = (float) Math.sin(Math.PI * elapsed / CHARGE_MS);
        } else if (progress == 1 && !switching) {
            switching = true;
            post(switchPage);
        }

        mesh.update(progress, charge, returningAt != 0, palette);
        int save = canvas.save();
        canvas.scale(density, density);
        drawTexture(canvas);
        if (!mesh.crossed && mesh.glow > 0) drawColors(canvas, mesh.rest, mesh.band, mesh.indices, flat);
        drawColors(canvas, mesh.edge, mesh.edgeColors, mesh.edgeIndices, flat);
        canvas.restoreToCount(save);
        postInvalidateOnAnimation();
    }

    private void drawTexture(Canvas canvas) {
        if (snapshot == null) return;
        if (mesh.crossed) {
            if (returningAt != 0) canvas.drawBitmap(snapshot, null, new RectF(0, 0, mesh.width, mesh.height), texture);
            return;
        }
        if (mesh.energy > .001f || mesh.gravity > .001f) {
            int layer = canvas.saveLayer(0, 0, mesh.width, mesh.height, null);
            for (int sample = 0; sample < channels.length; sample++) {
                float shift = sample / (float) (channels.length - 1) * 2 - 1;
                for (int i = 0; i < mesh.vertices.length; i++) {
                    mesh.displaced[i] = mesh.vertices[i] - mesh.split[i] * shift;
                }
                canvas.drawBitmapMesh(snapshot, mesh.columns, mesh.rows, mesh.displaced, 0, null, 0, channels[sample]);
            }
            drawColors(canvas, mesh.rest, mesh.cover, mesh.indices, mask);
            canvas.restoreToCount(layer);
        } else {
            canvas.drawBitmapMesh(snapshot, mesh.columns, mesh.rows, mesh.vertices, 0, mesh.cover, 0, texture);
        }
        if (mesh.energy > .001f) {
            canvas.drawBitmapMesh(soft, mesh.columns, mesh.rows, mesh.vertices, 0, mesh.near, 0, texture);
            canvas.drawBitmapMesh(diffuse, mesh.columns, mesh.rows, mesh.vertices, 0, mesh.far, 0, texture);
        }
    }

    private static void drawColors(Canvas canvas, float[] vertices, int[] colors, short[] indices, Paint paint) {
        canvas.drawVertices(Canvas.VertexMode.TRIANGLES, vertices.length, vertices, 0, null, 0,
                colors, 0, indices, 0, indices.length, paint);
    }

    /** Circular subset of the MIT-licensed AlbumWaveField geometry adapted from Libraries.dev (Jakub Antalik). */
    private static final class Mesh {
        final float width, height, cx, cy, reach, sourceRadius, perimeter;
        final int columns, rows;
        final float[] rest, vertices, split, displaced, edge;
        final int[] band, cover, near, far, edgeColors;
        final short[] indices, edgeIndices;
        final float[] edgeInset, edgePhase, edgePosition;
        final double[] lumps = new double[21];
        float glow, energy, gravity, rim, radius, clearRadius, hairRadius;
        boolean crossed;
        float time;

        Mesh(float width, float height, float cx, float cy, float sourceRadius) {
            this.width = width;
            this.height = height;
            this.cx = cx;
            this.cy = cy;
            this.sourceRadius = sourceRadius;
            reach = (float) Math.hypot(Math.max(cx, width - cx), Math.max(cy, height - cy));
            perimeter = 2 * (width + height);
            float spacing = Math.max(16, Math.max(width, height) / 48);
            columns = Math.max(2, (int) Math.ceil(width / spacing));
            rows = Math.max(2, (int) Math.ceil(height / spacing));
            int points = (columns + 1) * (rows + 1);
            rest = new float[points * 2];
            vertices = new float[points * 2];
            split = new float[points * 2];
            displaced = new float[points * 2];
            band = new int[points];
            cover = new int[points];
            near = new int[points];
            far = new int[points];
            for (int row = 0, point = 0; row <= rows; row++) {
                for (int col = 0; col <= columns; col++, point += 2) {
                    rest[point] = width * col / columns;
                    rest[point + 1] = height * row / rows;
                }
            }
            indices = grid(columns, rows);

            // The display compositor owns the physical corner mask. Place exact corner vertices in each edge strip.
            float[] insets = {0, .75f, 1.5f, 3, 6, 12, 24, 48, 90};
            int segments = Math.max(64, (int) Math.ceil(perimeter / 12));
            int rimPoints = (segments + 1) * insets.length;
            edge = new float[rimPoints * 2];
            edgeColors = new int[rimPoints];
            edgeInset = new float[rimPoints];
            edgePhase = new float[rimPoints];
            edgePosition = new float[rimPoints];
            edgeIndices = grid(segments, insets.length - 1);
            for (int row = 0, point = 0; row < insets.length; row++) {
                float inset = insets[row];
                float w = Math.max(1, width - 2 * inset);
                float h = Math.max(1, height - 2 * inset);
                float length = 2 * (w + h);
                for (int col = 0; col <= segments; col++, point++) {
                    float s = length * col / segments;
                    if (col == Math.round(w / length * segments)) s = w;
                    else if (col == Math.round((w + h) / length * segments)) s = w + h;
                    else if (col == Math.round((2 * w + h) / length * segments)) s = 2 * w + h;
                    float x, y;
                    if (s <= w) { x = inset + s; y = inset; }
                    else if (s <= w + h) { x = inset + w; y = inset + s - w; }
                    else if (s <= 2 * w + h) { x = inset + 2 * w + h - s; y = inset + h; }
                    else { x = inset; y = inset + length - s; }
                    edge[point * 2] = x;
                    edge[point * 2 + 1] = y;
                    edgeInset[point] = inset;
                    edgePosition[point] = position(x, y);
                    edgePhase[point] = (float) (Math.atan2((y - height / 2) / height, (x - width / 2) / width) / (2 * Math.PI));
                }
            }
        }

        void update(float progress, float charge, boolean reveal, WavePalette palette) {
            float t = progress * .4f;
            time = .5f + t * 3.12f;
            float since = time - .5f;
            float x = unit(since / 2.28f);
            float moved = DeliveryVisual.ease(x, .22f, 1, .36f, 1);
            float settling = 1 - smooth(.2f, .55f, x);
            gravity = 24 * (1 - smooth(0, .22f, since));
            energy = smooth(0, .05f, x) * settling;
            glow = (.165f + .835f * smooth(0, .07f, x)) * settling;
            rim = .82f * smooth(0, .1f, x) * (1 - smooth(.9f, 1, t)) * (1 + .18f * charge);
            radius = sourceRadius + (reach + 160 - sourceRadius) * moved;
            crossed = radius > reach + 60;
            float clearStart = sourceRadius - 343;
            float clearEnd = reach + (343 + 22) * 1.4f;
            clearRadius = clearStart + (clearEnd - clearStart) * DeliveryVisual.ease((since + .35f) / 3.03f, .42f, 0, .58f, 1);
            hairRadius = clearStart + (clearEnd - clearStart) * DeliveryVisual.ease((since - .12f) / 3, .42f, 0, .58f, 1);
            if (!crossed) updateFront(reveal, since, charge > 0, palette);
            updateRim(progress, charge, palette);
        }

        private void updateFront(boolean reveal, float since, boolean coverPage, WavePalette palette) {
            for (int point = 0; point < band.length; point++) {
                int j = point * 2;
                float x = rest[j], y = rest[j + 1];
                float dx = x - cx, dy = y - cy;
                float distance = (float) Math.hypot(dx, dy);
                float d = Math.max(.001f, distance) - radius;
                float inset = Math.min(Math.min(x, width - x), Math.min(y, height - y));
                float tint = bandAlpha(d, dx, inset);
                band[point] = tint > .5f / 255 ? bandColor(x, y, d, time, tint, palette) : 0;
                float inward = gravity * (float) Math.exp(-distance / 900) / Math.max(48, distance);
                float closeInward = gravity * (float) Math.exp(-distance / 240) / Math.max(48, distance);
                float lift = energy * 34 * gaussian(d / (d > 0 ? 127.5f : 225)) / Math.max(48, distance);
                float pinX = unit(Math.min(x, width - x) / 65);
                float pinY = unit(Math.min(y, height - y) / 65);
                vertices[j] = x + dx * (lift - inward) * pinX;
                vertices[j + 1] = y + dy * (lift - inward) * pinY;
                split[j] = .78f * dx * (lift - closeInward) * pinX;
                split[j + 1] = .78f * dy * (lift - closeInward) * pinY;
                float blur = 18 * energy * gaussian(d / (d > 0 ? 90 : 240));
                float alpha = Math.max(tint, blur / 18);
                if (reveal) alpha = coverPage ? 1 : since > 1e-8f ? 1 - smooth(-60, 60, d) : 0;
                cover[point] = white(alpha);
                near[point] = white(alpha * unit(blur / 5) * (1 - unit((blur - 5) / 13)));
                far[point] = white(alpha * unit((blur - 5) / 13));
            }
        }

        private float bandAlpha(float d, float dx, float inset) {
            if (glow <= 0 || d >= 130 || d <= -390) return 0;
            double alpha;
            if (d >= 0) {
                double k = 1 - d / 130;
                alpha = k * k * k * (k * (k * 6 - 15) + 10);
            } else {
                double along = dx * .0068;
                double lobes = .5 + .5 * Math.sin(along * 1.3 + time * 1.4) * Math.cos(along * .6 - time * .7 + 1.2);
                alpha = Math.pow(1 - unit((float) (-d / (300 * (.6 + .7 * lobes)))), 2.3);
            }
            return (float) (alpha * glow * .92 * (.6 + .4 * Math.exp(-inset / 140)));
        }

        private float position(float x, float y) {
            float hx = width / 2, hy = height / 2;
            float dx = x - hx, dy = y - hy;
            if (hx - Math.abs(dx) < hy - Math.abs(dy)) {
                return dx >= 0 ? hx + dy + hy : 3 * hx + 3 * hy - dy;
            }
            return dy < 0 ? dx >= 0 ? dx : perimeter + dx : 2 * hx + 2 * hy - dx;
        }

        private void updateRim(float progress, float charge, WavePalette palette) {
            for (int i = 0; i < 7; i++) {
                double a = hash(i * 12.9898 + 1.3), b = hash(i * 78.233 + 4.1), c = hash(i * 39.425 + 2.7);
                lumps[i * 3] = perimeter * (i + .35 * a) / 7 + time * (-22 + 44 * b) * 2.2;
                lumps[i * 3 + 1] = perimeter / 7 * (.2 + .25 * c);
                lumps[i * 3 + 2] = (.2 + 2.6 * b) * (1 + .43 * Math.sin(time * (1.1 + 1.2 * a) * 1.6 + i * 2.4));
            }
            float retained = smooth(.55f, .9f, progress);
            for (int point = 0; point < edgeColors.length; point++) {
                float x = edge[point * 2], y = edge[point * 2 + 1], inset = edgeInset[point];
                float position = edgePosition[point];
                float rimAlpha = retained >= .999f ? 0 : frontEdge(x, y, inset, position);
                if (retained > 0) {
                    double phase = position / perimeter * Math.PI * 2;
                    float wave = (float) (.5 + .5 * Math.sin(phase * 2));
                    float cross = (float) (.5 + .5 * Math.sin(phase * 3 + 1.1));
                    float halo = gaussian(inset / (28 + 10 * wave + 6 * charge))
                            * (.62f + .1f * wave + .06f * cross + .12f * charge) * retained;
                    float line = (1 - smooth(1 + 1.4f * wave, 3.2f + 1.4f * wave, inset)) * .98f * retained;
                    float ridge = gaussian((inset - 11 - 12 * wave) / 5.5f) * (.14f + .14f * cross) * retained;
                    rimAlpha = Math.max(rimAlpha, 1 - (1 - halo) * (1 - line) * (1 - ridge));
                }
                edgeColors[point] = rimAlpha >= .5f / 255 ? edgeColor(edgePhase[point], time, rimAlpha, palette.rim) : 0;
            }
        }

        private float frontEdge(float x, float y, float inset, float position) {
            if (rim <= 0) return 0;
            float distance = (float) Math.hypot(x - cx, y - cy);
            float d = distance - radius;
            if (d >= 65) return 0;
            float reached = 1 - smooth(-91, 65, d);
            float kept = smooth(-343, 343, distance - clearRadius);
            float hairKept = inset <= 1.5 ? smooth(-343, 343, distance - hairRadius) : 0;
            if (kept <= 0 && hairKept <= 0) return 0;
            double thickness = .08;
            for (int i = 0; i < 7; i++) {
                double ds = position - lumps[i * 3];
                ds -= perimeter * Math.round(ds / perimeter);
                thickness += lumps[i * 3 + 2] * gaussian((float) (ds / lumps[i * 3 + 1]));
            }
            thickness /= 1.0498;
            float shimmer = (float) (.5 + .5 * Math.sin(time * 3.4 - position / perimeter * 4 * Math.PI));
            float color = gaussian((float) (inset / (14 * thickness))) * reached * kept * rim * (.82f + .18f * shimmer);
            float hair = (1 - smooth(.75f, 1.5f, inset)) * reached * hairKept * rim * .9f
                    * (.5f + .5f * smooth(.1f, 1.5f, (float) thickness)) * (.73f + .27f * shimmer);
            return 1 - (1 - color) * (1 - hair);
        }

        private static short[] grid(int columns, int rows) {
            short[] result = new short[rows * columns * 6];
            for (int row = 0, i = 0; row < rows; row++) {
                for (int col = 0; col < columns; col++) {
                    int a = row * (columns + 1) + col;
                    int b = a + 1, c = a + columns + 1, d = c + 1;
                    result[i++] = (short) a;
                    result[i++] = (short) b;
                    result[i++] = (short) c;
                    result[i++] = (short) b;
                    result[i++] = (short) d;
                    result[i++] = (short) c;
                }
            }
            return result;
        }
    }

    private static final class WavePalette {
        final float hue;
        final double[][] band = new double[BAND_COLORS.length][];
        final double[] ahead, behind;
        final int[] rim;

        WavePalette(float hue) {
            this.hue = hue;
            for (int i = 0; i < band.length; i++) band[i] = themeLab(BAND_COLORS[i], hue);
            ahead = themeLab(0xffff7ab6, hue);
            behind = themeLab(0xff5abeff, hue);
            rim = rimPalette(band);
        }
    }

    private static double[] themeLab(int color, float hue) {
        int tinted = ScreenStyle.motionTint(color, hue);
        return lab(tinted >> 16 & 255, tinted >> 8 & 255, tinted & 255);
    }

    private static int bandColor(float x, float y, float d, float time, float alpha, WavePalette palette) {
        double phase = .62 + x * .00136 + time * .13 + d * .0015 + .05 * Math.sin(y * .009 + time);
        double n = (phase - Math.floor(phase)) * palette.band.length;
        int i = (int) n;
        double f = n - i, blend = f * f * (3 - 2 * f);
        double[] first = palette.band[i], next = palette.band[(i + 1) % palette.band.length];
        double l = mix(first[0], next[0], blend);
        double a = mix(first[1], next[1], blend);
        double b = mix(first[2], next[2], blend);
        double ahead = .50 * gaussian((d - 30) / 50), behind = .50 * gaussian((d + 84) / 72);
        double white = .70 * gaussian((d + 8) / 26);
        l = mix(mix(mix(l, palette.ahead[0], ahead), palette.behind[0], behind), .99, white);
        a = mix(mix(a, palette.ahead[1], ahead), palette.behind[1], behind) * 1.22 * (1 - white);
        b = mix(mix(b, palette.ahead[2], ahead), palette.behind[2], behind) * 1.22 * (1 - white);
        return rgb(l, a, b) | Math.round(unit(alpha) * 255) << 24;
    }

    private static int edgeColor(float phase, float time, float alpha, int[] rimPalette) {
        double angle = phase + time * .27;
        double index = (angle - Math.floor(angle)) * rimPalette.length;
        int i = (int) index;
        int first = rimPalette[i], next = rimPalette[(i + 1) % rimPalette.length];
        double fraction = index - i;
        int red = (int) Math.round(mix(first >>> 16, next >>> 16, fraction));
        int green = (int) Math.round(mix(first >>> 8 & 255, next >>> 8 & 255, fraction));
        int blue = (int) Math.round(mix(first & 255, next & 255, fraction));
        return Math.round(unit(alpha) * 255) << 24 | red << 16 | green << 8 | blue;
    }

    private static int[] rimPalette(double[][] colors) {
        int[] palette = new int[1024];
        for (int i = 0; i < palette.length; i++) {
            double phase = (double) i * colors.length / palette.length;
            int first = (int) phase;
            double f = phase - first, blend = f * f * (3 - 2 * f);
            double[] a = colors[first], b = colors[(first + 1) % colors.length];
            palette[i] = rgb(mix(a[0], b[0], blend), mix(a[1], b[1], blend), mix(a[2], b[2], blend));
        }
        return palette;
    }

    private static int rgb(double l, double a, double b) {
        double ll = l + .3963377774 * a + .2158037573 * b;
        double mm = l - .1055613458 * a - .0638541728 * b;
        double ss = l - .0894841775 * a - 1.291485548 * b;
        ll = ll * ll * ll;
        mm = mm * mm * mm;
        ss = ss * ss * ss;
        return channel(4.0767416621 * ll - 3.3077115913 * mm + .2309699292 * ss) << 16
                | channel(-1.2684380046 * ll + 2.6097574011 * mm - .3413193965 * ss) << 8
                | channel(-.0041960863 * ll - .7034186147 * mm + 1.707614701 * ss);
    }

    private static double[] lab(int r, int g, int b) {
        double red = linear(r / 255.0), green = linear(g / 255.0), blue = linear(b / 255.0);
        double l = Math.cbrt(.4122214708 * red + .5363325363 * green + .0514459929 * blue);
        double m = Math.cbrt(.2119034982 * red + .6806995451 * green + .1073969566 * blue);
        double s = Math.cbrt(.0883024619 * red + .2817188376 * green + .6299787005 * blue);
        return new double[]{
                .2104542553 * l + .793617785 * m - .0040720468 * s,
                1.9779984951 * l - 2.428592205 * m + .4505937099 * s,
                .0259040371 * l + .7827717662 * m - .808675766 * s
        };
    }

    private static int channel(double value) {
        float clamped = unit((float) value);
        return (int) Math.round(255 * (value <= .0031308 ? 12.92 * clamped : 1.055 * Math.pow(clamped, 1 / 2.4) - .055));
    }

    private static double linear(double value) {
        return value <= .04045 ? value / 12.92 : Math.pow((value + .055) / 1.055, 2.4);
    }

    private static double hash(double seed) {
        double fraction = Math.sin(seed) * 43758.5453;
        return fraction - Math.floor(fraction);
    }

    private static float gaussian(float x) { return (float) Math.exp(-x * x); }
    private static double mix(double a, double b, double t) { return a + (b - a) * t; }
    private static float smooth(float a, float b, float t) { return DeliveryVisual.ramp(a, b, t); }
    private static float unit(float value) { return DeliveryVisual.unit(value); }
    private static int white(float alpha) { return Math.round(unit(alpha) * 255) << 24 | 0xffffff; }
}
