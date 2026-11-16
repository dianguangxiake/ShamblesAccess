using System.Text.Json;

namespace ShamblesAccess.Host;

public sealed class HostConfig
{
    public string WorkerHost { get; set; } = "127.0.0.1";
    public int WorkerPort { get; set; } = 47821;
    public bool AutoLaunchWorker { get; set; } = true;
    public string WorkerExeRelPath { get; set; } = @"Worker\ShamblesAccess.Worker.exe";
    public string WorkerPythonExe { get; set; } = "";
    public string WorkerScriptRelPath { get; set; } = "";
    public string ModuleRelPath { get; set; } = @"Module\ShamblesAccess.Module.dll";
    public bool AutoReloadModule { get; set; } = true;
    public int AutoReloadPollMs { get; set; } = 500;
    public bool HideWorkerConsole { get; set; } = true;

    public static HostConfig LoadOrDefault(string accessRootDir)
    {
        var path = Path.Combine(accessRootDir, "config.json");
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<HostConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (cfg != null) return cfg;
            }
        }
        catch
        {
            // Fall back cleanly to defaults if user config has syntax issue.
        }
        return new HostConfig();
    }
}

