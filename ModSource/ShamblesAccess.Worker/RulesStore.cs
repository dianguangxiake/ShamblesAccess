using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ShamblesAccess.Worker;

internal sealed class RulesStore
{
    private static readonly Regex SpriteTagRegex = new(
        @"<sprite\s+name=[""']?([^""'>\s]+)[""']?\s*/?>",
        RegexOptions.Compiled);

    private static readonly Regex AnyTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private readonly string _path;
    private readonly WorkerLogger _logger;
    private readonly object _lock = new();
    private readonly JavaScriptSerializer _serializer = new() { MaxJsonLength = int.MaxValue };

    private DateTime? _lastWriteUtc;
    private int _debounceMs = 120;
    private Dictionary<string, string> _spriteNames = new(StringComparer.Ordinal);
    private List<(Regex Pattern, string Replacement)> _replacements = new();

    public RulesStore(string path, WorkerLogger logger)
    {
        _path = path;
        _logger = logger;
        ReloadIfChanged();
    }

    public int DebounceMs
    {
        get
        {
            lock (_lock)
            {
                return _debounceMs;
            }
        }
    }

    public void ReloadIfChanged()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path))
                    return;

                DateTime mtime = File.GetLastWriteTimeUtc(_path);
                if (_lastWriteUtc.HasValue && _lastWriteUtc.Value == mtime)
                    return;

                string raw = File.ReadAllText(_path);
                if (_serializer.DeserializeObject(raw) is not Dictionary<string, object> root)
                    return;

                int newDebounce = 120;
                if (WorkerPaths.TryGetIgnoreCase(root, "debounce_ms", out object? debObj) && debObj != null)
                {
                    if (int.TryParse(debObj.ToString(), out int parsed))
                        newDebounce = parsed;
                }

                var newSprites = new Dictionary<string, string>(StringComparer.Ordinal);
                if (WorkerPaths.TryGetIgnoreCase(root, "sprite_names", out object? sprObj) &&
                    sprObj is Dictionary<string, object> sprDict)
                {
                    foreach (var kv in sprDict)
                    {
                        newSprites[kv.Key] = kv.Value?.ToString() ?? string.Empty;
                    }
                }

                var newReplacements = new List<(Regex, string)>();
                if (WorkerPaths.TryGetIgnoreCase(root, "replacements", out object? repObj) &&
                    repObj is Dictionary<string, object> repDict)
                {
                    foreach (var kv in repDict)
                    {
                        try
                        {
                            var rx = new Regex(kv.Key, RegexOptions.Compiled);
                            newReplacements.Add((rx, kv.Value?.ToString() ?? string.Empty));
                        }
                        catch (Exception rex)
                        {
                            _logger.Warning($"Invalid regex in rules.json replacements ('{kv.Key}'): {rex.Message}");
                        }
                    }
                }

                _debounceMs = newDebounce;
                _spriteNames = newSprites;
                _replacements = newReplacements;
                _lastWriteUtc = mtime;
                _logger.Info("Loaded rules.json (hot-reloaded).");
            }
            catch (Exception ex)
            {
                _logger.Warning($"Failed reloading rules.json: {ex.Message}");
            }
        }
    }

    public string FormatText(string? text)
    {
        ReloadIfChanged();
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        Dictionary<string, string> sprites;
        List<(Regex Pattern, string Replacement)> replacements;
        lock (_lock)
        {
            sprites = _spriteNames;
            replacements = _replacements;
        }

        string output = SpriteTagRegex.Replace(text, match =>
        {
            string key = match.Groups[1].Value;
            return sprites.TryGetValue(key, out string? mapped) ? mapped : string.Empty;
        });

        output = AnyTagRegex.Replace(output, string.Empty);

        foreach (var (pattern, replacement) in replacements)
        {
            output = pattern.Replace(output, replacement);
        }

        return output.Trim();
    }
}

