using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed record EmulatorCommandEvidence(string ActionId, string InstallationId, ExecutionValuesInterpreterImage Image,
    string[] Arguments, int? ExitCode, bool Natural, OwnedTargetInventory Stopped, byte[] StandardOutput, byte[] StandardError);

[SupportedOSPlatform("windows")]
internal sealed class EmulatorInventoryScope : IEmulatorInventory, IAsyncDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ResourceOperationLease _resource;
    private readonly Action _authorize;
    private readonly string[] _roots;
    private readonly BlueStacksDesktopInstallation? _desktop;
    private readonly EmulatorSourceLease _source = new();
    private readonly Dictionary<string, (EmulatorInstallation Value, ExecutionValuesInterpreterImage Control)> _installations = [];
    private readonly List<EmulatorCommandEvidence> _evidence = [];
    private readonly Dictionary<string, EmulatorLayout> _layouts = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _disposeGate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TimeSpan _timeout;
    private readonly string? _vendor;
    private readonly HashSet<string> _installationCandidates;
    private readonly Func<EmulatorLayout, string, string, bool>? _verifyFixture;
    private int _closing, _commands;
    private Task? _disposal;

    private EmulatorInventoryScope(RuntimeInstance instance, InstanceLease lease, ResourceOperationLease resource,
        string[] roots, Action authorize, TimeSpan timeout, BlueStacksDesktopInstallation? desktop, string? vendor,
        HashSet<string> installationCandidates, Func<EmulatorLayout, string, string, bool>? verifyFixture)
    {
        _instance = instance; _lease = lease; _resource = resource; _roots = roots; _authorize = authorize; _timeout = timeout; _desktop = desktop; _vendor = vendor;
        _installationCandidates = installationCandidates; _verifyFixture = verifyFixture;
        try { foreach (var root in roots) _source.HoldRoot(root); }
        catch { _source.Dispose(); resource.Dispose(); throw; }
    }

    internal static EmulatorInventoryScope Prepare(RuntimeInstance instance, InstanceLease lease, ResourceLeaseManager resources,
        IReadOnlyList<string> selectedRoots, Action authorize, TimeSpan timeout, BlueStacksDesktopInstallation? desktop, string? vendor,
        IEnumerable<string>? installationCandidates = null, Func<EmulatorLayout, string, string, bool>? verifyFixture = null)
    {
        lease.VerifyHeld(instance); authorize();
        if (selectedRoots.Count is < 1 or > 32 || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentException("emulator_inventory_scope_invalid");
        var roots = selectedRoots.Select(PhysicalPathPolicy.NormalizeWithoutLinks).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Any(path => !Directory.Exists(path) || Path.GetDirectoryName(path) is null)) throw new IOException("emulator_inventory_root_invalid");
        var claims = PhysicalResourceAdmission.Merge(roots.SelectMany(path => PhysicalResourceAdmission.Read(path, ResourceClaimMode.Reference, false)));
        var resource = resources.TryAcquire(Guid.NewGuid(), claims).Lease ?? throw new IOException("emulator_inventory_resources_unavailable");
        var candidates = new HashSet<string>(installationCandidates ?? [], StringComparer.OrdinalIgnoreCase);
        return new(instance, lease, resource, roots, authorize, timeout, desktop, vendor, candidates, verifyFixture);
    }

    public async ValueTask<IReadOnlyList<EmulatorInstallation>> DiscoverAsync(EmulatorLayout layout, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            RequireCurrent(); RequireLayout(layout);
            if (_vendor is not null && !StringComparer.OrdinalIgnoreCase.Equals(_vendor, layout.Vendor)) return [];
            layout = layout with { ControlPaths = layout.ControlPaths.ToArray(), AdbPaths = layout.AdbPaths.ToArray(),
                ConfigPaths = layout.ConfigPaths.ToArray(), SharedDataPaths = layout.SharedDataPaths.ToArray(),
                EnumerationArguments = layout.EnumerationArguments.ToArray(), ConfigurationExtensions = layout.ConfigurationExtensions.ToArray(),
                ControlParentDirectories = layout.ControlParentDirectories.ToArray() };
            var found = new Dictionary<string, EmulatorInstallation>(StringComparer.Ordinal);
            foreach (var root in _roots)
                foreach (var relative in layout.ControlPaths)
                {
                    lifetime.Token.ThrowIfCancellationRequested(); var path = Resolve(root, relative);
                    if (!File.Exists(path)) continue;
                    var installRoot = Path.GetDirectoryName(path)!;
                    if (layout.ControlParentDirectories.Contains(Path.GetFileName(installRoot), StringComparer.OrdinalIgnoreCase) &&
                        Path.GetDirectoryName(installRoot) is { } parent && _roots.Any(root => Within(root, parent))) installRoot = parent;
                    if (!(_verifyFixture?.Invoke(layout, installRoot, path) ??
                          (_installationCandidates.Contains(installRoot) &&
                           EmulatorVendorInstallation.OwnsControl(layout.Vendor, installRoot, path, _source, _desktop)))) continue;
                    var desktop = layout.Vendor.Equals(BlueStacksDesktopInstallation.Vendor, StringComparison.OrdinalIgnoreCase);
                    var physical = _source.HoldRoot(installRoot);
                    var id = "install:" + EmulatorSourceLease.Hash(layout.Vendor + "\n" + physical + "\n" +
                        EmulatorSourceLease.Identity(PhysicalObjectIdentity.Read(path)));
                    if (!_installations.TryGetValue(id, out var captured))
                        captured = CaptureInstallation(id, layout, path, installRoot, physical, desktop);
                    found[id] = Copy(captured.Value);
                }
            (EmulatorInstallation Value, ExecutionValuesInterpreterImage Control) CaptureInstallation(string id, EmulatorLayout layout,
                string path, string installRoot, string physical, bool desktop)
            {
                if (_installations.Count >= 128) throw new EmulatorException("emulator_installation_limit");
                var control = _source.Tool(path);
                var adb = layout.AdbPaths.Select(item => Resolve(installRoot, item)).Where(item => File.Exists(item) &&
                    (_verifyFixture is not null || EmulatorVendorInstallation.OwnsAdb(layout.Vendor, installRoot, item, _source)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (adb.Length > 1) throw new EmulatorException("emulator_bundled_adb_ambiguous");
                var configs = desktop
                    ? _roots.Contains(_desktop!.EngineRoot, StringComparer.OrdinalIgnoreCase) &&
                      _roots.Contains(_desktop.GuestRoot, StringComparer.OrdinalIgnoreCase) ? _desktop.Guests(_source) : []
                    : CaptureConfigs(layout, installRoot);
                var captured = (Value: new EmulatorInstallation(id, layout.Vendor, installRoot, physical, control.Value,
                    adb.Length == 0 ? null : _source.Tool(adb[0]).Value, configs), Control: control.Image);
                _installations.Add(id, captured);
                _layouts.Add(id, layout);
                return captured;
            }

            RequireCurrent(); return found.Values.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
        }
        finally { _gate.Release(); }
    }

    public ValueTask<EmulatorCommandResult> EnumerateAsync(EmulatorInstallation installation, EmulatorCommand command, CancellationToken cancellationToken) =>
        RunEnumerationAsync(installation, command, false, cancellationToken);

    internal ValueTask<EmulatorCommandResult> ReadMuMuInstanceAsync(EmulatorInstallation installation, int index, CancellationToken cancellation) =>
        RunEnumerationAsync(installation, new(installation.Control.Id, MuMuInfoParser.InstanceArguments(index)), true, cancellation);

    private async ValueTask<EmulatorCommandResult> RunEnumerationAsync(EmulatorInstallation installation, EmulatorCommand command,
        bool readMuMuInstance, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            RequireCurrent();
            if (!_installations.TryGetValue(installation.Id, out var captured) || !Same(installation, captured.Value) || command.Detached ||
                command.ToolId != captured.Value.Control.Id || (readMuMuInstance
                    ? captured.Value.Vendor != EmulatorVendorInstallation.MuMuVendor
                    : _layouts[installation.Id].EnumerationArguments.Count == 0 ||
                      !command.Arguments.SequenceEqual(_layouts[installation.Id].EnumerationArguments, StringComparer.Ordinal)))
                throw new EmulatorException("emulator_enumeration_unbound");
            if (++_commands > 128) throw new EmulatorException("emulator_command_limit");
            var remaining = _timeout - _clock.Elapsed; if (remaining <= TimeSpan.Zero) throw new EmulatorException("emulator_inventory_timeout");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); deadline.CancelAfter(remaining);
            var action = Guid.NewGuid().ToString("D");
            try
            {
                var result = await OwnedCaptureCommand.RunAsync(captured.Control, command.Arguments.ToArray(), _instance.InstanceId,
                    _resource.OperationId, 1024 * 1024, 2 * 1024 * 1024, 5000, (_, _) => RequireCurrent(), deadline.Token).ConfigureAwait(false);
                RequireCurrent(); _evidence.Add(new(action, installation.Id, captured.Control, command.Arguments.ToArray(), result.ExitCode,
                    result.Natural, result.Stopped, result.StandardOutput, result.StandardError));
                int? codePage = installation.Vendor.Equals("LdPlayer", StringComparison.OrdinalIgnoreCase) &&
                    command.Arguments.SequenceEqual(["list2"], StringComparer.Ordinal) &&
                    Path.GetFileName(captured.Value.Control.Path).Equals("ldconsole.exe", StringComparison.OrdinalIgnoreCase) ? 936 : null;
                return new(result.Natural ? "completed" : "incomplete", result.ExitCode,
                    Decode(result.StandardOutput, codePage), Decode(result.StandardError, codePage), action);
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { return new("timeout", null, "", "", action); }
        }
        finally { _gate.Release(); }
    }

    internal IReadOnlyList<EmulatorCommandEvidence> ReadEvidence()
    {
        if (!_gate.Wait(0)) throw new IOException("emulator_inventory_operation_pending");
        try { RequireCurrent(); return _evidence.ToArray(); }
        finally { _gate.Release(); }
    }

    internal string InstanceDirectory(EmulatorTarget target, EmulatorTargetDescription description)
    {
        RequireCurrent();
        if (!_installations.TryGetValue(target.Installation.Id, out var captured) || !Same(target.Installation, captured.Value))
            throw new EmulatorException("emulator_installation_unbound");
        var candidates = new List<string>();
        if (description.Locations.Count > 32) throw new EmulatorException("emulator_instance_location_limit");
        foreach (var location in description.Locations)
        {
            var root = target.Installation.RootPath;
            if (location.ConfigurationId is { } id)
            {
                var config = target.Installation.Configurations.SingleOrDefault(value => value.Id == id && target.Instance.ConfigIds.Contains(id))
                    ?? throw new EmulatorException("emulator_config_unbound");
                root = Path.GetDirectoryName(_source.ConfigPath(config))!;
            }
            candidates.Add(location.RelativePath == "." ? root : Resolve(root, location.RelativePath));
        }
        var found = candidates.Where(Directory.Exists).Select(PhysicalPathPolicy.NormalizeWithoutLinks)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (found.Length != 1) throw new EmulatorException("emulator_instance_directory_unavailable");
        return found[0];
    }

    private EmulatorConfig[] CaptureConfigs(EmulatorLayout layout, string installRoot)
    {
        var paths = layout.ConfigPaths.Select(relative => (Path: Resolve(installRoot, relative), Relative: relative)).ToList();
        for (var index = 0; index < _roots.Length; index++)
            foreach (var relative in layout.SharedDataPaths) paths.Add((Resolve(_roots[index], relative), "external/" + index + "/" + relative));
        var configs = new Dictionary<string, EmulatorConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, relative) in paths)
        {
            if (File.Exists(path)) configs.TryAdd(path, _source.Config(path, relative));
            else if (Directory.Exists(path))
            {
                var files = layout.InstanceConfigurationPath is { } configPath ? InstanceConfigs(path, configPath) :
                    _source.ConfigFiles(path, layout.ConfigurationExtensions);
                foreach (var file in files) configs.TryAdd(file,
                    _source.Config(file, relative.TrimEnd('/') + "/" + Path.GetRelativePath(path, file).Replace('\\', '/')));
            }
        }
        return configs.Values.OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static string[] InstanceConfigs(string root, string relative)
    {
        var children = Directory.EnumerateDirectories(root).Take(4097).ToArray();
        if (children.Length > 4096) throw new EmulatorException("emulator_config_count_limit");
        return children.Select(path => Resolve(PhysicalPathPolicy.NormalizeWithoutLinks(path), relative)).Where(File.Exists).ToArray();
    }

    private static string Resolve(string root, string relative)
    {
        if (relative.Length is < 1 or > 512 || relative.Any(value => char.IsControl(value) || value is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') ||
            relative.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part[^1] is ' ' or '.')) throw new EmulatorException("emulator_inventory_path_invalid");
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new EmulatorException("emulator_inventory_path_invalid");
        return File.Exists(path) || Directory.Exists(path) ? PhysicalPathPolicy.NormalizeWithoutLinks(path) : path;
    }
    private static bool Within(string root, string path) => root.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void RequireLayout(EmulatorLayout layout)
    {
        if (layout.Vendor is not { Length: >= 1 and <= 80 } || !char.IsAsciiLetter(layout.Vendor[0]) ||
            layout.Vendor.Any(value => !char.IsAsciiLetterOrDigit(value) && value is not ('-' or '.')) ||
            layout.ControlPaths.Count is < 1 or > 16 || layout.AdbPaths.Count > 16 ||
            layout.ConfigPaths.Count > 16 || layout.SharedDataPaths.Count > 16 || layout.EnumerationArguments.Count > 8 ||
            layout.EnumerationArguments.Any(value => value.Length is < 1 or > 512 || value.Any(char.IsControl)) ||
            layout.ConfigurationExtensions.Count > 16 || layout.ConfigurationExtensions.Any(value => value.Length is < 2 or > 16 ||
                value[0] != '.' || value[1..].Any(character => !char.IsAsciiLetterOrDigit(character))) ||
            layout.ControlParentDirectories.Count > 16 || layout.ControlParentDirectories.Any(value => value.Length is < 1 or > 64 ||
                value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))) throw new EmulatorException("emulator_layout_invalid");
    }
    private static bool Same(EmulatorInstallation value, EmulatorInstallation expected) => value.Id == expected.Id && value.Vendor == expected.Vendor &&
        value.RootPath == expected.RootPath && value.RootPhysicalId == expected.RootPhysicalId && value.Control == expected.Control && value.Adb == expected.Adb &&
        value.Configurations.Count == expected.Configurations.Count && value.Configurations.Zip(expected.Configurations).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.PhysicalId == pair.Second.PhysicalId && pair.First.RelativePath == pair.Second.RelativePath &&
            pair.First.Sha256 == pair.Second.Sha256 && pair.First.Revision == pair.Second.Revision && pair.First.Bytes.Span.SequenceEqual(pair.Second.Bytes.Span));
    private static EmulatorInstallation Copy(EmulatorInstallation value) => value with
        { Configurations = value.Configurations.Select(config => config with { Bytes = config.Bytes.ToArray() }).ToArray() };
    internal static string Decode(byte[] bytes, int? codePage)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff'); }
        catch (DecoderFallbackException)
        {
            var encoding = codePage is { } value ? LegacyEncoding(value) : null;
            if (encoding is not null)
                try { return encoding.GetString(bytes); }
                catch (DecoderFallbackException) { }
            throw new EmulatorException("emulator_cli_encoding_invalid");
        }
    }
    private static Encoding? LegacyEncoding(int codePage) => codePage is > 0 and <= 65535
        ? CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) : null;
    private void RequireCurrent()
    {
        if (Volatile.Read(ref _closing) != 0) throw new ObjectDisposedException(nameof(EmulatorInventoryScope));
        _stopping.Token.ThrowIfCancellationRequested(); _lease.VerifyHeld(_instance); _authorize(); _source.RequireCurrent();
    }
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new(_disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _stopping.Cancel(); await _gate.WaitAsync().ConfigureAwait(false);
        try { _source.Dispose(); _resource.Dispose(); }
        finally { _gate.Release(); _stopping.Dispose(); }
    }
}
