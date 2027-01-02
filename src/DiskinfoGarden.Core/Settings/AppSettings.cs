using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiskinfoGarden.Core.Settings;

public enum IoConcurrencyMode
{
    Auto = 0,
    LowLoad = 1,
    Custom = 2
}

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public sealed class DuplicateTargetFolderEntry
{
    public string Path { get; set; } = string.Empty;
    public bool IsChecked { get; set; } = true;
}

public sealed class AppSettings
{
    public const int MinFullCheckThresholdMiB = 0;
    public const int MaxFullCheckThresholdMiB = 102_400;
    public const double MinQuickCheckSegmentSizeMiB = 0.0625; // 64 KiB
    public const double MaxQuickCheckSegmentSizeMiB = 64.0;
    public const int MinQuickCheckSegmentCount = 2;
    public const int MaxQuickCheckSegmentCount = 64;

    public long MinDuplicateFileSizeBytes { get; set; } = 1024;
    public bool ExcludeHiddenAndSystem { get; set; } = true;
    public bool ExcludeCloudPlaceholders { get; set; } = true;
    public bool FullCheckUnlimited { get; set; } = false;
    public int FullCheckThresholdMiB { get; set; } = 100;
    public double QuickCheckSegmentSizeMiB { get; set; } = 0.5;
    public int QuickCheckSegmentCount { get; set; } = 10;
    public bool DetectSuspectedCorruption { get; set; } = true;
    public List<string> ExcludePatterns { get; set; } =
    [
        "$RECYCLE.BIN",
        "System Volume Information"
    ];

    public IoConcurrencyMode IoConcurrencyMode { get; set; } = IoConcurrencyMode.Auto;
    public int CustomEnumerationConcurrency { get; set; } = 4;
    public int CustomHashConcurrency { get; set; } = 2;

    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;
    public string UiLanguage { get; set; } = "system";
    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public bool SplitTreeBarByDirectAndSubdir { get; set; } = false;
    public bool ScaleDetailBarByMaxItem { get; set; } = false;
    public int DiskAnalysisCacheThresholdSeconds { get; set; } = 20;

    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 820;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }
    public bool DuplicateHorizontalSplit { get; set; } = false;

    public List<string> RecentPaths { get; set; } = [];
    public List<DuplicateTargetFolderEntry> DuplicateTargetFolders { get; set; } = [];

    public void AddRecentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var trimmed = path.Trim();
        RecentPaths.RemoveAll(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase));
        RecentPaths.Insert(0, trimmed);
        if (RecentPaths.Count > 20)
        {
            RecentPaths.RemoveRange(20, RecentPaths.Count - 20);
        }
    }

    public bool RemoveRecentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return RecentPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            MinDuplicateFileSizeBytes = MinDuplicateFileSizeBytes,
            ExcludeHiddenAndSystem = ExcludeHiddenAndSystem,
            ExcludeCloudPlaceholders = ExcludeCloudPlaceholders,
            FullCheckUnlimited = FullCheckUnlimited,
            FullCheckThresholdMiB = FullCheckThresholdMiB,
            QuickCheckSegmentSizeMiB = QuickCheckSegmentSizeMiB,
            QuickCheckSegmentCount = QuickCheckSegmentCount,
            DetectSuspectedCorruption = DetectSuspectedCorruption,
            ExcludePatterns = [.. ExcludePatterns],
            IoConcurrencyMode = IoConcurrencyMode,
            CustomEnumerationConcurrency = CustomEnumerationConcurrency,
            CustomHashConcurrency = CustomHashConcurrency,
            ThemeMode = ThemeMode,
            UiLanguage = UiLanguage,
            AutoCheckUpdatesOnStartup = AutoCheckUpdatesOnStartup,
            SplitTreeBarByDirectAndSubdir = SplitTreeBarByDirectAndSubdir,
            ScaleDetailBarByMaxItem = ScaleDetailBarByMaxItem,
            DiskAnalysisCacheThresholdSeconds = DiskAnalysisCacheThresholdSeconds,
            WindowWidth = WindowWidth,
            WindowHeight = WindowHeight,
            WindowLeft = WindowLeft,
            WindowTop = WindowTop,
            WindowMaximized = WindowMaximized,
            DuplicateHorizontalSplit = DuplicateHorizontalSplit,
            RecentPaths = [.. RecentPaths],
            DuplicateTargetFolders = DuplicateTargetFolders
                .Select(static e => new DuplicateTargetFolderEntry { Path = e.Path, IsChecked = e.IsChecked })
                .ToList()
        };
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsFilePath { get; }
    public string LogsDirectoryPath { get; }

    public SettingsStore(string? baseDirectory = null)
    {
        var root = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DiskinfoGarden");
        SettingsFilePath = Path.Combine(root, "settings.json");
        LogsDirectoryPath = Path.Combine(root, "logs");
    }

    public AppSettings Load(out bool recoveredFromCorruption)
    {
        recoveredFromCorruption = false;

        if (!File.Exists(SettingsFilePath))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null)
            {
                BackupCorruptFile();
                recoveredFromCorruption = true;
                var defaults = new AppSettings();
                Save(defaults);
                return defaults;
            }

            Sanitize(settings);
            return settings;
        }
        catch
        {
            BackupCorruptFile();
            recoveredFromCorruption = true;
            var defaults = new AppSettings();
            try
            {
                Save(defaults);
            }
            catch
            {
                // Ignore save failure if directory is read-only.
            }
            return defaults;
        }
    }

    public void Save(AppSettings settings)
    {
        Sanitize(settings);
        var dir = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempFile = SettingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempFile, json);
        File.Move(tempFile, SettingsFilePath, overwrite: true);
    }

    private void BackupCorruptFile()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var backupPath = $"{SettingsFilePath}.corrupt-{stamp}.bak";
            if (File.Exists(SettingsFilePath))
            {
                File.Move(SettingsFilePath, backupPath, overwrite: true);
            }
        }
        catch
        {
            // Best-effort backup.
        }
    }

    private static void Sanitize(AppSettings settings)
    {
        if (settings.MinDuplicateFileSizeBytes < 1)
        {
            settings.MinDuplicateFileSizeBytes = 1;
        }

        settings.CustomEnumerationConcurrency = Math.Clamp(settings.CustomEnumerationConcurrency, 1, 32);
        settings.CustomHashConcurrency = Math.Clamp(settings.CustomHashConcurrency, 1, 32);
        settings.FullCheckThresholdMiB = Math.Clamp(settings.FullCheckThresholdMiB, AppSettings.MinFullCheckThresholdMiB, AppSettings.MaxFullCheckThresholdMiB);
        if (double.IsNaN(settings.QuickCheckSegmentSizeMiB) || double.IsInfinity(settings.QuickCheckSegmentSizeMiB))
        {
            settings.QuickCheckSegmentSizeMiB = 0.5;
        }
        settings.QuickCheckSegmentSizeMiB = Math.Clamp(settings.QuickCheckSegmentSizeMiB, AppSettings.MinQuickCheckSegmentSizeMiB, AppSettings.MaxQuickCheckSegmentSizeMiB);
        settings.QuickCheckSegmentCount = Math.Clamp(settings.QuickCheckSegmentCount, AppSettings.MinQuickCheckSegmentCount, AppSettings.MaxQuickCheckSegmentCount);
        settings.DiskAnalysisCacheThresholdSeconds = Math.Clamp(settings.DiskAnalysisCacheThresholdSeconds, 0, 3600);
        if (string.IsNullOrWhiteSpace(settings.UiLanguage))
        {
            settings.UiLanguage = "system";
        }
        settings.ExcludePatterns ??= [];
        settings.RecentPaths ??= [];
        if (settings.RecentPaths.Count > 20)
        {
            settings.RecentPaths.RemoveRange(20, settings.RecentPaths.Count - 20);
        }

        settings.DuplicateTargetFolders ??= [];
        var seenDupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        settings.DuplicateTargetFolders = settings.DuplicateTargetFolders
            .Where(static e => e is not null && !string.IsNullOrWhiteSpace(e.Path))
            .Select(static e => new DuplicateTargetFolderEntry { Path = e.Path.Trim(), IsChecked = e.IsChecked })
            .Where(e => seenDupPaths.Add(e.Path))
            .ToList();
    }
}
