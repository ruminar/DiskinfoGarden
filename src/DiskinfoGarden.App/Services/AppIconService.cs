using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskinfoGarden.App.Services;

/// <summary>
/// Manages the portable application icon (app.ico placed next to DiskinfoGarden.App.exe).
/// - On first launch, seeds the default embedded app.ico to &lt;AppRoot&gt;\app.ico ONLY if absent.
/// - Never overwrites an existing app.ico, so user-customized icons survive all auto-updates.
/// - Loads app.ico into memory (never locking the file on disk) and falls back cleanly to the
///   embedded default icon if app.ico is missing or corrupted.
/// </summary>
public static class AppIconService
{
    public const string IconFileName = "app.ico";
    private const string EmbeddedResourceName = "DiskinfoGarden.App.Assets.app.ico";

    private static ImageSource? _cachedIcon;

    public static ImageSource? CurrentIcon => _cachedIcon;

    public static string GetPortableIconPath(string appRootDirectory) =>
        Path.Combine(appRootDirectory, IconFileName);

    public static byte[]? ReadEmbeddedDefaultIconBytes()
    {
        var asm = typeof(AppIconService).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedResourceName);
        if (stream is null)
        {
            return null;
        }

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Seeds &lt;AppRoot&gt;\app.ico with the default icon ONLY if the file does not already exist.
    /// Existing files (including user-customized icons) are strictly preserved.
    /// </summary>
    public static bool EnsureDefaultAppIconFile(string appRootDirectory, bool readOnly = false)
    {
        if (readOnly || string.IsNullOrWhiteSpace(appRootDirectory))
        {
            return false;
        }

        try
        {
            var targetPath = GetPortableIconPath(appRootDirectory);
            if (File.Exists(targetPath) || Directory.Exists(targetPath))
            {
                return false;
            }

            var bytes = ReadEmbeddedDefaultIconBytes();
            if (bytes is not { Length: > 0 })
            {
                return false;
            }

            Directory.CreateDirectory(appRootDirectory);
            var tmpPath = Path.Combine(appRootDirectory, $".app.ico.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(tmpPath, bytes);
                File.Move(tmpPath, targetPath, overwrite: false);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                    // Ignore cleanup errors.
                }
            }
        }
        catch
        {
            // Never block startup if app directory is read-only.
            return false;
        }
    }

    public static ImageSource? LoadEffectiveIcon(string appRootDirectory)
    {
        if (!string.IsNullOrWhiteSpace(appRootDirectory))
        {
            var externalPath = GetPortableIconPath(appRootDirectory);
            if (File.Exists(externalPath))
            {
                try
                {
                    var externalBytes = File.ReadAllBytes(externalPath);
                    var decoded = DecodeIconBytes(externalBytes);
                    if (decoded is not null)
                    {
                        return decoded;
                    }
                }
                catch
                {
                    // Fall back to embedded default icon if user's file is invalid or unreadable.
                }
            }
        }

        var embedded = ReadEmbeddedDefaultIconBytes();
        return embedded is { Length: > 0 } ? DecodeIconBytes(embedded) : null;
    }

    public static void Initialize(string appRootDirectory, bool readOnly = false)
    {
        EnsureDefaultAppIconFile(appRootDirectory, readOnly);
        _cachedIcon = LoadEffectiveIcon(appRootDirectory);
    }

    public static void ApplyToWindow(Window? window)
    {
        if (window is null || _cachedIcon is null)
        {
            return;
        }

        if (window.Icon is null)
        {
            window.Icon = _cachedIcon;
        }
    }

    private static ImageSource? DecodeIconBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(
                ms,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var bestFrame = decoder.Frames
                .OrderByDescending(static f => f.PixelWidth * f.PixelHeight)
                .First();
            bestFrame.Freeze();
            return bestFrame;
        }
        catch
        {
            return null;
        }
    }
}
