using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using ShamblesAccess.Contracts;
using UnityEngine;

namespace ShamblesAccess.Module;

/// <summary>
/// Runtime localization and external string resolver.
/// Resolves game terms dynamically from CommonDefine.Current / DAOs / live UI components first,
/// and falls back to externalized ShamblesAccess\strings.json templates without C# hardcoding.
/// </summary>
internal static class GameLocale
{
    private static readonly Regex TemplateTokenRegex = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex PlaceholderKeyRegex = new(@"^CommonDefine\.[A-Za-z0-9_]+$", RegexOptions.Compiled);

    public static readonly string[] SupportedLanguages = { "zh_CN", "en_US", "ja_JP", "ko_KR", "zh_TW" };

    private static IModHost? _host;
    private static string _defaultPlayerName = string.Empty;
    private static string _currentLanguageCode = string.Empty;
    private static Dictionary<string, string> _meta = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _nav = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _sceneFallbacks = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _popupNames = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _objectNames = new(StringComparer.Ordinal);
    private static Dictionary<string, Dictionary<string, string>> _enumLabels = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _messages = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _spriteNames = new(StringComparer.OrdinalIgnoreCase);
    private static List<string> _closeKeywords = new();
    private static readonly Dictionary<ENUM_EQUIPMENT_PART, (string Name, string FallbackKey)> _equipmentPartNameCache = new();

    public static string CurrentLanguageCode => string.IsNullOrEmpty(_currentLanguageCode) ? "zh_CN" : _currentLanguageCode;

    public static void Initialize(IModHost host)
    {
        _host = host;
        LoadExternalStrings();
    }

    public static string ResolveGameLanguageCode()
    {
        string? raw = null;
        try
        {
            raw = SettingManager.CurrentLanguageString;
        }
        catch { }

        if (string.IsNullOrWhiteSpace(raw) || IsPlaceholderTemplate(raw))
        {
            try
            {
                raw = SettingManager.CurrentLanguage.ToString();
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            string trimmed = raw.Trim();
            foreach (var code in SupportedLanguages)
            {
                if (string.Equals(trimmed, code, StringComparison.OrdinalIgnoreCase))
                    return code;
            }
            string norm = trimmed.Replace('-', '_').ToLowerInvariant();
            if (norm.StartsWith("ko")) return "ko_KR";
            if (norm.StartsWith("ja")) return "ja_JP";
            if (norm == "zh_tw" || norm == "zh_hk" || norm == "zh_mo" || norm.Contains("hant")) return "zh_TW";
            if (norm.StartsWith("zh")) return "zh_CN";
            if (norm.StartsWith("en")) return "en_US";
        }

        try
        {
            string ui = System.Globalization.CultureInfo.CurrentUICulture.Name.Replace('-', '_').ToLowerInvariant();
            if (ui.StartsWith("ko")) return "ko_KR";
            if (ui.StartsWith("ja")) return "ja_JP";
            if (ui == "zh_tw" || ui == "zh_hk" || ui == "zh_mo") return "zh_TW";
            if (ui.StartsWith("zh")) return "zh_CN";
        }
        catch { }

        return "en_US";
    }

    public static bool SyncGameLanguage(bool forceReload = false)
    {
        string target = ResolveGameLanguageCode();
        if (!forceReload && string.Equals(target, _currentLanguageCode, StringComparison.Ordinal) && _messages.Count > 0)
            return false;

        LoadExternalStrings(target);
        return true;
    }

    public static void LoadExternalStrings(string? languageOverride = null)
    {
        FocusNavigator.InvalidateStaticCaches();
        GenerationAndMaintenanceHandler.InvalidateStaticCaches();
        BattleHandler.InvalidateStaticCaches();
        MetaMenusAndMapHandler.InvalidateStaticCaches();
        _equipmentPartNameCache.Clear();
        _meta.Clear();
        _nav.Clear();
        _sceneFallbacks.Clear();
        _popupNames.Clear();
        _objectNames.Clear();
        _enumLabels.Clear();
        _messages.Clear();
        _spriteNames.Clear();
        _closeKeywords.Clear();
        _defaultPlayerName = string.Empty;

        string? root = _host?.AccessRootDir;
        if (string.IsNullOrWhiteSpace(root))
            return;

        string basePath = Path.Combine(root, "strings.json");
        if (!File.Exists(basePath))
        {
            _host?.LogWarning($"External localization file not found: {basePath}");
            return;
        }

        ApplyStringsFile(basePath, replaceCloseKeywords: false);

        string lang = string.IsNullOrWhiteSpace(languageOverride) ? ResolveGameLanguageCode() : languageOverride;
        if (!string.Equals(lang, "zh_CN", StringComparison.OrdinalIgnoreCase))
        {
            string overlayPath = Path.Combine(root, $"strings.{lang}.json");
            if (File.Exists(overlayPath))
                ApplyStringsFile(overlayPath, replaceCloseKeywords: true);
        }

        _currentLanguageCode = lang;
        _defaultPlayerName = _meta.TryGetValue("default_player_name", out var dpn) ? dpn : string.Empty;
    }

    private static void ApplyStringsFile(string path, bool replaceCloseKeywords)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            ReadFlatDict(r, "meta", _meta);
            ReadFlatDict(r, "scene_fallbacks", _sceneFallbacks);
            ReadFlatDict(r, "popup_names", _popupNames);
            ReadFlatDict(r, "object_names", _objectNames);
            ReadFlatDict(r, "messages", _messages);
            ReadFlatDict(r, "sprite_names", _spriteNames);

            if (r.TryGetProperty("nav", out var navEl) && navEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in navEl.EnumerateObject())
                {
                    if (prop.Name == "close_keywords" && prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        var nextKeywords = new List<string>();
                        foreach (var item in prop.Value.EnumerateArray())
                        {
                            string? v = item.GetString();
                            if (!string.IsNullOrWhiteSpace(v))
                                nextKeywords.Add(v);
                        }
                        if (nextKeywords.Count > 0)
                        {
                            if (replaceCloseKeywords)
                                _closeKeywords.Clear();
                            _closeKeywords.AddRange(nextKeywords);
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        _nav[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }

            if (r.TryGetProperty("enum_labels", out var elEl) && elEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var group in elEl.EnumerateObject())
                {
                    if (group.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!_enumLabels.TryGetValue(group.Name, out var dict))
                    {
                        dict = new Dictionary<string, string>(StringComparer.Ordinal);
                        _enumLabels[group.Name] = dict;
                    }
                    foreach (var kv in group.Value.EnumerateObject())
                    {
                        if (kv.Value.ValueKind == JsonValueKind.String)
                            dict[kv.Name] = kv.Value.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _host?.LogWarning($"Failed to parse localization file {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    public static bool IsPlaceholderTemplate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return PlaceholderKeyRegex.IsMatch(raw.Trim());
    }

    public static string DefaultPlayerName => _defaultPlayerName ?? string.Empty;
    public static string CommaSep => _nav.TryGetValue("comma_sep", out var v) && !string.IsNullOrEmpty(v) ? v : ", ";
    public static string CommaPause => CommaSep;
    public static string ListSeparator => _nav.TryGetValue("list_sep", out var v) && !string.IsNullOrEmpty(v) ? v : ", ";
    public static string SemicolonSep => _nav.TryGetValue("semicolon_sep", out var v) && !string.IsNullOrEmpty(v) ? v : "; ";
    public static string SpriteSpeaker(string name) => !string.IsNullOrWhiteSpace(name) && _spriteNames.TryGetValue(name.Trim(), out var v) ? v : string.Empty;

    public static string Meta(string key) => Lookup(_meta, key);
    public static string Nav(string key) => Lookup(_nav, key);
    public static string Msg(string key) => Lookup(_messages, key);
    public static string ObjectFallback(string name) => _objectNames.TryGetValue(name, out var v) ? v : string.Empty;

    public static string FmtMeta(string key, object args) => FormatTemplate(Meta(key), args);
    public static string FmtNav(string key, object args) => FormatTemplate(Nav(key), args);
    public static string FmtMsg(string key, object args) => FormatTemplate(Msg(key), args);

    public static string EnumLabel(string group, string value)
    {
        if (_enumLabels.TryGetValue(group, out var d) && d.TryGetValue(value, out var s))
            return s;
        return value;
    }

    public static CommonDefineString? Define
    {
        get
        {
            try { return CommonDefine.Current; }
            catch { return null; }
        }
    }

    public static string Term(Func<CommonDefineString, string?> selector, string fallbackMsgKey = "")
    {
        var cd = Define;
        if (cd != null)
        {
            try
            {
                string cleaned = CleanTerm(selector(cd));
                if (!string.IsNullOrWhiteSpace(cleaned))
                    return cleaned;
            }
            catch { }
        }
        return string.IsNullOrWhiteSpace(fallbackMsgKey) ? string.Empty : Msg(fallbackMsgKey);
    }

    public static string CleanStatLabel(Func<CommonDefineString, string?> selector, string fallbackMsgKey = "")
    {
        return Term(selector, fallbackMsgKey).TrimEnd(':', '：', ' ');
    }

    public static string ArrayTerm(Func<CommonDefineString, Il2CppStringArray?> selector, int index, string fallback = "")
    {
        var cd = Define;
        if (cd != null && index >= 0)
        {
            try
            {
                var arr = selector(cd);
                if (arr != null && index < arr.Length)
                {
                    string cleaned = RichTextCleaner.Clean(arr[index], resolvePlayerName: false);
                    if (!string.IsNullOrWhiteSpace(cleaned) && !IsPlaceholderTemplate(cleaned))
                        return cleaned;
                }
            }
            catch { }
        }
        return fallback;
    }

    public static string SceneName(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName))
            return Lookup(_sceneFallbacks, "Unknown");

        // CommonDefineString.SceneNameString has index 0 = MainMenu, 1 = LoadingScene, 2..11 matching ENUM_SCENE 2..11.
        int arrIdx = sceneName switch
        {
            "MainMenu" => 0,
            "LoadingScene" => 1,
            _ when Enum.TryParse<ENUM_SCENE>(sceneName, out var e) => (int)e,
            _ => -1
        };
        string localized = ArrayTerm(c => c.SceneNameString, arrIdx);
        if (!string.IsNullOrWhiteSpace(localized))
            return localized;

        return _sceneFallbacks.TryGetValue(sceneName, out var fb) ? fb : sceneName;
    }

    public static string SceneName(ENUM_SCENE scene) => SceneName(scene.ToString());

    public static string LoadingReadyText(LoadingSceneManager? lsm)
    {
        string raw = lsm != null && lsm.loadingText != null
            ? RichTextCleaner.Clean(lsm.loadingText.text, resolvePlayerName: false)
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(raw) &&
            !IsPlaceholderTemplate(raw) &&
            !string.Equals(raw, "Click to Start", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        return ArrayTerm(
            c => c.LoadingText,
            (int)ENUM_LOADING_PROGRESS.END,
            ObjectFallback(lsm?.gameStartButton != null ? lsm.gameStartButton.gameObject.name : "StartGame"));
    }

    public static string PopupName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Lookup(_popupNames, "DefaultPopup");

        if (_popupNames.TryGetValue(raw, out var exact))
            return exact;

        foreach (var kv in _popupNames)
        {
            if (kv.Key != "DefaultPopup" && raw.Contains(kv.Key, StringComparison.Ordinal))
                return kv.Value;
        }
        return raw;
    }

    public static string CardTypeName(Card card)
    {
        string s = ArrayTerm(c => c.CardTypeString, (int)card.CardType);
        if (!string.IsNullOrWhiteSpace(s) && !IsPlaceholderTemplate(s))
            return s;
        try
        {
            s = RichTextCleaner.Clean(CardDao.GetCardTypeText(card.CardType), resolvePlayerName: false);
            if (!string.IsNullOrWhiteSpace(s) && !IsPlaceholderTemplate(s))
                return s;
        }
        catch { }
        s = RichTextCleaner.StripAllTags(card.cardTypeString);
        return !IsPlaceholderTemplate(s) ? s : string.Empty;
    }

    public static string CardStatTypeName(Card card)
    {
        ENUM_STATUS status;
        try
        {
            status = TextParser.Method_Internal_Static_ENUM_STATUS_ENUM_FACTION_0(card.cardFactionEnum);
        }
        catch
        {
            status = card.cardFactionEnum switch
            {
                ENUM_FACTION.CITADEL => ENUM_STATUS.HP,
                ENUM_FACTION.SAN_MAGIKA or ENUM_FACTION.MACHINAZE => ENUM_STATUS.INT,
                ENUM_FACTION.GREENPIA or ENUM_FACTION.ROA => ENUM_STATUS.DEX,
                _ => ENUM_STATUS.STR
            };
        }

        return status switch
        {
            ENUM_STATUS.HP => Term(c => c.HpCardString, "card_stat_hp"),
            ENUM_STATUS.DEX => Term(c => c.AgilityCardString, "card_stat_dex"),
            ENUM_STATUS.INT => Term(c => c.IntelligenceCardString, "card_stat_int"),
            _ => Term(c => c.StrengthCardString, "card_stat_str")
        };
    }

    public static string EnemyNextAction(ENUM_CARD_TYPE? cardType)
    {
        if (!cardType.HasValue) return string.Empty;
        string s = ArrayTerm(c => c.EnemyNextActionString, (int)cardType.Value);
        if (!string.IsNullOrWhiteSpace(s))
            return s;
        try
        {
            string ct = RichTextCleaner.Clean(CardDao.GetCardTypeText(cardType.Value), resolvePlayerName: false);
            if (!string.IsNullOrWhiteSpace(ct))
                return ct;
        }
        catch { }
        return ArrayTerm(c => c.CardTypeString, (int)cardType.Value);
    }

    public static string EquipmentPartName(ENUM_EQUIPMENT_PART part)
    {
        string fallback = ArrayTerm(c => c.EquipmentPartNameString, (int)part, part.ToString());
        if (_equipmentPartNameCache.TryGetValue(part, out var cached) &&
            string.Equals(cached.FallbackKey, fallback, StringComparison.Ordinal))
        {
            return cached.Name;
        }

        try
        {
            string db = RichTextCleaner.Clean(EquipmentDao.GetEquipmentPartName(part), resolvePlayerName: false);
            if (!string.IsNullOrWhiteSpace(db))
            {
                _equipmentPartNameCache[part] = (db, fallback);
                return db;
            }
        }
        catch { }
        _equipmentPartNameCache[part] = (fallback, fallback);
        return fallback;
    }

    public static string DifficultyName(ENUM_DIFFICULTY diff)
    {
        return ArrayTerm(c => c.DifficultyString, (int)diff, diff.ToString());
    }

    public static string DifficultySummaryDescription(ENUM_DIFFICULTY diff)
    {
        return ArrayTerm(c => c.DifficultyDescriptionString, (int)diff);
    }

    public static string DifficultyRuleDescription(ENUM_DIFFICULTY diff)
    {
        return ArrayTerm(c => c.DifficultyDescriptionStringList, (int)diff);
    }

    public static string DlcStatus(ENUM_DLC_SHOP_ITEM_STATUS status)
    {
        return ArrayTerm(c => c.DlcActivationStatusString, (int)status, status.ToString());
    }

    public static string IconTooltip(int index, string fallbackMsgKey = "")
    {
        string s = ArrayTerm(c => c.IconTooltipString, index);
        if (!string.IsNullOrWhiteSpace(s)) return s;
        return string.IsNullOrWhiteSpace(fallbackMsgKey) ? string.Empty : Msg(fallbackMsgKey);
    }

    public static string LiveOrTerm(string? uiText, Func<CommonDefineString, string?> termSelector, string fallbackMsgKey = "")
    {
        string cleaned = RichTextCleaner.Clean(uiText);
        if (!string.IsNullOrWhiteSpace(cleaned) && !IsPlaceholderTemplate(cleaned))
            return cleaned;
        return Term(termSelector, fallbackMsgKey);
    }

    public static string LiveOrMsg(string? uiText, string fallbackMsgKey)
    {
        string cleaned = RichTextCleaner.Clean(uiText);
        if (!string.IsNullOrWhiteSpace(cleaned) && !IsPlaceholderTemplate(cleaned))
            return cleaned;
        return Msg(fallbackMsgKey);
    }

    public static bool IsCloseLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;

        foreach (var kw in _closeKeywords)
        {
            if (label.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        string?[] localizedCloseTerms =
        {
            Term(c => c.CloseString),
            Term(c => c.CancelString),
            Term(c => c.NoString),
            Term(c => c.ReturnString),
            Term(c => c.ShopEndButtonString)
        };
        foreach (var term in localizedCloseTerms)
        {
            if (!string.IsNullOrWhiteSpace(term) &&
                (label.Equals(term, StringComparison.OrdinalIgnoreCase) || label.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public static string HumanizeObjectName(string name)
    {
        if (_objectNames.TryGetValue(name, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
            return mapped;
        return name.Replace("_", " ").Trim();
    }

    private static string CleanTerm(string? raw)
    {
        string c = RichTextCleaner.Clean(raw, resolvePlayerName: false);
        return IsPlaceholderTemplate(c) ? string.Empty : c;
    }

    private static string Lookup(Dictionary<string, string> dict, string key)
    {
        return dict.TryGetValue(key, out var val) ? val : key;
    }

    private static void ReadFlatDict(JsonElement root, string section, Dictionary<string, string> target)
    {
        if (!root.TryGetProperty(section, out var sec) || sec.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in sec.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
                target[prop.Name] = prop.Value.GetString() ?? string.Empty;
        }
    }

    private static string FormatTemplate(string template, object args)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        var props = args.GetType().GetProperties();
        var map = new Dictionary<string, string>(props.Length, StringComparer.Ordinal);
        foreach (var p in props)
            map[p.Name] = p.GetValue(args)?.ToString() ?? string.Empty;

        return TemplateTokenRegex.Replace(template, m =>
            map.TryGetValue(m.Groups[1].Value, out var val) ? val : m.Value);
    }
}
