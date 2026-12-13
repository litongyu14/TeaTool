// JarWriterAdapter.cs —— JarWriter 的反射适配层
//
// 【为什么用反射】
// TeaTool.Core 的 JarWriter 由另一位 agent 并行编写。为了让本自测工程今天就能编译通过
// （写代码时该类还不存在），又不引入"替身实现"来伪造通过，这里用【纯反射】调用真实的
// JarWriter.WriteJar；类型不存在时由 Probe 判定为"未就绪"，对应用例整组 SKIP。
// JarWriter 落地后，本层无需改动即可工作时直接调用，也可以在后续把这里替换为直接调用
// （编译期引用），测试逻辑本身不变。
//
// write_jar 的 Python 签名：
//     write_jar(jar, parsed, outdir, remove_sig=None, log=None, source=None)
// 参数按"名字"反射匹配，容忍可选参数缺省与命名差异（outdir/outDir、remove_sig/removeSig …）。

using System.Reflection;
using System.Text.Json.Nodes;

using TeaTool.Core;

namespace TeaTool.Core.Tests;

/// <summary>JarWriter 的反射适配层。</summary>
public static class JarWriterAdapter
{
    /// <summary>JarWriter 是否可用。</summary>
    public static bool Available => Probe.WriteJarMethod != null;

    /// <summary>
    /// 调用 write_jar，返回输出 jar 路径。
    /// <paramref name="removeSig"/> 对应 Python 的 remove_sig（签名文件列表），null 表示不传。
    /// </summary>
    public static string WriteJar(
        string jar,
        IDictionary<string, JsonNode?> parsed,
        string outdir,
        IReadOnlyCollection<string>? removeSig = null,
        JarSource? source = null,
        Action<string, string>? log = null)
    {
        var method = Probe.WriteJarMethod
                     ?? throw new InvalidOperationException("TeaTool.Core 尚未提供 JarWriter.WriteJar");

        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            object? value = p.Name switch
            {
                "jar" or "path" or "jarPath" => jar,
                "parsed" or "translations" => parsed,
                "outdir" or "outDir" or "outputDir" => outdir,
                "removeSig" or "remove_sig" => removeSig,
                "source" or "src" => source,
                "log" or "logger" => log == null ? null : AdaptLog(log, p.ParameterType),
                _ => null,
            };

            if (value == null && !p.HasDefaultValue && p.IsOptional == false
                && p.ParameterType.IsValueType && Nullable.GetUnderlyingType(p.ParameterType) == null)
            {
                value = Activator.CreateInstance(p.ParameterType);
            }

            args[i] = value;
        }

        object? result;
        try
        {
            result = method.Invoke(null, args);
        }
        catch (TargetInvocationException exc) when (exc.InnerException != null)
        {
            // 去掉反射包装，让调用方看到真实异常类型（便于断言与排查）
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exc.InnerException).Throw();
            throw;
        }

        return result switch
        {
            string path => path,
            FileSystemInfo info => info.FullName,
            _ => throw new InvalidOperationException(
                "write_jar 的返回值类型无法识别：" + (result?.GetType().FullName ?? "null")),
        };
    }

    /// <summary>
    /// 把 (level, msg) 回调适配成 Core 期望的委托类型。
    /// 支持 Action&lt;string,string&gt;、Action&lt;string&gt; 与带 Log 方法的接口（反射调用）。
    /// </summary>
    private static object? AdaptLog(Action<string, string> log, Type parameterType)
    {
        if (parameterType == typeof(Action<string, string>))
        {
            return log;
        }

        if (parameterType == typeof(Action<string>))
        {
            return new Action<string>(msg => log(msg, "info"));
        }

        // 其余情况不注入（等同 Python 的 log=None）
        return null;
    }
}
