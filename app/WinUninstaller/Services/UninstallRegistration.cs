using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static class UninstallRegistration
{
    internal enum Presence { Unknown, Present, Absent }
    internal sealed record Observation(Presence State, string Error = "", RegistryRegistrationSnapshot? Snapshot = null);
    internal readonly record struct RegistryLocation(RegistryHive Hive, RegistryView View, string SubKeyPath);
    private static readonly WindowsUninstallRegistrationProvider WindowsProvider = new();

    internal static long? ReadLastWrite(string path)
    {
        try
        {
            var location = ResolveLocation(path);
            return WindowsProvider.Read(location.Hive, location.View, location.SubKeyPath).LastWrite;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        { return null; }
    }

    internal static long? ReadLastWrite(SafeRegistryHandle key) =>
        RegQueryInfoKey(key, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out var lastWrite) == 0 && lastWrite > 0 ? lastWrite : null;

    [DllImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW", ExactSpelling = true)]
    private static extern int RegQueryInfoKey(SafeRegistryHandle key, IntPtr keyClass, IntPtr classLength, IntPtr reserved,
        IntPtr subKeyCount, IntPtr maxSubKeyLength, IntPtr maxClassLength, IntPtr valueCount, IntPtr maxValueNameLength,
        IntPtr maxValueLength, IntPtr securityDescriptorLength, out long lastWrite);

    // The same read-only identity boundary is used before launch, for completion
    // verification and by the review UI. Access errors are never called presence
    // or absence, and arbitrary Registry paths cannot become removal evidence.
    internal static RegistryLocation ResolveLocation(string path)
    {
        if (!UninstallBroker.IsRegistrationPath(path)) throw new ArgumentException("Unsupported uninstall registration identity.", nameof(path));
        var hive = path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        var subKeyPath = path[5..];
        var view = RegistryView.Default;
        if (Environment.Is64BitOperatingSystem)
        {
            const string wowNode = "SOFTWARE\\WOW6432Node\\";
            if (subKeyPath.StartsWith(wowNode, StringComparison.OrdinalIgnoreCase))
            {
                view = RegistryView.Registry32;
                subKeyPath = "SOFTWARE\\" + subKeyPath[wowNode.Length..];
            }
            else view = RegistryView.Registry64;
        }
        return new(hive, view, subKeyPath);
    }

    internal static Observation ReadExpected(InstalledApp app, IUninstallRegistrationProvider? provider = null) =>
        Read(app.RegistryKeyPath, provider ?? WindowsProvider, app);

    internal static Observation Read(string? path) => Read(path, WindowsProvider);

    internal static Observation Read(string? path, IUninstallRegistrationProvider provider, InstalledApp? expected = null)
    {
        if (!UninstallBroker.IsRegistrationPath(path)) return new(Presence.Unknown, "Unsupported uninstall registration identity.");
        try
        {
            var location = ResolveLocation(path!);
            var snapshot = provider.Read(location.Hive, location.View, location.SubKeyPath);
            if (!snapshot.Exists || !snapshot.HasValues && !snapshot.HasSubKeys)
                return new(Presence.Absent, Snapshot: snapshot);
            if (string.IsNullOrWhiteSpace(snapshot.DisplayName))
                return new(Presence.Unknown, "The uninstall key remains but has no product display identity (orphan registration).", snapshot);
            if (expected is not null && IdentityMismatch(expected, snapshot) is { } mismatch)
                return new(Presence.Unknown, "A different product identity is recorded at this Registry path. " + mismatch, snapshot);
            return new(Presence.Present, Snapshot: snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        { return new(Presence.Unknown, ex.GetType().Name + ": " + ex.Message); }
    }

    internal static bool MatchesIdentity(InstalledApp expected, RegistryRegistrationSnapshot actual) =>
        IdentityMismatch(expected, actual) is null;

    internal static string? IdentityMismatch(InstalledApp expected, RegistryRegistrationSnapshot actual)
    {
        if (!string.Equals(expected.Name.Trim(), actual.DisplayName.Trim(), StringComparison.OrdinalIgnoreCase))
            return "Display name differs.";
        if (!string.IsNullOrWhiteSpace(expected.Publisher) && !string.IsNullOrWhiteSpace(actual.Publisher) &&
            !string.Equals(expected.Publisher.Trim(), actual.Publisher.Trim(), StringComparison.OrdinalIgnoreCase))
            return "Publisher differs.";
        if (!string.IsNullOrWhiteSpace(expected.InstallLocation) && !string.IsNullOrWhiteSpace(actual.InstallLocation) &&
            (!TryNormalizeInstallLocation(expected.InstallLocation, out var expectedPath) ||
             !TryNormalizeInstallLocation(actual.InstallLocation, out var actualPath) ||
             !string.Equals(expectedPath, actualPath, StringComparison.OrdinalIgnoreCase)))
            return "Installation location differs or could not be normalized.";
        return null;
    }

    // Discovery removes a pair of enclosing quotes. Apply the same treatment to
    // fresh Registry values, including environment variables and slash styles.
    internal static bool TryNormalizeInstallLocation(string value, out string path)
    {
        path = "";
        var text = value.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1].Trim();
        text = Environment.ExpandEnvironmentVariables(text).Replace('/', '\\');
        if (!Path.IsPathFullyQualified(text) || text.Contains('\0') || text.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            text.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    internal static Task<VerificationStatus> VerifyRemovalAsync(InstalledApp app,
        IUninstallRegistrationProvider? provider = null, Func<TimeSpan, Task>? delay = null)
    {
        provider ??= WindowsProvider;
        delay ??= Task.Delay;
        return VerifyRemovalCoreAsync(app, provider, delay);
    }

    private static async Task<VerificationStatus> VerifyRemovalCoreAsync(InstalledApp app,
        IUninstallRegistrationProvider provider, Func<TimeSpan, Task> delay)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            var observed = Read(app.RegistryKeyPath, provider, app);
            if (observed.State == UninstallRegistration.Presence.Unknown && attempt == 4) return VerificationStatus.Unknown;
            if (observed.State == UninstallRegistration.Presence.Absent) return VerificationStatus.VerifiedRemoved;
        }
        return VerificationStatus.StillPresent;
    }
}
