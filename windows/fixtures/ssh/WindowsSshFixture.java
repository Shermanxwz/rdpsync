// SPDX-License-Identifier: GPL-3.0-only
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.security.KeyPairGenerator;
import java.util.*;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;
import org.apache.sshd.common.config.keys.KeyUtils;
import org.apache.sshd.common.digest.BuiltinDigests;
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory;
import org.apache.sshd.common.keyprovider.KeyPairProvider;
import org.apache.sshd.server.Environment;
import org.apache.sshd.server.ExitCallback;
import org.apache.sshd.server.Signal;
import org.apache.sshd.server.SshServer;
import org.apache.sshd.server.channel.ChannelSession;
import org.apache.sshd.server.command.Command;
import org.apache.sshd.sftp.server.SftpSubsystemFactory;

/** A loopback peer for the published WPF application. No OS account, command execution or external host. */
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
            boolean initial = "xterm-256color".equals(state.get(Environment.ENV_TERM))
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
        require("github-hosted".equals(System.getenv("RUNNER_ENVIRONMENT")) &&
                "Windows".equals(System.getenv("RUNNER_OS")) && args.length == 3, "runner");
        var generator = KeyPairGenerator.getInstance("RSA");
        generator.initialize(2048);
        var key = generator.generateKeyPair();
        String secret = UUID.randomUUID().toString();
        var attempts = new AtomicInteger();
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
                attempts.incrementAndGet();
                return user.equals("fixture") && secret.equals(password);
            });
            peer.setShellFactory(channel -> new Probe(receipt));
            peer.start();
            var app = new ProcessBuilder(args[0], "--data-dir", args[1], "--ui-self-test", args[2]);
            app.environment().put("RDPSYNC_FIXTURE_PORT", Integer.toString(peer.getPort()));
            app.environment().put("RDPSYNC_FIXTURE_PIN", KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.getPublic()));
            app.environment().put("RDPSYNC_FIXTURE_LOGIN", secret);
            app.redirectOutput(ProcessBuilder.Redirect.DISCARD);
            app.redirectError(ProcessBuilder.Redirect.DISCARD);
            var process = app.start();
            try {
                require(process.waitFor(180, TimeUnit.SECONDS), "desktop timeout");
                require(process.exitValue() == 0, "desktop report");
                require(receipt.get(3, TimeUnit.SECONDS), "terminal input and resize");
                require(attempts.get() == 2, "authentication count");
                try (var listing = Files.list(root)) {
                    require(listing.count() == 1 && Files.readString(sample).equals("hello"), "SFTP read-only home");
                }
                System.out.println("Verified two logins, terminal size, resize, input and unchanged SFTP fixture.");
            } finally {
                if (process.isAlive()) process.destroyForcibly().waitFor();
                peer.stop(true);
            }
        } finally {
            Files.deleteIfExists(sample);
            Files.deleteIfExists(root);
        }
    }
}
