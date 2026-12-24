package com.nuviodrop.sender;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.DocumentsContract;
import android.provider.MediaStore;
import android.webkit.MimeTypeMap;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;

final class Incoming {
    static final class Entry {
        final String name, hash;
        final long size;

        Entry(JSONObject json) throws JSONException, IOException {
            String original = json.getString("name");
            size = json.getLong("size");
            hash = json.getString("hash").toUpperCase(Locale.ROOT);
            name = original.replace('/', '_').replace('\\', '_').replaceAll("\\p{Cntrl}", "_").trim();
            if (name.isEmpty() || name.equals(".") || name.equals("..") || name.length() > 255 ||
                    size < 0 || size > Wire.FILE_LIMIT || !Wire.validKey(hash)) {
                throw new IOException("The computer sent an invalid file description.");
            }
        }

        String mime() {
            String type = MimeTypeMap.getSingleton().getMimeTypeFromExtension(Wire.ext(name).toLowerCase(Locale.ROOT));
            return type == null ? "application/octet-stream" : type;
        }
    }

    static final class Offer {
        final String id;
        final long total;
        final List<Entry> files;

        Offer(JSONObject json) throws JSONException, IOException {
            id = json.getString("id");
            JSONArray entries = json.getJSONArray("files");
            if (!id.matches("[0-9a-fA-F]{32}") || entries.length() < 1 || entries.length() > 500) {
                throw new IOException("The computer sent an invalid batch.");
            }
            files = new ArrayList<>(entries.length());
            long bytes = 0;
            for (int i = 0; i < entries.length(); i++) {
                Entry entry = new Entry(entries.getJSONObject(i));
                bytes += entry.size;
                files.add(entry);
            }
            total = bytes;
        }

        String path() { return "/pull/" + id; }
    }

    static void save(Context context, Uri directory, Wire wire, String path, String key, Entry entry,
                     Wire.Operation operation, Wire.Progress progress) throws IOException {
        ContentResolver resolver = context.getContentResolver();
        if (Build.VERSION.SDK_INT >= 29) {
            ContentValues values = new ContentValues();
            values.put(MediaStore.Downloads.DISPLAY_NAME, entry.name);
            values.put(MediaStore.Downloads.MIME_TYPE, entry.mime());
            values.put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/NuvioDrop");
            values.put(MediaStore.Downloads.IS_PENDING, 1);
            Uri item = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
            if (item == null) throw new IOException("Could not create a file in Downloads.");
            boolean committed = false;
            try {
                try (OutputStream output = resolver.openOutputStream(item, "w")) {
                    if (output == null) throw new IOException("Could not write to Downloads.");
                    wire.download(path, key, entry.size, entry.hash, output, operation, progress);
                }
                operation.check();
                ContentValues ready = new ContentValues();
                ready.put(MediaStore.Downloads.IS_PENDING, 0);
                if (resolver.update(item, ready, null, null) != 1) throw new IOException("Could not publish the downloaded file.");
                committed = true;
            } finally {
                if (!committed) resolver.delete(item, null, null);
            }
            return;
        }

        if (directory == null) throw new IOException("Choose a destination folder.");
        File staged = File.createTempFile("incoming-", ".part", context.getCacheDir());
        Uri destination = null;
        boolean committed = false;
        try {
            try (OutputStream out = new FileOutputStream(staged)) {
                wire.download(path, key, entry.size, entry.hash, out, operation, progress);
            }
            operation.check();
            Uri folder = DocumentsContract.buildDocumentUriUsingTree(directory, DocumentsContract.getTreeDocumentId(directory));
            destination = DocumentsContract.createDocument(resolver, folder, entry.mime(), entry.name);
            if (destination == null) throw new IOException("Could not create a file in the selected folder.");
            try (FileInputStream in = new FileInputStream(staged); OutputStream out = resolver.openOutputStream(destination, "w")) {
                if (out == null) throw new IOException("Could not write to the selected folder.");
                byte[] buffer = new byte[Wire.BUFFER];
                int count;
                while ((count = in.read(buffer)) != -1) {
                    operation.check();
                    out.write(buffer, 0, count);
                }
            }
            committed = true;
        } finally {
            staged.delete();
            if (!committed && destination != null) DocumentsContract.deleteDocument(resolver, destination);
        }
    }
}
