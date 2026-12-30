using System.Buffers.Binary;
using System.IO;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class ObservedUsage
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    // UserAssist is incomplete and its timestamps can change without a launch.
    // This is a review hint only. Missing entries never imply unused software.
    internal static bool OlderObservedFocus(byte[] data, DateTimeOffset now)
    {
        if (data.Length != 72 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4)) == 0) return false;
        var stamp = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(60, 8));
        try
        {
            var time = DateTimeOffset.FromFileTime(stamp);
            return time.Year >= 2009 && time <= now.AddDays(-90) && time <= now;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    internal static string Decode(string value) => new(value.Select(c => c switch
    {
        >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
        >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
        _ => c
    }).ToArray());

    internal static void Mark(IEnumerable<InstalledApp> apps, CancellationToken token)
    {
        var observations = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Root);
            if (root is null) return;
            foreach (var key in root.GetSubKeyNames().Take(64))
            {
                token.ThrowIfCancellationRequested();
                using var count = root.OpenSubKey(key + @"\Count");
                if (count is null) continue;
                foreach (var encoded in count.GetValueNames().Take(10000))
                {
                    token.ThrowIfCancellationRequested();
                    var path = Decode(encoded);
                    if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        count.GetValue(encoded) is not byte[] data || data.Length != 72) continue;
                    // A newer or ambiguous record prevents an old-focus classification.
                    var old = OlderObservedFocus(data, DateTimeOffset.UtcNow);
                    observations[path] = old && (!observations.TryGetValue(path, out var previous) || previous);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
        foreach (var app in apps)
        {
            var icon = ShellUninstallContextMenuService.GetDisplayIconExecutable(app.DisplayIcon);
            app.HasOlderObservedFocus = icon is not null && observations.GetValueOrDefault(icon);
        }
    }
}
