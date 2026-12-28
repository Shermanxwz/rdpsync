// SPDX-License-Identifier: GPL-3.0-only
import java.io.*;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.KeyPairGenerator;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;
import org.apache.sshd.common.config.keys.KeyUtils;
import org.apache.sshd.common.digest.BuiltinDigests;
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory;
import org.apache.sshd.common.keyprovider.KeyPairProvider;
import org.apache.sshd.common.session.Session;
import org.apache.sshd.common.util.net.SshdSocketAddress;
import org.apache.sshd.server.forward.StaticDecisionForwardingFilter;
import org.apache.sshd.server.Environment;
import org.apache.sshd.server.ExitCallback;
import org.apache.sshd.server.Signal;
import org.apache.sshd.server.SshServer;
import org.apache.sshd.server.channel.ChannelSession;
import org.apache.sshd.server.command.Command;
import org.apache.sshd.sftp.server.SftpSubsystemFactory;
import org.bouncycastle.crypto.generators.Ed25519KeyPairGenerator;
import org.bouncycastle.crypto.params.Ed25519KeyGenerationParameters;
import org.bouncycastle.crypto.params.Ed25519PrivateKeyParameters;
import org.bouncycastle.crypto.params.Ed25519PublicKeyParameters;
import org.bouncycastle.crypto.util.OpenSSHPrivateKeyUtil;

/** Disposable fixed-response peer shared by WPF and the Android emulator. No OS shell or external host. */
public class WindowsSshFixture {
    private static void require(boolean ok, String step) {
        if (!ok) throw new IllegalStateException("SSH acceptance failed at " + step);
    }

    static final class Probe implements Command {
        private final CompletableFuture<Boolean> resized = new CompletableFuture<>();
        private final CompletableFuture<Boolean> receipt;
        private InputStream input;
        private OutputStream output;
        private ExitCallback exit;
        private Thread worker;

        Probe(CompletableFuture<Boolean> receipt) { this.receipt = receipt; }
        public void setInputStream(InputStream stream) { input = stream; }
        public void setOutputStream(OutputStream stream) { output = stream; }
        public void setErrorStream(OutputStream stream) { }
        public void setExitCallback(ExitCallback callback) { exit = callback; }

        public void start(ChannelSession channel, Environment env) {
            var state = env.getEnv();
            String expected = "Linux".equals(System.getenv("RUNNER_OS")) ? "vt100" : "xterm-256color";
            boolean initial = expected.equals(state.get(Environment.ENV_TERM))
                && "96".equals(state.get(Environment.ENV_COLUMNS)) && "24".equals(state.get(Environment.ENV_LINES));
            env.addSignalListener((ignored, signal) -> resized.complete(
                "105".equals(env.getEnv().get(Environment.ENV_COLUMNS)) &&
                "36".equals(env.getEnv().get(Environment.ENV_LINES))), Signal.WINCH);
            worker = new Thread(() -> {
                try {
                    output.write("ready\r\n".getBytes(StandardCharsets.UTF_8));
                    output.flush();
                    boolean valid = initial && resized.get(10, TimeUnit.SECONDS)
                        && Arrays.equals(input.readNBytes(3), new byte[] { 97, 98, 99 });
                    if (valid) {
                        output.write("fixture:abc\r\n".getBytes(StandardCharsets.UTF_8));
                        output.flush();
                    }
                    receipt.complete(valid);
                    exit.onExit(valid ? 0 : 1);
                } catch (Exception failure) { receipt.complete(false); exit.onExit(1); }
            }, "fixed-pty-check");
            worker.setDaemon(true);
            worker.start();
        }

        public void destroy(ChannelSession channel) { if (worker != null) worker.interrupt(); }
    }

    public static void main(String[] args) throws Exception {
        boolean android = "Linux".equals(System.getenv("RUNNER_OS")) && args.length > 2 &&
            "--emulator".equals(args[0]) && "./gradlew".equals(args[1]);
        require("github-hosted".equals(System.getenv("RUNNER_ENVIRONMENT")) &&
                (android || ("Windows".equals(System.getenv("RUNNER_OS")) && args.length == 3)), "runner");
        var generator = KeyPairGenerator.getInstance("RSA");
        generator.initialize(2048);
        var key = generator.generateKeyPair();
        var edGen = new Ed25519KeyPairGenerator();
        edGen.init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var edPair = edGen.generateKeyPair();
        var edPrivate = (Ed25519PrivateKeyParameters) edPair.getPrivate();
        var edPublic = (Ed25519PublicKeyParameters) edPair.getPublic();
        String ed25519Pem = formatOpenSshPrivateKey(OpenSSHPrivateKeyUtil.encodePrivateKey(edPrivate));
        String ed25519Fingerprint = ed25519Fingerprint(edPublic.getEncoded());
        String secret = UUID.randomUUID().toString();
        var attempts = new AtomicInteger();
        var ed25519Logins = new AtomicInteger();
        var phoneSessions = new AtomicInteger();
        int phonePort = Integer.parseInt(System.getenv(android ? "RDPSYNC_PHONE_FORWARD_PORT" : "RDPSYNC_TEST_PHONE_PORT"));
        require(phonePort > 0 && phonePort <= 65535, "local phone fixture port");
        var receipt = new CompletableFuture<Boolean>();
        Path root = Files.createTempDirectory("rdpsync-home-");
        Path sample = Files.writeString(root.resolve("roundtrip.txt"), "hello", StandardCharsets.UTF_8);
        try (var peer = SshServer.setUpDefaultServer()) {
            peer.setHost("127.0.0.1");
            peer.setPort(0);
            peer.setKeyPairProvider(KeyPairProvider.wrap(key));
            peer.setFileSystemFactory(new VirtualFileSystemFactory(root));
            peer.setSubsystemFactories(List.of(new SftpSubsystemFactory.Builder().build()));
            peer.setPasswordAuthenticator((user, password, session) -> {
                if (user.equals("phone") && secret.equals(password)) {
                    phoneSessions.incrementAndGet();
                    return true;
                }
                attempts.incrementAndGet();
                return user.equals("fixture") && secret.equals(password);
            });
            peer.setPublickeyAuthenticator((user, presentedKey, session) -> {
                if ("fixture-ed25519".equals(user)
                        && ed25519Fingerprint.equals(KeyUtils.getFingerPrint(BuiltinDigests.sha256, presentedKey))) {
                    ed25519Logins.incrementAndGet();
                    return true;
                }
                return false;
            });
            peer.setForwardingFilter(new StaticDecisionForwardingFilter(false) {
                @Override public boolean canConnect(Type type, SshdSocketAddress address, Session session) {
                    return type == Type.Direct && "phone".equals(session.getUsername())
                            && "127.0.0.1".equals(address.getHostName()) && address.getPort() == phonePort;
                }
            });
            peer.setShellFactory(channel -> new Probe(receipt));
            peer.start();
            String pin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.getPublic());
            if (android) {
                runEmulator(peer.getPort(), pin, secret, ed25519Pem, args);
                require(phoneSessions.get() == 1, "one phone SSH connection");
                require(ed25519Logins.get() >= 1, "Android Ed25519 public-key SSH authentication");
                checkPeer(receipt, attempts, root, sample);
                System.out.println("Verified Android Ed25519 public-key SSH authentication (" + ed25519Logins.get() + " login).");
                return;
            }
            var app = new ProcessBuilder(args[0], "--data-dir", args[1], "--ui-self-test", args[2]);
            app.environment().put("RDPSYNC_FIXTURE_PORT", Integer.toString(peer.getPort()));
            app.environment().put("RDPSYNC_FIXTURE_PIN", pin);
            app.environment().put("RDPSYNC_FIXTURE_LOGIN", secret);
            app.redirectOutput(ProcessBuilder.Redirect.DISCARD);
            app.redirectError(ProcessBuilder.Redirect.DISCARD);
            var process = app.start();
            try {
                require(process.waitFor(180, TimeUnit.SECONDS), "desktop timeout");
                require(process.exitValue() == 0, "desktop report");
                require(phoneSessions.get() == 1, "one desktop phone SSH connection");
                checkPeer(receipt, attempts, root, sample);
            } finally {
                if (process.isAlive()) process.destroyForcibly().waitFor();
                peer.stop(true);
            }
        } finally {
            Files.deleteIfExists(sample);
            Files.deleteIfExists(root);
        }
    }

    private static void checkPeer(CompletableFuture<Boolean> receipt, AtomicInteger attempts, Path root, Path sample)
            throws Exception {
        require(receipt.get(3, TimeUnit.SECONDS), "terminal input and resize");
        require(attempts.get() == 3, "terminal, SFTP and VNC file browser authentication count");
        try (var listing = Files.list(root)) {
            require(listing.count() == 1 && Files.readString(sample).equals("hello"), "SFTP read-only home");
        }
        System.out.println("Verified three logins (terminal, SFTP, VNC files), terminal resize and input, and unchanged SFTP contents.");
    }

    private static String adb(String... args) throws Exception {
        var cmd = new ArrayList<>(List.of("adb", "-s", "emulator-5554", "reverse"));
        cmd.addAll(Arrays.asList(args));
        var command = new ProcessBuilder(cmd).redirectError(ProcessBuilder.Redirect.INHERIT).start();
        try {
            require(command.waitFor(12, TimeUnit.SECONDS) && command.exitValue() == 0, "emulator loopback");
            return new String(command.getInputStream().readAllBytes(), StandardCharsets.US_ASCII).trim();
        } finally {
            if (command.isAlive()) command.destroyForcibly().waitFor();
        }
    }

    // The known-host test needs a different endpoint from the pre-pinned phone.
    // Keep just this listener on the emulator and verify the mapping before Gradle.
    private record Reverse(int port) implements AutoCloseable {
        static Reverse open(int local) throws Exception {
            int port = Integer.parseInt(adb("--no-rebind", "tcp:0", "tcp:" + local));
            require(port > 0 && port <= 65535, "assigned loopback port");
            require(adb("--list").contains("tcp:" + port + " tcp:" + local), "reverse listener registration");
            return new Reverse(port);
        }
        @Override public void close() throws Exception { adb("--remove", "tcp:" + port); }
    }

    private static String formatOpenSshPrivateKey(byte[] raw) {
        String body = Base64.getMimeEncoder(70, new byte[] { '\n' }).encodeToString(raw);
        return "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n" + body + "\n-----END OPENSSH " + "PRIVATE KEY-----\n";
    }

    private static String ed25519Fingerprint(byte[] rawPubKey) throws Exception {
        byte[] algo = "ssh-ed25519".getBytes(StandardCharsets.US_ASCII);
        var buf = new ByteArrayOutputStream();
        try (var out = new DataOutputStream(buf)) {
            out.writeInt(algo.length);
            out.write(algo);
            out.writeInt(rawPubKey.length);
            out.write(rawPubKey);
        }
        byte[] digest = MessageDigest.getInstance("SHA-256").digest(buf.toByteArray());
        return "SHA256:" + Base64.getEncoder().withoutPadding().encodeToString(digest);
    }

    // Android Emulator's host loopback alias reaches the two ephemeral listeners
    // directly. Never put the generated login or pin in Gradle arguments or XML.
    private static void runEmulator(int port, String pin, String secret, String ed25519Pem, String[] args) throws Exception {
        var payloadBuf = new ByteArrayOutputStream();
        try (var data = new DataOutputStream(payloadBuf)) {
            data.writeUTF(pin);
            data.writeUTF(secret);
            data.writeUTF(ed25519Pem);
        }
        byte[] payload = payloadBuf.toByteArray();
        try (var control = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
             var ssh = Reverse.open(port)) {
            var sent = CompletableFuture.runAsync(() -> {
                for (int i = 0; i < 2; ++i) {
                    try (var socket = control.accept(); var out = socket.getOutputStream()) {
                        out.write(payload);
                        out.flush();
                    } catch (IOException failure) { throw new UncheckedIOException(failure); }
                }
            });
            var gradle = new ArrayList<>(Arrays.asList(args).subList(1, args.length));
            String option = "-Pandroid.testInstrumentationRunnerArguments.";
            gradle.add(option + "sshTestPort=" + ssh.port());
            gradle.add(option + "phoneSshPort=" + port);
            gradle.add(option + "loginTestPort=" + control.getLocalPort());
            var tests = new ProcessBuilder(gradle).inheritIO().start();
            try {
                require(tests.waitFor(900, TimeUnit.SECONDS) && tests.exitValue() == 0, "emulator instrumentation");
                sent.get(3, TimeUnit.SECONDS);
            } finally {
                if (tests.isAlive()) tests.destroyForcibly().waitFor();
            }
        }
    }
}
