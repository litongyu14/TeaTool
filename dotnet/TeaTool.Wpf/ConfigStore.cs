using System.IO;
using System.Text.Json;

namespace TeaTool.Wpf;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
    };

    private readonly string _path;

    public ConfigStore(string path)
    {
        _path = path;
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_path)) ?? new AppConfig();
            }
        }
        catch (Exception)
        {
            // 配置损坏时使用默认值
        }
        return new AppConfig();
    }

    public void Save(AppConfig config)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(_path, JsonSerializer.Serialize(config, Options));
        }
        catch (Exception)
        {
            // 保存失败不阻塞主流程
        }
    }
}
