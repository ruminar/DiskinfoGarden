using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DiskinfoGarden.Launcher;

internal static partial class Program
{
    private const string AppExecutableName = "DiskinfoGarden.App.exe";
    private const string CurrentVersionFileName = "current-version.txt";

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z")]
    private static partial Regex StableVersionRegex();

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string? processPath = Environment.ProcessPath;
            string installRoot = !string.IsNullOrEmpty(processPath)
                ? Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory
                : AppContext.BaseDirectory;

            string? targetExe = ResolveApplicationExecutable(installRoot);
            if (targetExe is null)
            {
                ShowError(
                    "DiskinfoGarden",
                    $"アプリケーション本体 ({AppExecutableName}) が見つかりません。\n" +
                    $"app\\versions\\<version>\\{AppExecutableName} が正しく配置されているか確認してください。\n\n" +
                    $"ルートフォルダ: {installRoot}");
                return 1;
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = installRoot,
                UseShellExecute = false
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                ShowError("DiskinfoGarden", $"アプリケーションの起動に失敗しました:\n{targetExe}");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            ShowError("DiskinfoGarden", $"起動中にエラーが発生しました:\n{ex.Message}");
            return 1;
        }
    }

    internal static string? ResolveApplicationExecutable(string installRoot)
    {
        string appDir = Path.Combine(installRoot, "app");
        string versionsDir = Path.Combine(appDir, "versions");

        // 1. Prefer explicitly pinned current-version.txt if valid and present
        string currentVersionFile = Path.Combine(appDir, CurrentVersionFileName);
        if (File.Exists(currentVersionFile))
        {
            try
            {
                string pinned = File.ReadAllText(currentVersionFile).Trim();
                if (StableVersionRegex().IsMatch(pinned))
                {
                    string pinnedExe = Path.Combine(versionsDir, pinned, AppExecutableName);
                    if (File.Exists(pinnedExe))
                    {
                        return pinnedExe;
                    }
                }
            }
            catch
            {
                // Fall back to scanning versions directory.
            }
        }

        // 2. Scan app\versions\<X.Y.Z> and pick the highest valid stable version
        if (Directory.Exists(versionsDir))
        {
            Version? bestVersion = null;
            string? bestExe = null;

            foreach (var dir in Directory.EnumerateDirectories(versionsDir))
            {
                string folderName = Path.GetFileName(dir);
                if (!StableVersionRegex().IsMatch(folderName))
                {
                    continue;
                }

                if (!Version.TryParse(folderName, out var parsed))
                {
                    continue;
                }

                string candidateExe = Path.Combine(dir, AppExecutableName);
                if (!File.Exists(candidateExe))
                {
                    continue;
                }

                if (bestVersion is null || parsed > bestVersion)
                {
                    bestVersion = parsed;
                    bestExe = candidateExe;
                }
            }

            if (bestExe is not null)
            {
                return bestExe;
            }
        }

        // 3. Fallback: flat layout next to launcher
        string flatExe = Path.Combine(installRoot, AppExecutableName);
        return File.Exists(flatExe) ? flatExe : null;
    }

    private static void ShowError(string title, string message) =>
        MessageBoxW(IntPtr.Zero, message, title, 0x00000010);

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);
}
