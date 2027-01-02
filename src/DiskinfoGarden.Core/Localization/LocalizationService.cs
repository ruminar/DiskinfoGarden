using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace DiskinfoGarden.Core.Localization;

public sealed record SupportedLanguageInfo(string Code, string NativeName);

/// <summary>
/// Central 10-language localization manager for DiskinfoGarden (matching AINovelGarden architecture).
/// - Loads ONLY English fallback + active UI language at startup.
/// - Supports live in-app language switching without restart via INotifyPropertyChanged ("Item[]") and LanguageChanged.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public const string SystemSettingValue = "system";
    public const string FallbackLanguageCode = "en";

    public static readonly IReadOnlyList<SupportedLanguageInfo> SupportedLanguages =
    [
        new("ja", "日本語"),
        new("en", "English"),
        new("zh-CN", "简体中文"),
        new("zh-TW", "繁體中文"),
        new("ko", "한국어"),
        new("de", "Deutsch"),
        new("fr", "Français"),
        new("es", "Español"),
        new("pt-BR", "Português (Brasil)"),
        new("ru", "Русский")
    ];

    private static readonly HashSet<string> SupportedSet =
        new(SupportedLanguages.Select(static l => l.Code), StringComparer.OrdinalIgnoreCase);

    public static LocalizationService Instance { get; } = new();

    private readonly object _sync = new();
    private readonly Assembly _assembly = typeof(LocalizationService).Assembly;

    private Dictionary<string, string> _fallback = new(StringComparer.Ordinal);
    private Dictionary<string, string> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedCodes = new(StringComparer.Ordinal);

    private string _configuredLanguage = SystemSettingValue;
    private string _currentLanguageCode = FallbackLanguageCode;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<string>? LanguageChanged;

    private LocalizationService()
    {
        ApplyLanguage(SystemSettingValue, notify: false);
    }

    public string ConfiguredLanguage => _configuredLanguage;
    public string CurrentLanguageCode => _currentLanguageCode;

    public IReadOnlyCollection<string> LoadedLanguageCodes
    {
        get { lock (_sync) return _loadedCodes.ToArray(); }
    }

    public string this[string key] => Get(key);

    public static string ResolveLanguageCode(string? configuredSetting, CultureInfo? osCulture = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredSetting) &&
            !string.Equals(configuredSetting.Trim(), SystemSettingValue, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeToSupported(configuredSetting.Trim()) ?? FallbackLanguageCode;
        }

        return ResolveCultureToSupported(osCulture ?? CultureInfo.CurrentUICulture);
    }

    private static string ResolveCultureToSupported(CultureInfo? culture)
    {
        if (culture is null || string.IsNullOrWhiteSpace(culture.Name))
        {
            return FallbackLanguageCode;
        }

        var exact = NormalizeToSupported(culture.Name);
        if (exact is not null)
        {
            return exact;
        }

        var name = culture.Name;
        var iso = culture.TwoLetterISOLanguageName;

        if (string.Equals(iso, "zh", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase))
            {
                return "zh-TW";
            }

            return "zh-CN";
        }

        if (string.Equals(iso, "pt", StringComparison.OrdinalIgnoreCase))
        {
            return "pt-BR";
        }

        return NormalizeToSupported(iso) ?? FallbackLanguageCode;
    }

    private static string? NormalizeToSupported(string candidate)
    {
        if (!SupportedSet.Contains(candidate))
        {
            return null;
        }

        foreach (var lang in SupportedLanguages)
        {
            if (string.Equals(lang.Code, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return lang.Code;
            }
        }

        return null;
    }

    public void ApplyLanguage(string? configuredSetting, CultureInfo? osCulture = null) =>
        ApplyLanguage(configuredSetting, osCulture, notify: true);

    private void ApplyLanguage(string? configuredSetting, CultureInfo? osCulture = null, bool notify = true)
    {
        var normalizedConfigured = string.IsNullOrWhiteSpace(configuredSetting)
            ? SystemSettingValue
            : configuredSetting.Trim();
        var resolved = ResolveLanguageCode(normalizedConfigured, osCulture);

        bool changed;
        lock (_sync)
        {
            if (_fallback.Count == 0)
            {
                _fallback = LoadEmbeddedDictionary(FallbackLanguageCode);
                _loadedCodes.Add(FallbackLanguageCode);
            }

            changed = !string.Equals(_currentLanguageCode, resolved, StringComparison.Ordinal) ||
                      !string.Equals(_configuredLanguage, normalizedConfigured, StringComparison.Ordinal);

            _configuredLanguage = normalizedConfigured;

            if (!string.Equals(_currentLanguageCode, resolved, StringComparison.Ordinal) || _active.Count == 0)
            {
                _currentLanguageCode = resolved;
                if (string.Equals(resolved, FallbackLanguageCode, StringComparison.Ordinal))
                {
                    _active = _fallback;
                }
                else
                {
                    _active = LoadEmbeddedDictionary(resolved);
                    _loadedCodes.Add(resolved);
                }
            }
        }

        if (notify && changed)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguageCode)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConfiguredLanguage)));
            LanguageChanged?.Invoke(this, resolved);
        }
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        lock (_sync)
        {
            if (_active.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            {
                return val;
            }

            if (_fallback.TryGetValue(key, out var fb) && !string.IsNullOrEmpty(fb))
            {
                return fb;
            }
        }

        return key;
    }

    public string Format(string key, params object[] args)
    {
        var template = Get(key);
        if (args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(GetCultureForActiveLanguage(), template, args);
        }
        catch (FormatException)
        {
            string fallback;
            lock (_sync)
            {
                fallback = _fallback.TryGetValue(key, out var fb) ? fb : template;
            }

            try
            {
                return string.Format(CultureInfo.InvariantCulture, fallback, args);
            }
            catch
            {
                return template;
            }
        }
    }

    public CultureInfo GetCultureForActiveLanguage()
    {
        try
        {
            return CultureInfo.GetCultureInfo(_currentLanguageCode);
        }
        catch
        {
            return CultureInfo.InvariantCulture;
        }
    }

    public Dictionary<string, string> LoadEmbeddedDictionary(string languageCode)
    {
        var resourceName = $"DiskinfoGarden.Core.Localization.ui.{languageCode}.json";
        using var stream = _assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
               ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public void ResetCachesForTest(string? initialSetting = null, CultureInfo? osCulture = null)
    {
        lock (_sync)
        {
            _fallback = new Dictionary<string, string>(StringComparer.Ordinal);
            _active = new Dictionary<string, string>(StringComparer.Ordinal);
            _loadedCodes.Clear();
            _currentLanguageCode = string.Empty;
            _configuredLanguage = string.Empty;
        }
        ApplyLanguage(initialSetting ?? SystemSettingValue, osCulture, notify: true);
    }
}
