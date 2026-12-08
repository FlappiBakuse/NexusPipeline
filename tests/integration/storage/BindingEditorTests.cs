using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class BindingEditorTests
{
    [Theory(DisplayName = "The binding editor isolates siblings, rejects a second profile and atomically binds a replacement")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SavesOneConfirmedProfile(bool exitsBeforeSave, bool draft)
    {
        await using var fixture = new InstalledBettergiFixture();
        await fixture.InstallAsync();
        var source = fixture.Source;
        var directory = Path.Combine(source.Root, "profile-editor");
        var profiles = Directory.CreateDirectory(Path.Combine(directory, "User", "OneDragon")).FullName;
        InstalledEditorPackage.PrepareImage(directory, "BetterGI.exe");
        var first = Path.Combine(profiles, "first.json");
        var second = Path.Combine(profiles, "second.json");
        var replacement = Path.Combine(profiles, "replacement.json");
        var empty = Path.Combine(profiles, "empty.json");
        File.WriteAllText(first, "{\"Name\":\"A\"}");
        File.WriteAllText(second, "{\"Name\":\"B\"}");
        File.WriteAllText(Path.Combine(directory, "User", "config.json"), "{}");
        var catalog = source.Definitions.Read();
        var root = new AutomationRoot(Guid.NewGuid(), 0, "Profile editor", AutomationRootKind.Script, directory);
        var script = catalog.Scripts.Single(item => item.Id == source.OtherScriptId) with {
            RootId = root.Id, Executable = new(root.Id, "BetterGI.exe"), Arguments = [], ConfigurationPaths = [], AdapterResources = [], LogPaths = []
        };
        var binding = new AutomationBinding(Guid.NewGuid(), 0, source.UserA, script.Id, false, 0);
        var change = new AutomationChanges(catalog.Revision, [root], [script], [], draft ? [] : [binding], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "editor", change), change, DateTimeOffset.UtcNow);
        script = source.Definitions.Read().Scripts.Single(item => item.Id == script.Id);
        var contracts = new ContractReader();
        var resources = fixture.Execution.Resources;
        using var controller = new NativeConfigEditorSession(source.Instance, source.Database, contracts,
            source.Lease, resources, fixture.Execution.Index, fixture.Installation.Activator);

        var sources = new ScriptSourceService(source.Instance, source.Database, source.Lease, resources, contracts,
            fixture.Installation.Roots, fixture.Installation.Activator);
        var request = new BindingEditorSelection(Guid.NewGuid(), binding.Id, draft ? 0 : 1, script.Revision, null)
        {
            Draft = draft ? new(binding.UserId, script.Id, script.Revision) : null
        };
        try
        {
            if (exitsBeforeSave) File.WriteAllText(empty, "");
            var offered = await controller.OpenBindingAsync(sources, "editor", request, () => { }, default);
            Assert.Null(offered.Session);
            Assert.Equal(2, offered.Options.Count);
            if (exitsBeforeSave) File.Delete(empty);
            var selected = request with { CandidateId = offered.Options[0].Id };
            var session = Assert.IsType<ConfigurationEditStatus>((await controller.OpenBindingAsync(sources, "editor", selected, () => { }, default)).Session);
            var pid = await WaitEditorAsync(directory);
            var revised = selected with { ExpectedScriptRevision = script.Revision + 1,
                Draft = selected.Draft is { } owner ? owner with { ScriptRevision = script.Revision + 1 } : null };
            await Assert.ThrowsAsync<OperationConflictException>(() => controller.OpenBindingAsync(sources, "editor", revised, () => { }, default));
            var original = Assert.IsType<ConfigurationEditStatus>((await controller.OpenBindingAsync(sources, "editor", selected, () => { }, default)).Session);
            Assert.Equal(session.SessionId, original.SessionId);
            Assert.Equal(session.Revision, original.Revision);
            Assert.False(original.IsNew);
            Assert.Equal(pid, await WaitEditorAsync(directory));
            Assert.True(File.Exists(first));
            Assert.False(File.Exists(second));
            var attached = await controller.OpenBindingAsync(sources, "editor", request with { SessionId = Guid.NewGuid() }, () => { }, default);
            Assert.Equal(session.SessionId, attached.Session?.SessionId);
            File.WriteAllText(replacement, "{\"Name\":\"C\"}");
            var rejected = await controller.SaveBindingAsync(Guid.NewGuid(), "editor", session.SessionId, session.Revision, null, DateTimeOffset.UtcNow);
            Assert.Equal("configuration_editor_multiple_profiles", rejected.Inspection?.Issue);
            Assert.True(File.Exists(replacement));
            Assert.Null(source.Definitions.Read().Bindings.SingleOrDefault(item => item.Id == binding.Id)?.Source);
            File.Delete(first);
            var review = await controller.SaveBindingAsync(Guid.NewGuid(), "editor", session.SessionId, session.Revision, null, DateTimeOffset.UtcNow);
            Assert.Equal("configuration_editor_confirm_replacement", review.Inspection?.Issue);
            var candidate = Assert.Single(review.Inspection!.Options).Id;
            var operation = Guid.NewGuid();
            var accepted = await controller.SaveBindingAsync(operation, "editor", session.SessionId, session.Revision, candidate, DateTimeOffset.UtcNow);
            if (draft)
            {
                Assert.Equal(operation, accepted.DraftCandidate);
                Assert.DoesNotContain(source.Definitions.Read().Bindings, item => item.Id == binding.Id);
                Assert.Empty(new ProfileSnapshotService.Revisions(source.Instance, source.Database, contracts).ReadCurrentRevisions(binding.Id));
                File.Delete(Path.Combine(directory, "nexus-editor-started"));
                var staged = Assert.IsType<ConfigurationEditStatus>((await controller.OpenBindingAsync(sources, "editor", request with {
                    SessionId = Guid.NewGuid(), DraftCandidateId = operation
                }, () => { }, default)).Session);
                await WaitEditorAsync(directory);
                Assert.Equal("{\"Name\":\"C\"}", File.ReadAllText(replacement));
                await controller.CancelAsync(Guid.NewGuid(), "editor", staged.SessionId, staged.Revision, DateTimeOffset.UtcNow);
                var parent = new AutomationChanges(source.Definitions.ReadRevision(), [], [], [], [binding], [], [], []);
                var parentOperation = AutomationDefinitionStore.DraftIdentity(Guid.NewGuid(), "editor", parent, [operation]);
                Assert.True(source.Definitions.CommitDrafts(parentOperation, parent, DateTimeOffset.UtcNow, [operation], controller.Drafts).IsNew);
                Assert.NotNull(source.Definitions.Lookup(parentOperation, parent, [operation]));
                request = request with { Draft = null, ExpectedBindingRevision = 1 };
            }
            else Assert.True(accepted.Saved?.IsNew);
            Assert.Equal(new[] { "startOneDragon", "C" }, source.Definitions.Read().Bindings.Single(item => item.Id == binding.Id).Source!.Arguments);
            Assert.Equal("{\"Name\":\"A\"}", File.ReadAllText(first));
            Assert.Equal("{\"Name\":\"B\"}", File.ReadAllText(second));
            Assert.False(File.Exists(replacement));
            if (!draft)
            {
                var replay = await controller.SaveBindingAsync(operation, "editor", session.SessionId, session.Revision, candidate, DateTimeOffset.UtcNow);
                Assert.False(replay.Saved?.IsNew);
            }


            File.Delete(Path.Combine(directory, "nexus-editor-started"));
            var reopened = Assert.IsType<ConfigurationEditStatus>((await controller.OpenBindingAsync(sources, "editor",
                request with { SessionId = Guid.NewGuid() }, () => { }, default)).Session);
            await WaitEditorAsync(directory);
            Assert.Equal("{\"Name\":\"C\"}", File.ReadAllText(replacement));
            Assert.False(File.Exists(first));
            Assert.False(File.Exists(second));
            File.WriteAllText(first, "{\"Name\":\"X\"}");
            await ExitEditorAsync(directory);
            var late = await controller.SaveBindingAsync(Guid.NewGuid(), "editor", reopened.SessionId, reopened.Revision, null, DateTimeOffset.UtcNow);
            Assert.Equal("configuration_editor_multiple_profiles", late.Inspection?.Issue);
            Assert.True(late.CanResume);
            using (File.Open(Path.Combine(directory, "BetterGI.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAnyAsync<IOException>(() => controller.ResumeBindingAsync(
                    "editor", reopened.SessionId, reopened.Revision, Guid.NewGuid()));
            if (exitsBeforeSave)
                await controller.CancelAsync(Guid.NewGuid(), "editor", reopened.SessionId, reopened.Revision, DateTimeOffset.UtcNow);
            else
            {
                var resumed = await controller.ResumeBindingAsync("editor", reopened.SessionId, reopened.Revision, Guid.NewGuid());
                Assert.Equal("{\"Name\":\"X\"}", File.ReadAllText(first));
                var stale = await Assert.ThrowsAsync<ConfigurationException>(() => controller.CancelAsync(
                    Guid.NewGuid(), "editor", resumed.SessionId, resumed.Revision - 1, DateTimeOffset.UtcNow));
                Assert.Equal("configuration_edit_revision_conflict", stale.Message);
                await controller.CancelAsync(Guid.NewGuid(), "editor", resumed.SessionId, resumed.Revision, DateTimeOffset.UtcNow);
            }
            Assert.Equal("{\"Name\":\"A\"}", File.ReadAllText(first));
            Assert.Equal("{\"Name\":\"B\"}", File.ReadAllText(second));
        }
        finally { await controller.StopAsync(TimeSpan.FromSeconds(25)); }
    }

    private static async Task<int> WaitEditorAsync(string directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = Path.Combine(directory, "nexus-editor-started");
        while (!File.Exists(started) || new FileInfo(started).Length == 0) await Task.Delay(20, deadline.Token);
        return int.Parse(File.ReadAllText(started), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExitEditorAsync(string directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exit = Path.Combine(directory, "nexus-editor-exit");
        using var editor = Process.GetProcessById(await WaitEditorAsync(directory));
        File.WriteAllText(exit, "");
        await editor.WaitForExitAsync(deadline.Token);
        File.Delete(exit);
    }
}
