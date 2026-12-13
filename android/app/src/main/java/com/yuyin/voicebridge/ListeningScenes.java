package com.yuyin.voicebridge;

import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RadialGradient;
import android.graphics.Shader;
import android.util.SparseArray;

import java.util.Arrays;

/** The same 80-unit stage as ListeningScenes.ets. Only the selected scene is drawn. */
final class ListeningScenes {
    private static final double TAU = Math.PI * 2;
    private static final double SAMPLE_PERIOD = 0.045;
    private static final String[] SHIP = {
        "   33            ",
        "    3333         ",
        "    311133       ",
        "  22 21111222    ",
        "  2241111551133  ",
        "  224111566513333",
        "  2241115551133  ",
        "  22 24444222    ",
        "    344433       ",
        "    3333         ",
        "   33            "
    };

    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Path path = new Path();
    private final SparseArray<RadialGradient> halos = new SparseArray<>();
    private final int mint, blue, violet, pink, gold, white, deep;
    private final int[] shipColors;
    private final double[] history = new double[32];
    private double sampleAt = -1;
    private int head;
    private LinearGradient band, frameBand;
    private double bandWidth, frameWidth;
    private Canvas canvas;

    ListeningScenes(float hue, boolean ice) {
        mint = ListeningVisual.tint(0xff60f2de, hue, ice);
        blue = ListeningVisual.tint(0xff54adff, hue, ice);
        violet = ListeningVisual.tint(0xffa380ff, hue, ice);
        pink = ListeningVisual.tint(0xffff81bb, hue, ice);
        gold = 0xffffd476;
        white = ListeningVisual.tint(0xfffff9f1, hue, ice);
        deep = ListeningVisual.tint(ListeningVisual.SURFACE, hue, ice);
        shipColors = new int[]{deep, white, violet, pink, blue, mint, deep};
        paint.setStrokeCap(Paint.Cap.ROUND);
        paint.setStrokeJoin(Paint.Join.ROUND);
        reset();
    }

    void draw(Canvas target, ListeningEffect effect, double width, double height, double t, double v) {
        double scale = Math.min(height / 80, width / 224);
        double w = width / scale;
        canvas = target;
        canvas.save();
        canvas.translate(0, (float) ((height - 80 * scale) / 2));
        canvas.scale((float) scale, (float) scale);
        switch (effect) {
            case PULSE: pulse(w, t, v); break;
            case CATS: cats(w, t, v); break;
            case SILK: silk(w, t, v); break;
            case ROCKET: rocket(w, t, v); break;
        }
        canvas.restore();
        canvas = null;
    }

    // Draw the trim in viewport units around the entire control, including the action row.
    void drawFrame(Canvas target, ListeningEffect effect, double w, double h, double t, double v) {
        if (w < 60 || h < 44) return;
        canvas = target;
        switch (effect) {
            case PULSE: pulseFrame(w, h, t, v); break;
            case CATS: catFrame(w, h, t, v); break;
            case SILK: silkFrame(w, h, t, v); break;
            case ROCKET: rocketFrame(w, h, t, v); break;
        }
        canvas = null;
    }

    // Two level meters grow out from the middle. Short neon arcs cap the ends.
    private void pulseFrame(double w, double h, double t, double v) {
        int half = (int) Math.max(1, Math.floor((w / 2 - 22) / 7.6));
        double step = (w - 44) / (2 * half + 1);
        double beat = 0.5 + 0.5 * Math.sin(5.8 * t);
        double reach = half * (0.06 + 0.86 * v + 0.08 * beat);
        for (int pass = 0; pass < 2; pass++) {
            path.rewind();
            for (int i = -half; i <= half; i++) {
                if (pass == 1 && Math.abs(i) > reach) continue;
                double x = w / 2 + i * step;
                for (int edge = 0; edge < 2; edge++) {
                    double y = edge == 0 ? 3 : h - 3;
                    moveTo(x - 0.24 * step, y);
                    lineTo(x + 0.24 * step, y);
                }
            }
            if (pass == 0) {
                bandStroke(w, 0.29, 1.65, true);
            } else {
                bandStroke(w, 0.13 + 0.13 * beat + 0.15 * v, 5.4, true);
                bandStroke(w, 1, 2.5, true);
                stroke(white, 0.45, 0.8);
            }
        }
        path.rewind();
        for (int side = -1; side <= 1; side += 2) {
            double x = side < 0 ? 3 : w - 3;
            for (int edge = -1; edge <= 1; edge += 2) {
                double y = edge < 0 ? 3 : h - 3;
                moveTo(x - side * 15, y);
                quad(x, y, x, y - edge * 15);
                lineTo(x, h / 2 + edge * (6 + 5 * v));
            }
        }
        bandStroke(w, 0.10 + 0.10 * beat + v * 0.12, 5.3, true);
        bandStroke(w, 0.79 + v * 0.21, 1.8, true);
        double size = 2 + 5 * v;
        line(3, h / 2 - size, 3, h / 2 + size, mint, 1, 2.6);
        line(w - 3, h / 2 - size, w - 3, h / 2 + size, gold, 1, 2.6);
    }

    private void catFrame(double w, double h, double t, double v) {
        int across = (int) Math.max(1, Math.round((w - 40) / 8));
        int down = (int) Math.max(1, Math.round((h - 36) / 8));
        path.rewind();
        for (int side = 0; side < 2; side++) {
            double x = side == 0 ? 3.6 : w - 3.6;
            double y = side == 0 ? 3.6 : h - 3.6;
            for (int i = 0; i < across; i++) {
                double u = 20 + (i + 0.5) * (w - 40) / across;
                moveTo(u - 1.45, y);
                lineTo(u + 1.45, y);
            }
            for (int i = 0; i < down; i++) {
                double u = 18 + (i + 0.5) * (h - 36) / down;
                moveTo(x, u - 1.45);
                lineTo(x, u + 1.45);
            }
        }
        bandStroke(w, 0.58 + v * 0.27, 1.5 + 0.3 * v, true);
        // Diagonally opposite paw prints tap together.
        for (int i = 0; i < 4; i++) {
            double side = i % 2 == 0 ? -1 : 1;
            double beat = 0.5 + 0.5 * Math.sin(t * 6.5 + (i == 0 || i == 3 ? 0 : Math.PI));
            double size = 0.84 + beat * (0.12 + 0.27 * v);
            int color = i == 0 ? pink : i == 1 ? mint : i == 2 ? violet : gold;
            canvas.save();
            canvas.translate((float) (side < 0 ? 12.6 : w - 12.6), (float) (i < 2 ? 11.6 : h - 11.6));
            canvas.rotate((float) Math.toDegrees(side * (0.35 + 0.18 * beat)));
            canvas.scale((float) size, (float) size);
            dot(-4.3, -1, 1.23, color, 0.98);
            dot(-1.6, -3.5, 1.42, color, 0.98);
            dot(1.6, -3.5, 1.42, color, 0.98);
            dot(4.3, -1, 1.23, color, 0.98);
            path.rewind();
            moveTo(-3.3, 2.2);
            curve(-1, -1.9, 1, -1.9, 3.3, 2.2);
            curve(5.1, 6, 1, 4.7, 0, 4.4);
            curve(-1, 4.7, -5.1, 6, -3.3, 2.2);
            fill(color, 1);
            canvas.restore();
        }
    }

    // Two threads cross on each edge, returning to the same tangent at the corners.
    private void silkFrame(double w, double h, double t, double v) {
        for (int strand = -1; strand <= 1; strand += 2) {
            path.rewind();
            moveTo(18, 4.6);
            for (int edge = 0; edge < 4; edge++) {
                boolean horizontal = edge % 2 == 0;
                double span = (horizontal ? w : h) - 36;
                int steps = (int) Math.min(96, Math.max(12, Math.ceil(span / 5)));
                double cycles = horizontal ? Math.max(2, Math.round(span / 124)) : 1;
                for (int j = 1; j <= steps; j++) {
                    double u = (double) j / steps;
                    double envelope = Math.sin(Math.PI * u);
                    double phase = TAU * cycles * u - 1.8 * t + edge * 1.7;
                    double depth = 4.6 + strand * (1.45 + 1.46 * v) * envelope * Math.sin(phase);
                    double along = 18 + span * u;
                    if (edge == 0) lineTo(along, depth);
                    if (edge == 1) lineTo(w - depth, along);
                    if (edge == 2) lineTo(w - along, h - depth);
                    if (edge == 3) lineTo(depth, h - along);
                }
                if (edge == 0) quad(w - 4.6, 4.6, w - 4.6, 18);
                if (edge == 1) quad(w - 4.6, h - 4.6, w - 18, h - 4.6);
                if (edge == 2) quad(4.6, h - 4.6, 4.6, h - 18);
                if (edge == 3) quad(4.6, 4.6, 18, 4.6);
            }
            path.close();
            if (strand < 0) {
                stroke(mint, 0.12, 4.6);
                stroke(mint, 0.65 + v * 0.22, 1.05);
            } else {
                bandStroke(w, 0.23, 5.2, true);
                bandStroke(w, 0.98, 1.8, true);
                stroke(white, 0.46, 0.55);
            }
        }
    }

    private void rocketFrame(double w, double h, double t, double v) {
        int cells = (int) Math.max(1, Math.floor((h - 38) / 6));
        for (int side = 0; side < 2; side++) {
            int color = side == 0 ? mint : pink;
            double y = side == 0 ? 3 : h - 5;
            box(17, y, w - 34, 2, violet, 0.42);
            // Pixel contrails scroll opposite the ship. Loud speech lengthens the tail.
            double span = w - 46;
            double head = 23 + Math.floor(span * (1 - (t * 0.37 + 0.13 + side * 0.51) % 1));
            for (int i = 0; i < 3 + (int) (v * 8); i++) {
                double x = 23 + (head - 23 + i * 6) % span;
                box(x, y, 4, 2, i == 0 ? white : color, 1 - i * 0.075);
            }
            for (int i = 0; i < cells; i++) {
                boolean active = i < 1 + Math.floor(v * (cells - 1));
                double x = side == 0 ? 3 : w - 6;
                box(x, h / 2 + (cells - 1 - i * 2) * 3 - 2, 3, 4, color, active ? 0.95 : 0.24);
            }
            for (int edge = 0; edge < 2; edge++) {
                canvas.save();
                canvas.translate(side == 0 ? 0 : (float) w, edge == 0 ? 0 : (float) h);
                canvas.scale(side == 0 ? 1 : -1, edge == 0 ? 1 : -1);
                box(13, 3, 9, 3, color, 1);
                box(8, 6, 5, 3, color, 1);
                box(6, 9, 3, 4, color, 1);
                box(3, 13, 3, 5, color, 1);
                box(12, 10, 3, 3, gold, 0.5 + 0.5 * v);
                canvas.restore();
            }
        }
    }

    private void brush(int color, double alpha, double size) {
        paint.setShader(null);
        paint.setColor(color);
        paint.setAlpha((int) Math.round(255 * alpha));
        paint.setStyle(size > 0 ? Paint.Style.STROKE : Paint.Style.FILL);
        if (size > 0) paint.setStrokeWidth((float) size);
    }

    private void stroke(int color, double alpha, double size) {
        brush(color, alpha, size);
        canvas.drawPath(path, paint);
    }

    private void fill(int color, double alpha) {
        brush(color, alpha, 0);
        canvas.drawPath(path, paint);
    }

    private void bandStroke(double w, double alpha, double size) {
        bandStroke(w, alpha, size, false);
    }

    private void bandStroke(double w, double alpha, double size, boolean frame) {
        // The stage can be scaled on short screens. Cache both coordinate spaces independently.
        LinearGradient gradient = frame ? frameBand : band;
        if (gradient == null || (frame ? frameWidth : bandWidth) != w) {
            gradient = new LinearGradient(0, 0, (float) w, 0, new int[]{mint, blue, violet, pink, gold},
                    new float[]{0, .26f, .5f, .74f, 1}, Shader.TileMode.CLAMP);
            if (frame) {
                frameBand = gradient;
                frameWidth = w;
            } else {
                band = gradient;
                bandWidth = w;
            }
        }
        brush(white, alpha, size);
        paint.setShader(gradient);
        canvas.drawPath(path, paint);
    }

    private void moveTo(double x, double y) {
        path.moveTo((float) x, (float) y);
    }

    private void lineTo(double x, double y) {
        path.lineTo((float) x, (float) y);
    }

    private void curve(double a, double b, double c, double d, double x, double y) {
        path.cubicTo((float) a, (float) b, (float) c, (float) d, (float) x, (float) y);
    }

    private void quad(double a, double b, double x, double y) {
        path.quadTo((float) a, (float) b, (float) x, (float) y);
    }

    private void dot(double x, double y, double radius, int color, double alpha) {
        brush(color, alpha, 0);
        canvas.drawCircle((float) x, (float) y, (float) radius, paint);
    }

    private void line(double x, double y, double x2, double y2, int color, double alpha, double size) {
        brush(color, alpha, size);
        canvas.drawLine((float) x, (float) y, (float) x2, (float) y2, paint);
    }

    private void box(double x, double y, double w, double h, int color, double alpha) {
        brush(color, alpha, 0);
        canvas.drawRect((float) x, (float) y, (float) (x + w), (float) (y + h), paint);
    }

    private void halo(double x, double y, double size, int color, double alpha) {
        RadialGradient light = halos.get(color);
        if (light == null) {
            light = new RadialGradient(0, 0, 1, color, color & 0x00ffffff, Shader.TileMode.CLAMP);
            halos.put(color, light);
        }
        brush(white, alpha, 0);
        paint.setShader(light);
        canvas.save();
        canvas.translate((float) x, (float) y);
        canvas.scale((float) size, (float) size);
        canvas.drawRect(-1, -1, 1, 1, paint);
        canvas.restore();
    }

    void reset() {
        sampleAt = -1;
        head = 0;
    }

    // Propagate real amplitude samples outwards. Stop time-based motion at t=0 for reduced motion.
    private void pulse(double w, double t, double v) {
        if (sampleAt < 0 || t == 0 || t < sampleAt || t - sampleAt > 1) {
            sampleAt = t;
            Arrays.fill(history, v);
        }
        while (t >= sampleAt + SAMPLE_PERIOD) {
            head = (head + 1) % history.length;
            history[head] = v;
            sampleAt += SAMPLE_PERIOD;
        }
        double mix = (t - sampleAt) / SAMPLE_PERIOD;
        int count = Math.min(28, (int) (w / 15));
        double step = w * 0.445 / count;
        double size = Math.min(6, step * 0.59);
        path.rewind();
        for (int i = -count; i <= count; i++) {
            int distance = Math.abs(i);
            int index = head + history.length - distance;
            double recent = distance == 0 ? v : history[(index + 1) % history.length];
            double strength = history[index % history.length] * (1 - mix) + recent * mix;
            double gain = 0.79 + 0.21 * Math.cos(distance * 1.55 + t * 3.1);
            double amplitude = 0.4 + 29 * gain * strength * (1 - 0.72 * Math.pow((double) distance / count, 1.6));
            double x = w / 2 + step * i;
            moveTo(x, 40 - amplitude);
            lineTo(x, 40 + amplitude);
        }
        bandStroke(w, 0.10 + v * 0.09, size * 2.3);
        bandStroke(w, 0.96, size);
        stroke(white, 0.25 + v * 0.18, size * 0.34);
    }

    private void cats(double w, double t, double v) {
        double spacing = Math.min(w * 0.176, 76);
        for (int i = -2; i <= 2; i++) {
            double beat = 0.5 + 0.5 * Math.sin(t * 6.5 + i * 1.4);
            double sing = v * (0.45 + 0.55 * beat);
            double scale = Math.min(1, spacing / 54) * (1.12 - Math.abs(i) * 0.12);
            double x = w / 2 + spacing * i;
            double y = 49 + 2.1 * Math.sin(t * 2.6 + i) - 12 * sing + Math.abs(i) * 2;
            int fur = i == 0 ? gold : (i == -1 ? pink : (i == 1 ? mint : violet));
            canvas.save();
            canvas.translate((float) x, (float) y);
            canvas.scale((float) scale, (float) scale);
            canvas.rotate((float) Math.toDegrees(Math.sin(t * 3.2 + i * 2) * (0.06 + 0.12 * v)));
            // Curved ears and cheeks share a silhouette so the head can tilt as a whole.
            path.rewind();
            moveTo(-17, -6);
            quad(-20, -28, -14, -22);
            lineTo(-6, -14);
            quad(0, -16, 6, -14);
            lineTo(14, -22);
            quad(20, -28, 17, -6);
            curve(25, 8, 13, 15, 0, 15);
            curve(-13, 15, -25, 8, -17, -6);
            fill(fur, 1);
            for (int side = -1; side <= 1; side += 2) {
                path.rewind();
                moveTo(14.7 * side, -18);
                lineTo(10 * side, -12);
                lineTo(15 * side, -10);
                fill(white, 0.66);
                double eye = 8 * side;
                boolean blink = (t + i * 0.57 + 4) % 3.7 < 0.12;
                if (blink || sing > 0.56) {
                    path.rewind();
                    moveTo(eye - 2.1, 0);
                    quad(eye, -3.6, eye + 2.1, 0);
                    stroke(deep, 1, 1.7);
                } else {
                    line(eye, -2, eye, 0, deep, 1, 2.6);
                }
                line(side * 10, 4, side * 13, 4, white, 0.65, 2.7);
                line(side * 16, 3, side * 22, 2, white, 0.76, 1.1);
                line(side * 16, 6, side * 22, 7, white, 0.76, 1.1);
            }
            if (sing > 0.12) {
                double mouth = 1 + sing * 3.9;
                dot(0, 5, mouth, deep, 1);
                dot(0, 5 + mouth * 0.45, mouth * 0.42, pink, 1);
            } else {
                path.rewind();
                moveTo(-3, 3);
                quad(-2, 6, 0, 3);
                quad(2, 6, 3, 3);
                stroke(deep, 1, 1.4);
            }
            canvas.restore();
        }
        for (int j = 0; j < 4; j++) {
            double phase = (0.68 * t + j * 0.36) % 1;
            double x = w / 2 + spacing * (j - 1.5) + Math.sin(phase * 6 + j) * 3;
            double y = 31 - phase * 15;
            double alpha = Math.sin(phase * Math.PI) * (0.22 + 0.78 * v);
            int color = j % 2 == 0 ? mint : pink;
            dot(x, y, 2.2, color, alpha);
            line(x + 1.5, y, x + 1.5, y - 7.5, color, alpha, 1.4);
            line(x + 1.5, y - 7.5, x + 5.5, y - 6, color, alpha, 1.8);
        }
    }

    private void silk(double w, double t, double v) {
        double amplitude = 7 + 21.5 * v;
        for (int layer = 0; layer < 3; layer++) {
            double phase = t * (1.95 + layer * 0.29) + layer * 2.1;
            for (int strand = 0; strand < 6; strand++) {
                path.rewind();
                for (int j = 0; j <= 48; j++) {
                    double u = j / 48.0;
                    double edge = Math.sin(Math.PI * u);
                    double twist = 0.81 * Math.sin(8.8 * u - phase + strand * 0.12) +
                        0.19 * Math.sin(15 * u + phase + layer);
                    double y = 40 + edge * (amplitude * twist + (strand - 2.5) * 1.6 * Math.cos(9 * u + phase));
                    double x = w * (0.054 + 0.892 * u);
                    if (j == 0) { moveTo(x, y); } else { lineTo(x, y); }
                }
                if (strand == 0) {
                    bandStroke(w, 0.14, 8);
                    bandStroke(w, 0.93, 2.1);
                    stroke(white, 0.68, 0.73);
                } else {
                    bandStroke(w, 0.64 - 0.077 * strand, 1.12);
                }
            }
        }
    }

    private void rocket(double w, double t, double v) {
        for (int i = 0; i < 32; i++) {
            double x = 15 + (w - 43) * (1 - ((i * 0.618 + t * (0.23 + (i % 4) * 0.12)) % 1));
            double y = 13 + (i * 23 + i * i * 3) % 52;
            double size = 1 + i % 2;
            box(x, y, size + v * (3 + i % 9), size, i % 3 == 0 ? mint : violet, 0.62);
            box(x, y, size, size, white, 0.88);
        }
        double x = Math.round(w * 0.47 + v * w * 0.08 + Math.sin(2.4 * t) * 5);
        double y = Math.round(27 + 9 * Math.sin(t * 3.2) - 8 * v);
        double flame = 11 + Math.round(39 * v);
        halo(x, y + 15, 16 + flame * 0.6, pink, 0.55);
        for (int i = -2; i <= 2; i++) {
            double length = Math.round(flame * (1 - 0.18 * Math.abs(i)) * (0.87 + 0.13 * Math.sin(22 * t + 4 * i)));
            box(x + 6 - length, y + 15 + i * 3, length, 3, pink, 1);
            if (Math.abs(i) < 2) {
                box(x + 6 - Math.round(length * 0.72), y + 15 + i * 3, Math.round(length * 0.72), 3, gold, 1);
            }
        }
        for (int row = 0; row < SHIP.length; row++) {
            String pixels = SHIP[row];
            for (int col = 0; col < pixels.length(); col++) {
                int ink = pixels.charAt(col) - 48;
                if (ink < 1) { continue; }
                int start = col;
                while (col + 1 < pixels.length() && pixels.charAt(col + 1) == ink + 48) { col++; }
                box(x + start * 3, y + row * 3, (col - start + 1) * 3, 3, shipColors[ink], 1);
            }
        }
        for (int i = 0; i < 3; i++) {
            double sx = Math.round(20 + (w - 40) * (1 - (i * 0.327 + t * 0.33 + 0.12) % 1));
            double sy = i == 1 ? 64 : 15 + i * 2;
            double fade = Math.min(1, (Math.min(sx, w - sx) - 20) / 12);
            box(sx - 1, sy - 5, 3, 11, gold, fade);
            box(sx - 5, sy - 1, 11, 3, gold, fade);
            box(sx, sy, 2, 2, white, fade);
        }
    }
}
