using System.IO;
using System.Xml;
using Microsoft.Win32;
using WinUninstaller.Models;

namespace WinUninstaller.Services;

public partial class ResidualScanService
{
    internal static IReadOnlyList<ResidualItem> FindHistoryCandidates(InstalledApp app, Action<string> unavailable, CancellationToken ct)
    {
        var items = new List<ResidualItem>();
        var root = app.InstallLocation;
        var registration = UninstallRegistration.Read(app.RegistryKeyPath);
        if (registration.State == UninstallRegistration.Presence.Unknown) unavailable(registration.Error);
        if (registration.State != UninstallRegistration.Presence.Absent) return items;
        if (Path.IsPathFullyQualified(root) && !IsReservedPath(root) && Directory.Exists(root) &&
            InstallationJournal.LocalPathWithoutLinks(root))
            items.Add(new() { Path = root, Type = ResidualType.Directory, Confidence = ConfidenceLevel.Low });
        AddExpandedInformationalMatches(app, items, new ForwardProgress(value =>
        {
            if (value.UnavailableReason is not null) unavailable(value.UnavailableReason);
        }), 0, deep: false, ct);
        return items;
    }

    // Discovery is read-only. A name or path association is evidence for review,
    // never proof of exclusive ownership or permission to delete.
    private static void AddExpandedInformationalMatches(InstalledApp app, List<ResidualItem> items,
        IProgress<ScanProgress>? progress, int startingCount, bool deep, CancellationToken ct)
    {
        var fullName = app.Name.Trim();
        if (!SafeSegment(fullName)) return;
        var originalPublisher = app.Publisher.Trim();
        var publisher = originalPublisher;
        foreach (var suffix in new[] { " Corporation", " Incorporated", " Inc.", " Inc", " LLC", " Ltd." })
            if (publisher.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                publisher = publisher[..^suffix.Length].Trim();
        if (!SafeSegment(publisher)) publisher = "";
        var publishers = new[] { publisher, originalPublisher }.Where(SafeSegment).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var product = publisher.Length > 0 && fullName.StartsWith(publisher + " ", StringComparison.OrdinalIgnoreCase)
            ? fullName[(publisher.Length + 1)..].Trim() : fullName;
        if (!SafeSegment(product)) product = fullName;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullName, product };
        var qualifier = product.IndexOf(" (", StringComparison.Ordinal);
        if (qualifier >= 5 && product.EndsWith(')'))
        {
            product = product[..qualifier];
            names.Add(product);
        }
        if (product.Contains(' ') && SafeSegment(product.Replace(" ", "", StringComparison.Ordinal)))
            names.Add(product.Replace(" ", "", StringComparison.Ordinal));
        var versionSeparator = fullName.LastIndexOf(' ');
        if (versionSeparator >= 3)
        {
            var suffix = fullName[(versionSeparator + 1)..];
            var version = app.Version.Trim();
            if (suffix.Contains('.') && suffix.Split('.').All(part => part.Length > 0 && part.All(char.IsAsciiDigit)) &&
                (version == suffix || version.StartsWith(suffix + ".", StringComparison.Ordinal)))
                names.Add(fullName[..versionSeparator]);
        }
        var executable = ShellUninstallContextMenuService.GetDisplayIconExecutable(app.DisplayIcon);
        var executableName = Path.GetFileName(executable);
        var executableStem = Path.GetFileNameWithoutExtension(executableName);
        if (executableStem is not null && SafeSegment(executableStem) && fullName.StartsWith(executableStem + " ", PathComparison))
            names.Add(executableStem);
        var vendorNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var firstWord = product.Split(' ', 2)[0];
        if (publisher.Length > 0 && SafeSegment(firstWord) && firstWord.Length >= 5)
            vendorNames.Add(firstWord);

        var discoveryRoot = DiscoveryRoot(app);
        var scanned = startingCount;
        var ownership = new Lazy<Func<string, bool>?>(() =>
        {
            try { return ResidualPathOwnership.IndexReferences(app.RegistryKeyPath, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                progress?.Report(new("Checking bounded application folders", scanned, UnavailableReason: ex.GetType().Name));
                return null;
            }
        });
        var rules = ResidualRuleEngine.Resolve(app);
        if (!rules.Complete)
            progress?.Report(new("Checking bounded application folders", scanned, UnavailableReason: "Residual rules could not be read."));
        var seen = new HashSet<string>(items.Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
        void Add(ResidualType type, string path, string reason, ConfidenceLevel confidence = ConfidenceLevel.Low,
            bool protectedItem = false, bool shared = false, ResidualItem.FolderProof proof = default)
        {
            if (seen.Add(path)) items.Add(new ResidualItem
            {
                OwnershipProof = proof, Type = type, Path = path, Confidence = confidence, EvidenceClass = ResidualRuleEngine.Classify(confidence, shared, protectedItem),
                Reason = reason, CanClean = false, IsSelected = false
            });
        }

        var profiles = deep ? AccessibleProfileRoots(reason =>
            progress?.Report(new("Checking accessible user profiles", scanned, UnavailableReason: reason))).Take(64).ToArray()
            : [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)];
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        foreach (var profile in profiles)
        {
            folders.Add(Path.Combine(profile, "AppData", "Local"));
            folders.Add(Path.Combine(profile, "AppData", "Roaming"));
            folders.Add(Path.Combine(profile, "AppData", "LocalLow"));
            if (SafeSegment(app.PackageFamilyName))
            {
                var packageFolder = Path.Combine(profile, "AppData", "Local", "Packages", app.PackageFamilyName);
                try
                {
                    if (Directory.Exists(packageFolder) && InstallationJournal.LocalPathWithoutLinks(packageFolder)) Add(ResidualType.Directory, packageFolder,
                        "Exact package-family folder; may contain personal app data and is review-only.", protectedItem: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        if (string.IsNullOrEmpty(app.InstallLocation) && discoveryRoot.Length > 0)
            AddFolder(discoveryRoot);
        var folderAliases = (rules.Shipped?.FolderAliases ?? []).Concat(rules.Local?.FolderAliases ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var registryAliases = (rules.Shipped?.RegistryAliases ?? []).Concat(rules.Local?.RegistryAliases ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var folder in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (SamePath(folder, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
            {
                if (ValidUpdaterDirectory(app.RecordedUpdaterDirectory))
                    AddFolder(Path.Combine(folder, app.RecordedUpdaterDirectory!));
                foreach (var name in names) AddFolder(Path.Combine(folder, name + "-updater"));
            }
            scanned++;
            foreach (var name in names)
            {
                AddFolder(Path.Combine(folder, name));
            }
            foreach (var vendor in publishers)
                foreach (var name in vendorNames) AddFolder(Path.Combine(folder, vendor, name));
            foreach (var alias in folderAliases) AddFolder(Path.Combine(folder, alias), matchedRule: true);
            progress?.Report(new("Checking bounded application folders", scanned));
        }

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in !Environment.Is64BitOperatingSystem
                     ? new[] { RegistryView.Default } : new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                var prefix = hive == RegistryHive.CurrentUser ? "HKCU\\" : "HKLM\\";
                foreach (var name in names)
                    AddRegistry(root, "Software\\" + name);
                foreach (var vendor in publishers)
                    foreach (var name in vendorNames) AddRegistry(root, "Software\\" + vendor + "\\" + name);
                foreach (var alias in registryAliases) AddRegistry(root, "Software\\" + alias, matchedRule: true);
                // Another registry view can retain the original uninstall identity.
                if (app.RegistryKeyPath.StartsWith(prefix, PathComparison) && UninstallBroker.IsRegistrationPath(app.RegistryKeyPath))
                {
                    var relative = app.RegistryKeyPath[prefix.Length..];
                    const string redirected = @"SOFTWARE\WOW6432Node\";
                    if (hive == RegistryHive.LocalMachine && Environment.Is64BitOperatingSystem && relative.StartsWith(redirected, PathComparison))
                        relative = @"SOFTWARE\" + relative[redirected.Length..];
                    AddRegistry(root, relative, ResidualType.InstallationInfo);
                }
                if (executableName is not null && SafeSegment(executableName) && executableName.EndsWith(".exe", PathComparison))
                {
                    var relative = @"Software\Microsoft\Windows\CurrentVersion\App Paths\" + executableName;
                    using var key = root.OpenSubKey(relative);
                    if (RegisteredExecutableUnder(key?.GetValue("") as string, discoveryRoot))
                        Add(ResidualType.RegistryKey, ViewPath(relative),
                            "App Paths points to an executable in the former install location; review only.");
                }
                AddShellEvidence(root, prefix, view, names, executable, items, seen,
                    reason => progress?.Report(new("Checking shell registrations", scanned, UnavailableReason: reason)), ct);
                scanned++;
                progress?.Report(new("Checking 32-bit and 64-bit Registry views", scanned));

                void AddRegistry(RegistryKey baseKey, string relativePath, ResidualType type = ResidualType.RegistryKey, bool matchedRule = false)
                {
                    using var key = baseKey.OpenSubKey(relativePath);
                    if (key is null) return;
                    Add(type, ViewPath(relativePath),
                        type == ResidualType.InstallationInfo
                            ? "Recorded uninstall identity remains in this Registry view; verify the registration before acting."
                            : matchedRule ? "A product rule matched this Registry key; exclusive ownership has not been established."
                            : "Product-name path match in this Registry view; shared ownership is unverified.", protectedItem: type == ResidualType.InstallationInfo);
                }

                string ViewPath(string relativePath) => prefix + relativePath + (view switch
                {
                    RegistryView.Registry32 => " [32-bit]",
                    RegistryView.Registry64 => " [64-bit]",
                    _ => ""
                });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { progress?.Report(new("Checking 32-bit and 64-bit Registry views", scanned, UnavailableReason: ex.GetType().Name)); }
        }

        {
            AddServices();
            AddTasks();
            AddStartupEntries();
            AddShortcuts();
        }

        void AddFolder(string path, bool matchedRule = false)
        {
            try
            {
                if (seen.Contains(path) || (File.GetAttributes(path) & FileAttributes.Directory) == 0 ||
                    SamePath(path, app.InstallLocation) || !InstallationJournal.LocalPathWithoutLinks(path)) return;
                var proof = ReadFolderProof(path, app);
                Add(ResidualType.Directory, path,
                    proof.HasFlag(ResidualItem.FolderProof.ConfiguredCache) ? "The pre-uninstall updater configuration named this cache directory." :
                    proof.HasFlag(ResidualItem.FolderProof.ProductBinary) ? "A binary inside this folder matches both the registered product and publisher." :
                    proof.HasFlag(ResidualItem.FolderProof.RegisteredPaths) ? "Both registered executable paths identify this former program folder." :
                    matchedRule ? "A product rule matched this folder; exclusive ownership has not been established." :
                    "Product or publisher/name path match only; ownership and user data are unverified.",
                    confidence: proof != default ? ConfidenceLevel.Medium : ConfidenceLevel.Low,
                    protectedItem: ownership.Value is null, shared: ownership.Value?.Invoke(path) == true, proof: proof);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { progress?.Report(new("Checking bounded application folders", scanned, UnavailableReason: ex.GetType().Name)); }
        }

        void AddServices()
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
                if (services is null) return;
                var installRoot = discoveryRoot.TrimEnd('\\', '/');
                if (!Path.IsPathFullyQualified(installRoot) || IsReservedPath(installRoot)) return;
                var denied = false;
                var serviceNames = services.GetSubKeyNames();
                foreach (var name in serviceNames.Take(4096))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var service = services.OpenSubKey(name);
                        if (service is null) continue;
                        var matches = RegisteredExecutableUnder(service.GetValue("ImagePath") as string, installRoot);
                        if (!matches)
                        {
                            using var parameters = service.OpenSubKey("Parameters");
                            matches = ExecutableUnder((parameters?.GetValue("ServiceDll") as string)?.Trim().Trim('"'), installRoot);
                        }
                        if (matches)
                            Add(ResidualType.Service, @"HKLM\SYSTEM\CurrentControlSet\Services\" + name,
                                "Service image or DLL refers to the former install location; review only.", ConfidenceLevel.Medium);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { denied = true; }
                }
                progress?.Report(new("Checking service registrations", ++scanned,
                    UnavailableReason: serviceNames.Length > 4096 ? "Service scan limit reached." : denied ? "Some service registrations were inaccessible." : null));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            { progress?.Report(new("Checking service registrations", scanned, UnavailableReason: ex.GetType().Name)); }
        }

        void AddTasks()
        {
            ct.ThrowIfCancellationRequested();
            var taskRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "Tasks");
            try { if (!Directory.Exists(taskRoot) || !InstallationJournal.LocalPathWithoutLinks(taskRoot)) return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { progress?.Report(new("Checking scheduled-task actions", scanned, UnavailableReason: ex.GetType().Name)); return; }
            const int maxTasks = 768;
            if (Path.IsPathFullyQualified(discoveryRoot) && !IsReservedPath(discoveryRoot))
            {
                var scannedTasks = 0;
                var incomplete = false;
                try
                {
                    var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8,
                        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
                    foreach (var file in Directory.EnumerateFiles(taskRoot, "*", options))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (scannedTasks++ == maxTasks) { incomplete = true; break; }
                        try
                        {
                            if (!InstallationJournal.LocalPathWithoutLinks(file)) continue;
                            using var input = File.OpenRead(file);
                            if (input.Length > 65_536) { incomplete = true; continue; }
                            if (TaskTargetsFormerInstall(input, discoveryRoot))
                                Add(ResidualType.ScheduledTask, file, "Scheduled task runs a program from the former install location; review only.", ConfidenceLevel.Medium);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { incomplete = true; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
                if (incomplete) progress?.Report(new("Checking scheduled-task actions", ++scanned, UnavailableReason: "Some task actions could not be read within the scan limits."));
                else progress?.Report(new("Checking scheduled-task actions", ++scanned));
            }
            foreach (var name in names)
            {
                AddTask(Path.Combine(taskRoot, name));
                if (publisher.Length > 0) AddTask(Path.Combine(taskRoot, publisher, name));
            }
            if (publisher.Length > 0)
            {
                var vendorTasks = Path.Combine(taskRoot, publisher);
                try
                {
                    if (Directory.Exists(vendorTasks) && InstallationJournal.LocalPathWithoutLinks(vendorTasks))
                        foreach (var path in Directory.EnumerateFiles(vendorTasks, "*", SearchOption.TopDirectoryOnly).Take(256))
                            if (vendorNames.Any(name => Path.GetFileName(path).StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)))
                                AddTask(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { progress?.Report(new("Checking named scheduled tasks", scanned, UnavailableReason: ex.GetType().Name)); }
            }
            progress?.Report(new("Checking named scheduled tasks", ++scanned));
        }

        void AddStartupEntries()
        {
            if (!Path.IsPathFullyQualified(discoveryRoot) || IsReservedPath(discoveryRoot)) return;
            foreach (var (hive, view) in InstallationScope.RegistryViews(Environment.Is64BitOperatingSystem))
            foreach (var name in new[] { "Run", "RunOnce" })
            {
                ct.ThrowIfCancellationRequested();
                const string basePath = @"Software\Microsoft\Windows\CurrentVersion\";
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
                        view == 0 ? RegistryView.Default : view == 32 ? RegistryView.Registry32 : RegistryView.Registry64);
                    using var key = root.OpenSubKey(basePath + name);
                    if (key is null) continue;
                    var values = key.GetValueNames();
                    foreach (var value in values.Take(512))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (RegisteredExecutableUnder(key.GetValue(value) as string, discoveryRoot))
                            Add(ResidualType.RegistryValue, $@"{hive}\{basePath}{name}\{value}" + (view == 0 ? "" : $" [{view}-bit]"),
                                "Startup command refers to the former install location; review only.", ConfidenceLevel.Medium);
                    }
                    progress?.Report(new("Checking startup commands", ++scanned, UnavailableReason: values.Length > 512 ? "Startup scan limit reached." : null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                { progress?.Report(new("Checking startup commands", scanned, UnavailableReason: ex.GetType().Name)); }
            }
        }

        void AddTask(string path)
        {
            try
            {
                if (File.Exists(path) && InstallationJournal.LocalPathWithoutLinks(path))
                    Add(ResidualType.ScheduledTask, path,
                        "Scheduled-task name matches the product identity; its actions and ownership are unverified.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { progress?.Report(new("Checking named scheduled tasks", scanned, UnavailableReason: ex.GetType().Name)); }
        }

        void AddShortcuts()
        {
            var roots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
            };
            foreach (var profile in profiles)
            {
                roots.Add(Path.Combine(profile, "Desktop"));
                roots.Add(Path.Combine(profile, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs"));
            }
            foreach (var root in roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                ScanShortcutFolder(root);
                foreach (var name in names) ScanShortcutFolder(Path.Combine(root, name));
                if (publisher.Length > 0) ScanShortcutFolder(Path.Combine(root, publisher));
                progress?.Report(new("Checking desktop and Start menu shortcuts", ++scanned));
            }
        }

        void ScanShortcutFolder(string folder)
        {
            try
            {
                if (!Directory.Exists(folder) || !InstallationJournal.LocalPathWithoutLinks(folder)) return;
                var links = Directory.EnumerateFiles(folder, "*.lnk", SearchOption.TopDirectoryOnly).Take(513).ToArray();
                foreach (var link in links.Take(512))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0 || new FileInfo(link).Length > 1024 * 1024) continue;
                    var label = Path.GetFileNameWithoutExtension(link);
                    var nameMatches = names.Any(name => label.Equals(name, StringComparison.OrdinalIgnoreCase));
                    var target = ShellShortcutFile.ReadTarget(link);
                    var targetMatches = ExecutableUnder(target, discoveryRoot);
                    if (nameMatches || targetMatches)
                        Add(ResidualType.Shortcut, link, targetMatches
                            ? "Shortcut target refers to the recorded former install location; review before removal."
                            : "Shortcut name matches the product only; target and ownership are unverified.");
                }
                if (links.Length > 512) progress?.Report(new("Checking desktop and Start menu shortcuts", scanned,
                    UnavailableReason: "Shortcut scan limit reached."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { progress?.Report(new("Checking desktop and Start menu shortcuts", scanned, UnavailableReason: ex.GetType().Name)); }
        }
    }

    internal static bool TaskTargetsFormerInstall(Stream source, string root)
    {
        const string scheduler = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 65_536 });
        var task = System.Xml.Linq.XDocument.Load(reader).Root;
        var ns = (System.Xml.Linq.XNamespace)scheduler;
        if (task?.Name != ns + "Task") return false;
        return task.Elements(ns + "Actions").SelectMany(actions => actions.Elements(ns + "Exec"))
            .Select(exec => exec.Element(ns + "Command")?.Value).Any(command => command is not null &&
                ExecutableUnder(Environment.ExpandEnvironmentVariables(command.Trim().Trim('"')), root));
    }

    internal static bool RegisteredExecutableUnder(string? command, string root)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var expanded = Environment.ExpandEnvironmentVariables(command).Trim();
        if (expanded.StartsWith(@"\??\", StringComparison.Ordinal)) expanded = expanded[4..];
        var (executable, _) = RegisteredUninstallCommand.SplitCommand(expanded);
        return ExecutableUnder(executable, root);
    }

    private static bool ExecutableUnder(string? executable, string root)
    {
        if (executable is null || !Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(root) ||
            executable.StartsWith(@"\\", StringComparison.Ordinal) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try { return !IsReservedPath(root) && InstallationJournal.Within(executable, root); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static IEnumerable<string> AccessibleProfileRoots(Action<string> unavailable)
    {
        var current = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Directory.Exists(current)) yield return current;
        string[] profiles;
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            profiles = list?.GetSubKeyNames().Take(64).Select(sid =>
            {
                using var key = list.OpenSubKey(sid);
                return Environment.ExpandEnvironmentVariables(key?.GetValue("ProfileImagePath") as string ?? "");
            }).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { profiles = []; unavailable("ProfileList: " + ex.GetType().Name); }
        foreach (var profile in profiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(profile) || profile.StartsWith(@"\\", StringComparison.Ordinal) ||
                profile.Equals(current, StringComparison.OrdinalIgnoreCase)) continue;
            bool accessible;
            try { accessible = Directory.Exists(profile) && (File.GetAttributes(profile) & FileAttributes.ReparsePoint) == 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { accessible = false; unavailable(profile + ": " + ex.GetType().Name); }
            if (accessible) yield return profile;
        }
    }

    private static bool SafeSegment(string value) => value.Length >= 3 && value.Length <= 100 &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.EndsWith('.') && !value.EndsWith(' ');
}
