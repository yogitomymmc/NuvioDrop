package com.nuviodrop.sender;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.List;
import java.util.UUID;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;

final class WindowsDiscovery {
    private static final String MAGIC = "NUVIODROP1 ";
    private static final int PORT = 43870;
    private static final int MAX_PACKET = 320;
    private static final int[] RESPONSE_WINDOWS_MS = {850, 1500, 3200, 5000};

    interface BindNetwork { void bind(DatagramSocket socket) throws IOException; }

    private volatile DatagramSocket active;
    private volatile boolean stopped;

    void stop() {
        stopped = true;
        DatagramSocket socket = active;
        if (socket != null) socket.close();
    }

    void scan(List<InetAddress> destinations, BindNetwork network, Consumer<Wire.Peer> found) throws IOException {
        if (destinations.isEmpty() || stopped) return;
        try (DatagramSocket socket = new DatagramSocket(null)) {
            active = socket;
            if (stopped) return;
            if (network != null) network.bind(socket);
            socket.bind(new InetSocketAddress(0));
            socket.setBroadcast(true);
            DatagramPacket reply = new DatagramPacket(new byte[MAX_PACKET + 1], MAX_PACKET + 1);
            for (int window : RESPONSE_WINDOWS_MS) {
                if (stopped) return;
                String challenge = MAGIC + UUID.randomUUID().toString().replace("-", "");
                byte[] query = Arrays.copyOf(challenge.getBytes(StandardCharsets.US_ASCII), MAX_PACKET);
                boolean sent = false;
                IOException sendError = null;
                for (InetAddress destination : destinations) {
                    try {
                        socket.send(new DatagramPacket(query, query.length, destination, PORT));
                        sent = true;
                    } catch (IOException error) { sendError = error; }
                }
                if (!sent && sendError != null) throw sendError;

                long deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(window);
                while (!stopped) {
                    long remaining = deadline - System.nanoTime();
                    if (remaining <= 0) break;
                    socket.setSoTimeout((int) Math.max(1, TimeUnit.NANOSECONDS.toMillis(remaining)));
                    reply.setLength(reply.getData().length);
                    try { socket.receive(reply); }
                    catch (SocketTimeoutException timeout) { break; }
                    Wire.Peer peer = readReply(reply, challenge);
                    if (peer != null) found.accept(peer);
                }
            }
        } finally {
            active = null;
        }
    }

    static Wire.Peer readReply(DatagramPacket packet, String challenge) {
        if (packet.getLength() > MAX_PACKET) return null;
        String text = new String(packet.getData(), packet.getOffset(), packet.getLength(), StandardCharsets.UTF_8);
        String[] parts = text.split("\n", -1);
        if (parts.length != 5 || !parts[0].equals(challenge) || !parts[2].matches("[0-9]{1,5}")
                || !("1".equals(parts[4]) || "0".equals(parts[4]))) return null;
        try {
            return new Wire.Peer(parts[1], packet.getAddress().getHostAddress(), Integer.parseInt(parts[2]),
                    parts[3], "1".equals(parts[4]));
        } catch (IllegalArgumentException incomplete) { return null; }
    }
}
