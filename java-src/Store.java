import java.io.Reader;
import java.io.Writer;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Properties;

/** 轻量配置存储（UTF-8 properties），与 Python 版配置互相独立。 */
final class Store {
    private final Path file;
    private final Properties properties = new Properties();

    Store(Path file) {
        this.file = file;
        load();
    }

    private void load() {
        if (!Files.exists(file)) return;
        try (Reader reader = Files.newBufferedReader(file, StandardCharsets.UTF_8)) {
            properties.load(reader);
        } catch (Exception ignored) {
            // 配置损坏时使用默认值
        }
    }

    String get(String key, String fallback) {
        return properties.getProperty(key, fallback);
    }

    int getInt(String key, int fallback) {
        try {
            return Integer.parseInt(properties.getProperty(key, String.valueOf(fallback)));
        } catch (Exception ignored) {
            return fallback;
        }
    }

    boolean getBool(String key, boolean fallback) {
        return Boolean.parseBoolean(properties.getProperty(key, String.valueOf(fallback)));
    }

    void set(String key, String value) {
        if (value == null) {
            properties.remove(key);
        } else {
            properties.setProperty(key, value);
        }
    }

    void save() {
        try {
            if (file.getParent() != null) Files.createDirectories(file.getParent());
            try (Writer writer = Files.newBufferedWriter(file, StandardCharsets.UTF_8)) {
                properties.store(writer, "TeaTool Java UI");
            }
        } catch (Exception ignored) {
            // 保存失败不阻塞主流程
        }
    }
}
