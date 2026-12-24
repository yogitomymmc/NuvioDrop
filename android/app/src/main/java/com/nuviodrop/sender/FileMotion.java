package com.nuviodrop.sender;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.RadialGradient;
import android.graphics.Rect;
import android.graphics.RectF;
import android.graphics.Shader;
import android.os.SystemClock;
import android.view.View;

import java.io.IOException;
import java.io.InputStream;

final class FileMotion extends View {
    private final Bitmap art;
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final Rect source = new Rect();
    private final RectF target = new RectF();
    private final Paint red = halo(0x6bff2420);
    private final Paint orange = halo(0xffff7600);
    private final Paint bright = halo(0xffffffff);
    private final Paint accent = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final long began;
    private final boolean incoming;
    private final boolean moving = ValueAnimator.areAnimatorsEnabled();

    FileMotion(Context context, Bitmap art, long began) {
        this(context, art, began, false);
    }

    FileMotion(Context context, Bitmap art, long began, boolean incoming) {
        super(context);
        this.art = art;
        this.began = began;
        this.incoming = incoming;
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
    }

    static Bitmap load(Context context) {
        try (InputStream input = context.getAssets().open("tiles.png")) {
            return BitmapFactory.decodeStream(input);
        } catch (IOException error) { return null; }
    }

    private static Paint halo(int color) {
        Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
        p.setShader(new RadialGradient(0, 0, 1, color, color & 0x00ffffff, Shader.TileMode.CLAMP));
        return p;
    }

    private static void glow(Canvas canvas, Paint shade, float radius, double light) {
        shade.setAlpha((int) (255 * light));
        canvas.save();
        canvas.scale(radius, radius);
        canvas.drawCircle(0, 0, 1, shade);
        canvas.restore();
    }

    @Override protected void onDraw(Canvas canvas) {
        long elapsed = SystemClock.elapsedRealtime() - began;
        double seconds = elapsed / 1000.0;
        double time = incoming ? .9 + seconds * 1.12 : Math.max(0, 6.4 - seconds - Math.max(0, seconds - 3.2));
        float w = getWidth(), h = getHeight(), mid = w * .5f;
        canvas.drawColor(0xff080808);
        if (w == 0 || h == 0) return;
        float scale = Math.min(w, h * .54f) / 390f;
        double light = smooth((time - .85) / 1.1) * (1 - smooth((time - 5.48) / .7));
        double pulse = 0;
        if (moving) {
            for (int i = 0; i < 4; i++) {
                double delta = (time - 3.32 - i * .66) / .15;
                pulse += Math.exp(-delta * delta);
            }
        }
        canvas.save();
        canvas.translate(mid, 0);
        canvas.scale(scale, scale);
        glow(canvas, red, 305, light);
        glow(canvas, orange, (float) (174 + 46 * pulse), light);
        glow(canvas, bright, (float) (84 + 42 * pulse), light);
        accent.setStyle(Paint.Style.STROKE);
        accent.setColor(0xffff751c);
        accent.setAlpha((int) (204 * light));
        accent.setStrokeWidth(1.5f);
        canvas.drawCircle(-337, -110, 355, accent);
        canvas.drawCircle(337, -110, 355, accent);
        if (moving) {
            accent.setStyle(Paint.Style.FILL);
            accent.setColor(0xffffdb56);
            for (int i = 0; i < 38; i++) {
                double p = (i * .618 + time * (.24 + (i % 4) * .03)) % 1;
                float x = (float) (Math.sin(i * 79.0) * p * p * 170);
                float y = (float) (p * 296);
                accent.setAlpha((int) (255 * .74 * light * Math.sin(p * Math.PI)));
                canvas.drawOval(x, y, x + 1.8f, y + 2 + (float) (p * 2), accent);
            }
        }
        canvas.restore();

        if (art != null && art.getWidth() == art.getHeight() * 4) {
            int edge = art.getHeight();
            int[] order = {2, 0, 1, 3};
            for (int i = 0; i < 4; i++) {
                double p = clamp((time - 3.24 - order[i] * .66) / .84);
                double q = moving ? 1 - Math.pow(1 - p, 2.5) : 1;
                float side = i - 1.5f;
                float x = mid + (float) (side * 82 * smooth(q)) * scale;
                float y = (float) (14 + q * 365) * scale;
                float size = (float) (12 + q * 55) * scale;
                source.set(i * edge, 0, (i + 1) * edge, edge);
                target.set(x - size / 2, y - size / 2, x + size / 2, y + size / 2);
                paint.setAlpha((int) (255 * smooth(p * 4) * (1 - smooth((time - 6.04) / .35))));
                canvas.save();
                if (moving) canvas.rotate((float) Math.toDegrees(side * .24 * (1 - q)), x, y);
                canvas.drawBitmap(art, source, target, paint);
                canvas.restore();
            }
        }
        if (elapsed < Wire.INTRO_MS) postInvalidateOnAnimation();
    }

    private static double clamp(double t) { return Math.max(0, Math.min(1, t)); }
    private static double smooth(double t) { double v = clamp(t); return v * v * (3 - 2 * v); }
}
