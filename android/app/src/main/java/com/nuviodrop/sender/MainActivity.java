package com.nuviodrop.sender;

import android.Manifest;
import android.animation.ValueAnimator;
import android.app.Activity;
import android.app.AlertDialog;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.bluetooth.BluetoothManager;
import android.content.ClipData;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.res.ColorStateList;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Insets;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.provider.MediaStore;
import android.text.TextUtils;
import android.os.Build;
import android.os.Bundle;
import android.os.SystemClock;
import android.text.format.Formatter;
import android.view.Gravity;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.MediaController;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.VideoView;

import org.json.JSONObject;

import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.net.SocketTimeoutException;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

import javax.net.ssl.SSLHandshakeException;

public final class MainActivity extends Activity implements Lan.Listener {
    private static final int PICK_FILES = 101, PICK_QR = 102, BLE_PERMISSION = 103, PICK_PHOTOS = 104, CHECK_BLE = 105;
    private static final int NOTIFY_PERMISSION = 106;
    private static final int SCAN_QR = 107;
    private static final int INBOX_FOLDER = 108;
    private static final int BACKGROUND = 0xff212121;
    private static final int TEXT = Glass.WHITE, MUTED = 0xffaaaaaf, ACCENT = Glass.CYAN;
    private enum Page { HOME, SETTINGS, COMPUTERS, DEVICE, REVIEW, PREVIEW, RESULT, INBOX_RESULT }
    private enum Work { IMPORT, QR, PAIR, TRANSFER, DEMO, RECEIVE }
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final Map<String, Wire.Peer> discovered = new LinkedHashMap<>();
    private final List<Documents> files = new ArrayList<>();
    private final Map<String, String> remembered = new LinkedHashMap<>();
    private final Map<String, Boolean> loaded = new LinkedHashMap<>();

    private FrameLayout content;
    private Lan lan;
    private PairKeys keys;
    private Bitmap art, laptop, handset, previewImage;
    private Documents previewFile;
    private VideoView previewVideo;
    private Wire.Peer selected;
    private BackupQr qr;
    private Wire.Operation running;
    private String status = "";
    private String searchStatus = "";
    private TextView statusView, receiptView;
    private ProgressBar progressView;
    private int percent;
    private long motionBegan;
    private boolean sending;
    private boolean closed;
    private boolean automaticSearch, autoCheck, notify, transferNearby, pairingMatched, completed, demoResult;
    private long approachBegan;
    private int confirmed, transferTotal;
    private Page page = Page.HOME;
    private Work workKind;
    private Wire.Pairing pendingPair;
    private CountDownLatch approval;
    private boolean receivingMode;
    private Incoming.Offer incomingOffer;
    private CountDownLatch incomingDecision;
    private AtomicBoolean incomingAccepted;
    private int filesReceived;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        keys = new PairKeys(this);
        lan = new Lan(this, this);
        art = FileMotion.load(this);
        laptop = ApproachScene.load(this, "laptop.png");
        handset = ApproachScene.load(this, "nearby.png");
        automaticSearch = getPreferences(MODE_PRIVATE).getBoolean("autoSearch", true);
        autoCheck = getPreferences(MODE_PRIVATE).getBoolean("checkBluetooth", true);
        notify = getPreferences(MODE_PRIVATE).getBoolean("notify", false);
        content = new FrameLayout(this);
        content.setBackgroundColor(BACKGROUND);
        content.setOnApplyWindowInsetsListener((view, insets) -> {
            if (Build.VERSION.SDK_INT >= 30) {
                Insets area = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
                view.setPadding(area.left, area.top, area.right, area.bottom);
            } else {
                view.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                        insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            }
            return insets;
        });
        setContentView(content);
        render();
        worker.execute(this::removeStaleStage);
    }

    @Override protected void onStart() {
        super.onStart();
        if (page == Page.COMPUTERS || page == Page.DEVICE) {
            searchStatus = "";
            lan.start(true);
            if (showingComputers()) render();
        } else if (automaticSearch && !files.isEmpty()) lan.start();
    }
    @Override protected void onStop() {
        if (workKind == Work.RECEIVE) cancel();
        lan.stop();
        discovered.clear();
        super.onStop();
    }

    @Override protected void onDestroy() {
        closed = true;
        if (running != null) cancel();
        worker.shutdownNow();
        super.onDestroy();
    }

    @Override public void found(Wire.Peer peer) {
        searchStatus = "";
        Wire.Peer previous = discovered.put(peer.name, peer);
        if (running == null && qr == null && selected != null && selected.name.equals(peer.name)) {
            if (selected.pin.equals(peer.pin)) selected = peer;
            else if (previous != null && selected.identity().equals(previous.identity())) {
                selected = null;
                setStatus("Сертификат компьютера изменился. Выбери его и сверь код снова.");
            }
        }
        if (showingComputers()) render();
    }

    @Override public void lost(String name) {
        Wire.Peer previous = discovered.remove(name);
        if (running == null && qr == null && previous != null && selected != null
                && previous.identity().equals(selected.identity())) selected = null;
        if (showingComputers()) render();
    }

    @Override public void searchProblem(String detail) {
        searchStatus = detail;
        if (showingComputers()) render();
    }

    private boolean showingComputers() {
        return running == null && (page == Page.COMPUTERS || page == Page.DEVICE);
    }

    private void rescan() {
        discovered.clear();
        if (qr == null) selected = null;
        searchStatus = "";
        lan.start(true);
        render();
    }

    private void render() {
        if (closed) return;
        content.removeAllViews();
        statusView = null;
        receiptView = null;
        progressView = null;
        boolean home = page == Page.HOME || page == Page.SETTINGS;
        boolean homeLayout = (running == null || workKind == Work.IMPORT) && home;
        content.setBackground(homeLayout ? null : new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                new int[]{0xff242424, 0xff050505, 0xff000000}));
        if (homeLayout) content.setBackgroundColor(BACKGROUND);
        if (motionBegan > 0) {
            content.addView(new FileMotion(this, art, motionBegan, workKind == Work.RECEIVE), new FrameLayout.LayoutParams(-1, -1));
            View cancel = button("Cancel", true, this::cancel);
            FrameLayout.LayoutParams bottom = new FrameLayout.LayoutParams(-1, dp(50), Gravity.BOTTOM);
            bottom.setMargins(dp(24), 0, dp(24), dp(18));
            content.addView(cancel, bottom);
            return;
        }
        LinearLayout shell = column();
        shell.setPadding(dp(24), dp(18), dp(24), dp(8));
        content.addView(shell, new FrameLayout.LayoutParams(-1, -1));
        if (homeLayout) {
            add(shell, label(page == Page.SETTINGS ? "Settings" : "Welcome to NuvioDrop!", 22, TEXT, true), 0);
            add(shell, label(page == Page.SETTINGS ? "NuvioDrop for Android" : "Send files to your Mac or Windows PC.", 15, MUTED, false), 3);
            LinearLayout body = scrollBody(shell, page == Page.HOME);
            if (page == Page.SETTINGS) showSettings(body);
            else showHome(body);
            LinearLayout tabs = row();
            tabs.setPadding(dp(4), dp(4), dp(4), dp(4));
            tabs.setBackground(Glass.surface(this, false));
            tabs.addView(Glass.tab(this, "Send files", Glass.Icon.FILES, page == Page.HOME, () -> changePage(Page.HOME)),
                    new LinearLayout.LayoutParams(dp(92), dp(54)));
            tabs.addView(Glass.tab(this, "Settings", Glass.Icon.SETTINGS, page == Page.SETTINGS, () -> changePage(Page.SETTINGS)),
                    new LinearLayout.LayoutParams(dp(92), dp(54)));
            LinearLayout.LayoutParams bar = new LinearLayout.LayoutParams(-2, -2);
            bar.gravity = Gravity.CENTER_HORIZONTAL;
            bar.bottomMargin = dp(7);
            shell.addView(tabs, bar);
            return;
        }
        if (running != null) {
            if (workKind == Work.PAIR) showPair(shell);
            else if (workKind == Work.RECEIVE) showIncoming(shell);
            else if (workKind == Work.TRANSFER || workKind == Work.DEMO) showTransfer(shell);
            else {
                LinearLayout body = scrollBody(shell, true);
                statusView = centered(status, 18, TEXT, true);
                add(body, new ProgressBar(this), 0, dp(30), dp(30));
                add(body, statusView, 14);
                footer(shell, "Cancel", this::cancel);
            }
            return;
        }
        switch (page) {
            case COMPUTERS: showComputers(shell); break;
            case DEVICE: showDevice(shell); break;
            case REVIEW: showReview(shell); break;
            case PREVIEW: showPreview(shell); break;
            case RESULT: showResult(shell); break;
            case INBOX_RESULT: showInboxResult(shell); break;
            default: break;
        }
    }

    private LinearLayout scrollBody(LinearLayout shell, boolean center) {
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setVerticalScrollBarEnabled(false);
        LinearLayout body = column();
        body.setGravity(center ? Gravity.CENTER : Gravity.TOP | Gravity.START);
        body.setPadding(0, dp(14), 0, dp(14));
        scroll.addView(body, new ScrollView.LayoutParams(-1, -2));
        shell.addView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        return body;
    }

    private void showHome(LinearLayout body) {
        if (workKind == Work.IMPORT) {
            add(body, new ProgressBar(this), 0, dp(28), dp(28));
            add(body, centered("Preparing selection…", 16, MUTED, false), 9);
            return;
        }
        TextView count = centered(files.size() == 1 ? "1 file selected" : files.size() + " files selected", 32, TEXT, true);
        add(body, count, 0);
        TextView explanation = centered(files.isEmpty() ? "Choose photos, videos or files to send to your computer."
                : "Review your selection before choosing a PC.", 15, MUTED, false);
        explanation.setMaxWidth(dp(280));
        add(body, explanation, 8, -2, -2);
        if (!files.isEmpty()) {
            add(body, button("Preview selection", false, this::review), 12, -2, -2);
            LinearLayout connections = column();
            add(connections, iconRow(Glass.Icon.WIFI, wifiText()), 0);
            add(connections, action(bluetoothText(), Glass.Icon.BLE, false, this::checkBluetooth), 12, -2, -2);
            add(body, connections, 20, -2, -2);
        }
        LinearLayout pickers = row();
        pickers.addView(action("Photos", Glass.Icon.PHOTO, false, () -> pick(PICK_PHOTOS)));
        LinearLayout.LayoutParams filesButton = new LinearLayout.LayoutParams(-2, -2);
        filesButton.leftMargin = dp(12);
        pickers.addView(action("Files", Glass.Icon.FOLDER, false, () -> pick(PICK_FILES)), filesButton);
        add(body, pickers, files.isEmpty() ? 12 : 20, -2, -2);
        if (!files.isEmpty()) add(body, action("Send to PC", Glass.Icon.SEND, true, this::openComputers), 12, -2, -2);
        add(body, action("Receive files", Glass.Icon.FOLDER, files.isEmpty(), () -> openComputers(true)), 12, -2, -2);
        if (!status.isEmpty()) add(body, centered(status, 13, MUTED, false), 12);
    }

    private void showSettings(LinearLayout body) {
        add(body, toggle("Search for PCs automatically", automaticSearch, checked -> {
            automaticSearch = checked;
            getPreferences(MODE_PRIVATE).edit().putBoolean("autoSearch", checked).apply();
            if (checked && !files.isEmpty()) lan.start(); else lan.stop();
        }), 22);
        add(body, toggle("Notify when complete", notify, this::toggleNotifications), 12);
        add(body, toggle("Check Bluetooth after selection", autoCheck, checked -> {
            autoCheck = checked;
            getPreferences(MODE_PRIVATE).edit().putBoolean("checkBluetooth", checked).apply();
        }), 12);
        add(body, button("Open Android Settings", false, () -> startActivity(new Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.fromParts("package", getPackageName(), null)))), 20, -2, -2);
        add(body, button("Forget paired PC", false, this::forgetFromSettings), 12, -2, -2);
        add(body, action("Preview transfer animation", Glass.Icon.PLAY, true, this::previewTransfer), 16, -2, -2);
        add(body, button("Bluetooth compatibility", false, this::showCompatibility), 12, -2, -2);
        add(body, label("Local network access is needed to find a PC. Compare codes once to remember your PC. QR is optional.",
                13, MUTED, false), 16);
    }

    private void showComputers(LinearLayout shell) {
        LinearLayout body = scrollBody(shell, false);
        add(body, label("Choose your PC", 32, TEXT, true), 0);
        add(body, label(receivingMode ? "Open Send files on your Mac or Windows PC, then choose that computer here."
                        : "Enable receiving in NuvioDrop on your Mac or Windows PC. Connect both devices to the same local network.",
                16, MUTED, false), 12);
        if (discovered.isEmpty() && searchStatus.isEmpty()) {
            LinearLayout waiting = row();
            waiting.addView(new ProgressBar(this), new LinearLayout.LayoutParams(dp(22), dp(22)));
            TextView detail = label("Looking for PCs on Wi-Fi…", 15, TEXT, false);
            detail.setPadding(dp(10), 0, 0, 0);
            waiting.addView(detail);
            add(body, waiting, 22);
        }
        if (!searchStatus.isEmpty()) add(body, label(searchStatus, 14, MUTED, false), 14);
        for (Wire.Peer peer : discovered.values()) {
            add(body, action(peer.name, Glass.Icon.COMPUTER, false, () -> choose(peer)), 12, -2, -2);
        }
        if (discovered.isEmpty()) add(body, button("Search again", false, this::rescan), 18, -2, -2);
        add(body, action("Use backup QR", Glass.Icon.QR, false, this::scanQr), 14, -2, -2);
        footer(shell, "Cancel", this::back);
    }

    private void showDevice(LinearLayout shell) {
        if (selected == null) {
            showComputers(shell);
            return;
        }
        LinearLayout body = scrollBody(shell, false);
        add(body, label("Is this your PC?", 32, TEXT, true), 0);
        LinearLayout card = column();
        card.setGravity(Gravity.CENTER);
        card.setPadding(dp(16), dp(24), dp(16), dp(24));
        GradientDrawable outline = new GradientDrawable();
        outline.setColor(0x10ffffff);
        outline.setCornerRadius(dp(28));
        outline.setStroke(dp(2), 0x43ffffff);
        card.setBackground(outline);
        add(card, new Glass.Glyph(this, Glass.Icon.COMPUTER, TEXT), 0, dp(46), dp(46));
        add(card, centered(selected.name, 22, TEXT, true), 12);
        if (!receivingMode) add(card, centered(files.size() + " selected", 15, MUTED, false), 7);
        add(body, card, 17);
        if (receivingMode) {
            if (!loaded.containsKey(selected.pin)) add(body, label("Checking pairing…", 14, MUTED, false), 16);
            else if (!remembered.containsKey(selected.pin)) add(body, button("Pair with code", true, this::pair), 14);
            else add(body, action("Ready to receive", Glass.Icon.FOLDER, true, this::prepareReceive), 14);
            if (!status.isEmpty()) add(body, label(status, 13, MUTED, false), 12);
            footer(shell, "Back", this::back);
            return;
        }
        boolean supportsNearby = selected.nearby && hasBle() && qr == null;
        String key = qr == null ? remembered.get(selected.pin) : qr.key;
        if (qr != null) {
            add(body, label("Send over Wi-Fi using this QR, or pair by code to remember the computer.",
                    14, MUTED, false), 16);
        } else if (!supportsNearby) {
            add(body, label("Nearby is unavailable for this receiver. Use Wi-Fi only and approve the transfer on the computer.",
                    14, MUTED, false), 16);
        }
        if (qr == null && !loaded.containsKey(selected.pin)) {
            add(body, label("Checking pairing…", 14, MUTED, false), 16);
        } else if (key == null) {
            if (supportsNearby) add(body, label("Once paired, hold your phone near the PC to send. Wi-Fi only asks for confirmation.",
                    14, MUTED, false), 16);
            add(body, button("Pair with code", true, this::pair), 14, -2, -2);
        } else {
            if (supportsNearby) add(body, button("Send when nearby", true, this::requestNearby), 16, -2, -2);
            add(body, button("Use Wi-Fi only", !supportsNearby, () -> send(false)), supportsNearby ? 12 : 14, -2, -2);
            if (qr != null) add(body, button("Pair with code", false, this::pair), 12, -2, -2);
        }
        if (!status.isEmpty()) add(body, label(status, 13, MUTED, false), 12);
        add(body, button("Choose another PC", false, this::back), 14, -2, -2);
        add(body, action("Use backup QR", Glass.Icon.QR, false, this::scanQr), 12, -2, -2);
        footer(shell, "Cancel", this::goHome);
    }

    private void showPair(LinearLayout shell) {
        LinearLayout body = scrollBody(shell, true);
        add(body, centered("Compare codes", 30, TEXT, true), 0);
        TextView code = centered(pendingPair.code, 29, TEXT, true);
        code.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        add(body, code, 16);
        add(body, centered("Check the code on " + selected.name + ". Confirm on both screens only if the codes match.",
                16, MUTED, false), 14);
        View agree = button(pairingMatched ? "Waiting for PC…" : "Codes match", true, () -> {
            pairingMatched = true;
            approval.countDown();
            render();
        });
        agree.setEnabled(!pairingMatched);
        add(body, agree, 19, -2, -2);
        add(body, button("Different code", false, this::cancel), 12, -2, -2);
        footer(shell, "Cancel", this::cancel);
    }

    private void showTransfer(LinearLayout shell) {
        if (sending) {
            LinearLayout body = scrollBody(shell, true);
            progress(body, false);
        } else {
            LinearLayout body = scrollBody(shell, false);
            add(body, new ApproachScene(this, laptop, handset, approachBegan), 12, -1, dp(280));
            TextView title = label(transferNearby ? "Hold your phone\nnear your PC" : "Send over Wi-Fi", 32, TEXT, true);
            add(body, title, 0);
            if (transferNearby) {
                add(body, label("Hold your phone as close as possible to the computer’s Bluetooth antenna.",
                        16, MUTED, false), 11);
                add(body, iconRow(Glass.Icon.BLE, bluetoothText()), 14);
            }
            statusView = label(status, 16, TEXT, true);
            add(body, statusView, 14);
            enter(title);
        }
        footer(shell, "Cancel", this::cancel);
    }

    private void progress(LinearLayout body, boolean done) {
        add(body, centered(done ? "Transfer complete" : "Sending files…", 32, TEXT, true), 0);
        progressView = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        progressView.setMax(100);
        progressView.setProgress(done ? 100 : percent);
        progressView.setProgressTintList(ColorStateList.valueOf(ACCENT));
        progressView.setProgressBackgroundTintList(ColorStateList.valueOf(0xff3d3d44));
        View line = progressView;
        LinearLayout.LayoutParams track = new LinearLayout.LayoutParams(-1, dp(8));
        track.topMargin = dp(22);
        track.leftMargin = dp(26);
        track.rightMargin = dp(26);
        body.addView(line, track);
        statusView = centered((done ? 100 : percent) + "%", 22, MUTED, false);
        statusView.setTypeface(Typeface.MONOSPACE);
        add(body, statusView, 17);
        receiptView = centered(demoResult || workKind == Work.DEMO ? "Demo · No files are sent"
                : confirmed + " of " + transferTotal + " saved", 15, MUTED, false);
        add(body, receiptView, 12);
    }

    private void showResult(LinearLayout shell) {
        LinearLayout body = scrollBody(shell, true);
        if (completed) {
            progress(body, true);
        } else {
            add(body, centered("Transfer stopped", 29, TEXT, true), 0);
            add(body, centered(status, 16, MUTED, false), 13);
            if (!files.isEmpty()) add(body, button("Back to connection options", false, () -> changePage(Page.DEVICE)),
                    17, -2, -2);
        }
        footer(shell, "Done", () -> changePage(demoResult ? Page.SETTINGS : Page.HOME));
    }

    private void pick(int kind) {
        if (kind == PICK_PHOTOS && Build.VERSION.SDK_INT >= 33) {
            Intent photos = new Intent(MediaStore.ACTION_PICK_IMAGES);
            int count = Math.min(500 - files.size(), MediaStore.getPickImagesMaxLimit());
            if (count > 1) photos.putExtra(MediaStore.EXTRA_PICK_IMAGES_MAX, count);
            try {
                startActivityForResult(photos, kind);
                return;
            } catch (android.content.ActivityNotFoundException ignored) {
                // Some Android builds provide only the Storage Access Framework.
            }
        }
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE);
        pick.setType(kind == PICK_QR ? "image/*" : "*/*");
        if (kind == PICK_PHOTOS) pick.putExtra(Intent.EXTRA_MIME_TYPES, new String[]{"image/*", "video/*"});
        pick.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, kind != PICK_QR);
        try { startActivityForResult(pick, kind); }
        catch (android.content.ActivityNotFoundException error) { message("The system file picker is unavailable."); }
    }

    private void scanQr() { startActivityForResult(new Intent(this, QrScanActivity.class), SCAN_QR); }

    private void selectQr(BackupQr read) {
        if (receivingMode) {
            choose(read.peer);
            return;
        }
        qr = read;
        selected = read.peer;
        page = Page.DEVICE;
        status = "";
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (resultCode != RESULT_OK || data == null || running != null) return;
        if (requestCode == INBOX_FOLDER) {
            Uri folder = data.getData();
            if (folder == null) return;
            try {
                getContentResolver().takePersistableUriPermission(folder, Intent.FLAG_GRANT_WRITE_URI_PERMISSION);
                getPreferences(MODE_PRIVATE).edit().putString("inboxFolder", folder.toString()).apply();
                startReceive(folder);
            } catch (SecurityException unavailable) {
                message("Could not save access to this folder.");
            }
        } else if (requestCode == SCAN_QR) {
            if (data.getBooleanExtra(QrScanActivity.PHOTO, false)) { pick(PICK_QR); return; }
            try {
                selectQr(BackupQr.parse(data.getStringExtra(QrScanActivity.PAYLOAD)));
                render();
            } catch (Exception invalid) { message("Could not read the NuvioDrop QR code."); }
        } else if (requestCode == PICK_QR) {
            Uri uri = data.getData();
            if (uri == null) return;
            Wire.Operation op = begin(Work.QR, "Reading QR from the photo…");
            worker.execute(() -> {
                try {
                    BackupQr read = BackupQr.read(getContentResolver(), uri);
                    ui(op, () -> {
                        if (!op.cancelled()) selectQr(read);
                        end(op, "");
                    });
                } catch (Exception error) {
                    ui(op, () -> {
                        searchStatus = "Could not read the QR code. Choose a clear photo of the NuvioDrop code.";
                        end(op, "");
                    });
                }
            });
        } else if (requestCode == PICK_FILES || requestCode == PICK_PHOTOS) {
            LinkedHashSet<Uri> uris = new LinkedHashSet<>();
            if (data.getData() != null) uris.add(data.getData());
            ClipData clip = data.getClipData();
            if (clip != null) {
                for (int i = 0; i < clip.getItemCount(); i++) uris.add(clip.getItemAt(i).getUri());
            }
            for (Documents old : files) uris.remove(old.uri);
            int capacity = 500 - files.size();
            Wire.Operation op = begin(Work.IMPORT, "Preparing selection…");
            worker.execute(() -> {
                ArrayList<Documents> accepted = new ArrayList<>();
                for (Uri uri : uris) {
                    if (op.cancelled() || accepted.size() >= capacity) break;
                    Documents file = Documents.selected(getContentResolver(), uri);
                    if (file != null) accepted.add(file);
                }
                ui(op, () -> {
                    if (!op.cancelled()) files.addAll(accepted);
                    if (automaticSearch && !files.isEmpty()) lan.start();
                    end(op, op.cancelled() || accepted.size() == uris.size() ? ""
                            : "Some files could not be imported. Check the file types, available space and selection limit.");
                });
            });
        }
    }

    private void review() {
        changePage(Page.REVIEW);
    }

    private void showReview(LinearLayout shell) {
        LinearLayout title = row();
        title.addView(label("Selected files", 28, TEXT, true), new LinearLayout.LayoutParams(0, -2, 1));
        title.addView(button("Done", false, this::goHome));
        add(shell, title, 0);
        LinearLayout body = scrollBody(shell, false);
        for (Documents file : files) {
            LinearLayout item = row();
            Glass.Icon symbol = isVideo(file.ext) ? Glass.Icon.PLAY : isImage(file.ext) ? Glass.Icon.PHOTO : Glass.Icon.FOLDER;
            item.addView(new Glass.Glyph(this, symbol, ACCENT), new LinearLayout.LayoutParams(dp(23), dp(23)));
            TextView filename = label(file.name, 16, TEXT, false);
            filename.setMaxLines(2);
            filename.setEllipsize(TextUtils.TruncateAt.END);
            filename.setGravity(Gravity.CENTER_VERTICAL);
            filename.setMinHeight(dp(54));
            filename.setPadding(dp(13), 0, dp(10), 0);
            filename.setOnClickListener(v -> preview(file));
            filename.setFocusable(true);
            item.addView(filename, new LinearLayout.LayoutParams(0, -2, 1));
            View remove = action("", Glass.Icon.TRASH, false, () -> {
                files.remove(file);
                if (files.isEmpty()) {
                    if (automaticSearch) lan.stop();
                    goHome();
                } else render();
            });
            remove.setContentDescription("Remove " + file.name);
            item.addView(remove, new LinearLayout.LayoutParams(dp(46), dp(46)));
            add(body, item, 0);
            View separator = new View(this);
            separator.setBackgroundColor(0x24ffffff);
            add(body, separator, 0, -1, 1);
        }
    }

    private void preview(Documents file) {
        previewFile = file;
        previewImage = null;
        changePage(Page.PREVIEW);
        if (!isImage(file.ext)) return;
        worker.execute(() -> {
            Bitmap image = null;
            BitmapFactory.Options options = new BitmapFactory.Options();
            try {
                options.inJustDecodeBounds = true;
                try (InputStream input = getContentResolver().openInputStream(file.uri)) {
                    BitmapFactory.decodeStream(input, null, options);
                }
                options.inSampleSize = 1;
                while (Math.max(options.outWidth, options.outHeight) / options.inSampleSize > 1440)
                    options.inSampleSize *= 2;
                options.inJustDecodeBounds = false;
                try (InputStream input = getContentResolver().openInputStream(file.uri)) {
                    image = BitmapFactory.decodeStream(input, null, options);
                }
            } catch (IOException | RuntimeException ignored) {}
            Bitmap ready = image;
            runOnUiThread(() -> {
                if (closed || page != Page.PREVIEW || previewFile != file) return;
                previewImage = ready;
                render();
            });
        });
    }

    private void showPreview(LinearLayout shell) {
        Documents file = previewFile;
        if (file == null) return;
        TextView title = label(file.name, 19, TEXT, true);
        title.setMaxLines(2);
        title.setEllipsize(TextUtils.TruncateAt.END);
        add(shell, title, 4);
        if (previewImage != null) {
            ImageView image = new ImageView(this);
            image.setImageBitmap(previewImage);
            image.setScaleType(ImageView.ScaleType.FIT_CENTER);
            shell.addView(image, new LinearLayout.LayoutParams(-1, 0, 1));
        } else if (isVideo(file.ext)) {
            VideoView video = new VideoView(this);
            MediaController controls = new MediaController(this);
            video.setMediaController(controls);
            video.setOnPreparedListener(player -> video.seekTo(1));
            video.setOnErrorListener((player, major, minor) -> {
                title.setText("Preview unavailable\n" + file.name);
                return true;
            });
            video.setVideoURI(file.uri);
            previewVideo = video;
            shell.addView(video, new LinearLayout.LayoutParams(-1, 0, 1));
        } else {
            LinearLayout body = scrollBody(shell, true);
            add(body, new Glass.Glyph(this, isImage(file.ext) ? Glass.Icon.PHOTO : Glass.Icon.FOLDER, ACCENT), 0, dp(52), dp(52));
            add(body, centered(file.ext.toUpperCase(java.util.Locale.ROOT) +
                    (file.size > 0 ? " · " + Formatter.formatFileSize(this, file.size) : ""), 16, MUTED, false), 12);
        }
        footer(shell, "Done", this::back);
    }

    private void choose(Wire.Peer peer) {
        selected = peer;
        qr = null;
        page = Page.DEVICE;
        status = "";
        if (!loaded.containsKey(peer.pin)) {
            worker.execute(() -> {
                String key = keys.read(peer);
                runOnUiThread(() -> {
                    if (closed) return;
                    if (key != null) remembered.put(peer.pin, key);
                    loaded.put(peer.pin, true);
                    if (running == null) render();
                });
            });
        }
        render();
    }

    private void pair() {
        Wire.Peer peer = selected;
        if (peer == null) return;
        Wire.Pairing pairing = new Wire.Pairing(peer);
        CountDownLatch approved = new CountDownLatch(1);
        pendingPair = pairing;
        approval = approved;
        pairingMatched = false;
        Wire.Operation op = begin(Work.PAIR, "");
        worker.execute(() -> {
            try {
                lan.connect(peer).pair(pairing, op);
                long deadline = SystemClock.elapsedRealtime() + 70_000;
                while (!approved.await(100, TimeUnit.MILLISECONDS)) {
                    op.check();
                    if (SystemClock.elapsedRealtime() >= deadline) throw new SocketTimeoutException("Код не подтверждён.");
                }
                op.check();
                keys.save(peer, pairing.key);
                ui(op, () -> {
                    remembered.put(peer.pin, pairing.key);
                    loaded.put(peer.pin, true);
                    qr = null;
                    selected = peer;
                    end(op, "");
                });
            } catch (Exception error) {
                ui(op, () -> end(op, op.cancelled() ? "" : failure(op, error, 0)));
            }
        });
    }

    private boolean hasBle() { return getPackageManager().hasSystemFeature(PackageManager.FEATURE_BLUETOOTH_LE); }

    private void prepareReceive() {
        if (Build.VERSION.SDK_INT >= 29) {
            startReceive(null);
            return;
        }
        String saved = getPreferences(MODE_PRIVATE).getString("inboxFolder", null);
        if (saved != null) {
            Uri folder = Uri.parse(saved);
            if (getContentResolver().getPersistedUriPermissions().stream()
                    .anyMatch(permission -> permission.isWritePermission() && folder.equals(permission.getUri()))) {
                startReceive(folder);
                return;
            }
        }
        Intent pick = new Intent(Intent.ACTION_OPEN_DOCUMENT_TREE)
                .addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
        try { startActivityForResult(pick, INBOX_FOLDER); }
        catch (android.content.ActivityNotFoundException unavailable) { message("The folder picker is unavailable."); }
    }

    private void startReceive(Uri directory) {
        Wire.Peer peer = selected;
        if (peer == null || running != null) return;
        String key = remembered.get(peer.pin);
        if (key == null) return;
        filesReceived = 0;
        Wire.Operation op = begin(Work.RECEIVE, "Waiting for files…");
        worker.execute(() -> receive(peer, key, directory, op));
    }

    private void receive(Wire.Peer peer, String key, Uri directory, Wire.Operation op) {
        Wire wire = null;
        Incoming.Offer offer = null;
        int saved = 0;
        boolean finished = false;
        try {
            wire = lan.connect(peer);
            String name = Build.MODEL.replaceAll("\\p{Cntrl}", "").trim();
            if (name.isEmpty()) name = "Android";
            JSONObject phone = new JSONObject().put("name", name.substring(0, Math.min(64, name.length())))
                    .put("platform", "android");
            while (offer == null) {
                JSONObject reply = wire.pull("POST", "/pull/open", key, phone, op).optJSONObject("offer");
                if (reply != null) offer = new Incoming.Offer(reply);
                else waitUntil(op, SystemClock.elapsedRealtime() + 1200);
            }
            Incoming.Offer batch = offer;
            CountDownLatch decision = new CountDownLatch(1);
            AtomicBoolean accepted = new AtomicBoolean();
            ui(op, () -> {
                incomingOffer = batch;
                incomingDecision = decision;
                incomingAccepted = accepted;
                render();
            });
            long deadline = SystemClock.elapsedRealtime() + 110_000;
            while (!decision.await(150, TimeUnit.MILLISECONDS)) {
                op.check();
                if (SystemClock.elapsedRealtime() >= deadline) throw new IOException("The offer expired.");
            }
            op.check();
            if (!accepted.get()) return;
            wire.pull("POST", batch.path() + "/accept", key, null, op);
            long intro = SystemClock.elapsedRealtime();
            ui(op, () -> {
                incomingOffer = null;
                motionBegan = intro;
                setStatus("Receiving files…");
                render();
            });
            waitUntil(op, intro + Wire.INTRO_MS);
            ui(op, () -> { motionBegan = 0; render(); });
            long bytes = 0;
            for (int i = 0; i < batch.files.size(); i++) {
                Incoming.Entry entry = batch.files.get(i);
                long base = bytes;
                String path = batch.path() + "/" + i;
                Incoming.save(this, directory, wire, path, key, entry, op, received -> {
                    int amount = batch.total == 0 ? 0 : (int) Math.min(99, 100 * (base + received) / batch.total);
                    ui(op, () -> {
                        percent = amount;
                        if (progressView != null) progressView.setProgress(amount, true);
                        if (receiptView != null) receiptView.setText(amount + "%");
                    });
                });
                saved++;
                bytes += entry.size;
                try { wire.pull("POST", path + "/saved", key, null, op); }
                catch (IOException interrupted) { wire.pull("POST", path + "/saved", key, null, op); }
            }
            finished = true;
        } catch (Exception error) {
            String detail = error instanceof Wire.ReplyError && ((Wire.ReplyError) error).status == 404 && offer == null
                    ? "Update NuvioDrop on your computer to send files to this phone." : error.getMessage();
            int stored = saved;
            ui(op, () -> end(op, (op.cancelled() ? "Transfer cancelled." : detail == null ? "Could not receive the files." : detail)
                    + (stored == 0 ? "" : " Files saved: " + stored + ".")));
        } finally {
            if (wire != null) {
                if (!finished && offer != null) endPull(wire, offer.path(), key);
                endPull(wire, "/pull/open", key);
            }
            boolean complete = finished;
            int stored = saved;
            ui(op, () -> {
                if (complete) {
                    filesReceived = stored;
                    page = Page.INBOX_RESULT;
                }
                end(op, "");
            });
        }
    }

    private static void endPull(Wire wire, String path, String key) {
        try { wire.pull("DELETE", path, key, null, new Wire.Operation()); }
        catch (Exception ignored) { /* The computer also expires disconnected sessions. */ }
    }

    private void decideIncoming(boolean accept) {
        if (incomingDecision == null) return;
        incomingAccepted.set(accept);
        incomingDecision.countDown();
        incomingDecision = null;
        incomingOffer = null;
        render();
    }

    private void showIncoming(LinearLayout shell) {
        LinearLayout body = scrollBody(shell, true);
        if (incomingOffer != null) {
            int count = incomingOffer.files.size();
            add(body, centered("Receive " + count + (count == 1 ? " file?" : " files?"), 31, TEXT, true), 0);
            add(body, centered("From " + selected.name, 16, MUTED, false), 8);
            for (int i = 0; i < Math.min(4, count); i++)
                add(body, centered(incomingOffer.files.get(i).name, 14, TEXT, false), 8);
            add(body, centered(Formatter.formatFileSize(this, incomingOffer.total), 13, MUTED, false), 12);
            footer(shell, "Accept", () -> decideIncoming(true));
            add(shell, button("Decline", false, () -> decideIncoming(false)), 6);
            return;
        }
        statusView = centered(status, 27, TEXT, true);
        add(body, statusView, 0);
        if (status.equals("Receiving files…")) {
            progressView = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
            progressView.setMax(100);
            progressView.setProgress(percent);
            add(body, progressView, 14, -1, dp(7));
            receiptView = centered(percent + "%", 14, MUTED, false);
            add(body, receiptView, 8);
        } else {
            add(body, centered("Choose this phone in NuvioDrop on your computer.", 15, MUTED, false), 12);
        }
        footer(shell, "Cancel", this::cancel);
    }

    private void showInboxResult(LinearLayout shell) {
        LinearLayout body = scrollBody(shell, true);
        add(body, centered("Received " + filesReceived + (filesReceived == 1 ? " file" : " files"), 31, TEXT, true), 0);
        add(body, centered(Build.VERSION.SDK_INT >= 29 ? "Saved to Downloads/NuvioDrop" : "Saved to your selected folder",
                15, MUTED, false), 10);
        footer(shell, "Done", this::goHome);
    }

    private void requestNearby() {
        if (Build.VERSION.SDK_INT >= 31 &&
                (checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) != PackageManager.PERMISSION_GRANTED ||
                        checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)) {
            requestPermissions(new String[]{Manifest.permission.BLUETOOTH_ADVERTISE, Manifest.permission.BLUETOOTH_CONNECT}, BLE_PERMISSION);
        } else send(true);
    }

    @Override public void onRequestPermissionsResult(int code, String[] permissions, int[] grants) {
        super.onRequestPermissionsResult(code, permissions, grants);
        if (code == CHECK_BLE) {
            render();
            return;
        }
        if (code == NOTIFY_PERMISSION) {
            saveNotify(grants.length == 1 && grants[0] == PackageManager.PERMISSION_GRANTED);
            render();
            return;
        }
        if (code != BLE_PERMISSION) return;
        if (Build.VERSION.SDK_INT < 31 ||
                checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) == PackageManager.PERMISSION_GRANTED &&
                checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED) send(true);
        else message("Bluetooth permission was not granted. You can use Wi-Fi only.");
    }

    private void send(boolean nearby) {
        Wire.Peer peer = selected;
        if (running != null || peer == null || files.isEmpty() || (nearby && (!peer.nearby || qr != null))) return;
        String key = qr == null ? remembered.get(peer.pin) : qr.key;
        if (!Wire.validKey(key)) return;
        ArrayList<Documents> batch = new ArrayList<>(files);
        transferNearby = nearby;
        approachBegan = SystemClock.elapsedRealtime();
        confirmed = 0;
        transferTotal = batch.size();
        demoResult = false;
        Wire.Operation op = begin(Work.TRANSFER, "Preparing files…");
        worker.execute(() -> transfer(batch, peer, key, nearby, op));
    }

    private void transfer(List<Documents> batch, Wire.Peer peer, String key, boolean nearby, Wire.Operation op) {
        File staging = null;
        Wire wire = null;
        String token = null;
        int saved = 0;
        try {
            wire = lan.connect(peer);
            staging = Files.createTempDirectory(getCacheDir().toPath(), "nuviodrop-").toFile();
            ArrayList<Wire.StagedFile> prepared = new ArrayList<>();
            long total = 0;
            for (int i = 0; i < batch.size(); i++) {
                op.check();
                int position = i + 1;
                ui(op, () -> setStatus("Preparing files… " + position + "/" + batch.size()));
                Documents file = batch.get(i);
                if (file.size > staging.getUsableSpace()) throw new IOException("Недостаточно места для временных копий на телефоне.");
                Wire.StagedFile item = file.stage(getContentResolver(), staging, i, op);
                prepared.add(item);
                total += item.size;
            }
            UUID beacon = UUID.randomUUID();
            ui(op, () -> setStatus(nearby ? "Keep your phone by the Bluetooth antenna."
                    : "Approve this transfer on " + peer.name + "."));
            try (NearbyRadio radio = nearby ? NearbyRadio.start(this, beacon, op) : null) {
                token = wire.offer(prepared, beacon, !nearby, key, op);
            }
            op.check();
            long start = SystemClock.elapsedRealtime();
            ui(op, () -> { motionBegan = start; render(); });
            long ready = start + Wire.INTRO_MS;
            while (SystemClock.elapsedRealtime() < ready) {
                op.check();
                Thread.sleep(Math.min(100, Math.max(1, ready - SystemClock.elapsedRealtime())));
            }
            op.check();
            ui(op, () -> {
                motionBegan = 0;
                sending = true;
                render();
            });
            long prior = 0;
            final long batchSize = total;
            for (int i = 0; i < prepared.size(); i++) {
                op.check();
                final int index = i;
                final long before = prior;
                Wire.StagedFile file = prepared.get(i);
                int receipt;
                try {
                    receipt = wire.upload(i, token, file, op, bytes -> ui(op,
                            () -> progress((before + bytes) * 100 / batchSize, index, prepared.size())));
                } catch (IOException lost) {
                    if (lost instanceof Wire.ReplyError || op.cancelled()) throw lost;
                    try { receipt = wire.saved(token, op); }
                    catch (IOException | org.json.JSONException checkFailed) { throw lost; }
                    if (receipt != i + 1) throw lost;
                }
                if (receipt != i + 1) throw new IOException("Не получено подтверждение сохранения файла.");
                saved = receipt;
                prior += file.size;
                file.file.delete();
            }
            int count = saved;
            ui(op, () -> {
                files.removeAll(batch.subList(0, count));
                finishTransfer(op, true, count, "");
            });
        } catch (Exception error) {
            int count = saved;
            if (token != null && wire != null) {
                // Clear an interrupt during the best-effort network cancellation.
                Thread.interrupted();
                wire.cancel(token);
            }
            ui(op, () -> {
                files.removeAll(batch.subList(0, count));
                String detail = !op.cancelled() && nearby && error instanceof Wire.ReplyError
                        && ((Wire.ReplyError) error).status == 403
                        ? "Windows не подтвердил близость. Поднеси телефон к Bluetooth-антенне ПК и проверь строку BLE в трее."
                        : failure(op, error, count);
                finishTransfer(op, false, count, detail);
            });
        } finally {
            if (staging != null) removeStagedFiles(staging);
        }
    }

    private void progress(long fraction, int saved, int total) {
        percent = (int) Math.min(99, fraction);
        confirmed = saved;
        if (progressView != null) progressView.setProgress(percent);
        if (statusView != null) statusView.setText(percent + "%");
        if (receiptView != null && workKind != Work.DEMO) receiptView.setText(saved + " of " + total + " saved");
    }

    private Wire.Operation begin(Work kind, String text) {
        Wire.Operation op = new Wire.Operation();
        running = op;
        workKind = kind;
        percent = 0;
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        setStatus(text);
        render();
        return op;
    }

    private void end(Wire.Operation op, String text) {
        if (running != op) return;
        running = null;
        workKind = null;
        approval = null;
        incomingOffer = null;
        incomingDecision = null;
        incomingAccepted = null;
        pendingPair = null;
        sending = false;
        motionBegan = 0;
        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        setStatus(text);
        render();
    }

    private void cancel() {
        Wire.Operation op = running;
        if (op == null || op.cancelled()) return;
        motionBegan = 0;
        setStatus("Cancelling…");
        new Thread(op::cancel, "NuvioDrop cancellation").start();
    }

    private void ui(Wire.Operation op, Runnable change) {
        runOnUiThread(() -> { if (!closed && running == op) change.run(); });
    }

    private String failure(Wire.Operation op, Exception error, int saved) {
        String text;
        if (op.cancelled() || error instanceof InterruptedException) text = "Передача остановлена.";
        else if (error instanceof SSLHandshakeException) text = "Не удалось проверить сертификат компьютера. Обнови поиск и сверь код.";
        else if (localNetworkBlocked(error)) text = "Android заблокировал доступ к локальной сети. Проверь разрешения NuvioDrop и доступ к локальной сети в настройках VPN, если он включён.";
        else if (error instanceof SocketTimeoutException) text = "Компьютер не ответил вовремя. Проверь сеть и экран приёмника.";
        else if (error instanceof SecurityException) text = "У приложения нет нужного разрешения.";
        else {
            text = error.getLocalizedMessage();
            if (text == null || text.isEmpty()) text = "Передача прервалась. Проверь подключение.";
        }
        return saved > 0 ? text + " Подтверждено файлов: " + saved + "." : text;
    }

    private static boolean localNetworkBlocked(Throwable error) {
        for (Throwable cause = error; cause != null; cause = cause.getCause()) {
            if (cause instanceof android.system.ErrnoException) {
                int errno = ((android.system.ErrnoException) cause).errno;
                if (errno == android.system.OsConstants.EPERM || errno == android.system.OsConstants.EACCES) return true;
            }
            if (cause instanceof IOException) {
                String message = cause.getMessage();
                if (message != null && (message.contains("EPERM") || message.contains("EACCES"))) return true;
            }
        }
        return false;
    }

    private void removeStaleStage() {
        File[] staged = getCacheDir().listFiles(file -> file.isDirectory() && file.getName().startsWith("nuviodrop-"));
        if (staged != null) for (File folder : staged) removeStagedFiles(folder);
    }

    private static void removeStagedFiles(File folder) {
        File[] files = folder.listFiles(file -> file.isFile() && file.getName().matches("[0-9]+\\.part"));
        if (files != null) for (File file : files) file.delete();
        folder.delete();
    }

    private void showCompatibility() {
        new AlertDialog.Builder(this).setTitle("Bluetooth compatibility")
                .setMessage("Send when nearby requires BLE advertising on Android and a supported receiver. " +
                        "The Mac receiver uses Wi-Fi with confirmation. MacBook Pro (Early 2011 and Late 2011) " +
                        "shipped with Bluetooth 2.1 + EDR without BLE.")
                .setPositiveButton("Done", null).show();
    }

    private void changePage(Page next) {
        if (previewVideo != null) {
            previewVideo.stopPlayback();
            previewVideo = null;
        }
        if (page == Page.PREVIEW && next != Page.PREVIEW) {
            previewFile = null;
            previewImage = null;
        }
        page = next;
        status = "";
        render();
    }

    private void back() {
        if (running != null) {
            cancel();
            return;
        }
        switch (page) {
            case SETTINGS: case REVIEW: case COMPUTERS: goHome(); break;
            case DEVICE: openComputers(receivingMode); break;
            case PREVIEW: changePage(Page.REVIEW); break;
            case RESULT: changePage(demoResult ? Page.SETTINGS : Page.HOME); break;
            case INBOX_RESULT: goHome(); break;
            default: super.onBackPressed();
        }
    }

    @Override public void onBackPressed() { back(); }

    private void goHome() {
        receivingMode = false;
        if (!automaticSearch) lan.stop();
        changePage(Page.HOME);
    }

    private void openComputers() { openComputers(false); }

    private void openComputers(boolean receive) {
        receivingMode = receive;
        discovered.clear();
        selected = null;
        qr = null;
        searchStatus = "";
        changePage(Page.COMPUTERS);
        lan.start(true);
    }

    private void forgetFromSettings() {
        new AlertDialog.Builder(this).setTitle("Forget paired PC?")
                .setMessage("You’ll need to compare codes again before sending.")
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Forget", (dialog, button) -> {
                    keys.forgetAll();
                    remembered.clear();
                    loaded.clear();
                    selected = null;
                    qr = null;
                }).show();
    }

    private void previewTransfer() {
        demoResult = true;
        confirmed = 0;
        approachBegan = SystemClock.elapsedRealtime();
        transferNearby = true;
        Wire.Operation op = begin(Work.DEMO, "Demo · No files are sent");
        worker.execute(() -> {
            try {
                waitUntil(op, approachBegan + 2400);
                long start = SystemClock.elapsedRealtime();
                ui(op, () -> { motionBegan = start; render(); });
                waitUntil(op, start + Wire.INTRO_MS);
                ui(op, () -> { motionBegan = 0; sending = true; render(); });
                long progressStart = SystemClock.elapsedRealtime();
                for (int step = 1; step <= 55; step++) {
                    waitUntil(op, progressStart + step * 100L);
                    int amount = step * 100 / 55;
                    ui(op, () -> progress(amount, 0, 0));
                }
                ui(op, () -> finishTransfer(op, true, 0, ""));
            } catch (Exception cancelled) {
                ui(op, () -> { page = Page.SETTINGS; end(op, ""); });
            }
        });
    }

    private static void waitUntil(Wire.Operation op, long deadline) throws Exception {
        while (SystemClock.elapsedRealtime() < deadline) {
            op.check();
            Thread.sleep(Math.min(100, Math.max(1, deadline - SystemClock.elapsedRealtime())));
        }
        op.check();
    }

    private void finishTransfer(Wire.Operation op, boolean success, int saved, String text) {
        completed = success;
        confirmed = saved;
        if (success && !demoResult && notify) notifyCompletion(saved);
        page = Page.RESULT;
        end(op, text);
    }

    private void toggleNotifications(boolean enabled) {
        if (enabled && Build.VERSION.SDK_INT >= 33 &&
                checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, NOTIFY_PERMISSION);
        } else saveNotify(enabled);
    }

    private void saveNotify(boolean enabled) {
        notify = enabled;
        getPreferences(MODE_PRIVATE).edit().putBoolean("notify", enabled).apply();
    }

    private void notifyCompletion(int saved) {
        NotificationManager manager = getSystemService(NotificationManager.class);
        if (manager == null || !manager.areNotificationsEnabled()) return;
        String channel = "transfers";
        manager.createNotificationChannel(new NotificationChannel(channel, "Transfers", NotificationManager.IMPORTANCE_DEFAULT));
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class)
                .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP), PendingIntent.FLAG_IMMUTABLE);
        Notification notice = new Notification.Builder(this, channel).setSmallIcon(R.drawable.nuvio_icon)
                .setContentTitle("Transfer complete").setContentText("Files saved: " + saved)
                .setContentIntent(open).setAutoCancel(true).build();
        manager.notify(1, notice);
    }

    private String wifiText() {
        ConnectivityManager manager = getSystemService(ConnectivityManager.class);
        if (manager != null) {
            for (Network network : manager.getAllNetworks()) {
                NetworkCapabilities caps = manager.getNetworkCapabilities(network);
                if (caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                        || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) return "Wi-Fi connected";
            }
        }
        return "Wi-Fi unavailable";
    }

    private String bluetoothText() {
        if (!hasBle()) return "Bluetooth unavailable";
        if ((!autoCheck && !transferNearby) || (Build.VERSION.SDK_INT >= 31
                && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)) return "Check Bluetooth";
        BluetoothManager manager = getSystemService(BluetoothManager.class);
        try {
            return manager != null && manager.getAdapter() != null && manager.getAdapter().isEnabled()
                    ? "Bluetooth is on" : "Bluetooth is off";
        } catch (SecurityException unavailable) {
            return "Check Bluetooth";
        }
    }

    private void checkBluetooth() {
        if (!hasBle()) { message("Bluetooth Low Energy is unavailable on this device."); return; }
        if (Build.VERSION.SDK_INT >= 31 && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT)
                != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.BLUETOOTH_CONNECT}, CHECK_BLE);
        } else {
            startActivity(new Intent(android.provider.Settings.ACTION_BLUETOOTH_SETTINGS));
        }
    }

    private static boolean isImage(String ext) {
        return ext.matches("jpg|jpeg|png|heic|gif|webp");
    }

    private static boolean isVideo(String ext) {
        return ext.matches("mov|mp4|avi|mkv|webm");
    }

    private void message(String text) { setStatus(text); render(); }
    private void setStatus(String text) { status = text; if (statusView != null) statusView.setText(text); }

    private TextView label(String text, int sp, int color, boolean bold) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextSize(sp);
        view.setTextColor(color);
        view.setIncludeFontPadding(false);
        if (bold) view.setTypeface(view.getTypeface(), Typeface.BOLD);
        return view;
    }

    private TextView centered(String text, int sp, int color, boolean bold) {
        TextView view = label(text, sp, color, bold);
        view.setGravity(Gravity.CENTER);
        return view;
    }

    private View button(String text, boolean primary, Runnable press) {
        return action(text, null, primary, press);
    }

    private View action(String text, Glass.Icon icon, boolean primary, Runnable press) {
        return Glass.button(this, text, icon, primary, press);
    }

    private LinearLayout column() {
        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    private LinearLayout row() {
        LinearLayout layout = new LinearLayout(this);
        layout.setGravity(Gravity.CENTER_VERTICAL);
        return layout;
    }

    private View iconRow(Glass.Icon icon, String title) {
        LinearLayout layout = row();
        layout.addView(new Glass.Glyph(this, icon, TEXT), new LinearLayout.LayoutParams(dp(21), dp(21)));
        TextView text = label(title, 16, TEXT, false);
        text.setPadding(dp(9), 0, 0, 0);
        layout.addView(text, new LinearLayout.LayoutParams(-2, -2));
        return layout;
    }

    private Switch toggle(String text, boolean checked, java.util.function.Consumer<Boolean> action) {
        Switch view = new Switch(this);
        view.setText(text);
        view.setTextSize(16);
        view.setMinHeight(dp(43));
        view.setChecked(checked);
        view.setOnCheckedChangeListener((control, value) -> action.accept(value));
        return view;
    }

    private void footer(LinearLayout shell, String text, Runnable click) {
        add(shell, button(text, true, click), 11, -1, dp(50));
    }

    private void enter(View view) {
        if (!ValueAnimator.areAnimatorsEnabled()) return;
        view.setAlpha(0f);
        view.setTranslationY(dp(12));
        view.animate().alpha(1f).translationY(0).setDuration(480).setStartDelay(90).start();
    }

    private void add(LinearLayout parent, View child, int top) {
        add(parent, child, top, -1, -2);
    }

    private void add(LinearLayout parent, View child, int top, int width, int height) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(width, height);
        params.topMargin = dp(top);
        parent.addView(child, params);
    }

    private int dp(float value) { return Math.round(value * getResources().getDisplayMetrics().density); }
}
