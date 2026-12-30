using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace WinUninstaller.Services;

internal sealed class InstallationTrace : IAsyncDisposable
{
    private const int MaximumEvents = 700;
    private readonly object _gate = new();
    private readonly InstallationProcessEvidence _tree = new();
    private readonly List<InstallationChange> _changes = [];
    private readonly Dictionary<(string Path, int View, int Pid, DateTimeOffset? Start, string Operation, string? Value), int> _changeIndex = [];
    private readonly Dictionary<ulong, InstallationChange> _pendingWrites = [];
    private readonly Dictionary<ulong, (string Path, int View)> _registryKeys = [];
    private readonly HashSet<(string Path, int View)> _otherWriters = [];
    private readonly HashSet<string> _issues = new(StringComparer.Ordinal);
    private readonly string _fileRootPrefix;
    private readonly string[] _startupPrefixes;
    private readonly string _registryScope;
    private readonly string? _sid;
    private readonly bool _detectInstallers;
    private TraceEventSession? _session;
    private Task? _reader;
    private bool _stopping;
    private bool _captureIncomplete;
    private bool _captureDrained;
    private bool _rootLifetimeVerified;
    private long _changeRevision;

    internal InstallationTrace(string root, string registryScope, bool detectInstallers = false)
    {
        _fileRootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        _startupPrefixes = new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup }
            .Select(Environment.GetFolderPath).Where(path => path.Length > 0)
            .Select(path => Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar).ToArray();
        _registryScope = registryScope;
        _detectInstallers = detectInstallers;
        using var identity = WindowsIdentity.GetCurrent();
        _sid = identity.User?.Value;
    }

    internal bool IsTracing { get; private set; }
    internal bool HasActiveChildren { get { lock (_gate) return _tree.HasActiveChildren; } }
    internal bool HasActiveProcesses { get { lock (_gate) return _tree.HasActiveProcesses; } }

    internal (long Changes, int Issues, int Processes, int Exits) Counts()
    {
        lock (_gate) return (_changeRevision, _issues.Count + (_tree.Truncated ? 1 : 0), _tree.Count, _tree.ExitedCount);
    }

    internal void Start()
    {
        try
        {
            _session = new TraceEventSession("Uninstaller77.Installation." + Guid.NewGuid().ToString("N"),
                TraceEventSessionOptions.Create | TraceEventSessionOptions.NoRestartOnCreate);
            var flags = KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread |
                KernelTraceEventParser.Keywords.DiskFileIO | KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit |
                KernelTraceEventParser.Keywords.Registry;
            _session.EnableKernelProvider(flags);
            var source = _session.Source;
            var kernel = new KernelTraceEventParser(source, KernelTraceEventParser.ParserTrackingOptions.ThreadToProcess |
                KernelTraceEventParser.ParserTrackingOptions.FileNameToObject | KernelTraceEventParser.ParserTrackingOptions.VolumeMapping);
            kernel.ProcessStart += item =>
            {
                var image = item.ImageFileName;
                var at = At(item);
                var detected = _detectInstallers && image.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
                    InstallationActivity.IsNewMsiLaunch(image, item.CommandLine) && InstallationActivity.ConfirmWindowsInstallerProcess(item.ProcessID, at);
                var detectedExe = _detectInstallers && !detected && InstallationActivity.IsExeInstallerCandidate(image) &&
                    InstallationActivity.ConfirmExeInstaller(item.ProcessID, at, image, item.CommandLine);
                lock (_gate) _tree.Started(item.ProcessID, item.ParentID, Bound(image), at, item.UniqueProcessKey, detected, detectedExe);
            };
            kernel.ProcessStop += item =>
            {
                lock (_gate) _tree.Stopped(item.ProcessID, At(item), item.UniqueProcessKey);
            };
            kernel.FileIOWrite += item => FileOperation(item, item.IrpPtr, item.FileName, "Written");
            kernel.FileIOCreate += item => InvalidateRequest(item.IrpPtr);
            kernel.FileIORead += item => InvalidateRequest(item.IrpPtr);
            kernel.FileIOSetInfo += item => FileOperation(item, item.IrpPtr, item.FileName, "MetadataChanged");
            kernel.FileIODelete += item => FileOperation(item, item.IrpPtr, item.FileName, "DeleteRequested");
            kernel.FileIORename += item => FileOperation(item, item.IrpPtr, item.FileName, "Renamed");
            kernel.FileIOOperationEnd += CompleteWrite;
            kernel.RegistryCreate += item => RegistryOperation(item, "KeyCreateOrOpen");
            kernel.RegistryDelete += item => RegistryOperation(item, "Deleted");
            kernel.RegistrySetValue += item => RegistryOperation(item, "ValueSet");
            kernel.RegistryDeleteValue += item => RegistryOperation(item, "ValueDeleted");
            kernel.RegistryOpen += RememberRegistryKey;
            kernel.RegistryKCBCreate += RememberRegistryKey;
            kernel.RegistryKCBRundownBegin += RememberRegistryKey;
            kernel.RegistryKCBDelete += item => { lock (_gate) _registryKeys.Remove(item.KeyHandle); };

            _reader = Task.Factory.StartNew(() =>
            {
                try { source.Process(); }
                catch (Exception ex) when (IsTraceFailure(ex))
                { Warn("ETW event capture stopped: " + ex.Message, captureIncomplete: true); }
                finally
                {
                    lock (_gate)
                    {
                        if (!_stopping) Warn("The ETW stream ended before recording finished.", captureIncomplete: true);
                        if (source.EventsLost > 0) Warn("Windows reported dropped ETW events.", captureIncomplete: true);
                    }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            IsTracing = true;
        }
        catch (Exception ex) when (IsTraceFailure(ex))
        {
            Warn("Windows kernel ETW is unavailable. Run Uninstaller 77 as administrator for process-level evidence. " + ex.Message, captureIncomplete: true);
            DisposeSession(_session);
            _session = null;
        }
    }

    internal void ObserveRoot(Process process, string image, bool suspended)
    {
        DateTimeOffset at;
        var lifetimeVerified = true;
        try { at = process.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            at = DateTimeOffset.UtcNow;
            suspended = false;
            lifetimeVerified = false;
            Warn("The launch process creation time could not be verified.");
        }
        lock (_gate)
        {
            _rootLifetimeVerified = lifetimeVerified;
            _tree.Root(process.Id, suspended ? Environment.ProcessId : null, Bound(image), at, suspended, lifetimeVerified);
        }
    }

    internal void ObserveRootExit(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                lock (_gate) _tree.Stopped(process.Id, process.ExitTime.ToUniversalTime());
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { Warn("The installer exit time could not be read."); }
    }

    internal (InstallationChange[] Changes, InstallationProcess[] Processes, string[] Issues) Read()
    {
        lock (_gate)
        {
            var processes = _tree.Processes;
            var incomplete = _captureIncomplete || _tree.Truncated;
            return (incomplete ? _changes.Select(item => item with { Confidence = "Low" }).ToArray() : _changes.ToArray(),
                incomplete ? processes.Select(item => item.Role == "Child" ? item with { Confidence = "Low" } : item).ToArray() : processes,
                _tree.Truncated ? [.. _issues, "The process tree recording limit was reached."] : _issues.ToArray());
        }
    }

    internal (InstallationChange[] Changes, HashSet<(string Path, int View)> Conflicts) Corroboration()
    {
        lock (_gate) return (CanCorroborate(_captureDrained, _captureIncomplete, _tree.Truncated) && _rootLifetimeVerified
            ? _changes.ToArray() : [], new(_otherWriters));
    }

    private void FileOperation(TraceEvent item, ulong request, string path, string operation)
    {
        lock (_gate)
        {
            // Every new request invalidates the previous use of its kernel address.
            _pendingWrites.Remove(request);
            var (fullPath, startup) = ScopedFilePath(path);
            if (path.Length > 0 && fullPath is null) return;
            var at = At(item);
            var actor = _tree.Attributed(item.ProcessID, at);
            if (startup && actor is null) return;
            if (fullPath is null)
            {
                if (actor is not null) Warn("Some installer file events had no resolvable path.", captureIncomplete: true);
                return;
            }
            if (request == 0 || _pendingWrites.Count >= MaximumEvents)
            { Warn("Some file requests could not be matched to an ETW completion.", captureIncomplete: true); return; }
            _pendingWrites[request] = new("FileEvent", operation, fullPath, at, "During", "ProcessObserved",
                Confidence: actor?.Confidence ?? "Low", Evidence: "EtwFileOperation", ProcessId: actor?.Pid,
                ProcessStartedAt: actor?.StartedAt, Artifact: startup ? "Startup" :
                    fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "LibraryFile" : null);
        }
    }

    private void InvalidateRequest(ulong request)
    {
        lock (_gate) _pendingWrites.Remove(request);
    }

    private (string? FullPath, bool Startup) ScopedFilePath(string path)
    {
        if (path.Length is 0 or > 640) return default;
        var startup = false;
        if (!path.StartsWith(_fileRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!_startupPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return default;
            startup = true;
        }
        try
        {
            var fullPath = Path.GetFullPath(path);
            return (startup ? _startupPrefixes.Any(prefix => fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) :
                fullPath.StartsWith(_fileRootPrefix, StringComparison.OrdinalIgnoreCase)) ? (fullPath, startup) : default;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return default; }
    }

    private void CompleteWrite(FileIOOpEndTraceData item)
    {
        lock (_gate)
        {
            if (_pendingWrites.Remove(item.IrpPtr, out var write) && item.NtStatus == 0 && At(item) >= write.At)
                Track(write with { OperationCompletedAt = At(item) });
        }
    }

    private void RegistryOperation(RegistryTraceData item, string operation)
    {
        lock (_gate)
        {
            var key = item.KeyName;
            if (operation == "KeyCreateOrOpen") RememberRegistryKey(item);
            var at = At(item);
            var actor = _tree.Attributed(item.ProcessID, at);
            var scope = NormalizeRegistry(key, _sid, Environment.Is64BitOperatingSystem);
            if (scope is null && key.Length == 0 && _registryKeys.TryGetValue(item.KeyHandle, out var known))
                scope = known;
            if (scope is not { } resolved)
            {
                if (actor is not null && key.Length == 0) Warn("Some installer Registry events had no resolvable key.", captureIncomplete: true);
                return;
            }
            if (resolved.Path.Length > 640) return;
            var artifact = actor is null ? null : InstallationActivity.RegistryArtifact(resolved.Path);
            if (!IsRegistryInScope(resolved.Path) && artifact is null) return;
            // The classic Registry provider puts the NTSTATUS at offset 8 starting at event version 2.
            var payload = item.EventData();
            if (item.Version < 2 || payload.Length < 12 || BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(8)) != 0) return;
            Track(new("RegistryEvent", operation, resolved.Path, at, "During", "ProcessObserved", View: resolved.View,
                Confidence: actor?.Confidence ?? "Low", Evidence: "EtwRegistryOperation", ProcessId: actor?.Pid, ProcessStartedAt: actor?.StartedAt,
                ValueName: operation is "ValueSet" or "ValueDeleted" ? Bound(item.ValueName) : null, Artifact: artifact));
        }
    }

    private void RememberRegistryKey(RegistryTraceData item)
    {
        if (item.KeyHandle == 0 || item.KeyName.Length == 0) return;
        lock (_gate)
        {
            _registryKeys.Remove(item.KeyHandle);
            if (NormalizeRegistry(item.KeyName, _sid, Environment.Is64BitOperatingSystem) is not { } scope ||
                scope.Path.Length > 640 || !IsRegistryInScope(scope.Path) &&
                (InstallationActivity.RegistryArtifact(scope.Path) is null || _tree.Attributed(item.ProcessID, At(item)) is null)) return;
            if (_registryKeys.Count < MaximumEvents) _registryKeys[item.KeyHandle] = scope;
            else Warn("The Registry path correlation limit was reached.", captureIncomplete: true);
        }
    }

    private bool IsRegistryInScope(string path) => path.Length <= 640 && InstallationScope.IsRegistryPathInScope(path, _registryScope);

    internal static (string Path, int View)? NormalizeRegistry(string native, string? sid, bool is64Bit)
    {
        const string machine = @"\REGISTRY\MACHINE\";
        const string redirected = @"SOFTWARE\WOW6432Node\";
        if (native.StartsWith(machine, StringComparison.OrdinalIgnoreCase))
        {
            var key = native[machine.Length..];
            const string classes32 = @"SOFTWARE\CLASSES\WOW6432Node\";
            if (is64Bit && key.StartsWith(classes32, StringComparison.OrdinalIgnoreCase))
                return (@"HKLM\SOFTWARE\Classes\" + key[classes32.Length..], 32);
            return is64Bit && key.StartsWith(redirected, StringComparison.OrdinalIgnoreCase)
                ? (@"HKLM\SOFTWARE\" + key[redirected.Length..], 32)
                : (@"HKLM\" + key, is64Bit ? 64 : 32);
        }
        var user = $@"\REGISTRY\USER\{sid}\";
        var classes = $@"\REGISTRY\USER\{sid}_Classes\";
        if (!string.IsNullOrEmpty(sid) && native.StartsWith(classes, StringComparison.OrdinalIgnoreCase))
        {
            var key = native[classes.Length..];
            const string wow = @"WOW6432Node\";
            return is64Bit && key.StartsWith(wow, StringComparison.OrdinalIgnoreCase)
                ? (@"HKCU\SOFTWARE\Classes\" + key[wow.Length..], 32) : (@"HKCU\SOFTWARE\Classes\" + key, 0);
        }
        return !string.IsNullOrEmpty(sid) && native.StartsWith(user, StringComparison.OrdinalIgnoreCase)
            ? (@"HKCU\" + native[user.Length..], 0) : null;
    }

    private void Track(InstallationChange change)
    {
        if (change.ProcessId is not int pid)
        {
            var key = (change.Path.ToUpperInvariant(), change.View);
            if (_otherWriters.Count < 2 * MaximumEvents || _otherWriters.Contains(key))
            {
                if (_otherWriters.Add(key)) _issues.Add("Independent activity was observed inside the selected scope.");
            }
            else Warn("The independent activity correlation limit was reached.", captureIncomplete: true);
            return;
        }
        var identity = (change.Path.ToUpperInvariant(), change.View, pid, change.ProcessStartedAt, change.Change, change.ValueName);
        if (_changeIndex.TryGetValue(identity, out var existing))
        {
            if (change.At >= _changes[existing].At) { _changes[existing] = change; _changeRevision++; }
        }
        else if (_changes.Count < MaximumEvents)
        {
            _changeIndex.Add(identity, _changes.Count);
            _changes.Add(change);
            _changeRevision++;
        }
        else Warn("The ETW event recording limit was reached.", captureIncomplete: true);
    }

    private void Warn(string message, bool captureIncomplete = false)
    {
        lock (_gate)
        {
            _captureIncomplete |= captureIncomplete;
            _issues.Add(Bound(message));
        }
    }
    private static string Bound(string value) => value.Length <= 350 ? value : value[..350];
    private static DateTimeOffset At(TraceEvent item) => item.TimeStamp.ToUniversalTime();

    internal static bool CanCorroborate(bool drained, bool incomplete, bool truncated) => drained && !incomplete && !truncated;

    private static bool IsTraceFailure(Exception ex) => ex is Win32Exception or COMException or InvalidOperationException or
        UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException or IOException or TimeoutException;

    private void DisposeSession(TraceEventSession? session)
    {
        try { session?.Dispose(); }
        catch (Exception ex) when (IsTraceFailure(ex)) { Warn("The ETW session did not stop cleanly.", captureIncomplete: true); }
    }

    public async ValueTask DisposeAsync()
    {
        TraceEventSession session;
        lock (_gate)
        {
            if (_session is not { } active) return;
            session = active;
            _stopping = true;
            _session = null;
        }
        try
        {
            if (!session.Stop(noThrow: true)) Warn("The ETW session did not stop cleanly.", captureIncomplete: true);
            if (_reader is not null)
            {
                await _reader.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                lock (_gate) _captureDrained = true;
            }
        }
        catch (Exception ex) when (IsTraceFailure(ex))
        { Warn("The final ETW buffer could not be collected: " + ex.Message, captureIncomplete: true); }
        finally { DisposeSession(session); }
        lock (_gate)
        {
            if (_pendingWrites.Count > 0) Warn("Some file requests had no matching completion event.", captureIncomplete: true);
            _pendingWrites.Clear();
        }
    }
}
