// TempDirectory.cs —— 临时目录管理（对照 tests/test_core.py 第 21-31 / 163 行）
//
// Python 版：
//     _TMP_ROOT = APP_DIR / ".test-tmp"
//     _TMP_ROOT.mkdir(exist_ok=True)
//     def _mkdtemp(prefix):
//         _TMP_SEQ[0] += 1
//         path = _TMP_ROOT / ("%s%d" % (prefix, _TMP_SEQ[0]))
//         path.mkdir(parents=True, exist_ok=True)
//         return path
//     每个用例 finally: shutil.rmtree(tmp, ignore_errors=True)
//
// C# 版同样使用工作目录下的 .test-tmp/：<prefix><序号>，用完即删。

namespace TeaTool.Core.Tests;

/// <summary>临时目录工厂接口（便于用例组接收一个"造目录 / 删目录"的能力）。</summary>
public interface ITempDirectoryFactory
{
    /// <summary>创建 ".test-tmp/&lt;prefix&gt;&lt;序号&gt;"，返回绝对路径。</summary>
    string Create(string prefix);

    /// <summary>递归删除（对应 Python 的 shutil.rmtree(..., ignore_errors=True)）。</summary>
    void Delete(string path);

    /// <summary>.test-tmp 根目录的绝对路径。</summary>
    string Root { get; }
}

/// <summary>基于工作目录 .test-tmp/ 的临时目录工厂。</summary>
public sealed class TempDirectory : ITempDirectoryFactory
{
    private static int _seq;

    private TempDirectory(string root) => Root = root;

    /// <summary>.test-tmp 根目录绝对路径。</summary>
    public string Root { get; }

    /// <summary>
    /// 定位工作目录下的 .test-tmp：
    /// 从当前工作目录与程序所在目录逐级向上查找，找到含 teatool.py 的目录（仓库根），
    /// 取 <c>仓库根/.test-tmp</c>；找不到时退回当前工作目录下的 .test-tmp。
    /// </summary>
    public static TempDirectory Open()
    {
        string root = Path.Combine(FindWorkspaceRoot(), ".test-tmp");
        Directory.CreateDirectory(root);
        return new TempDirectory(root);
    }

    /// <summary>创建临时目录。</summary>
    public string Create(string prefix)
    {
        _seq++;
        string path = Path.Combine(Root, prefix + _seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>删除临时目录（忽略错误，对照 ignore_errors=True）。</summary>
    public void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // 与 Python 的 ignore_errors=True 一致：清理失败不影响测试结论
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    /// <summary>从给定目录逐级向上查找仓库根（含 teatool.py 的目录）。</summary>
    private static string FindWorkspaceRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "teatool.py")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return Directory.GetCurrentDirectory();
    }
}
