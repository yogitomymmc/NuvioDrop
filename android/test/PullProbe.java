package com.nuviodrop.sender;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.nio.file.Files;
import java.nio.file.Path;

/** Runs the same pinned client used by Receive files in the Android app. */
public final class PullProbe {
    public static void main(String[] args) throws Exception {
        Wire.Peer peer = new Wire.Peer("Receiver test", args[0], Integer.parseInt(args[1]), args[2], false);
        Path destination = Path.of(args[3]);
        Wire wire = new Wire(peer);
        Wire.Operation op = new Wire.Operation();
        Wire.Pairing pairing = new Wire.Pairing(peer);
        System.out.println("Code: " + pairing.code);
        wire.pair(pairing, op);
        JSONObject phone = new JSONObject().put("name", "Android test").put("platform", "android");
        JSONObject offer = null;
        long deadline = System.nanoTime() + 15_000_000_000L;
        while (offer == null && System.nanoTime() < deadline) {
            offer = wire.pull("POST", "/pull/open", pairing.key, phone, op).optJSONObject("offer");
            if (offer == null) Thread.sleep(250);
        }
        require(offer != null, "Receiver offered no files");
        String path = "/pull/" + offer.getString("id");
        try {
            wire.download(path + "/0", pairing.key, 0, "0".repeat(64), new ByteArrayOutputStream(), op, ignored -> {});
            throw new AssertionError("Downloaded a file before approval");
        } catch (Wire.ReplyError expected) { require(expected.status == 409, "Approval required"); }
        wire.pull("POST", path + "/accept", pairing.key, null, op);
        JSONArray files = offer.getJSONArray("files");
        require(files.length() == 2, "Two files offered");
        for (int i = 0; i < files.length(); i++) {
            JSONObject item = files.getJSONObject(i);
            ByteArrayOutputStream output = new ByteArrayOutputStream();
            wire.download(path + "/" + i, pairing.key, item.getLong("size"), item.getString("hash"),
                    output, op, ignored -> {});
            Files.write(destination.resolve(item.getString("name")), output.toByteArray());
            JSONObject receipt = wire.pull("POST", path + "/" + i + "/saved", pairing.key, null, op);
            require(receipt.getInt("saved") == i + 1, "Saved receipt");
        }
        wire.pull("DELETE", "/pull/open", pairing.key, null, op);
        System.out.println("Android reverse transfer passed");
    }

    private static void require(boolean valid, String step) {
        if (!valid) throw new AssertionError(step);
    }
}
