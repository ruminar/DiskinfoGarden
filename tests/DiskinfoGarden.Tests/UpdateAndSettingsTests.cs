using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DiskinfoGarden.Core.Settings;
using DiskinfoGarden.Core.Updates;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class UpdateAndSettingsTests : IDisposable
{
    private readonly string _tempRoot;

    public UpdateAndSettingsTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "_utest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup issues.
        }
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private byte[] CreatePortableZipBytes(string topFolder, string exeName, bool includeZipSlip = false)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry($"{topFolder}/{exeName}");
            using (var w = new StreamWriter(entry.Open()))
            {
                w.Write("fake-exe-payload");
            }

            if (includeZipSlip)
            {
                var evil = archive.CreateEntry("../evil.txt");
                using var ew = new StreamWriter(evil.Open());
                ew.Write("escape");
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void ParseStableVersion_ParsesValidAndRejectsInvalid()
    {
        Assert.Equal(new Version(0, 2, 1), GitHubUpdateService.ParseStableVersion("v0.2.1"));
        Assert.Equal(new Version(1, 0, 0), GitHubUpdateService.ParseStableVersion("1.0.0"));
        Assert.Null(GitHubUpdateService.ParseStableVersion("v0.2.0-beta.1"));
        Assert.Null(GitHubUpdateService.ParseStableVersion("invalid"));
    }

    [Fact]
    public async Task CheckAndDownloadStage_VerifiesSha256AndExtractsPortablePayload()
    {
        var zipBytes = CreatePortableZipBytes("DiskinfoGarden-v0.2.0-win-x64-portable", GitHubUpdateService.DefaultExecutableName);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        var shaContent = Encoding.ASCII.GetBytes($"{sha256}  DiskinfoGarden-v0.2.0-win-x64-portable.zip\r\n");

        var releaseJson = $$"""
            {
              "tag_name": "v0.2.0",
              "draft": false,
              "prerelease": false,
              "html_url": "https://github.com/ruminar/DiskinfoGarden/releases/tag/v0.2.0",
              "body": "Dark mode & auto-update",
              "assets": [
                {
                  "name": "DiskinfoGarden-v0.2.0-win-x64-portable.zip",
                  "state": "uploaded",
                  "size": {{zipBytes.Length}},
                  "digest": "sha256:{{sha256}}"
                },
                {
                  "name": "DiskinfoGarden-v0.2.0-win-x64-portable.zip.sha256",
                  "state": "uploaded",
                  "size": {{shaContent.Length}}
                }
              ]
            }
            """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith(".sha256", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(shaContent)
                };
            }
            if (url.EndsWith(".zip", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var service = new GitHubUpdateService(handler: handler);
        var info = await service.CheckForUpdateAsync(new Version(0, 1, 0));

        Assert.NotNull(info);
        Assert.Equal("0.2.0", info.VersionString);
        Assert.Equal("DiskinfoGarden-v0.2.0-win-x64-portable.zip", info.AssetName);

        var staged = await service.DownloadAndStageAsync(info, _tempRoot);
        Assert.Equal(sha256, staged.VerifiedSha256);
        Assert.True(File.Exists(Path.Combine(staged.PayloadDirectory, GitHubUpdateService.DefaultExecutableName)));
    }

    [Fact]
    public async Task DownloadAndStage_RejectsTamperedSha256()
    {
        var zipBytes = CreatePortableZipBytes("DiskinfoGarden-v0.2.0-win-x64-portable", GitHubUpdateService.DefaultExecutableName);
        var wrongSha = new string('a', 64);

        var release = new UpdateReleaseInfo(
            Version: new Version(0, 2, 0),
            VersionString: "0.2.0",
            TagName: "v0.2.0",
            ReleaseNotes: "",
            HtmlUrl: "https://github.com/ruminar/DiskinfoGarden/releases/tag/v0.2.0",
            AssetName: "DiskinfoGarden-v0.2.0-win-x64-portable.zip",
            AssetSize: zipBytes.Length,
            AssetDigest: $"sha256:{wrongSha}",
            Sha256AssetName: null,
            Sha256AssetSize: null);

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(zipBytes)
        });

        using var service = new GitHubUpdateService(handler: handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAndStageAsync(release, _tempRoot));
    }

    [Fact]
    public async Task DownloadAndStage_RejectsDisallowedRedirectHost()
    {
        var release = new UpdateReleaseInfo(
            Version: new Version(0, 2, 0),
            VersionString: "0.2.0",
            TagName: "v0.2.0",
            ReleaseNotes: "",
            HtmlUrl: "https://github.com/ruminar/DiskinfoGarden/releases/tag/v0.2.0",
            AssetName: "DiskinfoGarden-v0.2.0-win-x64-portable.zip",
            AssetSize: 128,
            AssetDigest: $"sha256:{new string('0', 64)}",
            Sha256AssetName: null,
            Sha256AssetSize: null);

        var handler = new FakeHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example.com/payload.zip");
            return resp;
        });

        using var service = new GitHubUpdateService(handler: handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAndStageAsync(release, _tempRoot));
    }

    [Fact]
    public void ExtractAndValidateZip_RejectsZipSlipTraversal()
    {
        var zipPath = Path.Combine(_tempRoot, "slip.zip");
        File.WriteAllBytes(zipPath, CreatePortableZipBytes("pkg", GitHubUpdateService.DefaultExecutableName, includeZipSlip: true));

        Assert.Throws<InvalidDataException>(() =>
            GitHubUpdateService.ExtractAndValidateZip(
                zipPath,
                Path.Combine(_tempRoot, "out"),
                GitHubUpdateService.DefaultExecutableName));
    }

    [Fact]
    public void ResolveInstallationRoot_ResolvesVersionedLauncherLayoutAndKeepsFlatLayout()
    {
        var versionedAppDir = Path.Combine(_tempRoot, "DiskinfoGarden", "app", "versions", "0.1.1");
        var expectedRoot = Path.Combine(_tempRoot, "DiskinfoGarden");
        Assert.Equal(expectedRoot, GitHubUpdateService.ResolveInstallationRoot(versionedAppDir));

        var flatAppDir = Path.Combine(_tempRoot, "FlatInstall");
        Assert.Equal(flatAppDir, GitHubUpdateService.ResolveInstallationRoot(flatAppDir));
    }

    [Fact]
    public void ExtractAndValidateZip_ReturnsLauncherRootForVersionedPackage()
    {
        var zipPath = Path.Combine(_tempRoot, "launcher-pkg.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(archive.CreateEntry("DiskinfoGarden-0.2.0-win-x64-portable/DiskinfoGarden.exe").Open()))
            {
                w.Write("launcher-stub");
            }
            using (var w = new StreamWriter(archive.CreateEntry("DiskinfoGarden-0.2.0-win-x64-portable/app/versions/0.2.0/DiskinfoGarden.App.exe").Open()))
            {
                w.Write("app-stub");
            }
        }

        var extractedPayload = GitHubUpdateService.ExtractAndValidateZip(
            zipPath,
            Path.Combine(_tempRoot, "extract-launcher"),
            GitHubUpdateService.DefaultExecutableName);

        Assert.True(File.Exists(Path.Combine(extractedPayload, GitHubUpdateService.DefaultLauncherExecutableName)));
        Assert.True(File.Exists(Path.Combine(extractedPayload, "app", "versions", "0.2.0", GitHubUpdateService.DefaultExecutableName)));
    }

    [Fact]
    public void SettingsStore_PersistsThemeModeAndAutoUpdateFlag()
    {
        var store = new SettingsStore(_tempRoot);
        var settings = new AppSettings
        {
            ThemeMode = AppThemeMode.Dark,
            AutoCheckUpdatesOnStartup = false
        };
        store.Save(settings);

        var loaded = store.Load(out bool recovered);
        Assert.False(recovered);
        Assert.Equal(AppThemeMode.Dark, loaded.ThemeMode);
        Assert.False(loaded.AutoCheckUpdatesOnStartup);
    }
}
