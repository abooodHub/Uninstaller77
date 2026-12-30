using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace WinUninstaller.Services;

internal static partial class BrowserExtensionManager
{
    internal static string? FindExecutable(string browser)
    {
        var folders = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }
            .Select(folder => Environment.GetFolderPath(folder)).Where(path => path.Length != 0);
        var relativePaths = browser switch
        {
            "Firefox" => new[] { @"Mozilla Firefox\firefox.exe" },
            "Google Chrome" => new[] { @"Google\Chrome\Application\chrome.exe" },
            "Microsoft Edge" => new[] { @"Microsoft\Edge\Application\msedge.exe" },
            "Brave" => new[] { @"BraveSoftware\Brave-Browser\Application\brave.exe" },
            "Vivaldi" => new[] { @"Vivaldi\Application\vivaldi.exe" },
            "Opera" => new[] { @"Opera\launcher.exe", @"Programs\Opera\launcher.exe", @"Opera\opera.exe", @"Programs\Opera\opera.exe" },
            _ => [],
        };
        return folders.SelectMany(root => relativePaths.Select(path => Path.Combine(root, path))).FirstOrDefault(File.Exists);
    }

    internal static bool IsSupportedProfile(string browser, string profile) => browser == "Firefox" ? FirefoxProfile().IsMatch(profile) : browser == "Opera"
        ? profile == "Opera Stable" : profile == "Default" || ProfileName().IsMatch(profile);

    internal static bool IsFirefoxId(string id) => FirefoxId().IsMatch(id);
    internal static bool IsExtensionId(string id) => id.Length == 32 && id.All(c => c is >= 'a' and <= 'p');

    internal static ProcessStartInfo CreateLaunch(string browser, string profile, string? id)
    {
        if (!IsSupportedProfile(browser, profile) || (id is not null && !(browser == "Firefox" ? IsFirefoxId(id) : IsExtensionId(id))))
            throw new InvalidDataException("Invalid browser extension identity.");
        if (browser == "Firefox")
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox", "Profiles", profile);
            if (!Directory.Exists(root) || !InstallationJournal.LocalPathWithoutLinks(root)) throw new DirectoryNotFoundException();
            var firefox = FindExecutable(browser) ?? throw new FileNotFoundException();
            var launch = new ProcessStartInfo(firefox) { UseShellExecute = false };
            launch.ArgumentList.Add("-profile"); launch.ArgumentList.Add(root);
            launch.ArgumentList.Add("about:addons");
            return launch;
        }
        var page = browser switch
        {
            "Google Chrome" => "chrome://extensions/",
            "Microsoft Edge" => "edge://extensions/",
            "Brave" => "brave://extensions/",
            "Vivaldi" => "vivaldi://extensions/",
            "Opera" => "opera://extensions/",
            _ => throw new InvalidDataException("Unsupported browser."),
        };
        var executable = FindExecutable(browser) ?? throw new FileNotFoundException("Browser executable unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (browser != "Opera") start.ArgumentList.Add("--profile-directory=" + profile);
        start.ArgumentList.Add(id is not null && (browser is "Google Chrome" or "Microsoft Edge" or "Brave") ? page + "?id=" + id : page);
        return start;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,126}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxProfile();
    [GeneratedRegex(@"\A[A-Za-z0-9{}@._-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FirefoxId();

    [GeneratedRegex(@"\AProfile [1-9][0-9]{0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileName();
}
