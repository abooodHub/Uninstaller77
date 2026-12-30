using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace WinUninstaller.Services;

internal static class PackageUpdateCheck
{
    private const int OutputLimit = 64 * 1024;
    private static readonly char[] LineSeparators = ['\r', '\n'];

    internal static async Task<string> CheckAsync(CancellationToken token)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "winget.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("WinGet is not available.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "list", "--upgrade-available", "--disable-interactivity", "--nowarn", "--source", "winget" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("WinGet could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var stdout = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            var stderr = ReadBoundedAsync(process.StandardError, timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"WinGet returned 0x{unchecked((uint)process.ExitCode):X8}. {error} {output}");
            return output;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    internal sealed record Package(string Name, string Id, string Installed, string Available);

    // WinGet's table headings are localized. Accept only complete rows ending in
    // the requested source and reject ambiguous IDs or truncated columns.
    internal static Package[] ParsePackages(string report)
    {
        var clean = Regex.Replace(report, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        var rows = new List<Package>();
        foreach (var line in clean.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries).Take(5000))
        {
            var columns = Regex.Split(line.Trim(), @"\s{2,}");
            if (columns.Length != 5 || !columns[4].Equals("winget", StringComparison.OrdinalIgnoreCase) ||
                !ValidId(columns[1]) || columns[0].Length is 0 or > 200 ||
                columns[2].Length is 0 or > 80 || columns[3].Length is 0 or > 80 ||
                columns.Take(4).Any(c => c.Contains('…') || c.Any(char.IsControl))) continue;
            rows.Add(new(columns[0], columns[1], columns[2], columns[3]));
        }
        return rows.GroupBy(row => row.Id, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).Take(500).ToArray();
    }

    private static bool ValidId(string id) => id.Length is >= 2 and <= 128 &&
        char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    internal static bool IsListedPackage(string id, string report) =>
        ValidId(id) && ParsePackages(report).Any(package => package.Id.Equals(id, StringComparison.Ordinal));

    internal static Process StartInteractiveUpgrade(string id)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "winget.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("WinGet is not available.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = true };
        foreach (var arg in new[] { "upgrade", "--id", id, "--exact", "--source", "winget" }) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("WinGet did not start.");
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            if (result.Length < OutputLimit)
                result.Append(buffer, 0, Math.Min(count, OutputLimit - result.Length));
        return result.ToString();
    }
}
