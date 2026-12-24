package com.nuviodrop.sender;

import android.content.ContentResolver;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.net.Uri;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.LuminanceSource;
import com.google.zxing.RGBLuminanceSource;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import org.json.JSONObject;

import java.io.IOException;
import java.io.InputStream;
import java.net.URI;
import java.util.EnumMap;

final class BackupQr {
    final Wire.Peer peer;
    final String key;

    private BackupQr(Wire.Peer peer, String key) {
        this.peer = peer;
        this.key = key;
    }

    static BackupQr parse(String decoded) throws Exception {
        if (decoded == null || decoded.length() > 1500) throw new IOException("Ожидался QR-код NuvioDrop.");
        JSONObject payload = new JSONObject(decoded);
        URI url = new URI(payload.getString("url"));
        String ip = url.getHost();
        int port = url.getPort();
        if (!url.toString().equals("https://" + ip + ":" + port)) throw new IOException("Неверный адрес в QR-коде.");
        String key = payload.getString("key");
        if (!Wire.validKey(key)) throw new IOException("Неверный ключ в QR-коде.");
        return new BackupQr(new Wire.Peer(payload.getString("name"), ip, port, payload.getString("pin"),
                payload.optBoolean("nearby", true)), key);
    }

    static String decode(LuminanceSource luminance) throws com.google.zxing.ReaderException {
        BinaryBitmap image = new BinaryBitmap(new HybridBinarizer(luminance));
        EnumMap<DecodeHintType, Object> hints = new EnumMap<>(DecodeHintType.class);
        hints.put(DecodeHintType.TRY_HARDER, Boolean.TRUE);
        return new QRCodeReader().decode(image, hints).getText();
    }

    static BackupQr read(ContentResolver resolver, Uri uri) throws Exception {
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inJustDecodeBounds = true;
        try (InputStream input = resolver.openInputStream(uri)) {
            BitmapFactory.decodeStream(input, null, options);
        }
        if (options.outWidth < 1 || options.outHeight < 1) throw new IOException("Изображение не открылось.");
        options.inSampleSize = 1;
        while (Math.max(options.outWidth, options.outHeight) / options.inSampleSize > 1800) options.inSampleSize *= 2;
        options.inJustDecodeBounds = false;
        Bitmap photo;
        try (InputStream input = resolver.openInputStream(uri)) {
            photo = BitmapFactory.decodeStream(input, null, options);
        }
        if (photo == null) throw new IOException("Изображение не открылось.");
        try {
            int width = photo.getWidth(), height = photo.getHeight();
            int[] pixels = new int[width * height];
            photo.getPixels(pixels, 0, width, 0, 0, width, height);
            return parse(decode(new RGBLuminanceSource(width, height, pixels)));
        } finally {
            photo.recycle();
        }
    }
}
