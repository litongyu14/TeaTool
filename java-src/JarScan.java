import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.Enumeration;
import java.util.List;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipInputStream;

/** 扫描 jar（含嵌套 jar）中的语言文件，并检测签名文件。 */
final class JarScan {
    static final class Lang {
        final String path;
        final String modid;
        final boolean english;

        Lang(String path, String modid, boolean english) {
            this.path = path;
            this.modid = modid;
            this.english = english;
        }

        boolean nested() {
            return path.contains("!/");
        }

        @Override public String toString() {
            return path;
        }
    }

    static final class Result {
        final List<Lang> langs = new ArrayList<>();
        boolean signed;
        int nestedCount;
    }

    private JarScan() {}

    static Result scan(Path jar) throws IOException {
        Result result = new Result();
        try (ZipFile zip = new ZipFile(jar.toFile())) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                ZipEntry entry = entries.nextElement();
                String name = entry.getName();
                if (isLang(name)) {
                    result.langs.add(make(name));
                }
                if (isSignature(name)) {
                    result.signed = true;
                }
            }
            entries = zip.entries();
            while (entries.hasMoreElements()) {
                ZipEntry entry = entries.nextElement();
                String name = entry.getName();
                if (depthAllowed(name) && name.toLowerCase().endsWith(".jar")) {
                    try (InputStream in = zip.getInputStream(entry)) {
                        scanNested(in.readAllBytes(), name + "!/", 1, result);
                    } catch (Exception ignored) {
                        // 损坏的嵌套 jar 不影响整体扫描
                    }
                }
            }
        }
        result.langs.sort(Comparator.comparing(lang -> lang.path));
        return result;
    }

    private static void scanNested(byte[] data, String prefix, int depth, Result result) {
        try (ZipInputStream zis = new ZipInputStream(new ByteArrayInputStream(data))) {
            List<byte[]> jars = new ArrayList<>();
            List<String> jarNames = new ArrayList<>();
            ZipEntry entry;
            while ((entry = zis.getNextEntry()) != null) {
                String name = entry.getName();
                if (isLang(name)) {
                    result.langs.add(make(prefix + name));
                    result.nestedCount++;
                }
                if (depth < 3 && name.toLowerCase().endsWith(".jar")) {
                    jars.add(zis.readAllBytes());
                    jarNames.add(name);
                }
            }
            for (int i = 0; i < jars.size(); i++) {
                scanNested(jars.get(i), prefix + jarNames.get(i) + "!/", depth + 1, result);
            }
        } catch (Exception ignored) {
            // 忽略无法解析的嵌套 jar
        }
    }

    private static boolean depthAllowed(String name) {
        return name.startsWith("META-INF/jarjar/") || name.endsWith(".jar");
    }

    static boolean isLang(String name) {
        if (!name.startsWith("assets/") || !name.contains("/lang/")) return false;
        if (!name.toLowerCase().endsWith(".json")) return false;
        String base = baseName(name).toLowerCase();
        return !base.startsWith("zh");
    }

    static boolean isSignature(String name) {
        if (!name.startsWith("META-INF/")) return false;
        String upper = name.toUpperCase();
        return upper.endsWith(".SF") || upper.endsWith(".RSA") || upper.endsWith(".DSA");
    }

    static boolean isEnglish(String name) {
        String base = baseName(name).toLowerCase();
        return base.equals("en_us.json") || base.equals("en-us.json");
    }

    static String baseName(String name) {
        return name.substring(name.lastIndexOf('/') + 1);
    }

    static String modid(String path) {
        String inner = path.contains("!/") ? path.substring(path.lastIndexOf("!/") + 2) : path;
        String[] parts = inner.split("/");
        if (parts.length >= 3 && parts[0].equals("assets")) return parts[1];
        return baseName(inner);
    }

    private static Lang make(String path) {
        return new Lang(path, modid(path), isEnglish(path));
    }
}
