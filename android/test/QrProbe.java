package com.nuviodrop.sender;

import com.google.zxing.BarcodeFormat;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.common.BitMatrix;
import com.google.zxing.qrcode.QRCodeWriter;

/** Exercise the decoder with the same NV21 luminance layout as the camera. */
public final class QrProbe {
    public static void main(String[] args) throws Exception {
        String pin = Wire.digest("receiver"), key = Wire.digest("backup");
        String raw = "{\"name\":\"Windows PC\",\"url\":\"https://192.168.31.6:14325\",\"pin\":\""
                + pin + "\",\"key\":\"" + key + "\",\"nearby\":true}";
        int width = 640, height = 480;
        BitMatrix code = new QRCodeWriter().encode(raw, BarcodeFormat.QR_CODE, 304, 304);
        byte[] frame = new byte[width * height * 3 / 2];
        java.util.Arrays.fill(frame, (byte) 235);
        for (int y = 0; y < code.getHeight(); y++) {
            for (int x = 0; x < code.getWidth(); x++) {
                if (code.get(x, y)) frame[(y + 85) * width + x + 170] = 18;
            }
        }
        BackupQr scanned = BackupQr.parse(BackupQr.decode(
                new PlanarYUVLuminanceSource(frame, width, height, 0, 0, width, height, false)));
        if (!scanned.peer.pin.equals(pin) || !scanned.key.equals(key) || !scanned.peer.nearby)
            throw new AssertionError("Windows QR did not survive camera decode");
        if (BackupQr.parse(raw.replace("\"nearby\":true", "\"nearby\":false")).peer.nearby)
            throw new AssertionError("Wi-Fi-only receiver advertised nearby");
        try {
            BackupQr.parse(raw.replace("192.168.31.6", "example.com"));
            throw new AssertionError("Non-LAN QR was accepted");
        } catch (IllegalArgumentException expected) {}
        System.out.println("QR camera buffer, receiver capabilities, and private address validation OK");
    }
}
