using System.Text.RegularExpressions;

namespace ShamblesAccess.Module;

internal static class RichTextCleaner
{
    private static readonly Regex TagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex NonSpriteTagRegex = new(@"<(?!sprite\b)[^>]+>", RegexOptions.Compiled);
    private static readonly Regex SpriteTagRegex = new(@"<sprite\s+name=[""']?([^""'>\s]+)[""']?\s*/?>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"[ \t\u00A0]{2,}", RegexOptions.Compiled);
    private static readonly Regex MultiNewlineRegex = new(@"\r?\n(\s*\r?\n)+", RegexOptions.Compiled);

    private static string _cachedPlayerName = string.Empty;
    private static long _cachedPlayerNameAtMs;
    private const long PlayerNameCacheTtlMs = 2000;

    public static void InvalidatePlayerNameCache()
    {
        _cachedPlayerName = string.Empty;
        _cachedPlayerNameAtMs = 0;
    }

    public static string ResolvePlayerName()
    {
        long nowMs = Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(_cachedPlayerName) && (nowMs - _cachedPlayerNameAtMs) < PlayerNameCacheTtlMs)
            return _cachedPlayerName;

        try
        {
            var info = PlayerInfoDao.GetPlayerRawInfo();
            if (info != null && !string.IsNullOrWhiteSpace(info.name))
            {
                _cachedPlayerName = info.name.Trim();
                _cachedPlayerNameAtMs = nowMs;
                return _cachedPlayerName;
            }
        }
        catch { }
        return GameLocale.DefaultPlayerName;
    }

    public static string Clean(string? raw, bool resolvePlayerName = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string text = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        if (resolvePlayerName && text.Contains("#player_name", StringComparison.Ordinal))
        {
            string pName = ResolvePlayerName();
            if (!string.IsNullOrEmpty(pName))
            {
                text = text.Replace("*#player_name*", pName, StringComparison.Ordinal)
                           .Replace("#player_name", pName, StringComparison.Ordinal);
            }
        }

        // Resolve <sprite name="..."> via localized sprite_names first, or preserve for Worker rules.json fallback.
        text = NonSpriteTagRegex.Replace(text, string.Empty);
        text = SpriteTagRegex.Replace(text, match =>
        {
            string mapped = GameLocale.SpriteSpeaker(match.Groups[1].Value);
            return string.IsNullOrEmpty(mapped) ? match.Value : mapped;
        });
        text = WhitespaceRegex.Replace(text, " ");
        string pause = GameLocale.CommaSep;
        text = MultiNewlineRegex.Replace(text, pause);
        text = text.Replace("\n", pause);
        string result = text.Trim().Trim('，', ',', '、', ' ').Trim();
        return GameLocale.IsPlaceholderTemplate(result) ? string.Empty : result;
    }

    public static string StripAllTags(string? raw, bool resolvePlayerName = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string text = raw;
        if (resolvePlayerName && text.Contains("#player_name", StringComparison.Ordinal))
        {
            string pName = ResolvePlayerName();
            if (!string.IsNullOrEmpty(pName))
            {
                text = text.Replace("*#player_name*", pName, StringComparison.Ordinal)
                           .Replace("#player_name", pName, StringComparison.Ordinal);
            }
        }

        text = TagRegex.Replace(text, string.Empty);
        text = WhitespaceRegex.Replace(text, " ");
        string pause = GameLocale.CommaSep;
        string result = text.Replace("\r", "").Replace("\n", pause).Trim().Trim('，', ',', '、', ' ').Trim();
        return GameLocale.IsPlaceholderTemplate(result) ? string.Empty : result;
    }
}
