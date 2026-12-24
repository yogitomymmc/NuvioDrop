package com.nuviodrop.sender;

import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothManager;
import android.bluetooth.le.AdvertiseCallback;
import android.bluetooth.le.AdvertiseData;
import android.bluetooth.le.AdvertiseSettings;
import android.bluetooth.le.BluetoothLeAdvertiser;
import android.content.Context;
import android.os.ParcelUuid;

import java.io.IOException;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

final class NearbyRadio implements AutoCloseable {
    private final BluetoothLeAdvertiser advertiser;
    private final AdvertiseCallback callback;

    private NearbyRadio(BluetoothLeAdvertiser advertiser, AdvertiseCallback callback) {
        this.advertiser = advertiser;
        this.callback = callback;
    }

    static NearbyRadio start(Context context, UUID beacon, Wire.Operation operation) throws Exception {
        BluetoothManager manager = context.getSystemService(BluetoothManager.class);
        BluetoothAdapter adapter = manager == null ? null : manager.getAdapter();
        if (adapter == null) throw new IOException("На телефоне нет доступного Bluetooth-адаптера.");
        if (!adapter.isEnabled()) throw new IOException("Включи Bluetooth или выбери отправку по Wi-Fi.");
        BluetoothLeAdvertiser advertiser = adapter.getBluetoothLeAdvertiser();
        if (advertiser == null) throw new IOException("Телефон не может передавать BLE-сигнал. Используй Wi-Fi.");
        CountDownLatch ready = new CountDownLatch(1);
        AtomicInteger result = new AtomicInteger(-1);
        AdvertiseCallback callback = new AdvertiseCallback() {
            @Override public void onStartSuccess(AdvertiseSettings settings) {
                result.set(0);
                ready.countDown();
            }
            @Override public void onStartFailure(int errorCode) {
                result.set(errorCode);
                ready.countDown();
            }
        };
        NearbyRadio radio = new NearbyRadio(advertiser, callback);
        boolean started = false;
        try {
            advertiser.startAdvertising(
                    new AdvertiseSettings.Builder().setConnectable(false)
                            .setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
                            .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_HIGH).setTimeout(120_000).build(),
                    new AdvertiseData.Builder().addServiceUuid(new ParcelUuid(beacon)).build(), callback);
            for (int i = 0; i < 32 && !ready.await(125, TimeUnit.MILLISECONDS); i++) operation.check();
            operation.check();
            int outcome = result.get();
            if (outcome != 0) throw new IOException(startFailure(outcome));
            started = true;
            return radio;
        } finally {
            if (!started) radio.close();
        }
    }

    private static String startFailure(int code) {
        switch (code) {
            case -1: return "Android не запустил BLE-сигнал вовремя. Проверь Bluetooth и попробуй снова.";
            case AdvertiseCallback.ADVERTISE_FAILED_FEATURE_UNSUPPORTED:
                return "Bluetooth-адаптер телефона не поддерживает BLE-рекламу. Используй Wi-Fi.";
            case AdvertiseCallback.ADVERTISE_FAILED_TOO_MANY_ADVERTISERS:
                return "Bluetooth телефона занят другими приложениями. Попробуй позже или выбери Wi-Fi.";
            default: return "Android не запустил BLE-сигнал (код " + code + "). Проверь Bluetooth или выбери Wi-Fi.";
        }
    }

    @Override public void close() {
        try { advertiser.stopAdvertising(callback); }
        catch (IllegalArgumentException | SecurityException ignored) {}
    }
}
