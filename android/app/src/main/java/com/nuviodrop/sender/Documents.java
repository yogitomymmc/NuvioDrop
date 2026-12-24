package com.nuviodrop.sender;

import android.content.ContentResolver;
import android.database.Cursor;
import android.net.Uri;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.security.MessageDigest;

final class Documents {
    final Uri uri;
    final String name, ext;
    final long size;

    private Documents(Uri uri, String name, String ext, long size) {
        this.uri = uri;
        this.name = name;
        this.ext = ext;
        this.size = size;
    }

    static Documents selected(ContentResolver resolver, Uri uri) {
        if (uri == null || !ContentResolver.SCHEME_CONTENT.equals(uri.getScheme())) return null;
        String name = null;
        long length = -1;
        try (Cursor cursor = resolver.query(uri, new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE},
                null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                int nameColumn = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                int sizeColumn = cursor.getColumnIndex(OpenableColumns.SIZE);
                if (nameColumn >= 0) name = cursor.getString(nameColumn);
                if (sizeColumn >= 0 && !cursor.isNull(sizeColumn)) length = cursor.getLong(sizeColumn);
            }
        } catch (RuntimeException error) {
            return null;
        }
        if (name == null || length == 0 || length > Wire.FILE_LIMIT) return null;
        String ext = Wire.ext(name);
        return new Documents(uri, name, ext, length);
    }

    Wire.StagedFile stage(ContentResolver resolver, File folder, int index, Wire.Operation operation) throws IOException {
        File path = new File(folder, index + ".part");
        long count = 0;
        MessageDigest hash = Wire.sha256();
        try (InputStream input = resolver.openInputStream(uri); FileOutputStream output = new FileOutputStream(path)) {
            if (input == null) throw new IOException("Не удалось открыть «" + name + "».");
            byte[] buffer = new byte[Wire.BUFFER];
            int n;
            while ((n = input.read(buffer)) != -1) {
                operation.check();
                count += n;
                if (count > Wire.FILE_LIMIT) throw new IOException("Файл больше 64 ГиБ.");
                output.write(buffer, 0, n);
                hash.update(buffer, 0, n);
            }
        }
        if (count == 0) throw new IOException("Файл «" + name + "» пуст.");
        String sentName = name.length() <= 255 ? name :
                "NuvioDrop_" + (index + 1) + (ext.isEmpty() ? "" : "." + ext);
        return new Wire.StagedFile(path, sentName, ext, Wire.hex(hash.digest()), count);
    }
}
