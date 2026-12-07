using NexusPipeline.Platform.Installation;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class MaintenanceBinaryFixture : IDisposable
{
    internal string Root { get; }
    internal RuntimeInstance Instance { get; }
    internal NexusStateDatabase Database { get; }
    internal Guid OperationId { get; private set; } = Guid.NewGuid();
    internal string Target { get; }
    internal StagedHostUpdate Update => new UpdateOperations(Database).Read(OperationId, Subject) ?? throw new IOException("fixture_pending_missing");
    private readonly UpdateSourceSeed.SignedSource _source;
    private readonly string _candidate;
    internal string HostPath { get; }
    internal Uri Address { get; }
    internal string Subject { get; private set; }
    internal Task<string> HostErrors { get; private set; } = Task.FromResult("");
    private readonly List<Process> _processes = [];
    private readonly bool _desktop;
    private readonly bool _failCandidateStartup;

    internal MaintenanceBinaryFixture(bool failCandidateStartup = false, HostUpdateTiming timing = HostUpdateTiming.Now,
        bool desktop = false, bool acceptPending = true, string hostVersion = "0.18.0", PublishedUpdateInputs? published = null,
        InstalledMaintenanceScope? installed = null)
    {
        _desktop = desktop;
        _failCandidateStartup = failCandidateStartup;
        Root = installed?.Root ?? Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "m-" + Guid.NewGuid().ToString("N")[..8]);
        if (installed is null) ExclusiveDirectory.Create(Root);
        var contracts = new ContractReader();
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        Subject = "local:" + user.User!.Value;
        var target = Target = Path.Combine(Root, "installed");
        Directory.CreateDirectory(target);
        Instance = new InstanceRoot(contracts).OpenOrCreate(Path.Combine(target, "runtime"));
        Database = NexusStateDatabase.CreateFresh(Instance, null);
        if (published is null)
        {
            CopyBuild(target, desktop, bundled: true);
            if (desktop) MaintenanceDesktopBundle.CopyTo(Path.Combine(target, "resources", "desktop"));
            File.WriteAllText(Path.Combine(target, "README.md"), "original");
            ApplicationPayloadSeed.Write(target);
        }
        else if (installed is null) published.CopyOriginal(target);
        HostPath = Path.Combine(target, ApplicationTree.HostEntry);
        var candidate = _candidate = Path.Combine(Root, "candidate");
        if (published is null)
        {
            CopyBuild(candidate, desktop, bundled: true);
            if (desktop) MaintenanceDesktopBundle.CopyTo(Path.Combine(candidate, "resources", "desktop"));
            File.WriteAllText(Path.Combine(candidate, "README.md"), "candidate");
        }
        else published.ExtractCandidate(candidate);
        if (installed is not null) _source = published!.BindOwnedCandidate(Instance, Database, candidate);
        else if (published is not null) _source = published.Bind(Instance, Database, candidate);
        else
        {
            var manifest = ApplicationPayloadSeed.Write(candidate, hostVersion);
            var archive = Path.Combine(Root, "candidate.zip");
            ApplicationPayloadSeed.Archive(candidate, archive, manifest);
            _source = UpdateSourceSeed.Register(Instance, Database, archive, manifest, UpdateSourceSeed.StoreBinding(), hostVersion);
        }
        var roots = new PayloadApplyRoots(target, Path.Combine(Instance.RuntimeRoot, "extensions"));
        var recovery = new RecoveryIndex(); recovery.PublishVerified(0, 1, []);
        var resources = new ResourceLeaseManager(new(recovery, TimeProvider.System));
        if (acceptPending) using (var lease = InstanceLease.Acquire(Instance, contracts))
        {
            var service = new HostUpdateService(Instance, Database, lease, resources, contracts, roots,
                UpdateReleaseTrust.Configured(), CreateUpdateClient, null);
            try
            {
                var window = desktop ? new UpdateWindowIntent(UpdateWindowMode.Desktop, true, "/settings")
                    : new(UpdateWindowMode.Headless, false, "/");
                _ = service.PrepareAsync(new(OperationId, Subject, _source.Identity, _source.HostVersion, timing, window),
                    CancellationToken.None, null).GetAwaiter().GetResult();
            }
            finally { service.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        Address = new($"http://127.0.0.1:{number}/");
        var store = new HostSettingsStore(Database); var before = store.Read();
        var change = new HostSettingsChange(before.Revision, before.Values with
        { Service = before.Values.Service with { WebPort = number },
            Updates = desktop ? before.Values.Updates with
                { CheckEnabled = false, AutoApplyEnabled = false, PluginAutoUpdateEnabled = false } : before.Values.Updates,
            Desktop = desktop ? before.Values.Desktop with
                { Mode = DesktopMode.Desktop, OpenOnStartup = true, MinimizeToTray = false } : before.Values.Desktop });
        store.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "fixture", change), change, DateTimeOffset.UtcNow);
    }

    internal HttpClient CreateUpdateClient() => new(new ArtifactHandler(_source));

    internal void UseOperation(Guid operationId, string subject)
    {
        OperationId = operationId;
        Subject = subject;
        _ = Update;
    }

    private sealed class ArtifactHandler(UpdateSourceSeed.SignedSource source) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = request.RequestUri!.AbsoluteUri switch
            {
                "https://updates.example.test/metadata/update/1/stable/feed.json" => source.Feed,
                "https://updates.example.test/metadata/update/1/stable/feed.sig.json" => source.Signature,
                _ when request.RequestUri.AbsoluteUri == $"https://assets.example.test/releases/download/host/{source.HostVersion}/Host.zip" => source.Archive,
                _ => throw new IOException("fixture_unexpected_update_request")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { RequestMessage = request, Content = new ByteArrayContent(bytes) });
        }
    }

    internal Process Start()
    {
        var start = new ProcessStartInfo(HostPath) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true };
        if (_failCandidateStartup)
            start.Environment["NEXUS_TEST_UPDATE_FAIL_VERSION"] =
                _source.HostVersion;
        foreach (var value in new[] { _desktop ? "desktop" : "serve", "--runtime-root", Instance.RuntimeRoot, "--port", "saved" }) start.ArgumentList.Add(value);
        var process = Process.Start(start) ?? throw new IOException("fixture_host_start_failed");
        HostErrors = process.StandardError.ReadToEndAsync();
        _processes.Add(process); return process;
    }

    internal Process ObserveSuccessor(int previousId)
    {
        foreach (var process in Process.GetProcessesByName("NexusPipeline"))
        {
            try
            {
                if (process.Id != previousId && !process.HasExited &&
                    StringComparer.OrdinalIgnoreCase.Equals(ProcessIdentityReader.Read(process.Id).ImagePath, HostPath))
                { _ = process.Handle; return process; }
            }
            catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        throw new IOException("fixture_restored_host_missing");
    }

    internal void TrackCandidate(int processId)
    {
        if (_processes.Any(process => process.Id == processId)) return;
        _processes.Add(Process.GetProcessById(processId));
    }

    internal async Task<Process> AwaitHelperAsync(CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return ObserveHelper(); }
            catch (IOException error) when (error.Message == "fixture_maintenance_helper_not_observed")
            { await Task.Delay(100, cancellation); }
        }
    }

    internal Process ObserveHelper()
    {
        var helper = Path.Combine(HostPayloadExchange.WorkerDirectory(Target, Update), ApplicationTree.HostEntry);
        foreach (var process in Process.GetProcessesByName("NexusPipeline"))
        {
            try
            {
                if (!process.HasExited && StringComparer.OrdinalIgnoreCase.Equals(ProcessIdentityReader.Read(process.Id).ImagePath, helper))
                { _ = process.Handle; return process; }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 87 || process.HasExited) { }
            process.Dispose();
        }
        throw new IOException("fixture_maintenance_helper_not_observed");
    }

    internal static void CopyBuild(string target, bool desktop = false, bool bundled = false)
    {
        var bundle = bundled ? Environment.GetEnvironmentVariable("NEXUS_TEST_BUNDLE_ROOT")
            ?? throw new IOException("test_bundle_required") : null;
        var host = bundle is null ? Path.GetDirectoryName(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE"))!
            : Path.Combine(bundle, "host");
        var maintenance = bundle is null ? Path.GetFullPath(Path.Combine(host, "..", "..", "NexusPipeline.Maintenance", "release"))
            : Path.Combine(bundle, "maintenance");
        Directory.CreateDirectory(target);
        Copy(host); Copy(maintenance);
        if (bundle is not null)
        {
            var launcher = Path.Combine(target, ApplicationTree.LauncherEntry);
            Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
            File.Copy(Path.Combine(bundle, "launcher", "NexusPipeline.Launcher.exe"), launcher, overwrite: true);
        }
        void Copy(string source)
        {
            foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, path);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (Path.GetExtension(path) == ".pdb" || parts[0] == "runtimes" && parts[1] is not ("win" or "win-x64")) continue;
                var destination = Path.Combine(target, relative switch
                {
                    "NexusPipeline.Host.exe" => ApplicationTree.HostEntry,
                    "NexusPipeline.Maintenance.exe" => ApplicationTree.MaintenanceEntry,
                    _ => relative
                });
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(destination)))
                        throw new IOException("fixture_build_files_disagree");
                }
                else File.Copy(path, destination);
            }
        }
    }

    public void Dispose()
    {
        var hashes = new[] { HostPath, Path.Combine(_candidate, ApplicationTree.HostEntry) }
            .Where(File.Exists).Select(InstallationAnchor.ReadFile).Select(file => file.Sha256).ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "NexusPipeline", "NexusPipeline.update" })
        foreach (var observed in Process.GetProcessesByName(name))
        {
            try
            {
                if (observed.HasExited) continue;
                var identity = ProcessIdentityReader.Read(observed.Id);
                if (identity.ImagePath.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    hashes.Contains(identity.ImageSha256) && identity.UserSid == ProcessIdentityReader.Read(Environment.ProcessId).UserSid)
                    TrackCandidate(identity.ProcessId);
            }
            catch (ArgumentException) { }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 87 || observed.HasExited) { }
            finally { observed.Dispose(); }
        }
        foreach (var process in _processes.AsEnumerable().Reverse())
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(10000)) throw new IOException("fixture_process_stop_unconfirmed");
                }
            }
            finally { process.Dispose(); }
        }
        File.WriteAllText(Path.Combine(Root, "host-stderr.txt"), HostErrors.Wait(TimeSpan.FromSeconds(2))
            ? HostErrors.GetAwaiter().GetResult() : "fixture_stderr_drain_incomplete");
    }
}
