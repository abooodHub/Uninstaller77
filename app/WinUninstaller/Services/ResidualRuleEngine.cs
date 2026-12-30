using System.Collections.Frozen;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

internal sealed class ResidualRuleEngine
{
    private const int MaxBytes = 64 * 1024;
    private const string FileName = "ResidualRules.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };
    private static readonly Lazy<ResidualRuleEngine> Embedded = new(() => ReadFrom(
        Path.Combine(AppContext.BaseDirectory, "Resources", FileName), optional: false));
    private static string LocalFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinUninstaller", FileName);

    internal sealed record Rule(string Name, string Publisher, string[]? FolderAliases, string[]? RegistryAliases,
        bool ReviewOnly = false);
    private sealed record Document(int SchemaVersion, Rule[] Rules);

    private readonly FrozenDictionary<string, Rule> _rules;
    private ResidualRuleEngine(IEnumerable<Rule> rules) => _rules = rules.ToFrozenDictionary(
        rule => Key(rule.Name, rule.Publisher), StringComparer.OrdinalIgnoreCase);

    internal static (Rule? Shipped, Rule? Local, bool Complete) Resolve(InstalledApp app)
    {
        Rule? shipped = null;
        try
        {
            shipped = Embedded.Value.Find(app);
            var local = ReadFrom(LocalFile, optional: true);
            return (shipped, local.Find(app), true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or System.Security.SecurityException)
        { return (shipped, null, false); }
    }

    internal Rule? Find(InstalledApp app) => _rules.GetValueOrDefault(Key(app.Name, app.Publisher));

    internal static bool RequiresReviewOnly(InstalledApp app)
    {
        var rules = Resolve(app);
        return !rules.Complete || rules.Shipped?.ReviewOnly == true || rules.Local?.ReviewOnly == true;
    }

    internal static ResidualEvidenceClass Classify(ConfidenceLevel strength, bool shared = false, bool protectedItem = false) =>
        protectedItem ? ResidualEvidenceClass.Protected : shared ? ResidualEvidenceClass.Shared :
        strength == ConfidenceLevel.High ? ResidualEvidenceClass.Confirmed : strength == ConfidenceLevel.Medium ? ResidualEvidenceClass.Probable : ResidualEvidenceClass.Uncertain;

    internal static ResidualRuleEngine Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Residual rule set is too large.");
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        var document = JsonSerializer.Deserialize<Document>(bytes, Options);
        if (document is not { SchemaVersion: 1, Rules.Length: <= 256 })
            throw new InvalidDataException("Invalid residual rule schema.");
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in document.Rules)
        {
            if (rule is null || !ValidIdentity(rule.Name) || !ValidIdentity(rule.Publisher) ||
                !identities.Add(Key(rule.Name, rule.Publisher)) || !ValidAliases(rule.FolderAliases) || !ValidAliases(rule.RegistryAliases))
                throw new InvalidDataException("Invalid or duplicate residual rule.");
        }
        return new(document.Rules);
    }

    private static bool ValidIdentity(string? value) => value is { Length: > 0 and <= 160 } && value.Trim() == value &&
        !value.Any(char.IsControl);

    private static bool ValidAliases(string[]? aliases) => aliases is null || aliases.Length <= 12 &&
        aliases.All(alias => alias is { Length: >= 3 and <= 64 } && alias.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.') &&
            char.IsLetterOrDigit(alias[0]) && char.IsLetterOrDigit(alias[^1]) && !ReservedAlias(alias));

    private static bool ReservedAlias(string alias)
    {
        var name = alias.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(name[3]) || name[3] is '¹' or '²' or '³');
    }

    private static string Key(string name, string publisher) => name.Trim() + '\0' + publisher.Trim();

    private static ResidualRuleEngine ReadFrom(string path, bool optional)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("Residual rules must be stored locally.");
            var ancestors = new Stack<string>();
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent)) ancestors.Push(parent);
            foreach (var parent in ancestors)
                if ((File.GetAttributes(parent) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("Residual rule folder is redirected.");
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Residual rule file is redirected.");
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxBytes) throw new InvalidDataException("Residual rule set is too large.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Residual rule set changed while being read.");
            return Parse(bytes);
        }
        catch (IOException ex) when (optional && ex is FileNotFoundException or DirectoryNotFoundException)
        { return new([]); }
    }
}
