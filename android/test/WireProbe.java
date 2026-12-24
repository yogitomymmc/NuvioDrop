package com.nuviodrop.sender;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import java.util.UUID;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;

import javax.net.ssl.SSLHandshakeException;

/** Host-side protocol test. A receiver must approve the emitted pair and offer prompts. */
public final class WireProbe {
    public static void main(String[] args) throws Exception {
        Wire.Peer peer = new Wire.Peer("NuvioDrop test", args[0], Integer.parseInt(args[1]), args[2], false);
        Path files = Paths.get(args[3]);
        Wire wire = new Wire(peer);

        String otherPin = (peer.pin.charAt(0) == '0' ? "1" : "0") + peer.pin.substring(1);
        Wire wrong = new Wire(new Wire.Peer(peer.name, peer.ip, peer.port, otherPin, false));
        try {
            wrong.pair(new Wire.Pairing(peer), new Wire.Operation());
            throw new AssertionError("Unpinned certificate accepted");
        } catch (SSLHandshakeException expected) {}

        byte[] pdf = "%PDF-1.6\nNuvioDrop Android protocol test\n".getBytes(StandardCharsets.UTF_8);
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        try (ZipOutputStream zip = new ZipOutputStream(bytes)) {
            zip.putNextEntry(new ZipEntry("probe.txt"));
            zip.write(pdf);
            zip.closeEntry();
        }
        Wire.StagedFile document = stage(files, "Probe.pdf", "pdf", pdf);
        Wire.StagedFile archive = stage(files, "Probe.zip", "zip", bytes.toByteArray());
        ByteArrayOutputStream wordBytes = new ByteArrayOutputStream();
        try (ZipOutputStream zip = new ZipOutputStream(wordBytes)) {
            entry(zip,"[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
                    + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
                    + "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            entry(zip,"_rels/.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                    + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            entry(zip,"word/document.xml","<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">"
                    + "<w:body><w:p><w:r><w:t>NuvioDrop test</w:t></w:r></w:p></w:body></w:document>");
        }
        Wire.StagedFile word = stage(files, "Probe.docx", "docx", wordBytes.toByteArray());
        Wire.StagedFile bare = stage(files, "README", "", "NuvioDrop".getBytes(StandardCharsets.UTF_8));
        List<Wire.StagedFile> batch = Arrays.asList(document, archive, word, bare);
        try {
            wire.offer(batch, UUID.randomUUID(), true, Wire.secret(), new Wire.Operation());
            throw new AssertionError("Unauthenticated offer accepted");
        } catch (Wire.ReplyError expected) { require(expected.status == 401, "HTTP 401"); }

        Wire.Pairing pairing = new Wire.Pairing(peer);
        System.out.println("Code: " + pairing.code);
        wire.pair(pairing, new Wire.Operation());
        try {
            wire.offer(batch, UUID.randomUUID(), false, pairing.key, new Wire.Operation());
            throw new AssertionError("Receiver unexpectedly accepted BLE mode");
        } catch (Wire.ReplyError expected) { require(expected.status == 403, "HTTP 403"); }

        String accepted = wire.offer(batch, UUID.randomUUID(), true, pairing.key, new Wire.Operation());
        require(wire.upload(0, accepted, document, new Wire.Operation(), null) == 1, "First receipt");
        require(wire.upload(1, accepted, archive, new Wire.Operation(), null) == 2, "Second receipt");
        require(wire.upload(2, accepted, word, new Wire.Operation(), null) == 3, "DOCX receipt");
        require(wire.upload(3, accepted, bare, new Wire.Operation(), null) == 4, "No-extension receipt");
        require(wire.saved(accepted, new Wire.Operation()) == 4, "Final receipt");

        String stopped = wire.offer(Collections.singletonList(document), UUID.randomUUID(), true, pairing.key, new Wire.Operation());
        wire.cancel(stopped);
        try {
            wire.upload(0, stopped, document, new Wire.Operation(), null);
            throw new AssertionError("Cancelled session accepted a file");
        } catch (Wire.ReplyError expected) { require(expected.status == 401, "Cancelled session"); }
        System.out.println("Android protocol probe passed");
    }

    private static void entry(ZipOutputStream zip, String path, String content) throws Exception {
        zip.putNextEntry(new ZipEntry(path));
        zip.write(content.getBytes(StandardCharsets.UTF_8));
        zip.closeEntry();
    }

    private static Wire.StagedFile stage(Path folder, String name, String ext, byte[] payload) throws Exception {
        File path = Files.write(folder.resolve(name), payload).toFile();
        return new Wire.StagedFile(path, name, ext, Wire.hex(Wire.sha256().digest(payload)), payload.length);
    }

    private static void require(boolean valid, String step) {
        if (!valid) throw new AssertionError(step);
    }
}
