using System.Globalization;
using System.Text.RegularExpressions;
using DiskinfoGarden.Core.Localization;
using DiskinfoGarden.Core.Settings;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed partial class LocalizationTests
{
    [GeneratedRegex(@"\{(\d+)(?::[^}]+)?\}")]
    private static partial Regex PlaceholderRegex();

    [Fact]
    public void All10LanguageDictionaries_ContainEveryKeyAndMatchingPlaceholders()
    {
        var service = LocalizationService.Instance;
        var enDict = service.LoadEmbeddedDictionary("en");
        Assert.True(enDict.Count >= 140, $"Expected >=140 keys in en.json, got {enDict.Count}");

        Assert.Equal(10, LocalizationService.SupportedLanguages.Count);

        foreach (var lang in LocalizationService.SupportedLanguages)
        {
            var dict = service.LoadEmbeddedDictionary(lang.Code);
            Assert.NotEmpty(dict);

            foreach (var kv in enDict)
            {
                Assert.True(
                    dict.TryGetValue(kv.Key, out var localized),
                    $"Language '{lang.Code}' is missing key '{kv.Key}'.");

                if (kv.Key != "Main.Status.IssuesSuffix")
                {
                    Assert.False(
                        string.IsNullOrWhiteSpace(localized),
                        $"Language '{lang.Code}' has empty value for key '{kv.Key}'.");
                }

                var enPlaceholders = PlaceholderRegex().Matches(kv.Value).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
                var locPlaceholders = PlaceholderRegex().Matches(localized ?? string.Empty).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
                Assert.Equal(enPlaceholders, locPlaceholders);
            }
        }
    }

    [Theory]
    [InlineData("ja", "en-US", "ja")]
    [InlineData("de", "ja-JP", "de")]
    [InlineData("system", "ja-JP", "ja")]
    [InlineData("system", "en-GB", "en")]
    [InlineData("system", "zh-CN", "zh-CN")]
    [InlineData("system", "zh-SG", "zh-CN")]
    [InlineData("system", "zh-TW", "zh-TW")]
    [InlineData("system", "zh-HK", "zh-TW")]
    [InlineData("system", "ko-KR", "ko")]
    [InlineData("system", "fr-CA", "fr")]
    [InlineData("system", "es-MX", "es")]
    [InlineData("system", "pt-PT", "pt-BR")]
    [InlineData("system", "ru-RU", "ru")]
    [InlineData("system", "sv-SE", "en")]
    public void ResolveLanguageCode_MapsExplicitAndSystemCulturesCorrectly(string configured, string osCultureName, string expected)
    {
        var resolved = LocalizationService.ResolveLanguageCode(configured, CultureInfo.GetCultureInfo(osCultureName));
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void ApplyLanguage_LoadsOnlyFallbackAndActiveAndRaisesEvents()
    {
        var loc = LocalizationService.Instance;
        loc.ResetCachesForTest("ja");

        Assert.Equal("ja", loc.CurrentLanguageCode);
        Assert.Equal(["en", "ja"], loc.LoadedLanguageCodes.OrderBy(x => x).ToArray());
        Assert.Equal("ディスク分析", loc.Get("Main.Tab.DiskAnalysis"));

        bool indexerNotified = false;
        string? changedTo = null;
        loc.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "Item[]")
            {
                indexerNotified = true;
            }
        };
        loc.LanguageChanged += (_, code) => changedTo = code;

        loc.ApplyLanguage("fr");
        Assert.True(indexerNotified);
        Assert.Equal("fr", changedTo);
        Assert.Equal("Analyse de disque", loc.Get("Main.Tab.DiskAnalysis"));

        // Restore system default for other tests
        loc.ApplyLanguage(LocalizationService.SystemSettingValue);
    }

    [Fact]
    public void SettingsStore_PersistsUiLanguage()
    {
        var tempDir = Path.Combine(AppContext.BaseDirectory, "_ltest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new SettingsStore(tempDir);
            store.Save(new AppSettings { UiLanguage = "ko" });

            var loaded = store.Load(out bool recovered);
            Assert.False(recovered);
            Assert.Equal("ko", loaded.UiLanguage);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
