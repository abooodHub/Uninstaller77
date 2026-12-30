using System.IO;
using Microsoft.Win32;

namespace WinUninstaller.Services;

// Checks references protected by other registrations, including entries hidden from the apps list.
internal static class ResidualPathOwnership
{
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private const string SharedDlls = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";

    internal sealed record Claim(string Path, bool Directory)
    {
        internal bool Overlaps(string root) => IsChild(Path, root) || Directory && (Path.Equals(root, IgnoreCase) || IsChild(root, Path));
    }

    internal static bool HasConflictingReference(string root, string registration, CancellationToken token = default) =>
        ReadClaims(registration, token, root).Any(claim => claim.Overlaps(root));

    internal static Func<string, bool> IndexReferences(string registration, CancellationToken token) =>
        CreateReferenceIndex(ReadClaims(registration, token));

    internal static Func<string, bool> CreateReferenceIndex(IEnumerable<Claim> claims)
    {
        var ordered = claims.ToArray();
        Array.Sort(ordered, static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path));
        return root => Matches(ordered, root);
    }

    private static bool Matches(Claim[] ordered, string root)
    {
        // A descendant must begin at a path separator. Nearby names like Product-old are siblings.
        ReadOnlySpan<char> prefix;
        if (Path.EndsInDirectorySeparator(root)) prefix = root;
        else
        {
            Span<char> qualified = root.Length < 512 ? stackalloc char[root.Length + 1] : new char[root.Length + 1];
            root.AsSpan().CopyTo(qualified);
            qualified[^1] = Path.DirectorySeparatorChar;
            if (HasDescendant(ordered, qualified)) return true;
            prefix = default;
        }
        if (!prefix.IsEmpty && HasDescendant(ordered, prefix)) return true;

        for (var ancestor = root.AsSpan(); !ancestor.IsEmpty;)
        {
            var index = LowerBound(ordered, ancestor);
            while (index < ordered.Length && ordered[index].Path.AsSpan().Equals(ancestor, IgnoreCase))
                if (ordered[index++].Directory) return true;
            var separator = ancestor.LastIndexOf(Path.DirectorySeparatorChar);
            // Keep the separator on the drive root so an explicit volume claim is included.
            ancestor = separator > 2 ? ancestor[..separator] : separator == 2 && ancestor.Length > 3 ? ancestor[..3] : default;
        }
        return false;
    }

    private static bool HasDescendant(Claim[] ordered, ReadOnlySpan<char> prefix)
    {
        var index = LowerBound(ordered, prefix);
        while (index < ordered.Length && ordered[index].Path.AsSpan().Equals(prefix, IgnoreCase)) index++;
        return index < ordered.Length && ordered[index].Path.AsSpan().StartsWith(prefix, IgnoreCase);
    }

    private static int LowerBound(Claim[] ordered, ReadOnlySpan<char> target)
    {
        var low = 0;
        var high = ordered.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (ordered[middle].Path.AsSpan().CompareTo(target, IgnoreCase) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static IEnumerable<Claim> ReadClaims(string registration, CancellationToken token, string? scope = null)
    {
        var is64Bit = Environment.Is64BitOperatingSystem;
        var nativeView = is64Bit ? RegistryView.Registry64 : RegistryView.Default;
        var uninstallBranches = is64Bit ? new[] { RegistryDiscoveryService.UninstallPath64, RegistryDiscoveryService.UninstallPath32 }
            : [RegistryDiscoveryService.UninstallPath64];
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            using var parent = RegistryKey.OpenBaseKey(hive, nativeView);
            foreach (var branch in uninstallBranches)
            {
                token.ThrowIfCancellationRequested();
                using var uninstall = parent.OpenSubKey(branch);
                if (uninstall is null) continue;
                var prefix = (hive == RegistryHive.LocalMachine ? "HKLM\\" : "HKCU\\") + branch + "\\";
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    if (registration.Equals(prefix + name, IgnoreCase)) continue;
                    using var key = uninstall.OpenSubKey(name);
                    if (key is null) continue;
                    if (LocalPath(key.GetValue("InstallLocation") as string) is { } location) yield return new(location, true);
                    if (IconPath(key.GetValue("DisplayIcon") as string) is { } icon) yield return new(icon, false);
                    if (CommandPath(key.GetValue("UninstallString") as string) is { } executable) yield return new(executable, false);
                    if (CommandPath(key.GetValue("QuietUninstallString") as string) is { } quiet) yield return new(quiet, false);
                }
            }
        }

        foreach (var view in is64Bit ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : [RegistryView.Default])
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var shared = machine.OpenSubKey(SharedDlls);
            if (shared is null) continue;
            foreach (var path in shared.GetValueNames())
            {
                token.ThrowIfCancellationRequested();
                if (LocalPath(path) is { } canonical && (scope is null || IsChild(canonical, scope)) &&
                    shared.GetValue(path) is int and not 0 or long and not 0L) yield return new(canonical, false);
            }
        }
    }

    internal static bool InstallLocationsOverlap(string root, string? location)
    {
        var path = LocalPath(location);
        return path is not null && (path.Equals(root, IgnoreCase) || IsChild(path, root) || IsChild(root, path));
    }

    internal static bool IconClaimsRoot(string root, string? icon) => IconPath(icon) is { } path && IsChild(path, root);

    internal static bool CommandClaimsRoot(string root, string? command) => CommandPath(command) is { } path && IsChild(path, root);

    private static string? IconPath(string? icon) => icon is null ? null : LocalPath(ShellUninstallContextMenuService.GetDisplayIconExecutable(icon));

    private static string? CommandPath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var (executable, _) = RegisteredUninstallCommand.SplitCommand(Environment.ExpandEnvironmentVariables(command));
        return LocalPath(executable);
    }

    internal static bool FileClaimsRoot(string root, string? value) => LocalPath(value) is { } path && IsChild(path, root);

    internal static bool ComServerClaimsRoot(string root, string registryPath, string? server, string? codeBase)
    {
        if (InstallationActivity.RegistryArtifact(registryPath) != "ComRegistration") return false;
        if (registryPath.EndsWith("\\LocalServer32", IgnoreCase)) return CommandClaimsRoot(root, server);
        if (FileClaimsRoot(root, server)) return true;
        return codeBase is { Length: > 0 and <= 4096 } && Uri.TryCreate(codeBase, UriKind.Absolute, out var uri) &&
            uri.IsFile && !uri.IsUnc && uri.Host.Length == 0 && FileClaimsRoot(root, uri.LocalPath);
    }

    private static string? LocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsChild(string path, string root)
    {
        if (Path.EndsInDirectorySeparator(root)) return path.StartsWith(root, IgnoreCase) && path.Length > root.Length;
        return path.StartsWith(root, IgnoreCase) && path.Length > root.Length && path[root.Length] == Path.DirectorySeparatorChar;
    }
}
