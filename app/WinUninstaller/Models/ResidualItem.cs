using CommunityToolkit.Mvvm.ComponentModel;

namespace WinUninstaller.Models;

public enum ResidualType
{
    Directory,
    File,
    RegistryKey,
    RegistryValue,
    Service,
    ScheduledTask,
    Shortcut,
    InstallationInfo
}

public enum ConfidenceLevel
{
    High,
    Medium,
    Low
}

public enum ResidualEvidenceClass { Probable, Confirmed, Shared, Protected, Uncertain }

public partial class ResidualItem : ObservableObject
{
    public string ReviewItemId { get; } = Guid.NewGuid().ToString("N");
    public ResidualType Type { get; set; }
    public string Path { get; set; } = string.Empty;
    public int? ContainedFiles { get; set; }
    public int ContainedFolders { get; set; }
    public bool CountIncomplete { get; set; }
    [Flags]
    internal enum FolderProof { None = 0, RegisteredPaths = 1, ProductBinary = 2, ConfiguredCache = 4 }
    internal FolderProof OwnershipProof { get; init; }
    internal string? ReviewedRoot { get; init; }
    public long SizeBytes { get; set; }
    public ConfidenceLevel Confidence { get; set; }
    public ResidualEvidenceClass EvidenceClass { get; set; }
    public string Reason { get; set; } = string.Empty;
    public bool CanClean { get; set; }
    public bool CanSelectInBulk { get; init; } = true;
    internal string? ReviewedFingerprint { get; init; }
    internal string? ReviewedTarget { get; init; }
    internal Services.RegistryResidualEvidence? RegistryEvidence { get; init; }
    internal Services.BrokenRegistrationReview.Evidence? BrokenRegistration { get; init; }
    internal IReadOnlyList<Services.UnregisteredAppService.Entry>? ReviewedFiles { get; init; }
    public string Title => string.IsNullOrEmpty(Path) ? string.Empty : (System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : Path);

    [ObservableProperty]
    private bool _isSelected;

    public string SizeDisplay => SizeBytes switch
    {
        0 when Type != ResidualType.File => Type switch
        {
            ResidualType.RegistryKey or ResidualType.RegistryValue => "Registry",
            ResidualType.Service => "Service",
            ResidualType.ScheduledTask => "Scheduled task",
            ResidualType.Shortcut => "Shortcut",
            ResidualType.InstallationInfo => "Installation info",
            _ => "Unknown"
        },
        < 1024 => $"{SizeBytes} B",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{SizeBytes / 1024.0 / 1024.0:F1} MB",
        _ => $"{SizeBytes / 1024.0 / 1024.0 / 1024.0:F1} GB"
    };

    public string TypeDisplay => Type switch
    {
        ResidualType.Directory => "📁 Folder",
        ResidualType.File => "📄 File",
        ResidualType.RegistryKey => "🔑 Registry Key",
        ResidualType.RegistryValue => "🏷 Registry Value",
        ResidualType.Service => "Service",
        ResidualType.ScheduledTask => "Scheduled task",
        ResidualType.Shortcut => "Shortcut",
        ResidualType.InstallationInfo => "Installation info",
        _ => "Item"
    };

    public string ConfidenceDisplay => Confidence switch
    {
        ConfidenceLevel.High => "High",
        ConfidenceLevel.Medium => "Medium",
        ConfidenceLevel.Low => "Low",
        _ => "Unknown"
    };
}
