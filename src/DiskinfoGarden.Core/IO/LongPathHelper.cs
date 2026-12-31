using System.IO.Enumeration;

namespace DiskinfoGarden.Core.IO;

public static class LongPathHelper
{
    public const FileAttributes FileAttributeOffline = FileAttributes.Offline; // 0x1000
    public const FileAttributes FileAttributeRecallOnOpen = (FileAttributes)0x00040000;
    public const FileAttributes FileAttributeRecallOnDataAccess = (FileAttributes)0x00400000;

    private const FileAttributes CloudPlaceholderMask =
        FileAttributeOffline | FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess;

    public static bool IsUncPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return false;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ||
               path.StartsWith("//", StringComparison.Ordinal);
    }

    public static string StripExtendedPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path[4..];
        }

        return path;
    }

    public static string ToExtendedLengthPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + full[2..];
        }

        return @"\\?\" + full;
    }

    public static string ToSafeIoPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        return path.Length >= 240 ? ToExtendedLengthPath(path) : path;
    }

    public static string NormalizeDirectoryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        }

        var stripped = StripExtendedPrefix(path.Trim());
        var full = Path.GetFullPath(stripped);
        full = full.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar);
    }

    public static bool IsDriveRoot(string normalizedPath)
    {
        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        return string.Equals(
            normalizedPath.TrimEnd(Path.DirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMappedNetworkDrive(string path)
    {
        try
        {
            var stripped = StripExtendedPrefix(path);
            if (IsUncPath(stripped))
            {
                return false;
            }

            var root = Path.GetPathRoot(Path.GetFullPath(stripped));
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
            {
                return false;
            }

            var driveInfo = new DriveInfo(root);
            return driveInfo.DriveType == DriveType.Network;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsNetworkPath(string path) =>
        IsUncPath(path) || IsMappedNetworkDrive(path);

    public static bool IsCloudPlaceholder(FileAttributes attributes) =>
        (attributes & CloudPlaceholderMask) != 0;

    public static bool IsReparsePoint(FileAttributes attributes) =>
        (attributes & FileAttributes.ReparsePoint) != 0;

    public static bool IsHiddenOrSystem(FileAttributes attributes) =>
        (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    public static bool IsExcludedByPatterns(ReadOnlySpan<char> entryName, IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0 || entryName.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < patterns.Count; i++)
        {
            var pattern = patterns[i];
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (FileSystemName.MatchesSimpleExpression(pattern.AsSpan(), entryName, ignoreCase: true))
            {
                return true;
            }
        }

        return false;
    }

    public static string? TryGetUncShareRoot(string path)
    {
        var stripped = StripExtendedPrefix(path);
        if (!stripped.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = stripped[2..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        return $@"\\{parts[0]}\{parts[1]}";
    }
}
