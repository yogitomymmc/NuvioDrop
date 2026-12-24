package com.nuviodrop.sender;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.ImageFormat;
import android.graphics.Insets;
import android.graphics.Matrix;
import android.graphics.SurfaceTexture;
import android.graphics.drawable.GradientDrawable;
import android.hardware.Camera;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.view.View;
import android.view.WindowInsets;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;

import java.io.IOException;
import java.util.List;

// Camera1's buffered NV21 preview provides a working frame stream on Android 8+
// without bringing in a second camera stack. All camera operations use one thread.
@SuppressWarnings("deprecation")
public final class QrScanActivity extends Activity implements TextureView.SurfaceTextureListener {
    static final String PAYLOAD = "nuviodrop.qr";
    static final String PHOTO = "nuviodrop.photo";
    private static final int CAMERA_PERMISSION = 1;
    private HandlerThread thread;
    private Handler cameraQueue;
    private Camera camera;
    private TextureView preview;
    private TextView hint;
    private volatile int generation;
    private boolean visible, requested, delivering;
    private long nextDecode;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        thread = new HandlerThread("NuvioDrop QR camera");
        thread.start();
        cameraQueue = new Handler(thread.getLooper());
        requested = state != null && state.getBoolean("requested");

        LinearLayout shell = new LinearLayout(this);
        shell.setOrientation(LinearLayout.VERTICAL);
        shell.setBackgroundColor(0xff17171a);
        shell.setOnApplyWindowInsetsListener((view, insets) -> {
            if (Build.VERSION.SDK_INT >= 30) {
                Insets area = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
                view.setPadding(area.left + dp(24), area.top + dp(16), area.right + dp(24), area.bottom + dp(16));
            } else {
                view.setPadding(insets.getSystemWindowInsetLeft() + dp(24), insets.getSystemWindowInsetTop() + dp(16),
                        insets.getSystemWindowInsetRight() + dp(24), insets.getSystemWindowInsetBottom() + dp(16));
            }
            return insets;
        });
        TextView title = new TextView(this);
        title.setText("Scan the QR code on your PC");
        title.setTextColor(Glass.WHITE);
        title.setTextSize(25);
        title.setTypeface(title.getTypeface(), android.graphics.Typeface.BOLD);
        shell.addView(title);
        hint = new TextView(this);
        hint.setTextColor(0xffb5b5bc);
        hint.setTextSize(14);
        hint.setText("Open the backup QR in NuvioDrop on Windows or Mac.");
        add(shell, hint, 10);

        FrameLayout cameraView = new FrameLayout(this);
        cameraView.setBackgroundColor(0xff050505);
        preview = new TextureView(this);
        preview.setSurfaceTextureListener(this);
        preview.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        cameraView.addView(preview, new FrameLayout.LayoutParams(-1, -1));
        View guide = new View(this);
        GradientDrawable border = new GradientDrawable();
        border.setCornerRadius(dp(24));
        border.setColor(0x00000000);
        border.setStroke(dp(2), 0xdbc9e7ff);
        guide.setBackground(border);
        FrameLayout.LayoutParams mark = new FrameLayout.LayoutParams(dp(204), dp(204), Gravity.CENTER);
        cameraView.addView(guide, mark);
        LinearLayout.LayoutParams viewport = new LinearLayout.LayoutParams(-1, 0, 1);
        viewport.topMargin = dp(18);
        shell.addView(cameraView, viewport);
        add(shell, Glass.button(this, "Choose QR from photo", Glass.Icon.PHOTO, false, () -> {
            setResult(RESULT_OK, new Intent().putExtra(PHOTO, true));
            finish();
        }), 13);
        add(shell, Glass.button(this, "Cancel", null, true, this::finish), 9);
        setContentView(shell);
    }

    @Override protected void onResume() {
        super.onResume();
        visible = true;
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) startCamera();
        else if (!requested) {
            requested = true;
            requestPermissions(new String[]{Manifest.permission.CAMERA}, CAMERA_PERMISSION);
        } else permissionHint();
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        state.putBoolean("requested", requested);
        super.onSaveInstanceState(state);
    }

    @Override protected void onPause() {
        visible = false;
        stopCamera();
        super.onPause();
    }

    @Override protected void onDestroy() {
        stopCamera();
        thread.quitSafely();
        super.onDestroy();
    }

    @Override public void onRequestPermissionsResult(int code, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(code, permissions, results);
        if (code != CAMERA_PERMISSION) return;
        if (results.length == 1 && results[0] == PackageManager.PERMISSION_GRANTED) startCamera();
        else permissionHint();
    }

    private void permissionHint() {
        hint.setText("Allow camera access in Android Settings, or choose a photo of the QR code.");
    }

    @Override public void onSurfaceTextureAvailable(SurfaceTexture texture, int width, int height) { startCamera(); }
    @Override public void onSurfaceTextureSizeChanged(SurfaceTexture texture, int width, int height) {
        stopCamera();
        startCamera();
    }
    @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture texture) { stopCamera(); return true; }
    @Override public void onSurfaceTextureUpdated(SurfaceTexture texture) {}

    private void startCamera() {
        if (!visible || delivering || !preview.isAvailable() ||
                checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) return;
        SurfaceTexture texture = preview.getSurfaceTexture();
        int ticket = generation;
        int rotate = getWindowManager().getDefaultDisplay().getRotation();
        cameraQueue.post(() -> openCamera(texture, ticket, rotate));
    }

    private void stopCamera() {
        generation++;
        if (cameraQueue != null) cameraQueue.post(this::release);
    }

    private void openCamera(SurfaceTexture texture, int ticket, int rotate) {
        if (ticket != generation || camera != null || texture == null) return;
        try {
            Camera.CameraInfo info = new Camera.CameraInfo();
            int count = Camera.getNumberOfCameras();
            if (count < 1) throw new IOException();
            int id = 0;
            for (int i = 0; i < count; i++) {
                Camera.getCameraInfo(i, info);
                if (info.facing == Camera.CameraInfo.CAMERA_FACING_BACK) { id = i; break; }
            }
            Camera.getCameraInfo(id, info);
            Camera opened = Camera.open(id);
            camera = opened;
            Camera.Parameters params = opened.getParameters();
            List<Integer> formats = params.getSupportedPreviewFormats();
            if (formats == null || !formats.contains(ImageFormat.NV21)) throw new IOException();
            Camera.Size size = params.getPreviewSize();
            int best = Integer.MAX_VALUE;
            for (Camera.Size candidate : params.getSupportedPreviewSizes()) {
                int distance = Math.abs(candidate.width * candidate.height - 960 * 720);
                if (distance < best) { size = candidate; best = distance; }
            }
            params.setPreviewSize(size.width, size.height);
            params.setPreviewFormat(ImageFormat.NV21);
            List<String> focus = params.getSupportedFocusModes();
            if (focus != null && focus.contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE))
                params.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE);
            else if (focus != null && focus.contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO))
                params.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO);
            opened.setParameters(params);
            size = opened.getParameters().getPreviewSize();

            int degrees = rotate == Surface.ROTATION_90 ? 90 : rotate == Surface.ROTATION_180 ? 180
                    : rotate == Surface.ROTATION_270 ? 270 : 0;
            int orientation = info.facing == Camera.CameraInfo.CAMERA_FACING_FRONT
                    ? (360 - (info.orientation + degrees) % 360) % 360 : (info.orientation - degrees + 360) % 360;
            opened.setDisplayOrientation(orientation);
            int width = size.width, height = size.height;
            texture.setDefaultBufferSize(width, height);
            opened.setPreviewTexture(texture);
            runOnUiThread(() -> fitPreview(width, height, orientation, ticket));
            opened.addCallbackBuffer(new byte[width * height * 3 / 2]);
            opened.addCallbackBuffer(new byte[width * height * 3 / 2]);
            nextDecode = 0;
            opened.setPreviewCallbackWithBuffer((frame, source) -> decode(frame, source, width, height, ticket));
            opened.startPreview();
            if (Camera.Parameters.FOCUS_MODE_AUTO.equals(params.getFocusMode())) {
                try { opened.autoFocus(null); } catch (RuntimeException ignored) {}
            }
        } catch (IOException | RuntimeException error) {
            release();
            runOnUiThread(() -> {
                if (visible && ticket == generation) hint.setText("The camera is unavailable. You can choose a QR photo.");
            });
        }
    }

    private void fitPreview(int width, int height, int orientation, int ticket) {
        if (!visible || ticket != generation || preview.getWidth() == 0 || preview.getHeight() == 0) return;
        float w = orientation % 180 == 0 ? width : height, h = orientation % 180 == 0 ? height : width;
        float viewW = preview.getWidth(), viewH = preview.getHeight();
        float scale = Math.max(viewW / w, viewH / h);
        Matrix matrix = new Matrix();
        matrix.setScale(w * scale / viewW, h * scale / viewH, viewW / 2, viewH / 2);
        preview.setTransform(matrix);
    }

    private void decode(byte[] frame, Camera source, int width, int height, int ticket) {
        if (ticket != generation || camera != source || frame == null) return;
        boolean accepted = false;
        try {
            long now = SystemClock.elapsedRealtime();
            if (now < nextDecode) return;
            nextDecode = now + 140;
            String raw = BackupQr.decode(new PlanarYUVLuminanceSource(frame, width, height, 0, 0, width, height, false));
            BackupQr.parse(raw);
            accepted = true;
            release();
            runOnUiThread(() -> {
                if (!visible || delivering || ticket != generation) return;
                delivering = true;
                setResult(RESULT_OK, new Intent().putExtra(PAYLOAD, raw));
                finish();
            });
        } catch (ReaderException ignored) {
            // Most frames will not contain a readable code yet.
        } catch (Exception invalidQr) {
            runOnUiThread(() -> {
                if (visible && ticket == generation) hint.setText("Aim at the QR code shown by NuvioDrop.");
            });
        } finally {
            if (!accepted && camera == source && ticket == generation) source.addCallbackBuffer(frame);
        }
    }

    private void release() {
        Camera old = camera;
        camera = null;
        if (old != null) {
            try { old.setPreviewCallbackWithBuffer(null); old.stopPreview(); }
            catch (RuntimeException ignored) {}
            finally { old.release(); }
        }
    }

    private void add(LinearLayout layout, View view, int top) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(-1, -2);
        params.topMargin = dp(top);
        layout.addView(view, params);
    }

    private int dp(float value) { return Glass.dp(this, value); }
}
