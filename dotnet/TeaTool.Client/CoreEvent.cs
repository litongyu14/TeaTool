using System.Text.Json;

namespace TeaTool.Client;

/// <summary>
/// Python 核心通过 stdout 输出的 JSON Lines 事件。
/// 字段按事件类型选择性出现，未出现的字段为 null。
/// </summary>
public sealed record CoreEvent
{
    /// <summary>事件类型：hello / log / status / stats / progress / row / outpath / done / fail。</summary>
    public required string Type { get; init; }

    public string? Level { get; init; }
    public string? Message { get; init; }

    public int? Todo { get; init; }
    public int? Cached { get; init; }
    public int? Done { get; init; }
    public int? Fail { get; init; }
    public int? Total { get; init; }

    public string? File { get; init; }
    public string? Key { get; init; }
    public string? Source { get; init; }
    public string? Destination { get; init; }
    public string? Flag { get; init; }

    public string? Path { get; init; }

    public int? Protocol { get; init; }
    public string? Engine { get; init; }
    public string? Version { get; init; }

    public static CoreEvent Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        string? GetString(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        int? GetInt(string name) =>
            root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : null;

        return new CoreEvent
        {
            Type = GetString("type") ?? "unknown",
            Level = GetString("level"),
            Message = GetString("message"),
            Todo = GetInt("todo"),
            Cached = GetInt("cached"),
            Done = GetInt("done"),
            Fail = GetInt("fail"),
            Total = GetInt("total"),
            File = GetString("file"),
            Key = GetString("key"),
            Source = GetString("src"),
            Destination = GetString("dst"),
            Flag = GetString("flag"),
            Path = GetString("path"),
            Protocol = GetInt("protocol"),
            Engine = GetString("engine"),
            Version = GetString("version"),
        };
    }
}
