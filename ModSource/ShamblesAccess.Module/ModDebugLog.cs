using System.Text;
using System.Text.Json;
using ShamblesAccess.Contracts;

namespace ShamblesAccess.Module;

internal static class ModDebugLog
{
    private const long MaxLogBytes = 2L * 1024L * 1024L;
    private static readonly object _sync = new();
    private static IModHost? _host;
    private static string _logPath = string.Empty;
    private static string _prevLogPath = string.Empty;

    public static bool Enabled { get; private set; }
    public static string LogFilePath => _logPath;

    public static void Initialize(IModHost host)
    {
        lock (_sync)
        {
            _host = host;
            _logPath = Path.Combine(host.AccessRootDir, "debug.log");
            _prevLogPath = Path.Combine(host.AccessRootDir, "debug.prev.log");
            Enabled = ReadConfigDebugMode(host.AccessRootDir);
        }

        if (Enabled)
            Write("INIT", $"Debug mode enabled via config.json -> {_logPath}");
    }

    public static bool Toggle()
    {
        bool nowEnabled;
        lock (_sync)
        {
            Enabled = !Enabled;
            nowEnabled = Enabled;
        }

        WriteAlways(nowEnabled ? "ON" : "OFF", nowEnabled ? "Debug logging enabled by Shift+F12." : "Debug logging disabled by Shift+F12.");
        return nowEnabled;
    }

    public static void Write(string tag, string message)
    {
        if (!Enabled) return;
        WriteAlways(tag, message);
    }

    private static void WriteAlways(string tag, string message)
    {
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{tag}] {message}";
        try
        {
            _host?.LogInfo($"[Debug:{tag}] {message}");
        }
        catch { }

        if (string.IsNullOrWhiteSpace(_logPath)) return;

        lock (_sync)
        {
            try
            {
                if (File.Exists(_logPath))
                {
                    var fi = new FileInfo(_logPath);
                    if (fi.Length >= MaxLogBytes)
                    {
                        try
                        {
                            if (File.Exists(_prevLogPath)) File.Delete(_prevLogPath);
                            File.Move(_logPath, _prevLogPath);
                        }
                        catch { }
                    }
                }
                File.AppendAllText(_logPath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    private static bool ReadConfigDebugMode(string accessRootDir)
    {
        try
        {
            string cfgPath = Path.Combine(accessRootDir, "config.json");
            if (!File.Exists(cfgPath)) return false;
            string json = File.ReadAllText(cfgPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "DebugMode", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.True) return true;
                    if (prop.Value.ValueKind == JsonValueKind.False) return false;
                }
            }
        }
        catch { }
        return false;
    }
}
