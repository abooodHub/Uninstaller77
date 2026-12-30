using System.IO;
using System.Text.Json;

namespace WinUninstaller.Services;

public static partial class BrowserExtensionInventoryService
{
    internal static bool FirefoxStillPresent(string profile, string id)
    {
        if (!BrowserExtensionManager.IsSupportedProfile("Firefox", profile) || !BrowserExtensionManager.IsFirefoxId(id)) return false;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox", "Profiles");
        var folder = Path.Combine(root, profile);
        if (!InstallationJournal.LocalPathWithoutLinks(folder)) return false;
        var file = Path.Combine(folder, "extensions.json");
        try { return File.Exists(file) && ReadFirefoxProfile(folder, profile, file).Any(item => item.Id == id && !item.IsPolicyManaged); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or System.Security.SecurityException)
        { return false; }
    }

    private static IEnumerable<Extension> ScanFirefox(string root, Action<ScanDiagnostic>? diagnostic,
        CancellationToken token)
    {
        var profiles = SafeDirectories(root, ex => diagnostic?.Invoke(new("Firefox", "", "Profiles", ex.GetType().Name)));
        if (profiles.Length > 20) diagnostic?.Invoke(new("Firefox", "", "Limit", "ProfileLimitExceeded"));
        foreach (var profile in profiles.Take(20))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(profile);
            var file = Path.Combine(profile, "extensions.json");
            if (!File.Exists(file)) continue;
            if (!InstallationJournal.LocalPathWithoutLinks(profile) || !InstallationJournal.LocalPathWithoutLinks(file))
            { diagnostic?.Invoke(new("Firefox", name, "Profile", "LinkedOrUnavailablePath")); continue; }
            Extension[] items;
            try { items = ReadFirefoxProfile(profile, name, file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                InvalidOperationException or System.Security.SecurityException)
            { diagnostic?.Invoke(new("Firefox", name, "Extensions", ex.GetType().Name)); continue; }
            foreach (var item in items) yield return item;
        }
    }

    private static Extension[] ReadFirefoxProfile(string profile, string name, string file)
    {
        using var doc = JsonDocument.Parse(ReadBoundedJson(file, 16_777_216), new JsonDocumentOptions { MaxDepth = 40 });
        if (!doc.RootElement.TryGetProperty("addons", out var addons) || addons.ValueKind != JsonValueKind.Array)
            throw new JsonException("Firefox add-on inventory is unavailable.");
        var result = new List<Extension>();
        foreach (var addon in addons.EnumerateArray().Take(501))
        {
            if (result.Count >= 500) throw new JsonException("Firefox add-on limit exceeded.");
            if (addon.ValueKind != JsonValueKind.Object || Text(addon, "type") != "extension") continue;
            var id = Text(addon, "id");
            if (!BrowserExtensionManager.IsFirefoxId(id)) continue;
            var locale = addon.TryGetProperty("defaultLocale", out var localized) && localized.ValueKind == JsonValueKind.Object
                ? localized : default;
            var permissions = addon.TryGetProperty("userPermissions", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var active = addon.TryGetProperty("active", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? (a.GetBoolean() ? "Enabled" : "Disabled") : "Installed";
            var location = Text(addon, "location");
            var managed = location.Contains("policy", StringComparison.OrdinalIgnoreCase) ||
                location.Contains("system", StringComparison.OrdinalIgnoreCase) ||
                location.Contains("builtin", StringComparison.OrdinalIgnoreCase);
            // Inventory paths are derived from the profile and validated ID, never from arbitrary JSON paths.
            var xpi = Path.Combine(profile, "extensions", id + ".xpi");
            result.Add(new("Firefox", name, id, Text(locale, "name") is { Length: > 0 } title ? title : id,
                Text(locale, "description"), Text(addon, "version"), null, managed, xpi,
                Array(permissions, "permissions"), [], Array(permissions, "origins"), [], [], active,
                managed ? "Policy-managed" : "Unknown", managed ? "Unsupported" : "Browser"));
        }
        return result.ToArray();

        static string Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "")[..Math.Min(v.GetString()?.Length ?? 0, 300)] : "";
        static string[] Array(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object
            ? ReadStringArray(element, key) : [];
    }
}
