using System.IO;

namespace WinUninstaller.Services;

// A PID identifies a process only within its observed lifetime.
internal sealed class InstallationProcessEvidence
{
    private const int Limit = 128;
    private readonly List<InstallationProcess> _processes = [];
    private readonly Dictionary<int, int> _active = [];
    private readonly Dictionary<int, ulong> _kernelKeys = [];
    internal bool Truncated { get; private set; }
    internal InstallationProcess[] Processes => _processes.ToArray();
    internal int Count => _processes.Count;
    internal int ExitedCount { get; private set; }
    internal bool HasActiveChildren => _active.Values.Any(index => _processes[index].Role == "Child");
    internal bool HasActiveProcesses => _active.Count > 0;

    internal void Root(int pid, int? parentPid, string image, DateTimeOffset at, bool suspended, bool lifetimeVerified = true)
    {
        if (pid <= 0) return;
        if (_active.TryGetValue(pid, out var prior))
        {
            var previous = _processes[prior];
            if (SameImage(previous.Image, image) && (at - previous.StartedAt).Duration() < TimeSpan.FromMilliseconds(20)) return;
            if (at < previous.StartedAt) return;
            Forget(pid);
        }
        Add(new(pid, parentPid, image, at, null, "Installer", suspended ? "SuspendedLaunch" : "ShellLaunch",
            lifetimeVerified ? (suspended ? "High" : "Medium") : "Low"));
    }

    internal void Started(int pid, int parent, string image, DateTimeOffset at, ulong kernelKey, bool detectedInstaller = false,
        bool detectedExe = false)
    {
        if (pid <= 0 || pid == parent) return;
        // Bind an explicit launch at most once. A different kernel key is a different lifetime.
        if (_active.TryGetValue(pid, out var prior))
        {
            var previous = _processes[prior];
            var known = _kernelKeys.GetValueOrDefault(pid);
            if (known != 0 && known == kernelKey) return;
            if (!_kernelKeys.ContainsKey(pid) && previous.Evidence is "SuspendedLaunch" or "ShellLaunch" &&
                (previous.ParentPid is null || previous.ParentPid == parent) &&
                (at - previous.StartedAt).Duration() < TimeSpan.FromMilliseconds(20) &&
                SameImage(previous.Image, image))
            {
                _kernelKeys[pid] = kernelKey;
                return;
            }
            if (at < previous.StartedAt) return;
            Forget(pid);
        }
        if (_active.TryGetValue(parent, out var parentIndex) && at >= _processes[parentIndex].StartedAt)
            Add(new(pid, parent, image, at, null, "Child", "EtwProcessStart", _processes[parentIndex].Confidence));
        else if (detectedInstaller || detectedExe)
            Add(new(pid, parent, image, at, null, "Installer", detectedExe ? "DetectedExeLaunch" : "DetectedMsiLaunch", "Medium"));
        if (_active.ContainsKey(pid)) _kernelKeys[pid] = kernelKey;
    }

    internal InstallationProcess? Attributed(int pid, DateTimeOffset at) =>
        _active.TryGetValue(pid, out var index) && at >= _processes[index].StartedAt ? _processes[index] : null;

    internal void Stopped(int pid, DateTimeOffset at, ulong kernelKey = 0)
    {
        if (Attributed(pid, at) is not { } process) return;
        if (kernelKey != 0 && _kernelKeys.TryGetValue(pid, out var known) && known != 0 && known != kernelKey) return;
        _processes[_active[pid]] = process with { ExitedAt = at };
        ExitedCount++;
        Forget(pid);
    }

    private void Forget(int pid) { _active.Remove(pid); _kernelKeys.Remove(pid); }

    private static bool SameImage(string left, string right) =>
        (Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right) ? left.Equals(right, StringComparison.OrdinalIgnoreCase) :
            Path.GetFileName(left).Equals(Path.GetFileName(right), StringComparison.OrdinalIgnoreCase));

    private void Add(InstallationProcess process)
    {
        if (_processes.Count == Limit) { Truncated = true; return; }
        _active[process.Pid] = _processes.Count;
        _processes.Add(process);
    }
}
