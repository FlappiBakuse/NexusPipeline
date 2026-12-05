using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class StartupPresentationTests
{
    [Fact(DisplayName = "Fresh Startup Presentation Does Not Initialize A Database")]
    public void KeepsFreshState()
    {
        var instance = Create();
        using var lease = InstanceLease.Acquire(instance, new());
        var before = Files(instance);
        var value = StartupPresentation.Read(instance, lease);
        Assert.Equal(HostSettings.Default.Desktop, value.Desktop);
        Assert.Equal("dark", value.Theme);
        Assert.Equal(before, Files(instance));
    }

    [Theory(DisplayName = "First Desktop Startup Initializes Databases Alongside The Desktop Profile")]
    [InlineData(false)]
    [InlineData(true)]
    public void InitializesWithDesktopProfile(bool retry)
    {
        var instance = Create();
        using var lease = InstanceLease.Acquire(instance, new());
        var profile = Directory.CreateDirectory(Path.Combine(instance.RuntimeRoot, "desktop-profile")).FullName;
        var log = Path.Combine(profile, "logs", "chromium.log");
        if (retry)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log, "prior desktop launch");
        }

        _ = StartupPresentation.Read(instance, lease);
        var database = NexusStateDatabase.CreateFresh(instance, lease);

        Assert.Equal(instance.InstanceId, NexusStateDatabase.OpenCurrent(instance, lease).InstanceId);
        Assert.True(File.Exists(database.DatabasePath));
        Assert.True(Directory.Exists(profile));
        if (retry) Assert.Equal("prior desktop launch", File.ReadAllText(log));
    }

    [Theory(DisplayName = "First Startup Preserves Unexpected Runtime Entries And Rejects Database Initialization")]
    [InlineData("desktop-profile")]
    [InlineData("unrecognized-data")]
    public void RejectsUnexpectedRuntimeFiles(string name)
    {
        var instance = Create();
        using var lease = InstanceLease.Acquire(instance, new());
        var file = Path.Combine(instance.RuntimeRoot, name);
        File.WriteAllText(file, "existing data");

        Assert.Throws<IOException>(() => NexusStateDatabase.CreateFresh(instance, lease));
        Assert.Equal("existing data", File.ReadAllText(file));
        Assert.False(File.Exists(new RuntimeLayout(instance).Database));
    }

    [Theory(DisplayName = "Startup Presentation Reads Saved Desktop Preferences Without Changing Database Bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsSavedPresentation(bool browser)
    {
        var instance = Create();
        var database = NexusStateDatabase.CreateFresh(instance, null);
        using var lease = InstanceLease.Acquire(instance, new());
        var settings = HostSettings.Default with { Desktop = new(browser ? DesktopMode.Browser : DesktopMode.Desktop, false, true), Locale = HostLocale.EnUs };
        _ = RuntimeStorage.Initialize(instance, lease);
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        _ = config.Save(config.Read(true).Revision, new Dictionary<string, JsonElement>
            { ["settings.json"] = JsonSerializer.SerializeToElement(settings, RuntimeDocumentFile.Json) }, false);
        var before = Files(instance);
        StartupPresentation value;
        using (File.Open(database.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            value = StartupPresentation.Read(instance, lease);
        Assert.Equal(settings.Desktop, value.Desktop);
        Assert.Equal(settings.Locale, value.Locale);
        Assert.Equal(before, Files(instance));
    }

    [Theory(DisplayName = "Startup Presentation Reads The Saved Interface Theme Without Writing State")]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("system")]
    public void ReadsSavedTheme(string theme)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var preferences = new InterfacePreferences(source.Lease, fixture.Resources);
        var saved = preferences.Read();
        preferences.Save(Guid.NewGuid(), "theme-fixture", saved.Revision, saved.Values with { Theme = theme });
        var before = Files(source.Instance);

        Assert.Equal(theme, StartupPresentation.Read(source.Instance, source.Lease).Theme);
        Assert.Equal(before, Files(source.Instance));
    }

    [Fact(DisplayName = "Desktop Presentation Reads Defaults Even With An Unrecognized Database")]
    public void PreservesUnknownPresentation()
    {
        var instance = Create();
        var database = NexusStateDatabase.CreateFresh(instance, null);
        using var lease = InstanceLease.Acquire(instance, new());
        using (var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open(new SqliteConnectionStringBuilder { DataSource = database.DatabasePath, Pooling = false }.ToString()))
        {
            connection.Open(); using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=91;"; command.ExecuteNonQuery();
        }
        var before = Files(instance);
        Assert.Equal(HostSettings.Default.Desktop, StartupPresentation.Read(instance, lease).Desktop);
        Assert.Equal(before, Files(instance));
    }

    [Fact(DisplayName = "Presentation Queries Reject Sql Writes And Leave All Original Files Unchanged")]
    public void RejectsPresentationWrites()
    {
        var instance = Create(); var database = NexusStateDatabase.CreateFresh(instance, null);
        using var lease = InstanceLease.Acquire(instance, new());
        var before = Files(instance);
        using (var reading = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        {
            using var command = reading.CreateCommand(); command.CommandText = "DELETE FROM main.settings_current;";
            Assert.Equal(8, Assert.Throws<SqliteException>(() => command.ExecuteNonQuery()).SqliteErrorCode);
        }
        Assert.Equal(before, Files(instance));
    }

    private static RuntimeInstance Create() => new InstanceRoot(new()).OpenOrCreate(Path.Combine(
        Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "presentation-" + Guid.NewGuid().ToString("N")));

    [Fact(DisplayName = "Desktop Presentation Leaves Unexpected Wal Files And Databases Intact")]
    public void PreservesUnexpectedWal()
    {
        var instance = Create();
        var database = NexusStateDatabase.CreateFresh(instance, null);
        File.WriteAllBytes(database.DatabasePath + "-wal", [1, 2, 3]);
        using var lease = InstanceLease.Acquire(instance, new());
        var before = Files(instance);
        Assert.Equal(HostSettings.Default.Desktop, StartupPresentation.Read(instance, lease).Desktop);
        Assert.Equal(before, Files(instance));
    }

    private static string[] Files(RuntimeInstance instance) => Directory.EnumerateFiles(instance.RuntimeRoot, "*", SearchOption.AllDirectories)
        .Where(path => !path.EndsWith("instance.lock", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(instance.RuntimeRoot, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
}
