using System.Web.Script.Serialization;

namespace ShamblesAccess.Worker;

internal sealed class WorkerPaths
{
    public string AccessDir { get; }
    public string GameDir { get; }
    public string TalkReleaseDir { get; }
    public string TolkDllPath { get; }
    public string RulesPath { get; }
    public string ConfigPath { get; }
    public string LogPath { get; }

    private WorkerPaths(string accessDir, string gameDir)
    {
        AccessDir = accessDir;
        GameDir = gameDir;
        TalkReleaseDir = Path.Combine(gameDir, "talk", "x64", "Release");
        TolkDllPath = Path.Combine(TalkReleaseDir, "Tolk.dll");
        RulesPath = Path.Combine(accessDir, "rules.json");
        ConfigPath = Path.Combine(accessDir, "config.json");
        LogPath = Path.Combine(accessDir, "worker.log");
    }

    public static WorkerPaths Discover()
    {
        string baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        string accessDir = ResolveAccessDir(baseDir);
        string gameDir = Directory.GetParent(accessDir)?.FullName ?? accessDir;
        return new WorkerPaths(accessDir, gameDir);
    }

    private static string ResolveAccessDir(string baseDir)
    {
        var dir = new DirectoryInfo(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // Direct placement under ShamblesAccess\ or nested under ShamblesAccess\Worker\.
        if (HasAccessFiles(dir.FullName))
            return dir.FullName;

        if (dir.Parent != null && HasAccessFiles(dir.Parent.FullName))
            return dir.Parent.FullName;

        // Fallback if started with ShamblesAccess\ as working directory.
        string cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
        if (HasAccessFiles(cwd))
            return cwd;

        if (string.Equals(dir.Name, "Worker", StringComparison.OrdinalIgnoreCase) && dir.Parent != null)
            return dir.Parent.FullName;

        return dir.FullName;
    }

    private static bool HasAccessFiles(string directory)
    {
        return File.Exists(Path.Combine(directory, "config.json"))
            || File.Exists(Path.Combine(directory, "rules.json"))
            || File.Exists(Path.Combine(directory, "strings.json"));
    }

    public (string Host, int Port) LoadWorkerDefaults()
    {
        string host = "127.0.0.1";
        int port = 47821;

        try
        {
            if (!File.Exists(ConfigPath))
                return (host, port);

            string raw = File.ReadAllText(ConfigPath);
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            if (serializer.DeserializeObject(raw) is not Dictionary<string, object> cfg)
                return (host, port);

            if (TryGetIgnoreCase(cfg, "WorkerHost", out object? hObj) && hObj != null)
            {
                string h = hObj.ToString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(h))
                    host = h;
            }

            if (TryGetIgnoreCase(cfg, "WorkerPort", out object? pObj) && pObj != null)
            {
                if (int.TryParse(pObj.ToString(), out int p) && p > 0)
                    port = p;
            }
        }
        catch
        {
            // Keep safe defaults if config.json has transient edits or syntax errors.
        }

        return (host, port);
    }

    internal static bool TryGetIgnoreCase(IDictionary<string, object> dict, string key, out object? value)
    {
        if (dict.TryGetValue(key, out value))
            return true;

        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}

