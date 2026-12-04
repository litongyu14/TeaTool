import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.io.Writer;
import java.net.URLDecoder;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/** 启动 Python 核心进程，并通过制表符协议接收进度与日志。 */
final class Engine {
    interface Listener {
        void event(String type, Map<String, String> data);
    }

    private Process process;
    private Thread reader;

    static Path resolveScript() {
        Path base;
        try {
            Path self = Paths.get(Engine.class.getProtectionDomain()
                    .getCodeSource().getLocation().toURI());
            base = Files.isDirectory(self) ? self : self.getParent();
        } catch (Exception ignored) {
            base = Paths.get("").toAbsolutePath();
        }
        Path candidate = base.resolve("teatool.py");
        if (Files.exists(candidate)) return candidate;
        Path cwd = Paths.get("").toAbsolutePath().resolve("teatool.py");
        return Files.exists(cwd) ? cwd : candidate;
    }

    void start(Map<String, String> config, List<String> entries, Listener listener)
            throws IOException {
        Path script = resolveScript();
        if (!Files.exists(script)) {
            throw new IOException("找不到 teatool.py：" + script);
        }
        ProcessBuilder builder = new ProcessBuilder(
                pickPython(), script.getFileName().toString(), "--cli");
        builder.directory(script.getParent().toFile());
        builder.redirectErrorStream(true);
        process = builder.start();

        try (Writer writer = new OutputStreamWriter(process.getOutputStream(),
                StandardCharsets.UTF_8)) {
            for (String entry : entries) {
                writer.write("entry=" + encode(entry) + "\n");
            }
            for (Map.Entry<String, String> item : config.entrySet()) {
                writer.write(item.getKey() + "=" + encode(item.getValue()) + "\n");
            }
        }

        reader = new Thread(() -> readLoop(listener), "teatool-reader");
        reader.setDaemon(true);
        reader.start();
    }

    private static String encode(String value) {
        return URLEncoder.encode(value == null ? "" : value, StandardCharsets.UTF_8);
    }

    private void readLoop(Listener listener) {
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(
                process.getInputStream(), StandardCharsets.UTF_8))) {
            String line;
            while ((line = reader.readLine()) != null) {
                String[] parts = line.split("\t", -1);
                if (parts.length == 0 || parts[0].isEmpty()) continue;
                Map<String, String> data = new HashMap<>();
                for (int i = 1; i < parts.length; i++) {
                    int eq = parts[i].indexOf('=');
                    if (eq > 0) {
                        data.put(parts[i].substring(0, eq), URLDecoder.decode(
                                parts[i].substring(eq + 1), StandardCharsets.UTF_8));
                    }
                }
                listener.event(parts[0], data);
            }
        } catch (Exception exc) {
            listener.event("FAIL", Map.of("msg", "读取 Python 输出失败：" + exc.getMessage()));
        }
    }

    private static String pickPython() {
        for (String candidate : new String[]{"python", "py", "python3"}) {
            try {
                Process probe = new ProcessBuilder(candidate, "--version")
                        .redirectErrorStream(true).start();
                probe.getInputStream().readAllBytes();
                if (probe.waitFor() == 0) return candidate;
            } catch (Exception ignored) {
                // 尝试下一个命令
            }
        }
        return "python";
    }

    void cancel() {
        if (process != null) process.destroy();
    }

    boolean running() {
        return process != null && process.isAlive();
    }

    int exitCode() {
        try {
            return process == null ? -1 : process.exitValue();
        } catch (Exception ignored) {
            return -1;
        }
    }
}
