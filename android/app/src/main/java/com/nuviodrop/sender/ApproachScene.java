package com.nuviodrop.sender;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.graphics.PorterDuff;
import android.graphics.PorterDuffXfermode;
import android.graphics.Shader;
import android.os.SystemClock;
import android.view.View;

import java.io.IOException;
import java.io.InputStream;

final class ApproachScene extends View {
    private final Bitmap laptop, phone;
    private final long began;
    private final boolean moving = ValueAnimator.areAnimatorsEnabled();
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG | Paint.FILTER_BITMAP_FLAG);
    private final Paint fade = new Paint();
    private final RectF rect = new RectF();
    private final Path mask = new Path();

    ApproachScene(Context context, Bitmap laptop, Bitmap phone, long began) {
        super(context);
        this.laptop = laptop;
        this.phone = phone;
        this.began = began;
        setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
    }

    @Override protected void onSizeChanged(int width, int height, int oldWidth, int oldHeight) {
        if (height <= 0) return;
        fade.setShader(new LinearGradient(0, 0, 0, height, new int[]{0x00ffffff, 0xffffffff, 0xffffffff, 0x00ffffff},
                new float[]{0, .08f, .67f, 1}, Shader.TileMode.CLAMP));
        fade.setXfermode(new PorterDuffXfermode(PorterDuff.Mode.DST_IN));
    }

    static Bitmap load(Context context, String filename) {
        try (InputStream input = context.getAssets().open(filename)) {
            return BitmapFactory.decodeStream(input);
        } catch (IOException error) { return null; }
    }

    @Override protected void onDraw(Canvas canvas) {
        if (laptop == null || phone == null) return;
        int layer = canvas.saveLayer(0, 0, getWidth(), getHeight(), null);
        float w = Math.min(getWidth(), getHeight() * 1.12f);
        long elapsed = SystemClock.elapsedRealtime() - began;
        float lid = moving ? ease(elapsed / 1160f) : 1;
        float handset = moving ? ease((elapsed - 120) / 1280f) : 1;
        float center = getWidth() * .5f;
        float laptopWidth = w * .94f;
        float top = w * (.09f - .65f * (1 - lid));
        rect.set(center - laptopWidth / 2, top, center + laptopWidth / 2,
                top + laptopWidth * laptop.getHeight() / laptop.getWidth());
        paint.setAlpha(Math.round(lid * 255));
        canvas.drawBitmap(laptop, null, rect, paint);

        canvas.save();
        float offset = w * (-.05f + .81f * (1 - handset));
        rect.set(center - w * .22f, w * .34f + offset, center + w * .22f, w * 1.34f + offset);
        mask.rewind();
        mask.addRoundRect(rect, w * .085f, w * .085f, Path.Direction.CW);
        canvas.clipPath(mask);
        rect.set(center - w * .5f, offset, center + w * .5f, offset + w * 4 / 3);
        paint.setAlpha(Math.round(handset * 255));
        canvas.drawBitmap(phone, null, rect, paint);
        canvas.restore();
        canvas.drawRect(0, 0, getWidth(), getHeight(), fade);
        canvas.restoreToCount(layer);
        if (moving && elapsed < 1400) postInvalidateOnAnimation();
    }

    private static float ease(float t) {
        return 1f - (float) Math.pow(1 - Math.max(0, Math.min(1, t)), 3.5);
    }
}
