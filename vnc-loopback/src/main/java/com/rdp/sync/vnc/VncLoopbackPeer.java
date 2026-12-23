// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc;

import java.awt.image.BufferedImage;
import java.io.*;
import java.math.BigInteger;
import java.net.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.*;
import java.util.*;
import java.util.concurrent.TimeUnit;
import java.util.zip.*;
import javax.crypto.Cipher;
import javax.crypto.spec.SecretKeySpec;
import javax.imageio.ImageIO;
import javax.net.ssl.*;
import org.apache.sshd.common.config.keys.KeyUtils;
import org.apache.sshd.common.digest.BuiltinDigests;
import org.apache.sshd.common.keyprovider.KeyPairProvider;
import org.apache.sshd.common.session.Session;
import org.apache.sshd.common.util.net.SshdSocketAddress;
import org.apache.sshd.server.SshServer;
import org.apache.sshd.server.forward.StaticDecisionForwardingFilter;

/** Independent, fixed loopback peer for JVM and Windows tests. Has no command or file channels. */
public final class VncLoopbackPeer implements AutoCloseable {
    private static final String LOCAL = "127.0.0.1";
    private static final String USER = "测试";
    private static final SecureRandom random = new SecureRandom();
    private final ServerSocket listener;
    private final String mode;
    public final String secret;
    public final int port;
    private SshServer ssh;
    public String pin = "-";
    public int sshPort;
    private SSLContext context;
    public String fingerprint = "-";

    public VncLoopbackPeer(String mode) throws Exception {
        this.mode = mode;
        String generated = UUID.randomUUID().toString();
        secret = mode.equals("short") ? generated.substring(0, 4) : generated + "🍎";
        listener = new ServerSocket(0, 4, InetAddress.getByName(LOCAL));
        listener.setSoTimeout(20000);
        port = listener.getLocalPort();
        if (mode.equals("tls") || mode.equals("changed")) tlsContext();
        if (mode.equals("ssh")) {
            var generator = KeyPairGenerator.getInstance("RSA");
            generator.initialize(2048);
            var key = generator.generateKeyPair();
            ssh = SshServer.setUpDefaultServer();
            ssh.setHost(LOCAL);
            ssh.setPort(0);
            ssh.setKeyPairProvider(KeyPairProvider.wrap(key));
            ssh.setPasswordAuthenticator((user, value, session) -> user.equals("fixture") && secret.equals(value));
            ssh.setForwardingFilter(new StaticDecisionForwardingFilter(false) {
                @Override public boolean canConnect(Type type, SshdSocketAddress address, Session session) {
                    return type == Type.Direct && LOCAL.equals(address.getHostName()) && address.getPort() == port;
                }
            });
            ssh.start();
            pin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.getPublic());
            sshPort = ssh.getPort();
        }
    }

    private void tlsContext() throws Exception {
        var dir = Files.createTempDirectory("rfb-");
        var file = dir.resolve("leaf.p12");
        String pass = UUID.randomUUID().toString();
        try {
            var keytool = Path.of(System.getProperty("java.home"), "bin", File.separatorChar == '\\' ? "keytool.exe" : "keytool");
            var builder = new ProcessBuilder(keytool.toString(), "-genkeypair", "-alias", "leaf", "-keyalg", "RSA",
                "-keysize", "2048", "-storetype", "PKCS12", "-keystore", file.toString(),
                "-storepass:env", "VNC_TEST_PHRASE", "-dname", "CN=localhost", "-validity", "1", "-noprompt")
                .redirectError(ProcessBuilder.Redirect.DISCARD).redirectOutput(ProcessBuilder.Redirect.DISCARD);
            builder.environment().put("VNC_TEST_PHRASE", pass);
            var tool = builder.start();
            try { check(tool.waitFor(30, TimeUnit.SECONDS) && tool.exitValue() == 0, "test certificate"); }
            finally { if (tool.isAlive()) tool.destroyForcibly(); }
            var store = KeyStore.getInstance("PKCS12");
            try (var stream = Files.newInputStream(file)) { store.load(stream, pass.toCharArray()); }
            var manager = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm());
            manager.init(store, pass.toCharArray());
            context = SSLContext.getInstance("TLS");
            context.init(manager.getKeyManagers(), null, random);
            fingerprint = HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(store.getCertificate("leaf").getEncoded()));
        } finally { Files.deleteIfExists(file); Files.deleteIfExists(dir); }
    }

    private static void check(boolean ok, String step) {
        if (!ok) throw new IllegalStateException("RFB peer failed at " + step);
    }
    private static byte[] read(DataInputStream in, int length) throws IOException {
        check(length >= 0 && length <= 1048576, "bounded payload");
        byte[] b = new byte[length];
        in.readFully(b);
        return b;
    }

    public void serve() throws Exception {
        if (mode.equals("noLeaf")) {
            context = SSLContext.getInstance("TLS");
            context.init(new KeyManager[0], null, random);
            connection(257, false);
            return;
        }
        if (context == null) { connection(0, false); return; }
        connection(262, true); // No username, challenge or ClientInit before approval.
        if (mode.equals("changed")) return;
        for (int type : new int[]{262, 261, 260, 259, 258, 257}) connection(type, false);
    }

    private void connection(int sub, boolean reject) throws Exception {
        try (var socket = listener.accept()) {
            socket.setSoTimeout(12000);
            socket.setTcpNoDelay(true);
            var in = new DataInputStream(socket.getInputStream());
            var out = new DataOutputStream(socket.getOutputStream());
            String minor = switch (mode) { case "none33" -> "003"; case "none37", "rejectLogin37" -> "007";
                case "apple", "classic" -> "889"; default -> "008"; };
            out.writeBytes("RFB 003." + minor + "\n");
            String wanted = "RFB 003." + (minor.equals("889") ? "008" : minor) + "\n";
            check(new String(read(in, 12), StandardCharsets.US_ASCII).equals(wanted), "version");
            if (mode.startsWith("reject")) {
                rejectConnection(in, out);
                return;
            }
            int type = switch (mode) { case "apple" -> 30; case "classic", "short", "ssh" -> 2;
                case "tls", "changed", "plain", "noLeaf" -> 19; default -> 1; };
            if (mode.equals("none33")) out.writeInt(1);
            else {
                byte[] offer = switch (type) { case 30, 2 -> new byte[]{3, 1, 2, 30};
                    case 19 -> new byte[]{4, 1, 2, 30, 19}; default -> new byte[]{1, 1}; };
                out.write(offer);
                if (mode.equals("downgrade")) {
                    check(in.read() == -1, "pinned downgrade accepted");
                    return;
                }
                check(in.readUnsignedByte() == type, "security choice");
            }
            if (type == 2) classic(in, out);
            if (type == 30) apple(in, out);
            if (type == 19) {
                out.writeShort(2);
                check(in.readUnsignedShort() == 2, "VeNCrypt version");
                out.writeByte(0);
                out.writeByte(mode.equals("plain") ? 1 : 2);
                out.writeInt(256);
                if (mode.equals("plain")) {
                    check(in.read() == -1, "unencrypted plain selected");
                    return;
                }
                out.writeInt(sub);
                check(in.readInt() == sub, "VeNCrypt subtype");
                out.writeByte(1);
                var tls = (SSLSocket)context.getSocketFactory().createSocket(socket, LOCAL, socket.getPort(), false);
                tls.setUseClientMode(false);
                if (mode.equals("noLeaf")) {
                    try { tls.startHandshake(); }
                    catch (SSLHandshakeException expected) { return; }
                    throw new IllegalStateException("RFB peer failed at certificate requirement");
                }
                tls.startHandshake();
                in = new DataInputStream(tls.getInputStream());
                out = new DataOutputStream(tls.getOutputStream());
                if (reject) {
                    try { check(in.read() == -1, "no credential before trust"); }
                    catch (SocketException | SSLException closed) { /* A closed TLS carrier has no application data. */ }
                    return;
                }
                if (sub == 258 || sub == 261) classic(in, out);
                if (sub == 259 || sub == 262) {
                    int u = in.readInt(), p = in.readInt();
                    check(Arrays.equals(read(in, u), USER.getBytes(StandardCharsets.UTF_8)), "TLS user");
                    check(Arrays.equals(read(in, p), secret.getBytes(StandardCharsets.UTF_8)), "TLS secret");
                }
            }
            if (type != 1 || minor.equals("008")) out.writeInt(0);
            check(in.readUnsignedByte() == 1, "shared flag");
            out.writeShort(2); out.writeShort(1); out.write(new byte[16]); out.writeInt(0);
            check(in.readInt() == 0, "pixel header");
            check(Arrays.equals(read(in, 16), new byte[]{32,24,0,1,0,-1,0,-1,0,-1,16,8,0,0,0,0}), "pixel format");
            encodings(in, 6, 5);
            request(in, 3, false, 2, 1);
            if (mode.equals("frames")) { frames(in, out); return; }
            if (mode.equals("resize")) { resize(in, out); return; }
            if (mode.equals("quality")) { quality(in, out); return; }
            if (mode.equals("cursor")) { cursor(in, out); return; }
            if (mode.equals("cursorLimit")) {
                out.writeInt(1); rect(out, 0, 0, 257, 1, -239);
                check(in.read() == -1, "oversized cursor");
                return;
            }
            if (mode.equals("ios")) {
                // TrollVNC supports Provide but not Notify. The client must send the text immediately.
                cut(out, 0x17000001, new byte[4]);
                check(cut(in, 0x1f000001).length == 4, "iOS capabilities");
            }
            out.writeInt(1);
            rect(out, 0, 0, 2, 1, 0);
            out.writeInt(0x03020100); out.writeInt(0x06050400);
            request(in, 3, true, 2, 1);
            if (mode.equals("ios")) {
                expectClipboard(in, "粘贴🍎\r\n\0");
                key(in, 0xffeb, true);
                key(in, 'v', true);
                key(in, 'v', false);
                key(in, 0xffeb, false);
                key(in, 0xff1b, true);
                key(in, 0xff1b, false);
            }
            if (mode.equals("short")) {
                check(in.readInt() == (6 << 24) && in.readInt() == 2 &&
                    in.readUnsignedByte() == 0xe9 && in.readUnsignedByte() == 10, "Latin-1 clipboard fallback");
            }
        }
    }

    private void rejectConnection(DataInputStream in, DataOutputStream out) throws Exception {
        boolean login = mode.startsWith("rejectLogin");
        if (login) {
            out.writeByte(1); out.writeByte(2);
            check(in.readUnsignedByte() == 2, "rejected login security");
            classic(in, out);
        }
        // Send the status and optional diagnostic together, even if the client immediately closes.
        var reply = new DataOutputStream(new BufferedOutputStream(out));
        if (login) reply.writeInt(1); else reply.writeByte(0);
        rejectionReason(reply, login);
        reply.flush();
    }

    private void rejectionReason(DataOutputStream out, boolean login) throws IOException {
        if (mode.endsWith("Eof")) return;
        if (mode.endsWith("Truncated")) { out.writeInt(8); out.writeByte(42); return; }
        if (mode.endsWith("Oversize")) { out.writeInt(1025); out.write("Z".repeat(1025).getBytes(StandardCharsets.US_ASCII)); return; }
        if (mode.endsWith("Negative")) { out.writeInt(-1); return; }
        if (mode.endsWith("Empty")) { out.writeInt(0); return; }
        var data = new ByteArrayOutputStream();
        if (mode.endsWith("Limit")) {
            // The 200th UTF-16 code unit starts a surrogate pair. Do not split it.
            data.writeBytes(("x".repeat(199) + "🍎" + "y".repeat(821)).getBytes(StandardCharsets.UTF_8));
        } else if (login) {
            data.writeBytes(("  登录被拒绝\u202e" + USER + "   " + secret + "\t").getBytes(StandardCharsets.UTF_8));
            data.write(0xff);
        } else {
            data.writeBytes(" Too  many\r\n authentication\tfailures\0".getBytes(StandardCharsets.UTF_8));
        }
        out.writeInt(data.size());
        data.writeTo(out);
    }

    private void classic(DataInputStream in, DataOutputStream out) throws Exception {
        byte[] challenge = new byte[16];
        random.nextBytes(challenge);
        out.write(challenge);
        byte[] key = new byte[8], raw = Arrays.copyOf(secret.getBytes(StandardCharsets.UTF_8), 8);
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 8; j++) key[i] |= (byte)(((raw[i] >>> j) & 1) << (7 - j));
        var des = Cipher.getInstance("DES/ECB/NoPadding");
        des.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "DES"));
        check(Arrays.equals(des.doFinal(read(in, 16)), challenge), "classic response");
    }

    private static byte[] fixed(BigInteger value) {
        var bytes = value.toByteArray();
        var result = new byte[65]; // Force at least one leading zero in the shared secret.
        System.arraycopy(bytes, 0, result, 65 - bytes.length, bytes.length);
        return result;
    }
    private void apple(DataInputStream in, DataOutputStream out) throws Exception {
        var p = BigInteger.probablePrime(512, random);
        var priv = new BigInteger(240, random);
        out.writeShort(5); out.writeShort(65);
        out.write(fixed(p)); out.write(fixed(BigInteger.valueOf(5).modPow(priv, p)));
        var encrypted = read(in, 128);
        var pub = new BigInteger(1, read(in, 65));
        check(pub.compareTo(BigInteger.ONE) > 0 && pub.compareTo(p) < 0, "Apple public value");
        var shared = fixed(pub.modPow(priv, p));
        var aes = Cipher.getInstance("AES/ECB/NoPadding");
        aes.init(Cipher.DECRYPT_MODE, new SecretKeySpec(MessageDigest.getInstance("MD5").digest(shared), "AES"));
        var plain = aes.doFinal(encrypted);
        var expected = new byte[128];
        System.arraycopy(USER.getBytes(StandardCharsets.UTF_8), 0, expected, 0, USER.getBytes(StandardCharsets.UTF_8).length);
        var bytes = secret.getBytes(StandardCharsets.UTF_8);
        System.arraycopy(bytes, 0, expected, 64, bytes.length);
        check(MessageDigest.isEqual(expected, plain), "Apple credential block");
    }

    private static void encodings(DataInputStream in, int quality, int level) throws IOException {
        check(in.readUnsignedShort() == 512, "SetEncodings");
        var ids = new HashSet<Integer>();
        for (int i = in.readUnsignedShort(); i > 0; --i) ids.add(in.readInt());
        check(ids.containsAll(List.of(0,1,5,6,7,16,-260,-308,-223,-224,-239,-312,-313,0xc0a1e5ce)), "encodings");
        check(ids.contains(quality - 32) && ids.contains(level - 256), "quality and compression hints");
    }

    private static void layout(DataOutputStream out, int reason, int status, int w, int h, int id) throws IOException {
        out.writeInt(1);
        rect(out, reason, status, w, h, -308);
        int count = status != 0 ? 0 : w == 2 ? 2 : 1;
        out.writeInt(count << 24);
        for (int i = 0; i < count; ++i) {
            out.writeInt(id + i); out.writeShort(i); out.writeShort(0);
            out.writeShort(w / count); out.writeShort(h); out.writeInt(0x80000020 | i);
        }
    }

    private static void expectResize(DataInputStream in, int w, int h, int id) throws IOException {
        check(in.readUnsignedShort() == 0xfb00 && in.readUnsignedShort() == w && in.readUnsignedShort() == h
            && in.readUnsignedShort() == 256 && in.readInt() == id && in.readInt() == 0
            && in.readUnsignedShort() == w && in.readUnsignedShort() == h && in.readInt() == 0x80000020, "SetDesktopSize");
    }

    private static void resize(DataInputStream in, DataOutputStream out) throws IOException {
        layout(out, 0, 0, 2, 1, 0x81234567);
        expectResize(in, 800, 602, 0x81234567);
        request(in, 3, true, 2, 1);
        // Coalesce two viewport changes while awaiting the first result. Reuse the new screen ID.
        layout(out, 1, 0, 800, 602, 73);
        expectResize(in, 1000, 776, 73);
        request(in, 3, false, 800, 602);
        layout(out, 1, 1, 1000, 776, 73);
        request(in, 3, true, 800, 602);
        layout(out, 0, 0, 800, 602, 74);
        request(in, 3, true, 800, 602);
        key(in, 0xff1b, true);
        key(in, 0xff1b, false);
    }

    private static void cursor(DataInputStream in, DataOutputStream out) throws IOException {
        out.writeInt(2);
        rect(out, 0, 0, 2, 1, 0); out.writeInt(0x03020100); out.writeInt(0x06050400);
        rect(out, 8, 1, 9, 2, -239);
        for (int i = 0; i < 18; ++i) out.writeInt(0x332211ee);
        out.writeInt(0x80ff407f); // Row padding is deliberately nonzero.
        request(in, 3, true, 2, 1);
        out.writeInt(1); rect(out, 0, 0, 0, 0, -239);
        request(in, 3, true, 2, 1);
    }

    private static void quality(DataInputStream in, DataOutputStream out) throws IOException {
        out.writeInt(248 << 24); out.writeInt(0x80000001); out.writeByte(0);
        check(in.readInt() == (248 << 24) && in.readInt() == 1 && in.readUnsignedByte() == 0, "Fence support");
        // Both clients use a deterministic monotonic clock. The server echoes actual Fence probes.
        for (int i = 1; i <= 41; ++i) {
            out.writeInt(1); rect(out, 0, 0, 1, 1, 0); out.writeInt(0x03020100);
            request(in, 3, true, 2, 1);
            if (i % 20 == 1) {
                check(in.readInt() == (248 << 24) && in.readInt() == Integer.MIN_VALUE && in.readUnsignedByte() == 8,
                    "quality ping");
                long stamp = in.readLong();
                check(stamp == (i - 1) * 100L, "ping interval");
                out.writeInt(248 << 24); out.writeInt(0); out.writeByte(8); out.writeLong(stamp);
            }
            if (i == 1) {
                encodings(in, 8, 3); encodings(in, 3, 8); encodings(in, 6, 5); encodings(in, 6, 5);
            }
        }
        encodings(in, 3, 8);
        key(in, 0xff1b, true); key(in, 0xff1b, false);
    }

    private static void request(DataInputStream in, int type, boolean flag, int w, int h) throws IOException {
        check(in.readUnsignedByte() == type && in.readBoolean() == flag && in.readInt() == 0 &&
            in.readUnsignedShort() == w && in.readUnsignedShort() == h, "update request");
    }
    private static void rect(DataOutputStream out, int x, int y, int w, int h, int type) throws IOException {
        out.writeShort(x); out.writeShort(y); out.writeShort(w); out.writeShort(h); out.writeInt(type);
    }

    private static final byte[] BGR = {0x33,0x22,0x11}, RGB = {0x11,0x22,0x33};
    private static byte[] repeat(byte[] value, int count) {
        var bytes = new ByteArrayOutputStream();
        for (int i = 0; i < count; i++) bytes.writeBytes(value);
        return bytes.toByteArray();
    }
    private static void compact(DataOutputStream out, byte[] data) throws IOException {
        int size = data.length;
        if (size >= 128) { out.writeByte(size | 128); size >>>= 7; }
        if (size >= 128) { out.writeByte(size | 128); size >>>= 7; }
        out.writeByte(size);
        out.write(data);
    }
    private static void compressed(DataOutputStream out, Deflater def, byte[] data, boolean tight) throws IOException {
        byte[] block = new byte[4096];
        def.setInput(data);
        int n = def.deflate(block, 0, block.length, Deflater.SYNC_FLUSH);
        check(n > 0 && n < block.length, "deflate segment");
        if (tight) compact(out, Arrays.copyOf(block, n));
        else { out.writeInt(n); out.write(block, 0, n); }
    }

    private static void pixels(DataOutputStream out) throws Exception {
        out.writeInt(65535); // Unknown rectangle count, terminated by LastRect.
        rect(out, 0, 0, 8, 24, -308);
        out.writeInt(1 << 24); out.writeInt(1); out.writeInt(0);
        out.writeShort(8); out.writeShort(24); out.writeInt(0);
        var bgra = repeat(new byte[]{0x33,0x22,0x11,0}, 8);
        rect(out, 0, 0, 8, 1, 0); out.write(bgra);
        rect(out, 0, 1, 8, 1, 1); out.writeInt(0);
        rect(out, 0, 2, 8, 1, 5);
        out.writeByte(26); out.writeInt(0x33221100); out.writeByte(1);
        out.writeInt(0xefcdab00); out.writeByte(0x10); out.writeByte(0x10);
        var streams = new Deflater[6];
        Arrays.setAll(streams, i -> new Deflater());
        try {
            for (int row = 3; row <= 4; ++row) {
                rect(out, 0, row, 8, 1, 6);
                compressed(out, streams[4], bgra, false);
            }
            int row = 5;
            for (int mode : new int[]{0,1,2,128,130}) {
                rect(out, 0, row++, 8, 1, 16);
                var tile = new ByteArrayOutputStream();
                tile.write(mode);
                tile.write(mode == 0 ? repeat(BGR, 8) : BGR);
                if (mode == 2 || mode == 130) tile.write(new byte[]{(byte)0xef,(byte)0xcd,(byte)0xab});
                if (mode == 2) tile.write(0x55);
                if (mode == 128) tile.write(7);
                if (mode == 130) { tile.write(128); tile.write(6); tile.write(1); }
                compressed(out, streams[5], tile.toByteArray(), false);
            }
            rect(out, 0, 10, 8, 1, 7); out.writeByte(0x80); out.write(RGB);
            for (int i = 0; i < 6; ++i) {
                rect(out, 0, 11 + i, 8, 1, 7);
                int stream = i < 4 ? i : 0;
                if (i == 5) streams[stream].reset();
                out.writeByte((stream << 4) | (i == 5 ? 1 : 0));
                compressed(out, streams[stream], repeat(RGB, 8), true);
            }
            for (int n = 2; n <= 3; ++n) {
                rect(out, 0, 15 + n, 8, 1, 7); out.writeByte(0x40); out.writeByte(1); out.writeByte(n - 1);
                out.write(RGB); out.write(new byte[]{(byte)0xab,(byte)0xcd,(byte)0xef});
                if (n == 2) out.writeByte(0x55);
                else { out.write(RGB); out.write(new byte[]{0,1,2,1,0,1,2,1}); }
            }
            rect(out, 0, 19, 8, 2, 7); out.writeByte(0x60); out.writeByte(2);
            compressed(out, streams[2], Arrays.copyOf(RGB, 48), true);
            var image = new BufferedImage(8, 1, BufferedImage.TYPE_INT_RGB);
            for (int x = 0; x < 8; x++) image.setRGB(x, 0, 0x112233);
            for (int i = 0; i < 2; i++) {
                var buffer = new ByteArrayOutputStream();
                check(ImageIO.write(image, i == 0 ? "png" : "jpg", buffer), "fixture codec");
                rect(out, 0, 21 + i, 8, 1, i == 0 ? -260 : 7);
                out.writeByte(i == 0 ? 0xa0 : 0x90);
                compact(out, buffer.toByteArray());
            }
            rect(out, 0, 23, 1, 1, 7); out.writeByte(0); out.write(RGB);
            rect(out, 1, 23, 7, 1, 7); out.writeByte(0x40); out.writeByte(1); out.writeByte(0);
            out.write(RGB); out.writeByte(1); // Seven zero indices and a nonzero padding bit.
            rect(out, 0, 0, 0, 0, -224);
        } finally { for (var def : streams) def.end(); }
    }

    private static void cut(DataOutputStream out, int flags, byte[] data) throws IOException {
        out.writeInt(3 << 24); out.writeInt(-4 - data.length); out.writeInt(flags); out.write(data);
    }
    private static byte[] cut(DataInputStream in, int flags) throws IOException {
        check(in.readInt() == (6 << 24), "ClientCutText");
        int length = -in.readInt();
        check(length >= 4 && in.readInt() == flags, "clipboard flags");
        return read(in, length - 4);
    }
    private static void clipboard(DataInputStream in, DataOutputStream out) throws Exception {
        var utf8 = "中文".getBytes(StandardCharsets.UTF_8);
        out.writeInt(3 << 24); out.writeInt(utf8.length); out.write(utf8);
        out.writeInt(3 << 24); out.writeInt(1); out.writeByte(0xe9);
        cut(out, 0x1f000001, new byte[]{0,16,0,0});
        check(cut(in, 0x1f000001).length == 4, "clipboard capabilities");
        cut(out, 0x08000001, new byte[0]);
        check(cut(in, 0x02000001).length == 0, "clipboard request");
        var text = "剪贴板🍎\r\n\0".getBytes(StandardCharsets.UTF_8);
        var buffer = new ByteArrayOutputStream();
        try (var z = new DataOutputStream(new DeflaterOutputStream(buffer))) { z.writeInt(text.length); z.write(text); }
        cut(out, 0x10000001, buffer.toByteArray());
    }
    private static void expectClipboard(DataInputStream in, String expected) throws IOException {
        var raw = cut(in, 0x10000001);
        try (var data = new DataInputStream(new InflaterInputStream(new ByteArrayInputStream(raw)))) {
            check(Arrays.equals(read(data, data.readInt()), expected.getBytes(StandardCharsets.UTF_8)) &&
                data.read() == -1, "text reply");
        }
    }
    private static void key(DataInputStream in, int symbol, boolean down) throws IOException {
        check(in.readUnsignedByte() == 4 && in.readBoolean() == down && in.readUnsignedShort() == 0 &&
            in.readInt() == symbol, "key event");
    }
    private static void frames(DataInputStream in, DataOutputStream out) throws Exception {
        clipboard(in, out);
        pixels(out);
        request(in, 3, false, 8, 24);
        expectClipboard(in, "回传🍎\r\n\0");
        for (int code : new int[]{0x01004e2d, 0x0101f34e}) {
            key(in, code, true);
            key(in, code, false);
        }
        key(in, 0xffe3, true);
        key(in, 'c', true);
        key(in, 'c', false);
        key(in, 0xffe3, false);
        for (int mask : new int[]{1,0,2,0,4,0,8,0,16,0,32,0,64,0})
            check(in.readUnsignedByte() == 5 && in.readUnsignedByte() == mask &&
                in.readUnsignedShort() == 7 && in.readUnsignedShort() == 23, "pointer clipping");
        for (int[] event : new int[][]{{1,1,2}, {1,6,20}, {0,6,20}, {4,3,4}, {0,3,4}})
            check(in.readUnsignedByte() == 5 && in.readUnsignedByte() == event[0] &&
                in.readUnsignedShort() == event[1] && in.readUnsignedShort() == event[2], "drag and secondary click");
        out.writeByte(150);
        request(in, 150, true, 8, 24);
        out.writeInt(1); rect(out, 0, 0, 1, 1, 0); out.writeInt(0x33221100);
        out.writeInt(248 << 24); out.writeInt(0x80000001); out.writeByte(1); out.writeByte(42);
        check(in.readInt() == (248 << 24) && in.readInt() == 1 && in.readUnsignedShort() == 298,
            "no incremental request during continuous mode");
        out.writeByte(150);
        request(in, 3, true, 8, 24);
        out.writeInt(2); rect(out, 0, 0, 2, 1, -223); rect(out, 0, 0, 2, 1, 0);
        out.writeInt(0x03020100); out.writeInt(0x06050400);
        request(in, 3, false, 2, 1);
        check(in.readInt() == (248 << 24) && in.readInt() == Integer.MIN_VALUE && in.readUnsignedByte() == 8, "ping");
        out.writeInt(248 << 24); out.writeInt(0); out.writeByte(8); out.writeLong(in.readLong());
        out.writeInt(1); rect(out, 0, 0, 2, 1, 1); out.writeInt(0);
        request(in, 3, true, 2, 1);
    }

    public static int[] pixels(byte[] bytes, int width, int height) throws IOException {
        // Keep the Android Kotlin test boundary independent of java.desktop types.
        var image = ImageIO.read(new ByteArrayInputStream(bytes));
        check(image != null && image.getWidth() == width && image.getHeight() == height, "fixture dimensions");
        return image.getRGB(0, 0, width, height, null, 0, width);
    }

    @Override public void close() throws Exception {
        listener.close();
        if (ssh != null) ssh.stop(true);
    }

    public static void main(String[] args) throws Exception {
        try (var peer = new VncLoopbackPeer(args[0])) {
            // Private child pipe. The parent never prints this line or includes it in test reports.
            System.out.println(String.join("\t", "READY", Integer.toString(peer.port), Integer.toString(peer.sshPort),
                peer.pin, Base64.getEncoder().encodeToString(peer.secret.getBytes(StandardCharsets.UTF_8)), peer.fingerprint));
            peer.serve();
        }
    }
}
