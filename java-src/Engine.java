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
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.TimeUnit;

/** 启动 Python 核心进程，并通过制表符协议接收进度与日志。 */
final class Engine {
    interface Listener {
        void event(String type, Map<String, String> data);
    }

    private Process process;
    private Thread reader;
    private volatile boolean canceled;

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

    /** 启动核心；返回实际使用的 Python 命令，便于日志展示。 */
    String start(Map<String, String> config, List<String> entries, Listener listener)
            throws IOException {
        Path script = resolveScript();
        if (!Files.exists(script)) {
            throw new IOException("找不到 teatool.py：" + script);
        }
        String python = pickPython();
        List<String> command = new ArrayList<>();
        command.add(python);
        if ("py".equals(python)) {
            command.add("-3");
        }
        command.add(script.getFileName().toString());
        command.add("--cli");

        ProcessBuilder builder = new ProcessBuilder(command);
        builder.directory(script.getParent().toFile());
        builder.redirectErrorStream(true);
        // 强制 Python 使用 UTF-8 与无缓冲输出，避免中文乱码和进度延迟
        builder.environment().put("PYTHONIOENCODING", "utf-8");
        builder.environment().put("PYTHONUTF8", "1");
        builder.environment().put("PYTHONUNBUFFERED", "1");
        process = builder.start();

        try (Writer writer = new OutputStreamWriter(process.getOutputStream(),
                StandardCharsets.UTF_8)) {
            for (String entry : entries) {
                writer.write("entry=" + encode(entry) + "\n");
            }
            for (Map.Entry<String, String> item : config.entrySet()) {
                writer.write(item.getKey() + "=" + encode(item.getValue()) + "\n");
            }
            writer.write("end=1\n");
            writer.flush();
        }

        reader = new Thread(() -> readLoop(listener), "teatool-reader");
        reader.setDaemon(true);
        reader.start();
        return String.join(" ", command);
    }

    private static String encode(String value) {
        return URLEncoder.encode(value == null ? "" : value, StandardCharsets.UTF_8);
    }

    private void readLoop(Listener listener) {
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(
                process.getInputStream(), StandardCharsets.UTF_8))) {
            String line;
            while ((line = reader.readLine()) != null) {
                if (line.isEmpty()) continue;
                String[] parts = line.split("\t", -1);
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
        } catch (Exception ignored) {
            // 进程被取消或正常结束时流会关闭，这里不再重复报错
        }
        if (!canceled) {
            try {
                int code = process.waitFor();
                if (code != 0) {
                    listener.event("FAIL", Map.of("msg", "Python 核心异常退出（代码 " + code + "）"));
                }
            } catch (Exception ignored) {
                // 忽略
            }
        }
    }

    private static String pickPython() {
        for (String candidate : new String[]{"python", "py", "python3"}) {
            try {
                List<String> probeCmd = new ArrayList<>();
                probeCmd.add(candidate);
                if ("py".equals(candidate)) probeCmd.add("-3");
                probeCmd.add("--version");
                Process probe = new ProcessBuilder(probeCmd)
                        .redirectErrorStream(true).start();
                probe.getInputStream().readAllBytes();
                if (probe.waitFor() == 0) return candidate;
            } catch (Exception ignored) {
                // 尝试下一个命令
            }
        }
        return "python";
    }

    /** 取消：先关闭输入流让核心有机会收尾，超时后强制结束进程树。 */
    void cancel() {
        canceled = true;
        Process current = process;
        if (current == null) return;
        try {
            current.getOutputStream().close();
        } catch (Exception ignored) {
            // 忽略
        }
        try {
            if (!current.waitFor(2, TimeUnit.SECONDS)) {
                current.destroy();
                if (!current.waitFor(2, TimeUnit.SECONDS)) {
                    current.destroyForcibly();
                }
            }
        } catch (Exception ignored) {
            current.destroyForcibly();
        }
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
