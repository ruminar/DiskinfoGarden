using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiskinfoGarden.Core.Updates;

public sealed record UpdateReleaseInfo(
    Version Version,
    string VersionString,
    string TagName,
    string ReleaseNotes,
    string HtmlUrl,
    string AssetName,
    long AssetSize,
    string? AssetDigest,
    string? Sha256AssetName,
    long? Sha256AssetSize);

public sealed record StagedUpdate(
    UpdateReleaseInfo Release,
    string PayloadDirectory,
    string StagingRootDirectory,
    string VerifiedSha256);

public sealed partial class GitHubUpdateService : IDisposable
{
    public const string DefaultRepository = "ruminar/DiskinfoGarden";
    public const string DefaultLauncherExecutableName = "DiskinfoGarden.exe";
    public const string DefaultExecutableName = "DiskinfoGarden.App.exe";
    public const long MaximumZipBytes = 256L * 1024 * 1024;
    public const long MaximumExtractedBytes = 512L * 1024 * 1024;
    private const int MetadataLimit = 1024 * 1024;

    private readonly string _repository;
    private readonly string _runtimeId;
    private readonly HttpClient _client;

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z")]
    private static partial Regex StableVersionRegex();

    public GitHubUpdateService(
        string repository = DefaultRepository,
        string runtimeId = "win-x64",
        HttpMessageHandler? handler = null)
    {
        _repository = repository;
        _runtimeId = runtimeId;
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("DiskinfoGarden-Updater/1.0");
    }

    public static Version GetCurrentVersion(Assembly? assembly = null)
    {
        var v = (assembly ?? Assembly.GetEntryAssembly() ?? typeof(GitHubUpdateService).Assembly).GetName().Version;
        return v is null ? new Version(0, 1, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    public static Version? ParseStableVersion(string? tagOrVersion)
    {
        if (string.IsNullOrWhiteSpace(tagOrVersion))
        {
            return null;
        }

        var trimmed = tagOrVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        if (!StableVersionRegex().IsMatch(trimmed))
        {
            return null;
        }

        return Version.TryParse(trimmed, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Resolves the portable installation root directory.
    /// When running from &lt;root&gt;\app\versions\&lt;version&gt;\DiskinfoGarden.App.exe, returns &lt;root&gt;.
    /// Otherwise returns the normalized appBaseDirectory.
    /// </summary>
    public static string ResolveInstallationRoot(string appBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(appBaseDirectory))
        {
            return appBaseDirectory;
        }

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(appBaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var versionsDir = current.Parent;
            var appDir = versionsDir?.Parent;
            var installRoot = appDir?.Parent;
            if (versionsDir is not null &&
                appDir is not null &&
                installRoot is not null &&
                string.Equals(versionsDir.Name, "versions", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(appDir.Name, "app", StringComparison.OrdinalIgnoreCase))
            {
                return installRoot.FullName;
            }

            return current.FullName;
        }
        catch
        {
            return appBaseDirectory;
        }
    }

    public static bool IsDevelopmentBuildDirectory(string appBaseDirectory)
    {
        try
        {
            var dir = new DirectoryInfo(appBaseDirectory);
            for (int depth = 0; depth < 5 && dir is not null; depth++, dir = dir.Parent)
            {
                if (dir.EnumerateFiles("*.csproj").Any())
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore probe errors.
        }

        return false;
    }

    public async Task<UpdateReleaseInfo?> CheckForUpdateAsync(
        Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{_repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var jsonBytes = await ReadSmallAsync(response, MetadataLimit, deadline.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(jsonBytes);
        var root = doc.RootElement;

        if ((root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) ||
            (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()))
        {
            return null;
        }

        string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        var nextVersion = ParseStableVersion(tag);
        if (nextVersion is null || nextVersion <= currentVersion)
        {
            return null;
        }

        string versionStr = $"{nextVersion.Major}.{nextVersion.Minor}.{nextVersion.Build}";
        string htmlUrl = root.TryGetProperty("html_url", out var urlProp)
            ? urlProp.GetString() ?? $"https://github.com/{_repository}/releases/tag/{tag}"
            : $"https://github.com/{_repository}/releases/tag/{tag}";
        string notes = root.TryGetProperty("body", out var bodyProp)
            ? bodyProp.GetString() ?? string.Empty
            : string.Empty;
        if (notes.Length > 3000)
        {
            notes = notes[..3000] + "…";
        }

        if (!root.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var assets = assetsProp.EnumerateArray().ToArray();
        var preferredName = $"DiskinfoGarden-{versionStr}-{_runtimeId}-portable.zip";
        var legacyPrefixedName = $"DiskinfoGarden-v{versionStr}-{_runtimeId}-portable.zip";

        JsonElement? zipAsset = FindAssetByName(assets, preferredName)
            ?? FindAssetByName(assets, legacyPrefixedName);
        if (zipAsset is null)
        {
            // Fallback: any matching runtime portable zip
            foreach (var a in assets)
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (name is not null &&
                    name.Contains(_runtimeId, StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipAsset = a;
                    break;
                }
            }
        }

        if (zipAsset is null)
        {
            return null;
        }

        var zipEl = zipAsset.Value;
        string assetName = zipEl.GetProperty("name").GetString() ?? string.Empty;
        long assetSize = zipEl.GetProperty("size").GetInt64();
        if (assetSize <= 0 || assetSize > MaximumZipBytes)
        {
            throw new InvalidDataException($"リリースアセット '{assetName}' のサイズが許容範囲外です。");
        }

        string? assetDigest = zipEl.TryGetProperty("digest", out var digestProp) ? digestProp.GetString() : null;

        var shaAsset = FindAssetByName(assets, assetName + ".sha256");
        string? shaName = null;
        long? shaSize = null;
        if (shaAsset is { } shaEl)
        {
            long s = shaEl.GetProperty("size").GetInt64();
            if (s > 0 && s <= MetadataLimit)
            {
                shaName = shaEl.GetProperty("name").GetString();
                shaSize = s;
            }
        }

        return new UpdateReleaseInfo(
            Version: nextVersion,
            VersionString: versionStr,
            TagName: tag,
            ReleaseNotes: notes,
            HtmlUrl: htmlUrl,
            AssetName: assetName,
            AssetSize: assetSize,
            AssetDigest: assetDigest,
            Sha256AssetName: shaName,
            Sha256AssetSize: shaSize);
    }

    public async Task<StagedUpdate> DownloadAndStageAsync(
        UpdateReleaseInfo release,
        string stagingBaseDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));

        string workDir = Path.Combine(stagingBaseDirectory, $"v{release.VersionString}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string? expectedSha256 = ParseDigestSha256(release.AssetDigest);

            if (!string.IsNullOrEmpty(release.Sha256AssetName) && release.Sha256AssetSize.HasValue)
            {
                using var shaResp = await GetReleaseAssetAsync(release.TagName, release.Sha256AssetName, deadline.Token).ConfigureAwait(false);
                var shaBytes = await ReadSmallAsync(shaResp, MetadataLimit, deadline.Token).ConfigureAwait(false);
                var shaText = Encoding.UTF8.GetString(shaBytes).Trim();
                var parsedFromFile = ParseSha256FileContent(shaText);
                if (parsedFromFile is null)
                {
                    throw new InvalidDataException("SHA-256 チェックサムファイルの形式が不正です。");
                }

                if (expectedSha256 is not null && !expectedSha256.Equals(parsedFromFile, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("GitHub API のダイジェストと .sha256 ファイルのハッシュが一致しません。");
                }

                expectedSha256 = parsedFromFile;
            }

            if (string.IsNullOrEmpty(expectedSha256))
            {
                throw new InvalidDataException("リリースアセットの SHA-256 チェックサムが提供されていないため検証できません。");
            }

            string zipFilePath = Path.Combine(workDir, "package.zip");
            string actualSha256;
            using (var zipResp = await GetReleaseAssetAsync(release.TagName, release.AssetName, deadline.Token).ConfigureAwait(false))
            await using (var fs = new FileStream(zipFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true))
            {
                await CopyResponseAsync(zipResp, fs, release.AssetSize, progress, deadline.Token).ConfigureAwait(false);
                fs.Position = 0;
                actualSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, deadline.Token).ConfigureAwait(false));
            }

            if (!actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"ダウンロードしたパッケージの SHA-256 が一致しません（期待: {expectedSha256[..12]}... / 実際: {actualSha256[..12]}...）。");
            }

            string extractDir = Path.Combine(workDir, "extracted");
            string payloadDir = ExtractAndValidateZip(zipFilePath, extractDir, DefaultExecutableName);
            progress?.Report(1.0);

            return new StagedUpdate(release, payloadDir, workDir, actualSha256);
        }
        catch
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup failure.
            }

            throw;
        }
    }

    public static string ExtractAndValidateZip(string zipFilePath, string extractDirectory, string expectedExeName)
    {
        Directory.CreateDirectory(extractDirectory);
        string fullExtractRoot = Path.GetFullPath(extractDirectory);
        if (!fullExtractRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullExtractRoot += Path.DirectorySeparatorChar;
        }

        long totalExtracted = 0;
        string? exeLocation = null;
        string? launcherLocation = null;

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(extractDirectory, entry.FullName));
            if (!destinationPath.StartsWith(fullExtractRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"ZIPエントリに不正なパスが含まれています: {entry.FullName}");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            totalExtracted += entry.Length;
            if (totalExtracted > MaximumExtractedBytes)
            {
                throw new InvalidDataException("ZIP展開サイズが許容上限を超えています。");
            }

            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);

            var fileName = Path.GetFileName(destinationPath);
            if (string.Equals(fileName, expectedExeName, StringComparison.OrdinalIgnoreCase))
            {
                exeLocation = Path.GetDirectoryName(destinationPath);
            }
            else if (string.Equals(fileName, DefaultLauncherExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                launcherLocation = Path.GetDirectoryName(destinationPath);
            }
        }

        if (string.IsNullOrEmpty(exeLocation))
        {
            throw new InvalidDataException($"更新パッケージ内に '{expectedExeName}' が見つかりませんでした。");
        }

        // Prefer launcher root if the package uses the versioned launcher layout
        // (<root>/DiskinfoGarden.exe + <root>/app/versions/<ver>/DiskinfoGarden.App.exe).
        if (!string.IsNullOrEmpty(launcherLocation))
        {
            var launcherPrefix = launcherLocation.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (exeLocation.StartsWith(launcherPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return launcherLocation;
            }
        }

        return exeLocation;
    }

    public static void LaunchDetachedSelfUpdater(
        StagedUpdate staged,
        string targetAppDirectory,
        int currentProcessId,
        string? executableName = null)
    {
        string effectiveTargetDir = ResolveInstallationRoot(targetAppDirectory);
        bool isLauncherPayload = File.Exists(Path.Combine(staged.PayloadDirectory, DefaultLauncherExecutableName));
        string effectiveExeName = executableName
            ?? (isLauncherPayload ? DefaultLauncherExecutableName : DefaultExecutableName);
        string newVersion = staged.Release.VersionString;

        string scriptPath = Path.Combine(staged.StagingRootDirectory, "apply-update.ps1");
        string script = """
            param(
                [int]$WaitPid,
                [string]$SourceDir,
                [string]$TargetDir,
                [string]$ExeName,
                [string]$NewVersion,
                [string]$StagingRoot
            )
            $ErrorActionPreference = 'Stop'
            for ($i = 0; $i -lt 150; $i++) {
                $proc = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 200
            }
            Start-Sleep -Milliseconds 300

            $sourceRoot = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd('\')
            Get-ChildItem -LiteralPath $sourceRoot -Recurse -Force | ForEach-Object {
                $rel = $_.FullName.Substring($sourceRoot.Length).TrimStart('\')
                $dest = Join-Path $TargetDir $rel
                if ($_.PSIsContainer) {
                    if (-not (Test-Path -LiteralPath $dest)) {
                        New-Item -ItemType Directory -Path $dest -Force | Out-Null
                    }
                }
                else {
                    # Preserve user-customized app.ico if already present in target root
                    if ($rel -ieq 'app.ico' -and (Test-Path -LiteralPath $dest)) {
                        return
                    }
                    $destDir = Split-Path -Path $dest -Parent
                    if (-not (Test-Path -LiteralPath $destDir)) {
                        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
                    }
                    for ($retry = 0; $retry -lt 10; $retry++) {
                        try {
                            Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
                            break
                        }
                        catch {
                            if ($retry -eq 9) { throw }
                            Start-Sleep -Milliseconds 250
                        }
                    }
                }
            }

            # For versioned launcher layout: record active version and clean obsolete version folders
            if (-not [string]::IsNullOrWhiteSpace($NewVersion)) {
                $versionsRoot = Join-Path $TargetDir 'app\versions'
                $newVerExe = Join-Path (Join-Path $versionsRoot $NewVersion) 'DiskinfoGarden.App.exe'
                if (Test-Path -LiteralPath $newVerExe) {
                    $verFile = Join-Path $TargetDir 'app\current-version.txt'
                    [System.IO.File]::WriteAllText($verFile, "$NewVersion`r`n", [System.Text.UTF8Encoding]::new($false))
                    Get-ChildItem -LiteralPath $versionsRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                        if ($_.Name -ne $NewVersion) {
                            try { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue } catch { }
                        }
                    }
                }
            }

            $exePath = Join-Path $TargetDir $ExeName
            if (Test-Path -LiteralPath $exePath) {
                Start-Process -FilePath $exePath -WorkingDirectory $TargetDir
            }

            Start-Sleep -Milliseconds 500
            try {
                Remove-Item -LiteralPath $StagingRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
            catch { }
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -WaitPid {currentProcessId} -SourceDir \"{staged.PayloadDirectory}\" -TargetDir \"{effectiveTargetDir}\" -ExeName \"{effectiveExeName}\" -NewVersion \"{newVersion}\" -StagingRoot \"{staged.StagingRootDirectory}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        Process.Start(psi);
    }

    public static string? ParseDigestSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = digest[prefix.Length..].Trim();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
    }

    public static string? ParseSha256FileContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var firstToken = content.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return firstToken is { Length: 64 } && firstToken.All(Uri.IsHexDigit)
            ? firstToken.ToLowerInvariant()
            : null;
    }

    private static JsonElement? FindAssetByName(JsonElement[] assets, string targetName)
    {
        foreach (var asset in assets)
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var state = asset.TryGetProperty("state", out var s) ? s.GetString() : "uploaded";
            if (string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state, "uploaded", StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> GetReleaseAssetAsync(string tag, string assetName, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://github.com/{_repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}");
        for (int remaining = 5; remaining > 0; remaining--)
        {
            if (uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                throw new InvalidDataException($"許可されていないダウンロード先リダイレクトを検出しました: {uri.Host}");
            }

            var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location)
                {
                    response.EnsureSuccessStatusCode();
                }
                else
                {
                    uri = new Uri(uri, location);
                    if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("不正なリダイレクト先が検出されました。");
                    }
                }
            }
        }

        throw new InvalidDataException("リダイレクト回数が上限を超えました。");
    }

    private static async Task<byte[]> ReadSmallAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        await CopyResponseAsync(
            response,
            ms,
            response.Content.Headers.ContentLength ?? maxBytes,
            progress: null,
            cancellationToken,
            exact: response.Content.Headers.ContentLength is not null).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task CopyResponseAsync(
        HttpResponseMessage response,
        Stream output,
        long expectedBytes,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        bool exact = true)
    {
        if (expectedBytes < 0 || expectedBytes > MaximumZipBytes)
        {
            throw new InvalidDataException("ダウンロードサイズが許容範囲外です。");
        }

        if (response.Content.Headers.ContentLength is { } contentLen && exact && contentLen != expectedBytes)
        {
            throw new InvalidDataException("レスポンスサイズがメタデータと一致しません。");
        }

        using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[64 * 1024];
        long copied = 0;

        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            copied += read;
            if (copied > expectedBytes)
            {
                throw new InvalidDataException("ダウンロードサイズが上限を超過しました。");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (progress is not null && expectedBytes > 0)
            {
                progress.Report(Math.Clamp((double)copied / expectedBytes * 0.95, 0.0, 0.95));
            }
        }

        if (exact && copied != expectedBytes)
        {
            throw new InvalidDataException("ダウンロードが途中で終了しました。");
        }
    }

    public void Dispose() => _client.Dispose();
}
