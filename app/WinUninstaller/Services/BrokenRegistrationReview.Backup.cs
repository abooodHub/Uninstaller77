using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal static partial class BrokenRegistrationReview
{
    private const string BackupFolder = "ForcedRegistration";
    private const int MaxReceiptBytes = 16_384;
    private const int MaxExportBytes = 65_536;
    internal sealed record StoredValue(string Name, RegistryValueKind Kind, string Data);
    internal sealed record Receipt(int Version, Evidence Evidence, StoredValue[] Values, string ExportHash);

    private static StoredValue[]? ReadValues(RegistryKey leaf)
    {
        if (leaf.SubKeyCount != 0 || leaf.ValueCount is < 1 or > 32) return null;
        var values = new List<StoredValue>();
        foreach (var name in leaf.GetValueNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            var kind = leaf.GetValueKind(name);
            if (Decode(kind, leaf.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)) is not { } value)
                return null;
            values.Add(new(name, kind, value));
        }
        return values.ToArray();
    }

    private static string? Decode(RegistryValueKind kind, object? value) => (kind, value) switch
    {
        (RegistryValueKind.String or RegistryValueKind.ExpandString, string text) => text,
        (RegistryValueKind.DWord, int number) => number.ToString(CultureInfo.InvariantCulture),
        (RegistryValueKind.QWord, long number) => number.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static object? Encode(StoredValue value) => value.Kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => value.Data,
        RegistryValueKind.DWord when int.TryParse(value.Data, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        RegistryValueKind.QWord when long.TryParse(value.Data, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        _ => null
    };

    internal static string Fingerprint(StoredValue[] values) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    internal static bool ValidateValues(string path, string root, StoredValue[] values, Func<string, bool> missing, out string? executable)
    {
        executable = null;
        if (values.Length is < 1 or > 32 || values.Any(value => value is null || value.Name is null || value.Data is null ||
            value.Name.Length > 256 || value.Data.Length > 4096 || value.Name.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
            value.Data.IndexOfAny(['\0', '\r', '\n']) >= 0 || Encode(value) is null) ||
            values.Sum(value => value.Name.Length + value.Data.Length) > 6000 ||
            values.Select(value => value.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length) return false;
        var byName = values.ToDictionary(value => value.Name, StringComparer.OrdinalIgnoreCase);
        if (byName.ContainsKey("ParentKeyName") || byName.ContainsKey("ReleaseType") ||
            !Unprotected("WindowsInstaller") || !Unprotected("NoRemove") || !Unprotected("SystemComponent")) return false;
        var identity = new InstalledApp { RegistryKeyPath = path, Publisher = Text("Publisher").Trim(), Name = Text("DisplayName").Trim() };
        if (!SupportedIdentity(identity) || string.IsNullOrWhiteSpace(identity.Name) || !missing(root) ||
            !Path.IsPathFullyQualified(Text("InstallLocation")) ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(Text("InstallLocation"))).Equals(root, IgnoreCase)) return false;
        foreach (var name in new[] { "UninstallString", "QuietUninstallString" })
        {
            var command = Text(name);
            if (string.IsNullOrWhiteSpace(command)) continue;
            var (image, _) = RegisteredUninstallCommand.SplitCommand(Environment.ExpandEnvironmentVariables(command));
            if (!Path.IsPathFullyQualified(image) || !image.EndsWith(".exe", IgnoreCase) ||
                !ResidualPathOwnership.FileClaimsRoot(root, image) || image.AsSpan(2).IndexOf(':') >= 0 || !missing(image)) return false;
            executable ??= image;
        }
        var icon = ShellUninstallContextMenuService.GetDisplayIconExecutable(Text("DisplayIcon"));
        return string.IsNullOrWhiteSpace(icon) || ResidualPathOwnership.FileClaimsRoot(root, icon) && missing(icon);

        string Text(string name) => byName.TryGetValue(name, out var value) && value.Kind is RegistryValueKind.String or RegistryValueKind.ExpandString ? value.Data : "";
        bool Unprotected(string name) => !byName.TryGetValue(name, out var value) || value.Kind is RegistryValueKind.DWord or RegistryValueKind.QWord && value.Data == "0";
    }

    private static string SaveReceipt(string export, Evidence evidence, StoredValue[] values)
    {
        var exportBytes = ExportBytes(evidence.Path, values);
        var receipt = new Receipt(1, evidence, values, Convert.ToHexString(SHA256.HashData(exportBytes)));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        if (bytes.Length > MaxReceiptBytes || exportBytes.Length > MaxExportBytes) throw new IOException("The forced-registration backup is too large.");
        var path = export + ".json";
        WriteDurable(export, exportBytes);
        WriteDurable(path, bytes);
        using var file = new FileStream(export, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!MatchesBackup(receipt, file)) throw new IOException("The forced-registration backup could not be verified.");
        return path;
    }

    private static void WriteDurable(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }

    internal static bool MatchesBackup(Receipt receipt, Stream export)
    {
        var expected = ExportBytes(receipt.Evidence.Path, receipt.Values);
        if (expected.Length > MaxExportBytes || export.Length != expected.Length ||
            Convert.ToHexString(SHA256.HashData(expected)) != receipt.ExportHash) return false;
        var actual = new byte[expected.Length];
        export.ReadExactly(actual);
        return actual.AsSpan().SequenceEqual(expected);
    }

    internal static bool CanRestore(Receipt receipt, Stream export, UninstallRegistration.Presence presence, bool conflictingOwner) =>
        presence == UninstallRegistration.Presence.Absent && !conflictingOwner && MatchesBackup(receipt, export);

    internal static byte[] ExportBytes(string path, StoredValue[] values)
    {
        var text = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER")
            .Append(path.AsSpan(4)).Append("]\r\n");
        foreach (var value in values)
        {
            text.Append(value.Name.Length == 0 ? "@" : Quote(value.Name)).Append('=');
            if (value.Kind == RegistryValueKind.String) text.Append(Quote(value.Data));
            else if (value.Kind == RegistryValueKind.DWord) text.Append("dword:").Append(((int)Encode(value)!).ToString("x8", CultureInfo.InvariantCulture));
            else if (value.Kind == RegistryValueKind.ExpandString) AppendHex("hex(2):", Encoding.Unicode.GetBytes(value.Data + '\0'));
            else AppendHex("hex(b):", BitConverter.GetBytes((long)Encode(value)!));
            text.Append("\r\n");
        }
        return [0xff, 0xfe, .. Encoding.Unicode.GetBytes(text.ToString())];

        static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        void AppendHex(string prefix, byte[] bytes)
        {
            text.Append(prefix);
            for (var i = 0; i < bytes.Length; i++)
            {
                if (i > 0) text.Append(i % 24 == 0 ? ",\\\r\n  " : ",");
                text.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            }
        }
    }

    internal static bool IsReceiptPath(string path, string backupRoot) => string.Equals(Path.GetDirectoryName(path),
        Path.Combine(backupRoot, BackupFolder), IgnoreCase) && Path.GetFileName(path) is { Length: 41 } name &&
        name.EndsWith(".reg.json", IgnoreCase) && Guid.TryParseExact(name[..32], "N", out _);

    internal static ResidualScanService.RestoreResult Restore(string path, string backupRoot)
    {
        try
        {
            if (!IsReceiptPath(path, backupRoot) || !InstallationJournal.LocalPathWithoutLinks(path) ||
                !InstallationJournal.LocalPathWithoutLinks(path[..^5])) return new(false, "Invalid Registry backup path.");
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length is <= 0 or > MaxReceiptBytes) return new(false, "Invalid Registry backup receipt size.");
            var receipt = JsonSerializer.Deserialize<Receipt>(source);
            if (receipt is not { Version: 1, Evidence: { } evidence, Values: { } values } ||
                !UninstallBroker.IsRegistrationPath(evidence.Path) || !TryMissingRoot(evidence.MissingRoot, out var missingRoot) ||
                !ValidateValues(evidence.Path, missingRoot, values, MissingPath, out _) || Fingerprint(values) != evidence.Fingerprint)
                return new(false, "The contents or identity of the Registry backup changed.");
            using var export = new FileStream(path[..^5], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!CanRestore(receipt, export, UninstallRegistration.Read(evidence.Path).State,
                ResidualPathOwnership.HasConflictingReference(missingRoot, evidence.Path)))
                return new(false, "The Registry backup changed or its target is occupied.");

            using var hive = OpenUser();
            var separator = evidence.Path.LastIndexOf('\\');
            using var parent = hive.OpenSubKey(evidence.Path[5..separator], writable: true);
            if (parent is null) return new(false, "The Registry destination is unavailable.");
            var status = RegistryResidualCleanupService.RegCreateKeyEx(parent.Handle, evidence.Path[(separator + 1)..], 0,
                IntPtr.Zero, 0, 0x2001f, IntPtr.Zero, out var handle, out var disposition);
            using var created = handle;
            if (status != 0 || disposition != 1) return new(false, "The Registry destination was not newly created.");
            using var key = RegistryKey.FromHandle(created, hive.View);
            foreach (var value in values.OrderBy(value => value.Name.Equals("DisplayName", IgnoreCase)))
                key.SetValue(value.Name, Encode(value)!, value.Kind);
            key.Flush();
            return ReadValues(key) is { } restored && Fingerprint(restored) == evidence.Fingerprint
                ? new(true, "The exact Registry registration was restored from its backup.")
                : new(false, "The Registry registration could not be fully verified. The backup was kept.");
        }
        catch (Exception ex) when (ReadFailure(ex) || ex is JsonException or InvalidOperationException)
        { return new(false, ex.Message); }
    }
}
