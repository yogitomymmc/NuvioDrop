package com.nuviodrop.sender;

import android.animation.ValueAnimator;
import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.accessibility.AccessibilityNodeInfo;
import android.widget.LinearLayout;
import android.widget.TextView;

final class Glass {
    static final int CYAN = 0xff27baff, WHITE = 0xfff8f8fb;
    enum Icon { FILES, PHOTO, FOLDER, SETTINGS, SEND, WIFI, BLE, COMPUTER, QR, TRASH, INFO, PLAY }

    static int dp(Context context, float value) {
        return Math.round(context.getResources().getDisplayMetrics().density * value);
    }

    static GradientDrawable surface(Context context, boolean blue) {
        GradientDrawable glass = new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                blue ? new int[]{0xf52c9cf9, 0xee0079e8, 0xe50a81e9}
                     : new int[]{0x48ffffff, 0x1af6f6ff, 0x27f1f1ff});
        glass.setCornerRadius(dp(context, 100));
        glass.setStroke(Math.max(1, dp(context, 1)), blue ? 0x8879c3ff : 0x51ffffff);
        return glass;
    }

    static View button(Context context, String text, Icon icon, boolean blue, Runnable action) {
        Control button = new Control(context, false);
        button.setGravity(Gravity.CENTER);
        button.setPadding(dp(context, 14), dp(context, 5), dp(context, 14), dp(context, 5));
        button.setMinimumHeight(dp(context, 46));
        button.setBackground(new RippleDrawable(ColorStateList.valueOf(0x27ffffff), surface(context, blue), null));
        if (icon != null) {
            LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(dp(context, 17), dp(context, 17));
            if (!text.isEmpty()) size.rightMargin = dp(context, 7);
            button.addView(new Glyph(context, icon, WHITE), size);
        }
        if (!text.isEmpty()) button.addView(caption(context, text, 15, WHITE));
        button.setOnClickListener(v -> action.run());
        button.setFocusable(true);
        return button;
    }

    static View tab(Context context, String text, Icon icon, boolean selected, Runnable action) {
        Control button = new Control(context, true);
        button.setOrientation(LinearLayout.VERTICAL);
        button.setGravity(Gravity.CENTER);
        button.setSelected(selected);
        int tint = selected ? CYAN : WHITE;
        if (selected) button.setBackground(surface(context, false));
        button.addView(new Glyph(context, icon, tint), new LinearLayout.LayoutParams(dp(context, 22), dp(context, 22)));
        LinearLayout.LayoutParams size = new LinearLayout.LayoutParams(-2, -2);
        size.topMargin = dp(context, 3);
        button.addView(caption(context, text, 11, tint), size);
        button.setOnClickListener(v -> action.run());
        button.setFocusable(true);
        return button;
    }

    private static TextView caption(Context context, String title, float size, int tint) {
        TextView text = new TextView(context);
        text.setText(title);
        text.setTextSize(size);
        text.setTextColor(tint);
        text.setIncludeFontPadding(false);
        text.setGravity(Gravity.CENTER);
        return text;
    }

    private static final class Control extends LinearLayout {
        final boolean tab;
        Control(Context context, boolean tab) { super(context); this.tab = tab; }
        @Override public CharSequence getAccessibilityClassName() { return "android.widget.Button"; }
        @Override public void onInitializeAccessibilityNodeInfo(AccessibilityNodeInfo info) {
            super.onInitializeAccessibilityNodeInfo(info);
            if (tab) info.setSelected(isSelected());
        }
        @Override public boolean onTouchEvent(MotionEvent event) {
            if (ValueAnimator.areAnimatorsEnabled() && isEnabled()) {
                if (event.getActionMasked() == MotionEvent.ACTION_DOWN) animate().scaleX(.96f).scaleY(.96f).setDuration(100).start();
                if (event.getActionMasked() == MotionEvent.ACTION_UP || event.getActionMasked() == MotionEvent.ACTION_CANCEL)
                    animate().scaleX(1).scaleY(1).setDuration(155).start();
            }
            return super.onTouchEvent(event);
        }
        @Override public void setEnabled(boolean enabled) {
            super.setEnabled(enabled);
            setAlpha(enabled ? 1f : .45f);
        }
    }

    static final class Glyph extends View {
        private final Icon icon;
        private final Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Path path = new Path();
        Glyph(Context context, Icon icon, int tint) {
            super(context);
            this.icon = icon;
            p.setColor(tint);
            p.setStrokeWidth(1.7f);
            p.setStrokeCap(Paint.Cap.ROUND);
            p.setStrokeJoin(Paint.Join.ROUND);
            p.setStyle(Paint.Style.STROKE);
            setImportantForAccessibility(IMPORTANT_FOR_ACCESSIBILITY_NO);
        }
        private void line(Canvas c, float... xy) {
            path.rewind();
            path.moveTo(xy[0], xy[1]);
            for (int i = 2; i < xy.length; i += 2) path.lineTo(xy[i], xy[i + 1]);
            c.drawPath(path,p);
        }
        @Override protected void onDraw(Canvas c) {
            c.save();
            c.scale(getWidth() / 24f, getHeight() / 24f);
            switch (icon) {
                case FILES:
                    c.drawRoundRect(5, 6, 22, 21, 3, 3, p);
                    line(c, 2, 17, 2, 6, 4, 3, 17, 3);
                    line(c, 6, 17, 11, 12, 14, 15, 17, 12, 21, 16);
                    c.drawCircle(17, 10, 1.15f, p);
                    break;
                case PHOTO:
                    c.drawRoundRect(2.5f, 4, 21.5f, 20, 3, 3, p);
                    line(c, 3, 17, 9, 11.5f, 13, 15, 16, 12, 21, 16);
                    c.drawCircle(16.5f, 8.5f, 1.35f, p);
                    break;
                case FOLDER:
                    line(c, 2, 19, 2, 6, 4, 4.5f, 9, 4.5f, 11.5f, 7, 20, 7, 22, 9, 22, 18, 20, 20, 4, 20, 2, 19);
                    break;
                case SETTINGS:
                    path.rewind();
                    for (int i = 0; i < 32; i++) {
                        double a = i * Math.PI / 16;
                        float radius = i % 4 < 2 ? 10 : 8.25f;
                        float x = 12 + radius * (float) Math.cos(a), y = 12 + radius * (float) Math.sin(a);
                        if (i == 0) path.moveTo(x,y); else path.lineTo(x,y);
                    }
                    path.close();
                    c.drawPath(path,p);
                    c.drawCircle(12,12,3.8f,p);
                    break;
                case SEND:
                    c.drawCircle(12,12,9.3f,p);
                    line(c, 8.6f,11.1f, 12,7.4f, 15.4f,11.1f);
                    line(c, 12,7.7f,12,16.9f);
                    break;
                case WIFI:
                    for (int i = 0; i < 3; i++) {
                        float r = 5 + i * 3.6f;
                        c.drawArc(new RectF(12-r,19-r,12+r,19+r), 224, 92, false,p);
                    }
                    c.drawCircle(12,19,0.65f,p);
                    break;
                case BLE:
                    line(c, 7,7, 17,16, 12,21, 12,3, 17,8,7,17);
                    break;
                case COMPUTER:
                    c.drawRoundRect(2, 3, 22, 17, 1.8f, 1.8f,p);
                    line(c, 12,17,12,21);
                    line(c, 8,21,16,21);
                    break;
                case QR:
                    for (int i = 0; i < 3; i++) {
                        float x = i == 1 ? 15 : 3, y = i == 2 ? 15 : 3;
                        c.drawRect(x,y,x+6,y+6,p);
                    }
                    line(c, 15,21,15,16,19,16,19,19,21,19,21,15);
                    break;
                case TRASH:
                    line(c, 4,6,20,6); line(c,9,6,9,3,15,3,15,6);
                    line(c, 6,7,7.5f,21,16.5f,21,18,7); line(c,10,9,10.6f,17); line(c,14,9,13.4f,17);
                    break;
                case PLAY:
                    c.drawCircle(12,12,9.3f,p);
                    line(c, 10,8,16,12,10,16,10,8);
                    break;
                default:
                    c.drawCircle(12,12,9.3f,p);
                    line(c, 12,11,12,16.5f); c.drawCircle(12,7.7f,.45f,p);
            }
            c.restore();
        }
    }
}
