using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal sealed class WorkspaceToolsService
{
    internal sealed record Product(string Key, string Name, string Publisher, string Version, long SizeKb);
    internal sealed record Snapshot(DateTimeOffset Created, Product[] Products);
    internal sealed record Group(string Name, string[] Keys);
    internal sealed record Difference(string Kind, string Name, string Before, string After);
    internal sealed record Portable(string Path, string Name, string Publisher);
    private sealed record Store(int Schema, Snapshot? Baseline, Group[] Groups);
    private readonly string _file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinUninstaller", "Workspace", "workspace.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private Store _store;
    internal bool StorageUnavailable { get; private set; }

    internal WorkspaceToolsService() => _store = Read();
    internal Snapshot? Baseline => _store.Baseline;
    internal Group[] Groups => _store.Groups;

    internal static string Key(InstalledApp app) =>
        (app.Source + "|" + (string.IsNullOrWhiteSpace(app.PackageFamilyName) ? app.Id : app.PackageFamilyName)).ToUpperInvariant();

    internal static Product[] Products(IEnumerable<InstalledApp> apps) => apps
        .GroupBy(Key, StringComparer.Ordinal).Where(g => g.Count() == 1)
        .Select(g => g.Single()).Select(a => new Product(Key(a), a.Name, a.Publisher, a.Version, Math.Max(0, a.EstimatedSizeKB)))
        .OrderBy(a => a.Key, StringComparer.Ordinal).ToArray();

    internal void SaveBaseline(IEnumerable<InstalledApp> apps) =>
        Save(_store with { Baseline = new(DateTimeOffset.UtcNow, Products(apps)) });

    internal Difference[] Compare(IEnumerable<InstalledApp> apps)
    {
        if (Baseline is null) return [];
        var old = Baseline.Products.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var current = Products(apps).ToDictionary(a => a.Key, StringComparer.Ordinal);
        var changes = new List<Difference>();
        foreach (var (key, product) in current)
            if (!old.TryGetValue(key, out var prior)) changes.Add(new("Added", product.Name, "", product.Version));
            else if (prior.Version != product.Version) changes.Add(new("Changed", product.Name, prior.Version, product.Version));
        foreach (var (key, product) in old)
            if (!current.ContainsKey(key)) changes.Add(new("Removed", product.Name, product.Version, ""));
        return changes.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal void SaveGroup(string name, IEnumerable<InstalledApp> selected)
    {
        name = name.Trim();
        var keys = selected.Where(a => a.CanUninstall).Select(Key).Distinct(StringComparer.Ordinal).ToArray();
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl) || keys.Length == 0)
            throw new InvalidDataException("Choose a group name and select applications first.");
        var groups = Groups.Where(g => !g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (groups.Count >= 50) throw new InvalidDataException("The saved group limit has been reached.");
        groups.Add(new(name, keys));
        Save(_store with { Groups = groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToArray() });
    }

    internal void DeleteGroup(string name) =>
        Save(_store with { Groups = Groups.Where(g => !g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray() });

    private Store Read()
    {
        try
        {
            if (!File.Exists(_file)) return new(1, null, []);
            if (new FileInfo(_file).Length > 16 * 1024 * 1024) throw new IOException("Workspace file is too large.");
            var data = JsonSerializer.Deserialize<Store>(File.ReadAllText(_file), Json);
            if (data is null || data.Schema != 1 || data.Groups is null || data.Groups.Length > 50 ||
                data.Groups.Any(g => g is null || string.IsNullOrWhiteSpace(g.Name) || g.Keys is null) ||
                (data.Baseline is not null && (data.Baseline.Products is null || data.Baseline.Products.Any(p => p is null || string.IsNullOrEmpty(p.Key)) ||
                 data.Baseline.Products.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count() != data.Baseline.Products.Length)))
                throw new IOException("Workspace file is invalid.");
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { StorageUnavailable = true; return new(1, null, []); }
    }

    private void Save(Store data)
    {
        if (StorageUnavailable) throw new IOException("The saved workspace could not be read. Its file has been preserved.");
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, Json));
            File.Move(temp, _file, true);
            _store = data;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Read-only discovery within a directory explicitly selected by the user.
    internal static Portable[] FindPortable(string root)
    {
        var results = new List<Portable>();
        var pending = new Queue<(string Path, int Depth)>();
        pending.Enqueue((Path.GetFullPath(root), 0));
        var visited = 0;
        while (pending.Count > 0 && visited++ < 300 && results.Count < 200)
        {
            var (dir, depth) = pending.Dequeue();
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.exe").Take(100))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        var info = FileVersionInfo.GetVersionInfo(file);
                        results.Add(new(file, string.IsNullOrWhiteSpace(info.ProductName) ? Path.GetFileNameWithoutExtension(file) : info.ProductName,
                            info.CompanyName ?? ""));
                        if (results.Count >= 200) break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                }
                if (depth < 2)
                    foreach (var child in Directory.EnumerateDirectories(dir).Take(300))
                        if (pending.Count < 300) pending.Enqueue((child, depth + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return results.ToArray();
    }

    internal static bool ValidPackageId(string? id) => id is { Length: >= 2 and <= 128 } &&
        char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    internal static string[] ReadWingetIds(string file)
    {
        if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("Package list is too large.");
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        if (!doc.RootElement.TryGetProperty("Sources", out var sources) || sources.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid WinGet export.");
        var ids = new List<string>();
        foreach (var source in sources.EnumerateArray())
        {
            if (!source.TryGetProperty("SourceDetails", out var details) ||
                !details.TryGetProperty("Name", out var name) || name.GetString() != "winget" ||
                !source.TryGetProperty("Packages", out var packages) || packages.ValueKind != JsonValueKind.Array) continue;
            foreach (var package in packages.EnumerateArray())
                if (package.TryGetProperty("PackageIdentifier", out var id) && id.ValueKind == JsonValueKind.String && ValidPackageId(id.GetString()))
                    ids.Add(id.GetString()!);
        }
        return ids.Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToArray();
    }

    internal static string WingetPath()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(path) ? path : throw new FileNotFoundException("WinGet is not available.");
    }

    internal static async Task ExportWingetAsync(string file)
    {
        var start = new ProcessStartInfo(WingetPath()) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "export", "--output", file, "--source", "winget", "--include-versions", "--disable-interactivity" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("WinGet could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw new IOException("WinGet export timed out.");
        }
        if (process.ExitCode != 0) throw new IOException("WinGet export failed: " + process.ExitCode);
    }

    internal static void InstallWinget(string id)
    {
        if (!ValidPackageId(id)) throw new InvalidDataException("Invalid package identifier.");
        var start = new ProcessStartInfo(WingetPath()) { UseShellExecute = true };
        foreach (var arg in new[] { "install", "--id", id, "--exact", "--source", "winget" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("WinGet could not start.");
    }
}
