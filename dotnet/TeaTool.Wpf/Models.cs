namespace TeaTool.Wpf;

public sealed record PreviewRow(string File, string Key, string Source, string Target, string Flag);

public sealed class ProviderConfig
{
    public string Key { get; set; } = "";
    public string Base { get; set; } = "";
    public string Model { get; set; } = "";
}

public sealed class AppConfig
{
    public string Provider { get; set; } = "DeepSeek";
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new();
    public string Jar { get; set; } = "";
    public string OutputDir { get; set; } = "";
    public string Glossary { get; set; } = "";
    public int Batch { get; set; } = 100;
    public int Workers { get; set; } = 1;
    public bool UseDict { get; set; } = true;
    public bool Resume { get; set; } = true;
    public bool Remember { get; set; } = true;
    public bool DarkTheme { get; set; } = false;
    public string Accent { get; set; } = "";
    public bool SolidBackground { get; set; }
    public bool Motion { get; set; } = true;
    public string FreeUrl { get; set; } = "";
    public string FreeField { get; set; } = "translation";
}
