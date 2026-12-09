using NexusPipeline.Platform.Serialization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage;

public sealed class InstanceLease : IDisposable
{
    private readonly FileStream _lock;
    private readonly FileStream _identity;
    private readonly StableDirectoryLease? _identityDirectory;
    private readonly ExecutionPublicationQueue _executionPublications = new();
    private readonly object _executorGate = new();
    private Processes.ProcessIdentityLease? _executor;
    private readonly object _databaseGate = new();
    internal object ConfigurationBackupGate { get; } = new();
    private Sqlite.DatabaseConnectionPool? _databaseReads;
    public RuntimeInstance Instance { get; }
    internal Sqlite.NexusStateDatabase? Database { get; private set; }
    internal Guid StartupGeneration { get; private set; } = Guid.NewGuid();
    internal IInstanceLeaseServices Services { get; private set; }

    private InstanceLease(RuntimeInstance instance, FileStream instanceLock, FileStream identity, StableDirectoryLease? identityDirectory)
    {
        Instance = instance;
        Services = StorageRuntimeServices.Current.CreateLeaseServices(this);
        _lock = instanceLock;
        _identity = identity;
        _identityDirectory = identityDirectory;
    }

    public static InstanceLease Acquire(RuntimeInstance instance, ContractReader contracts)
        => AcquireCore(instance, contracts, installer: false);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static InstanceLease AcquireInstaller(RuntimeInstance instance, ContractReader contracts,
        NexusPipeline.Platform.Processes.ProcessIdentity setup)
    {
        StorageRuntimeServices.Current.RequireInstallerCaller(setup);
        return AcquireCore(instance, contracts, installer: true);
    }

    private static InstanceLease AcquireCore(RuntimeInstance instance, ContractReader contracts, bool installer)
    {
        if (!installer && OperatingSystem.IsWindows()) StorageRuntimeServices.Current.RequireInstallerAvailable(instance.RuntimeRoot);
        var identityDirectory = OperatingSystem.IsWindows() ? StableDirectoryLease.Acquire(instance.RuntimeRoot) : null;
        try
        {
            var actual = new InstanceRoot(contracts).OpenExisting(instance.RuntimeRoot);
            if (actual.InstanceId != instance.InstanceId) throw new IOException("runtime_identity_mismatch");
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(actual.RuntimeRoot, "instance.lock"));
            if (File.Exists(path) && new FileInfo(path).Length != 0) throw new IOException("unrecognized_instance_lock");
            var identity = new FileStream(Path.Combine(actual.RuntimeRoot, "instance.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (new InstanceRoot(contracts).OpenExisting(actual.RuntimeRoot) != actual)
                    throw new IOException("runtime_identity_changed");
                var instanceLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    if (!installer && OperatingSystem.IsWindows()) StorageRuntimeServices.Current.RequireInstallerAvailable(instance.RuntimeRoot);
                    if (instanceLock.Length == 0) return new(actual, instanceLock, identity, identityDirectory);
                    throw new IOException("unrecognized_instance_lock");
                }
                catch { instanceLock.Dispose(); throw; }
            }
            catch { identity.Dispose(); throw; }
        }
        catch { identityDirectory?.Dispose(); throw; }
    }

    public void Dispose()
    {
        _executionPublications.Close(() =>
        {
            Services.Close();
            lock (_executorGate) if (OperatingSystem.IsWindows()) _executor?.Dispose();
            try { lock (_databaseGate) _databaseReads?.Dispose(); }
            finally
            {
                try { _lock.Dispose(); _identity.Dispose(); }
                finally { _identityDirectory?.Dispose(); }
            }
        });
    }

    internal void BindDatabase(Sqlite.NexusStateDatabase database)
    {
        lock (_databaseGate)
        {
            VerifyHeld(Instance);
            Sqlite.DatabaseLayout.RequireInstance(database, Instance);
            if (Database is not null && !ReferenceEquals(Database, database))
                throw new IOException("database_instance_already_bound");
            _databaseReads ??= new(Sqlite.DatabaseLayout.RuntimePath(Instance));
            Database = database;
        }
    }

    internal Sqlite.NexusStateDatabase OpenState()
    {
        lock (_databaseGate)
        {
            VerifyHeld(Instance);
            var state = Database ?? Sqlite.NexusStateDatabase.OpenOrCreate(Instance, this);
            BindDatabase(state);
            return state;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal Processes.ProcessIdentityLease ExecutorIdentity
    {
        get
        {
            lock (_executorGate)
            {
                VerifyHeld(Instance);
                return _executor ??= Processes.ProcessIdentityLease.HoldCurrent();
            }
        }
    }

    internal void BeginServiceGeneration(bool switchDebugSession) => Services.BeginGeneration(() =>
    {
        lock (_databaseGate)
        {
            _databaseReads?.Dispose();
            _databaseReads = null;
            if (switchDebugSession)
            {
                Services.Close();
                Database = null;
                Services = StorageRuntimeServices.Current.CreateLeaseServices(this);
            }
            StartupGeneration = Guid.NewGuid();
        }
    });

    internal void RequirePublicationEntry() => _executionPublications.RequireNotReentrant();
    internal int ExecutionPublicationCount => _executionPublications.PendingCount;
    internal Task WhenExecutionPublicationsReleased => _executionPublications.Released;
    internal Task WaitForNextExecutionPublication() => _executionPublications.WaitForNextEnqueue();

    internal T PublishExecution<T>(Func<T> callback) => PublishExecution(callback, CancellationToken.None);

    internal T PublishExecution<T>(Func<T> callback, CancellationToken cancellation)
    {
        VerifyHeld(Instance);
        return _executionPublications.Run(() =>
        {
            VerifyHeld(Instance);
            using var instance = OperatingSystem.IsWindows() ? InstanceReadScope.Hold(Instance, this) : null;
            using var identity = OperatingSystem.IsWindows() ? new Processes.ProcessIdentityScope(ExecutorIdentity) : null;
            using var reads = OperatingSystem.IsWindows() ? Sqlite.DatabaseReadScope.Hold(Sqlite.DatabaseLayout.RuntimePath(Instance)) : null;
            using var journals = OperatingSystem.IsWindows() ? Services.HoldPublicationReads() : null;
            using var writes = OperatingSystem.IsWindows() ? new Sqlite.DatabaseWriteScope(Sqlite.DatabaseLayout.RuntimePath(Instance)) : null;
            return callback();
        }, cancellation);
    }

    internal void PublishExecution(Action callback) => PublishExecution(() => { callback(); return true; });
    internal void PublishExecution(Action callback, CancellationToken cancellation) =>
        PublishExecution(() => { callback(); return true; }, cancellation);

    internal void VerifyHeld(RuntimeInstance instance)
    {
        if (Instance != instance || !_lock.CanWrite || !_identity.CanRead)
            throw new IOException("runtime_exclusive_lease_required");
    }
}

internal sealed record StorageRuntimeServices(
    Func<RuntimeInstance, IStateDatabaseHooks> CreateDatabaseHooks,
    Func<RuntimeInstance, InstanceLease, NexusStateDatabase> InitializeFresh,
    Func<InstanceLease, IInstanceLeaseServices> CreateLeaseServices,
    Action<string> RequireInstallerAvailable,
    Action<ProcessIdentity> RequireInstallerCaller,
    Func<RuntimeInstance, BlobReference, FileStream?> OpenPackage,
    Action<SqliteConnection, SqliteTransaction, OperationIdentity> OperationAccepted,
    Action<SqliteConnection, SqliteTransaction, Guid> RequireDispatchOpen)
{
    private static StorageRuntimeServices? _current;

    internal static StorageRuntimeServices Current => _current ?? throw new InvalidOperationException("storage_services_unbound");

    internal static void Register(StorageRuntimeServices services)
    {
        if (Interlocked.CompareExchange(ref _current, services, null) is not null)
            throw new InvalidOperationException("storage_services_already_bound");
    }
}

internal interface IInstanceLeaseServices
{
    void Close();
    void BeginGeneration(Action begin);
    IDisposable HoldPublicationReads();
}
