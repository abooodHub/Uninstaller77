using System.Globalization;
using System.IO;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

/// <summary>Optional vendor evidence for this exact launch. Never establishes removal or starts an action.</summary>
internal static class VendorUninstallDiagnostics
{
    internal static string Guidance(InstalledApp app, string language)
    {
        var ar = language == "ar";
        if (app.Source == "MSIX")
            return ar ? "تُزال حزمة Windows للمستخدم الحالي. قد تمنع Windows إزالة بعض الحزم." : "Windows removes the package for the current user. Some packages are protected.";
        if (app.InstallerType == InstallType.Msi)
            return ar ? "يطلب Windows Installer التأكيد وقد يطلب صلاحيات المسؤول." : "Windows Installer may request confirmation or administrator access.";
        if (app.SafeUninstallCommand.Contains("steam.exe", StringComparison.OrdinalIgnoreCase))
            return ar ? "يتولى Steam الإزالة وقد يطلب تأكيدًا. ستُراجع حالة التسجيل بعد انتهاء المشغّل." : "Steam handles removal and may ask for confirmation. Registration is checked after the launcher exits.";
        if (app.SafeUninstallCommand.Contains("EpicGamesLauncher.exe", StringComparison.OrdinalIgnoreCase) ||
            app.SafeUninstallCommand.Contains("UbisoftConnect.exe", StringComparison.OrdinalIgnoreCase) ||
            app.SafeUninstallCommand.Contains("Uplay.exe", StringComparison.OrdinalIgnoreCase))
            return ar ? "قد يتولى مشغّل الناشر الإزالة بعد ظهور طلب تأكيد. ستُراجع حالة التسجيل لاحقًا." : "The publisher launcher may request confirmation. Registration is checked afterward.";
        if (app.Name.Equals("Riot Client", StringComparison.OrdinalIgnoreCase) && app.Publisher.Contains("Riot", StringComparison.OrdinalIgnoreCase))
            return ar ? "قد يرفض Riot Client الإزالة ما دامت ألعاب Riot مثبتة. اختر الألعاب التي تريد إزالتها بشكل منفصل." : "Riot Client may refuse removal while Riot games remain installed. Choose any games to remove separately.";
        return "";
    }
    internal const string RiotDependencyMessage = "Riot Client cannot be removed while Riot games remain installed.";
    internal const string RiotDependencyAdvice = "The Riot uninstaller refused removal because Riot games are still installed. Remove the games you choose separately, then retry Riot Client. Only applications explicitly confirmed in this queue can run; no Riot games are added automatically.";

    internal static bool HasRiotDependencyFailure(InstalledApp app, string executable, int processId,
        DateTimeOffset launchedAt, string? logDirectory = null)
    {
        if (processId <= 0 || !app.Name.Equals("Riot Client", StringComparison.OrdinalIgnoreCase) ||
            !app.Publisher.Contains("Riot", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(executable).Equals("RiotClientServices.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var root = logDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Riot Games", "Riot Client", "Logs", "Launcher");
            for (var path = new DirectoryInfo(root); path is not null; path = path.Parent)
                if ((path.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var suffix = "_" + processId.ToString(CultureInfo.InvariantCulture) + "_Launcher.log";
            foreach (var file in Directory.EnumerateFiles(root, "*" + suffix).Take(8))
            {
                var info = new FileInfo(file);
                var stamp = Path.GetFileName(file)[..19];
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is <= 0 or > 1_048_576 ||
                    !DateTime.TryParseExact(stamp, "yyyy-MM-ddTHH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localStamp) ||
                    Math.Abs((new DateTimeOffset(localStamp) - launchedAt).TotalSeconds) > 120 ||
                    info.LastWriteTimeUtc < launchedAt.UtcDateTime.AddSeconds(-5)) continue;
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(input);
                var buffer = new char[1_048_577];
                var count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count == buffer.Length) continue;
                var content = new string(buffer, 0, count);
                if (content.Contains("Cannot uninstall Riot Client due to Riot Games are still installed", StringComparison.Ordinal) ||
                    content.Contains("Cannot uninstall because the riot games are still installed, please remove all games prior to uninstalling riot client", StringComparison.Ordinal)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { }
        return false;
    }
}
