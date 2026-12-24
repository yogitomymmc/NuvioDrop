package com.nuviodrop.sender;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.Collection;
import java.util.List;
import java.util.Locale;
import java.util.UUID;

import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

final class Wire {
    static final int BUFFER = 128 * 1024;
    static final long FILE_LIMIT = 64L << 30;
    static final long INTRO_MS = 4800;
    private static final char[] HEX = "0123456789ABCDEF".toCharArray();

    static final class Peer {
        final String name, ip, pin;
        final int port;
        final boolean nearby;

        Peer(String name, String ip, int port, String pin, boolean nearby) {
            if (name == null || name.trim().isEmpty() || name.length() > 63 ||
                    !privateIp(ip) || port < 1 || port > 65535 || !validKey(pin)) {
                throw new IllegalArgumentException("Неверные данные компьютера");
            }
            this.name = name;
            this.ip = ip;
            this.port = port;
            this.pin = pin.toUpperCase(Locale.ROOT);
            this.nearby = nearby;
        }

        String identity() { return name + "|" + pin; }
    }

    static final class StagedFile {
        final File file;
        final String name, ext, hash;
        final long size;

        StagedFile(File file, String name, String ext, String hash, long size) {
            this.file = file;
            this.name = name;
            this.ext = ext;
            this.hash = hash;
            this.size = size;
        }

        JSONObject manifestEntry() throws JSONException {
            return new JSONObject().put("name", name).put("ext", ext).put("hash", hash).put("size", size);
        }
    }

    static final class Pairing {
        final String key, verifier, code;

        Pairing(Peer peer) {
            key = secret();
            verifier = digest(key);
            String codeHash = digest("NuvioDrop/1|" + peer.pin + "|" + verifier);
            code = codeHash.substring(0, 4) + " " + codeHash.substring(4, 8) + " " + codeHash.substring(8, 12);
        }
    }

    interface Progress { void bytes(long count); }
    interface Connector { HttpsURLConnection connect(URL url) throws IOException; }

    static final class Operation {
        private boolean cancelled;
        private HttpURLConnection request;

        synchronized void attach(HttpURLConnection connection) throws IOException {
            check();
            request = connection;
        }

        synchronized void detach(HttpURLConnection connection) {
            if (request == connection) request = null;
        }

        synchronized boolean cancelled() { return cancelled; }

        void cancel() {
            HttpURLConnection current;
            synchronized (this) {
                cancelled = true;
                current = request;
            }
            if (current != null) current.disconnect();
        }

        synchronized void check() throws IOException {
            if (cancelled || Thread.currentThread().isInterrupted()) throw new IOException("Операция отменена");
        }
    }

    private final Peer peer;
    private final SSLSocketFactory tls;
    private final Connector connect;

    Wire(Peer peer) throws GeneralSecurityException {
        this(peer, url -> (HttpsURLConnection) url.openConnection(Proxy.NO_PROXY));
    }

    Wire(Peer peer, Connector connect) throws GeneralSecurityException {
        this.peer = peer;
        this.connect = connect;
        SSLContext context = SSLContext.getInstance("TLS");
        context.init(null, new TrustManager[]{new X509TrustManager() {
            @Override public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                throw new CertificateException("Client authentication is unavailable");
            }

            @Override public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                if (chain == null || chain.length == 0) throw new CertificateException("Missing certificate");
                X509Certificate leaf = chain[0];
                leaf.checkValidity();
                if (!MessageDigest.isEqual(sha256().digest(leaf.getEncoded()), unhex(peer.pin))) {
                    throw new CertificateException("Unexpected certificate fingerprint");
                }
                Collection<List<?>> names = leaf.getSubjectAlternativeNames();
                if (names != null) {
                    for (List<?> name : names) {
                        if (name.size() >= 2 && Integer.valueOf(7).equals(name.get(0)) && peer.ip.equals(name.get(1))) return;
                    }
                }
                throw new CertificateException("Certificate IP address does not match");
            }

            @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
        }}, new SecureRandom());
        tls = context.getSocketFactory();
    }

    void pair(Pairing pairing, Operation operation) throws IOException, JSONException {
        request("POST", "/pair", null, new JSONObject().put("verifier", pairing.verifier), null, operation, null, 70_000);
    }

    String offer(List<StagedFile> files, UUID beacon, boolean manual, String key, Operation operation)
            throws IOException, JSONException {
        JSONArray entries = new JSONArray();
        for (StagedFile file : files) entries.put(file.manifestEntry());
        JSONObject manifest = new JSONObject().put("files", entries).put("beacon", beacon.toString())
                .put("manual", manual).put("platform", "android");
        String token = request("POST", "/offer", key, manifest, null, operation, null, 100_000).getString("token");
        if (!validKey(token)) throw new IOException("Компьютер вернул неверный токен");
        return token;
    }

    int upload(int index, String token, StagedFile file, Operation operation, Progress progress)
            throws IOException, JSONException {
        return request("PUT", "/files/" + index, token, null, file, operation, progress, 100_000).getInt("saved");
    }

    int saved(String token, Operation operation) throws IOException, JSONException {
        return request("GET", "/status", token, null, null, operation, null, 8_000).getInt("saved");
    }

    void cancel(String token) {
        try {
            request("DELETE", "/session", token, null, null, new Operation(), null, 5_000);
        } catch (IOException | JSONException ignored) {
            // The receiver also has a timeout for interrupted uploads.
        }
    }

    JSONObject pull(String method, String path, String key, JSONObject data, Operation operation)
            throws IOException, JSONException {
        return request(method, path, key, data, null, operation, null, 8_000);
    }

    void download(String path, String key, long length, String expectedHash, OutputStream output, Operation operation,
                  Progress progress) throws IOException {
        operation.check();
        HttpsURLConnection connection = connect.connect(new URL("https", peer.ip, peer.port, path));
        try {
            configure(connection, operation, "GET", key, 30_000);
            int status = connection.getResponseCode();
            if (status != 200) throw new ReplyError(status, path);
            if (connection.getHeaderFieldLong("Content-Length", -1) != length)
                throw new IOException("The file size changed.");
            MessageDigest hash = sha256();
            long count = 0, lastReport = 0;
            try (InputStream input = connection.getInputStream()) {
                byte[] buffer = new byte[BUFFER];
                int n;
                while ((n = input.read(buffer)) != -1) {
                    operation.check();
                    count += n;
                    if (count > length) throw new IOException("The file size changed.");
                    hash.update(buffer, 0, n);
                    output.write(buffer, 0, n);
                    long now = System.nanoTime();
                    if (count == length || now - lastReport >= 120_000_000L) {
                        progress.bytes(count);
                        lastReport = now;
                    }
                }
            }
            if (count != length || !MessageDigest.isEqual(hash.digest(), unhex(expectedHash)))
                throw new IOException("The file checksum did not match.");
        } finally {
            operation.detach(connection);
            connection.disconnect();
        }
    }

    private void configure(HttpsURLConnection connection, Operation operation, String method, String key, int timeout)
            throws IOException {
        operation.attach(connection);
        connection.setSSLSocketFactory(tls);
        // The trust manager also checked the exact IP SAN of the pinned leaf.
        connection.setHostnameVerifier((host, session) -> peer.ip.equals(host));
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(8_000);
        connection.setReadTimeout(timeout);
        connection.setUseCaches(false);
        connection.setRequestMethod(method);
        if (key != null) connection.setRequestProperty("Authorization", "Bearer " + key);
    }

    private JSONObject request(String method, String path, String key, JSONObject data, StagedFile upload,
                               Operation operation, Progress progress, int timeout) throws IOException, JSONException {
        operation.check();
        URL url = new URL("https", peer.ip, peer.port, path);
        HttpsURLConnection connection = connect.connect(url);
        try {
            configure(connection, operation, method, key, timeout);
            if (data != null) {
                byte[] json = data.toString().getBytes(StandardCharsets.UTF_8);
                connection.setRequestProperty("Content-Type", "application/json");
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(json.length);
                try (OutputStream output = connection.getOutputStream()) { output.write(json); }
            } else if (upload != null) {
                connection.setRequestProperty("Content-Type", "application/octet-stream");
                connection.setDoOutput(true);
                connection.setFixedLengthStreamingMode(upload.size);
                try (InputStream input = new FileInputStream(upload.file); OutputStream output = connection.getOutputStream()) {
                    byte[] buffer = new byte[BUFFER];
                    long sent = 0, lastReport = 0;
                    int count;
                    while ((count = input.read(buffer)) != -1) {
                        operation.check();
                        output.write(buffer, 0, count);
                        sent += count;
                        long now = System.nanoTime();
                        if (progress != null && (now - lastReport >= 120_000_000L || sent == upload.size)) {
                            progress.bytes(sent);
                            lastReport = now;
                        }
                    }
                }
            }
            int status = connection.getResponseCode();
            if (status != 200) throw new ReplyError(status, path);
            try (InputStream input = connection.getInputStream()) {
                ByteArrayOutputStream output = new ByteArrayOutputStream();
                byte[] buffer = new byte[1024];
                int count;
                while ((count = input.read(buffer)) != -1) {
                    int limit = path.equals("/pull/open") ? 1_048_576 : 16_384;
                    if (output.size() + count > limit) throw new IOException("Ответ компьютера слишком большой");
                    output.write(buffer, 0, count);
                }
                if (output.size() == 0) return new JSONObject();
                return new JSONObject(new String(output.toByteArray(), StandardCharsets.UTF_8));
            }
        } finally {
            operation.detach(connection);
            connection.disconnect();
        }
    }

    static final class ReplyError extends IOException {
        final int status;
        ReplyError(int status, String path) {
            super(message(status, path));
            this.status = status;
        }
        private static String message(int status, String path) {
            switch (status) {
                case 400: return "Проверь форматы файлов и версию приёмника.";
                case 401: return "Сопряжение устарело. Забудь компьютер и выполни сопряжение снова.";
                case 403: return path.equals("/pair") ? "Компьютер не подтвердил код."
                        : "Компьютер отклонил запрос или не увидел сигнал BLE. Можно выбрать Wi-Fi.";
                case 409: return "Компьютер занят или передача отменена.";
                case 412: return "Для отправки поблизости сначала сопряги телефон с компьютером по коду.";
                case 422: return "Компьютер отклонил формат или контрольную сумму файла.";
                case 429: return "Подожди несколько секунд перед повторным сопряжением.";
                case 503: return "Компьютер не может сканировать BLE. Проверь Bluetooth на Windows или выбери отправку по Wi-Fi.";
                case 507: return "Проверь свободное место и папку сохранения на компьютере.";
                default: return "Компьютер вернул ошибку HTTP " + status + ".";
            }
        }
    }

    static MessageDigest sha256() {
        try { return MessageDigest.getInstance("SHA-256"); }
        catch (GeneralSecurityException impossible) { throw new IllegalStateException(impossible); }
    }

    static String digest(String text) { return hex(sha256().digest(text.getBytes(StandardCharsets.UTF_8))); }

    static String secret() {
        byte[] bytes = new byte[32];
        new SecureRandom().nextBytes(bytes);
        return hex(bytes);
    }

    static String hex(byte[] bytes) {
        char[] result = new char[bytes.length * 2];
        for (int i = 0; i < bytes.length; i++) {
            int b = bytes[i] & 255;
            result[i * 2] = HEX[b >>> 4];
            result[i * 2 + 1] = HEX[b & 15];
        }
        return new String(result);
    }

    static boolean validKey(String text) { return text != null && text.matches("[A-Fa-f0-9]{64}"); }

    private static byte[] unhex(String text) {
        byte[] bytes = new byte[text.length() / 2];
        for (int i = 0; i < bytes.length; i++) bytes[i] = (byte) Integer.parseInt(text.substring(2 * i, 2 * i + 2), 16);
        return bytes;
    }

    static boolean privateIp(String ip) {
        if (ip == null) return false;
        String[] parts = ip.split("\\.", -1);
        if (parts.length != 4) return false;
        int[] numbers = new int[4];
        for (int i = 0; i < 4; i++) {
            if (!parts[i].matches("0|[1-9][0-9]{0,2}")) return false;
            numbers[i] = Integer.parseInt(parts[i]);
            if (numbers[i] > 255) return false;
        }
        return numbers[0] == 10 || (numbers[0] == 192 && numbers[1] == 168) ||
                (numbers[0] == 172 && numbers[1] >= 16 && numbers[1] <= 31);
    }

    static String ext(String name) {
        int dot = name.lastIndexOf('.');
        if (dot <= 0 || dot == name.length() - 1) return "";
        String extension = name.substring(dot + 1).toLowerCase(Locale.ROOT);
        return extension.matches("[a-z0-9_-]{1,32}") ? extension : "bin";
    }
}
