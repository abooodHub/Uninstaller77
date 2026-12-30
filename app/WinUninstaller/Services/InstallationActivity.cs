using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace WinUninstaller.Services;

internal static class InstallationActivity
{
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    internal static (IReadOnlyList<InstallationChange> Changes, bool Incomplete) ObserveSystemEvents(
        string root, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        var changes = new List<InstallationChange>();
        var serviceIncomplete = ReadSystemEvents("System", "Service Control Manager", "EventID=7045", start, end, changes,
            (entry, xml, time) => ServiceObservation(root, xml, time), token);
        var taskRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
        var taskIncomplete = ReadSystemEvents("Microsoft-Windows-TaskScheduler/Operational", "Microsoft-Windows-TaskScheduler",
            "(EventID=106 or EventID=140)", start, end, changes,
            (entry, xml, time) => TaskObservation(root, taskRoot, entry.Id, xml, time), token);
        return (changes, serviceIncomplete || taskIncomplete);
    }

    private static bool ReadSystemEvents(string log, string provider, string filter, DateTimeOffset start, DateTimeOffset end,
        List<InstallationChange> changes, Func<EventRecord, XDocument, DateTimeOffset, InstallationChange?> inspect, CancellationToken token)
    {
        var from = start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        var until = end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
        var query = $"*[System[Provider[@Name='{provider}'] and {filter} and TimeCreated[@SystemTime >= '{from}' and @SystemTime <= '{until}']]]";
        var incomplete = false;
        try
        {
            if (log != "System")
            {
                using var config = new EventLogConfiguration(log);
                if (!config.IsEnabled) return true;
            }
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query) { ReverseDirection = true });
            for (var index = 0; index <= 128; index++)
            {
                token.ThrowIfCancellationRequested();
                using var entry = reader.ReadEvent(TimeSpan.FromSeconds(1));
                if (entry is null) return incomplete;
                if (index == 128) return true;
                if (entry.TimeCreated is not DateTime time) continue;
                try
                {
                    if (inspect(entry, XDocument.Parse(entry.ToXml()), new DateTimeOffset(time.ToUniversalTime())) is { } change)
                        changes.Add(change);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { incomplete = true; }
            }
        }
        catch (Exception ex) when (ex is EventLogException or IOException or UnauthorizedAccessException or SecurityException) { return true; }
        return incomplete;
    }

    private static InstallationChange? ServiceObservation(string root, XDocument xml, DateTimeOffset time)
    {
        var service = EventValue(xml, "ServiceName");
        return service is { Length: > 0 and <= 256 } && service.IndexOfAny(['\\', '/', '\0', '\r', '\n']) < 0 &&
            ResidualScanService.RegisteredExecutableUnder(EventValue(xml, "ImagePath"), root)
            ? new("SystemArtifact", "Created", @"HKLM\SYSTEM\CurrentControlSet\Services\" + service,
                time, "During", Evidence: "ServiceEventLog", Artifact: "Service") : null;
    }

    private static InstallationChange? TaskObservation(string root, string taskRoot, int eventId, XDocument xml, DateTimeOffset time)
    {
        var name = EventValue(xml, "TaskName");
        var path = ScheduledTaskFile(taskRoot, name);
        if (path is null || !File.Exists(path) || !InstallationJournal.LocalPathWithoutLinks(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 65_536 || !ResidualScanService.TaskTargetsFormerInstall(stream, root)) return null;
        return new("SystemArtifact", eventId == 106 ? "Created" : "Modified", name!, time,
            "During", Evidence: "TaskEventLog", Artifact: "ScheduledTask");
    }

    private static string? EventValue(XDocument xml, string name) => xml.Descendants().FirstOrDefault(element =>
        element.Name.LocalName == "Data" && element.Attribute("Name")?.Value == name)?.Value;

    internal static string? ScheduledTaskFile(string root, string? name)
    {
        if (name is not { Length: > 1 and <= 512 } || name[0] != '\\' || !Path.IsPathFullyQualified(root)) return null;
        var relative = name[1..];
        var parts = relative.Split('\\');
        if (parts.Length > 8 || parts.Any(part => part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        return Path.Combine(root, relative);
    }

    internal static bool IsNewMsiLaunch(string image, string commandLine)
    {
        if (!Path.GetFileName(image).Equals("msiexec.exe", IgnoreCase) || commandLine.Length is 0 or > 32_767 || commandLine.Contains('\0')) return false;
        var (launcher, arguments) = RegisteredUninstallCommand.SplitCommand(commandLine);
        try { if (!RegisteredUninstallCommand.IsWindowsInstallerExecutable(launcher)) return false; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
        var tokens = RegisteredUninstallCommand.ParseArgumentTail(arguments);
        string? package = null;
        for (var index = 0; index < tokens.Length; index++)
        {
            var option = tokens[index].ToLowerInvariant();
            // Accept a package install mixed with ordinary UI/logging flags, but refuse competing operations.
            if (option is "/uninstall" or "/update" or "/repair" or "/a" or "/j" ||
                option.StartsWith("/x", StringComparison.Ordinal) || option.StartsWith("/f", StringComparison.Ordinal)) return false;
            if (option is not ("/i" or "/package")) continue;
            if (package is not null || ++index >= tokens.Length) return false;
            package = tokens[index];
        }
        return package is { Length: >= 8 } && package.EndsWith(".msi", IgnoreCase) &&
            char.IsAsciiLetter(package[0]) && package[1] == ':' && (package[2] is '\\' or '/');
    }

    internal static bool ConfirmWindowsInstallerProcess(int pid, DateTimeOffset observedStart)
        => LiveImage(pid, observedStart) is { } path && RegisteredUninstallCommand.IsWindowsInstallerExecutable(path);

    internal static bool IsExeInstallerCandidate(string image)
    {
        var file = Path.GetFileNameWithoutExtension(image);
        if (!image.EndsWith(".exe", IgnoreCase) || file.Length > 160 || file.Contains("uninstall", IgnoreCase) ||
            file.StartsWith("unins", IgnoreCase)) return false;
        return file.Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals("setup", IgnoreCase) || part.Equals("installer", IgnoreCase) || part.Equals("install", IgnoreCase));
    }

    internal static bool HasInstallerVersionMetadata(string? description, string? product, string? originalName) =>
        new[] { description, product, originalName }.Any(value => value is { Length: > 0 and <= 260 } &&
            (value.Contains("Inno Setup", IgnoreCase) || value.Contains("Nullsoft Install System", IgnoreCase) ||
             value.Contains("InstallShield Setup Launcher", IgnoreCase) || value.Equals("WiX Burn", IgnoreCase)));

    internal static bool ConfirmExeInstaller(int pid, DateTimeOffset at, string image, string commandLine)
    {
        var path = LiveImage(pid, at);
        if (path is null || !Path.GetFileName(path).Equals(Path.GetFileName(image), IgnoreCase) ||
            !PhysicalExePath(path) || commandLine.Length is 0 or > 32_767 || commandLine.Contains('\0')) return false;
        var (launcher, arguments) = RegisteredUninstallCommand.SplitCommand(commandLine);
        if (!Path.GetFileName(launcher).Equals(Path.GetFileName(path), IgnoreCase) ||
            RegisteredUninstallCommand.ParseArgumentTail(arguments).Any(IsMaintenanceOption)) return false;
        try
        {
            if (new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed || !InstallationJournal.LocalPathWithoutLinks(path)) return false;
            var metadata = FileVersionInfo.GetVersionInfo(path);
            return HasInstallerVersionMetadata(metadata.FileDescription, metadata.ProductName, metadata.OriginalFilename);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or System.ComponentModel.Win32Exception or ArgumentException)
        { return false; }
    }

    private static bool IsMaintenanceOption(string token)
    {
        if (token.Length < 2 || token[0] is not ('-' or '/')) return false;
        var option = token.TrimStart('-', '/').Split(['=', ':'], 2)[0];
        return option.Equals("remove", IgnoreCase) || option.Equals("uninstall", IgnoreCase) ||
            option.Equals("repair", IgnoreCase) || option.Equals("modify", IgnoreCase);
    }

    private static bool PhysicalExePath(string path) => Path.IsPathFullyQualified(path) && path.Length <= 640 &&
        path[1] == ':' && char.IsAsciiLetter(path[0]) && path.AsSpan(2).IndexOf(':') < 0;

    private static string? LiveImage(int pid, DateTimeOffset observedStart)
    {
        if (pid <= 0) return null;
        using var handle = OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid || !GetProcessTimes(handle, out var created, out _, out _, out _) || created <= 0) return null;
        var started = DateTimeOffset.FromFileTime(created);
        if ((started - observedStart).Duration() > TimeSpan.FromSeconds(1)) return null;
        var image = new StringBuilder(1024);
        var length = image.Capacity;
        if (!QueryFullProcessImageName(handle, 0, image, ref length)) return null;
        var path = image.ToString();
        return Path.IsPathFullyQualified(path) ? path : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1838:Avoid StringBuilder parameters for P/Invokes",
        Justification = "The Windows API writes a bounded path into a caller-provided UTF-16 buffer.")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);

    internal static string? RegistryArtifact(string path)
    {
        if (path.StartsWith(@"HKLM\SYSTEM\", IgnoreCase))
        {
            var system = path.AsSpan(@"HKLM\SYSTEM\".Length);
            var separator = system.IndexOf('\\');
            if (separator < 0) return null;
            var set = system[..separator];
            if ((set.Equals("CurrentControlSet", IgnoreCase) || set.Length == 13 && set.StartsWith("ControlSet", IgnoreCase) &&
                char.IsAsciiDigit(set[10]) && char.IsAsciiDigit(set[11]) && char.IsAsciiDigit(set[12])) &&
                system[(separator + 1)..].StartsWith(@"Services\", IgnoreCase) && system.Length > separator + 10) return "Service";
        }
        if (path.StartsWith(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\", IgnoreCase) ||
            path.StartsWith(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tasks\", IgnoreCase)) return "ScheduledTask";
        if (!path.StartsWith(@"HKCU\", IgnoreCase) && !path.StartsWith(@"HKLM\", IgnoreCase)) return null;
        var relative = path.AsSpan(5);
        if (relative.Equals(@"Software\Microsoft\Windows\CurrentVersion\Run", IgnoreCase) ||
            relative.Equals(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", IgnoreCase) ||
            relative.Equals(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", IgnoreCase)) return "Startup";
        const string com = @"Software\Classes\CLSID\";
        if (!relative.StartsWith(com, IgnoreCase)) return null;
        relative = relative[com.Length..];
        var classEnd = relative.IndexOf('\\');
        if (classEnd != 38 || !Guid.TryParseExact(relative[..classEnd], "B", out _)) return null;
        var server = relative[(classEnd + 1)..];
        return server.Equals("InprocServer32", IgnoreCase) || server.Equals("LocalServer32", IgnoreCase) ? "ComRegistration" : null;
    }
}
