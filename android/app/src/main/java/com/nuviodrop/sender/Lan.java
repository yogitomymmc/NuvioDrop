package com.nuviodrop.sender;

import android.content.Context;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.util.Log;

import java.io.IOException;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.Proxy;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;

import javax.net.ssl.HttpsURLConnection;

final class Lan {
    private static final String SERVICE = "_nuviodrop._tcp.";

    interface Listener {
        void found(Wire.Peer peer);
        void lost(String name);
        void searchProblem(String detail);
    }

    private final NsdManager nsd;
    private final ConnectivityManager connections;
    private final WifiManager wifi;
    private final Listener listener;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final ArrayDeque<NsdServiceInfo> pending = new ArrayDeque<>();
    private final Set<String> visible = new HashSet<>();
    private final Set<String> retried = new HashSet<>();
    private final Map<String,NsdManager.ServiceInfoCallback> trackers = new HashMap<>();
    private final Map<String,Wire.Peer> resolved = new HashMap<>();
    private NsdManager.DiscoveryListener discovery;
    private WindowsDiscovery windows;
    private WifiManager.MulticastLock multicast;
    private boolean resolving;
    private int generation;

    Lan(Context context, Listener listener) {
        nsd = context.getSystemService(NsdManager.class);
        connections = context.getSystemService(ConnectivityManager.class);
        wifi = context.getApplicationContext().getSystemService(WifiManager.class);
        this.listener = listener;
    }

    void start() { start(false); }

    void start(boolean findWindows) {
        stop();
        int scan = generation;
        if (findWindows && connections != null) {
            WindowsDiscovery broadcast = new WindowsDiscovery();
            windows = broadcast;
            new Thread(() -> scanWindows(broadcast, scan), "NuvioDrop discovery").start();
        }
        startBonjour();
        main.postDelayed(() -> {
            if (generation == scan && resolved.isEmpty())
                listener.searchProblem("No PCs responded on the local network. Check that receiving is enabled on your PC.");
        }, 12_000);
    }

    private void startBonjour() {
        if (nsd == null) {
            return;
        }
        if (Build.VERSION.SDK_INT <= 33 && wifi != null) {
            try {
                multicast = wifi.createMulticastLock("NuvioDrop discovery");
                multicast.setReferenceCounted(false);
                multicast.acquire();
            } catch (SecurityException unavailable) {
                multicast = null;
            }
        }
        discovery = new NsdManager.DiscoveryListener() {
            @Override public void onDiscoveryStarted(String type) {}
            @Override public void onDiscoveryStopped(String type) {}
            @Override public void onStopDiscoveryFailed(String type, int error) {}
            @Override public void onStartDiscoveryFailed(String type, int error) {
                main.post(() -> {
                    if (discovery == this) {
                        Log.d("NuvioDrop", "Bonjour discovery could not start: " + error);
                        stopBonjour();
                    }
                });
            }
            @Override public void onServiceFound(NsdServiceInfo service) {
                main.post(() -> {
                    if (discovery != this || visible.size() >= 64) return;
                    String key = serviceKey(service);
                    if (!visible.add(key)) return;
                    if (Build.VERSION.SDK_INT >= 34 && trackModern(service, key)) return;
                    pending.add(service);
                    resolveNext();
                });
            }
            @Override public void onServiceLost(NsdServiceInfo service) {
                main.post(() -> {
                    if (discovery != this) return;
                    String key = serviceKey(service);
                    visible.remove(key);
                    retried.remove(key);
                    pending.removeIf(item -> serviceKey(item).equals(key));
                    if (Build.VERSION.SDK_INT >= 34) untrack(trackers.remove(key));
                    lost(key, service.getServiceName());
                });
            }
        };
        try {
            nsd.discoverServices(SERVICE, NsdManager.PROTOCOL_DNS_SD, discovery);
        } catch (IllegalArgumentException | SecurityException error) {
            Log.d("NuvioDrop", "Bonjour discovery could not start", error);
            stopBonjour();
        }
    }

    void stop() {
        generation++;
        if (windows != null) windows.stop();
        windows = null;
        stopBonjour();
        resolved.clear();
    }

    private void stopBonjour() {
        if (discovery != null) {
            try { nsd.stopServiceDiscovery(discovery); }
            catch (IllegalArgumentException | SecurityException ignored) {}
        }
        discovery = null;
        if (Build.VERSION.SDK_INT >= 34) {
            for (NsdManager.ServiceInfoCallback tracker : trackers.values()) untrack(tracker);
            trackers.clear();
        }
        if (multicast != null && multicast.isHeld()) multicast.release();
        multicast = null;
        pending.clear();
        visible.clear();
        retried.clear();
    }

    @SuppressWarnings("deprecation") // getAllNetworks finds local Wi-Fi when mobile data is the default.
    private void scanWindows(WindowsDiscovery broadcast, int scan) {
        try {
            Network active = connections.getActiveNetwork();
            if (active == null) return;
            NetworkCapabilities caps = connections.getNetworkCapabilities(active);
            if (caps == null || caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return;
            Network local = localTransport(caps) ? active : null;
            if (local == null && caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) {
                for (Network candidate : connections.getAllNetworks()) {
                    NetworkCapabilities other = connections.getNetworkCapabilities(candidate);
                    if (other != null && other.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return;
                    if (local == null && localTransport(other)
                            && other.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) local = candidate;
                }
            }
            if (local == null) return;
            LinkProperties properties = connections.getLinkProperties(local);
            if (properties == null) return;
            ArrayList<InetAddress> destinations = new ArrayList<>();
            for (LinkAddress link : properties.getLinkAddresses()) {
                if (!(link.getAddress() instanceof Inet4Address) || link.getPrefixLength() < 1
                        || link.getPrefixLength() > 30 || !Wire.privateIp(link.getAddress().getHostAddress())) continue;
                int address = ipv4(link.getAddress());
                byte[] target = ByteBuffer.allocate(4).putInt(address | ~prefixMask(link.getPrefixLength())).array();
                destinations.add(InetAddress.getByAddress(target));
            }
            broadcast.scan(destinations, local.equals(active) ? null : local::bindSocket, peer -> {
                if (!sameSubnet(peer.ip, properties)) return;
                main.post(() -> {
                    if (generation == scan) remember("udp|" + peer.ip, peer);
                });
            });
        } catch (IOException | SecurityException error) {
            Log.d("NuvioDrop", "Windows broadcast discovery unavailable", error);
        }
    }

    private String serviceKey(NsdServiceInfo service) {
        Network network = Build.VERSION.SDK_INT >= 34 ? service.getNetwork() : null;
        return service.getServiceName() + "|" + (network == null ? "" : network.getNetworkHandle());
    }

    @android.annotation.TargetApi(34)
    private boolean trackModern(NsdServiceInfo service, String key) {
        NsdManager.ServiceInfoCallback callback = new NsdManager.ServiceInfoCallback() {
            @Override public void onServiceInfoCallbackRegistrationFailed(int error) {
                if (trackers.remove(key, this) && visible.contains(key)) {
                    pending.add(service);
                    resolveNext();
                }
            }
            @Override public void onServiceUpdated(NsdServiceInfo info) {
                if (trackers.get(key) == this && visible.contains(key)) publish(key, info);
            }
            @Override public void onServiceLost() {
                if (trackers.get(key) == this) lost(key, service.getServiceName());
            }
            @Override public void onServiceInfoCallbackUnregistered() {}
        };
        trackers.put(key, callback);
        try {
            nsd.registerServiceInfoCallback(service, main::post, callback);
            return true;
        } catch (IllegalArgumentException | IllegalStateException | SecurityException unavailable) {
            trackers.remove(key);
            return false;
        }
    }

    @android.annotation.TargetApi(34)
    private void untrack(NsdManager.ServiceInfoCallback callback) {
        if (callback == null) return;
        try { nsd.unregisterServiceInfoCallback(callback); }
        catch (IllegalArgumentException | IllegalStateException | SecurityException ignored) {}
    }

    private void lost(String key, String name) {
        if (resolved.remove(key) == null) return;
        for (Wire.Peer other : resolved.values()) {
            if (other.name.equals(name)) { listener.found(other); return; }
        }
        listener.lost(name);
    }

    @SuppressWarnings("deprecation") // Serialized resolution also works on Android 8–13.
    private void resolveNext() {
        if (resolving || discovery == null || pending.isEmpty()) return;
        NsdServiceInfo candidate = pending.remove();
        String key = serviceKey(candidate);
        NsdManager.DiscoveryListener generation = discovery;
        resolving = true;
        try {
            nsd.resolveService(candidate, new NsdManager.ResolveListener() {
                @Override public void onResolveFailed(NsdServiceInfo failed, int error) {
                    main.post(() -> {
                        resolving = false;
                        if (discovery == generation && retried.add(key)) {
                            main.postDelayed(() -> {
                                if (discovery != generation || !visible.contains(key)) return;
                                pending.add(candidate);
                                resolveNext();
                            }, 600);
                        }
                        resolveNext();
                    });
                }
                @Override public void onServiceResolved(NsdServiceInfo service) {
                    main.post(() -> {
                        resolving = false;
                        if (discovery == generation && visible.contains(key)) publish(key, service);
                        resolveNext();
                    });
                }
            });
        } catch (IllegalArgumentException | SecurityException error) {
            resolving = false;
            resolveNext();
        }
    }

    @SuppressWarnings("deprecation")
    private void publish(String key, NsdServiceInfo service) {
        Map<String,byte[]> fields = service.getAttributes();
        String ip = attribute(fields, "ip");
        if (ip.isEmpty()) {
            if (Build.VERSION.SDK_INT >= 34) {
                for (InetAddress address : service.getHostAddresses()) {
                    if (address instanceof Inet4Address && Wire.privateIp(address.getHostAddress())) {
                        ip = address.getHostAddress();
                        break;
                    }
                }
            } else if (service.getHost() instanceof Inet4Address) ip = service.getHost().getHostAddress();
        }
        String port = attribute(fields, "port");
        try {
            Wire.Peer peer = new Wire.Peer(service.getServiceName(), ip, port.isEmpty() ? service.getPort() : Integer.parseInt(port),
                    attribute(fields, "pin"), !"0".equals(attribute(fields, "nearby")));
            remember(key, peer);
        } catch (IllegalArgumentException incomplete) {
            // Modern discovery may deliver TXT or addresses in a subsequent update.
        }
    }

    private void remember(String key, Wire.Peer peer) {
        Wire.Peer prior = resolved.put(key, peer);
        if (prior == null || !prior.identity().equals(peer.identity()) || !prior.ip.equals(peer.ip)
                || prior.port != peer.port || prior.nearby != peer.nearby) listener.found(peer);
    }

    private static String attribute(Map<String, byte[]> fields, String key) {
        byte[] raw = fields.get(key);
        return raw == null ? "" : new String(raw, StandardCharsets.UTF_8);
    }

    @SuppressWarnings("deprecation")
    Wire connect(Wire.Peer peer) throws Exception {
        Network active = connections == null ? null : connections.getActiveNetwork();
        NetworkCapabilities caps = active == null ? null : connections.getNetworkCapabilities(active);
        if (localTransport(caps)) return new Wire(peer);

        if (caps != null) {
            Network direct = null;
            boolean local = false, vpn = caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN);
            for (Network candidate : connections.getAllNetworks()) {
                NetworkCapabilities other = connections.getNetworkCapabilities(candidate);
                if (other == null) continue;
                vpn |= other.hasTransport(NetworkCapabilities.TRANSPORT_VPN);
                if (localTransport(other)) {
                    local = true;
                    if (direct == null && other.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                            sameSubnet(peer.ip, connections.getLinkProperties(candidate))) direct = candidate;
                }
            }
            if (local && vpn) return new Wire(peer);
            if (direct != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) {
                // Wi-Fi without internet can be attached while cellular remains the default.
                final Network onLink = direct;
                return new Wire(peer, url -> (HttpsURLConnection) onLink.openConnection(url, Proxy.NO_PROXY));
            }
        }
        throw new IOException("Подключи телефон к той же сети Wi-Fi, что и компьютер. Android должен использовать её для подключения.");
    }

    private static boolean localTransport(NetworkCapabilities caps) {
        return caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
                || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET));
    }

    private static boolean sameSubnet(String ip, LinkProperties properties) {
        if (properties == null) return false;
        int remote = 0;
        for (String part : ip.split("\\.")) remote = remote << 8 | Integer.parseInt(part);
        for (LinkAddress link : properties.getLinkAddresses()) {
            if (!(link.getAddress() instanceof Inet4Address) || link.getPrefixLength() == 0) continue;
            int address = ipv4(link.getAddress());
            int mask = prefixMask(link.getPrefixLength());
            if ((remote & mask) == (address & mask)) return true;
        }
        return false;
    }

    private static int ipv4(InetAddress address) { return ByteBuffer.wrap(address.getAddress()).getInt(); }

    private static int prefixMask(int prefix) { return -1 << (32 - prefix); }
}
