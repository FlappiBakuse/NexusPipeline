using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using Xunit;

namespace NexusPipeline.CoreTests;

public sealed class AdapterRetryTests
{
    [Fact(DisplayName = "Retry Selection Separates Failed Business Leaves From Explicit Safe Dependency Gates")]
    public void SelectsExplicitGates()
    {
        var selection = AdapterRetryPolicy.Select(Tasks(), Observations(), ["failed"]);
        Assert.Equal(new[] { "failed" }, selection.Targets.ToArray());
        Assert.Equal(new[] { "gate", "failed" }, selection.SelectedIds.ToArray());
        Assert.DoesNotContain("completed", selection.SelectedIds);
        Assert.DoesNotContain("technical", selection.SelectedIds);
    }

    [Theory(DisplayName = "Partial Retry Rejects Unknown Missing And Undeclared Execution Prerequisites")]
    [InlineData("unsafe-gate")]
    [InlineData("missing-gate")]
    [InlineData("undeclared-gate")]
    [InlineData("cleanup-gate")]
    [InlineData("unmapped-enabled")]
    [InlineData("technical-target")]
    [InlineData("successful-target")]
    [InlineData("unknown-target")]
    [InlineData("parent-target")]
    public void RejectsUnsafeProjections(string fault)
    {
        var tasks = Tasks(); var previous = Observations(); var target = "failed";
        switch (fault)
        {
            case "unsafe-gate": tasks = tasks.SetItem(0, tasks[0] with { IsRetrySafe = false }); break;
            case "missing-gate": tasks = tasks.SetItem(0, tasks[0] with { Projection = null }); break;
            case "undeclared-gate": tasks = tasks.SetItem(1, tasks[1] with { RetryPrerequisites = [] }); break;
            case "cleanup-gate": tasks = tasks.SetItem(0, tasks[0] with { WorkflowRole = AdapterWorkflowRole.Cleanup }); break;
            case "unmapped-enabled": tasks = tasks.SetItem(3, tasks[3] with { Projection = null }); break;
            case "technical-target": target = "technical"; previous = previous.SetItem(3, previous[3] with { State = AdapterObservationState.Failed }); break;
            case "successful-target": target = "completed"; break;
            case "unknown-target": previous = previous.SetItem(1, previous[1] with { State = AdapterObservationState.Unknown }); break;
            case "parent-target": tasks = tasks.SetItem(0, tasks[0] with { WorkflowRole = AdapterWorkflowRole.Business }); target = "gate"; break;
        }
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, previous, [target]));
    }

    [Theory(DisplayName = "Retry Carry Forward Preserves Prior Completed Satisfied Inapplicable And Unknown Facts Without Accepting Unexecuted Claims")]
    [InlineData(AdapterObservationState.Succeeded, AdapterCompletion.Completed)]
    [InlineData(AdapterObservationState.Succeeded, AdapterCompletion.Satisfied)]
    [InlineData(AdapterObservationState.Succeeded, AdapterCompletion.Inapplicable)]
    [InlineData(AdapterObservationState.Unknown, AdapterCompletion.NotExecuted)]
    public void PreservesPriorFacts(AdapterObservationState state, AdapterCompletion completion)
    {
        var tasks = Tasks();
        var previous = Observations().SetItem(2, new("completed", state, "prior_fact", completion));
        var selection = AdapterRetryPolicy.Select(tasks, previous, ["failed"]);
        var current = previous.SetItem(1, new("failed", AdapterObservationState.Succeeded, "actual_retry", AdapterCompletion.Completed))
            .SetItem(2, new("completed", AdapterObservationState.Failed, "unexecuted_claim", default));
        var merged = AdapterRetryPolicy.Merge(tasks, previous, selection, current);
        Assert.Equal(previous[2], merged[2]);
        Assert.Equal(previous[3], merged[3]);
        Assert.Equal("actual_retry", merged[1].ReasonCode);
        Assert.Equal(AdapterObservationState.Succeeded, merged[1].State);
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Merge(tasks, previous,
            selection with { SelectedIds = selection.SelectedIds.Add("completed") }, current));
    }

    [Fact(DisplayName = "Retry Merge Keeps The Original Order And Validates A Fresh Result Set")]
    public void ValidatesFreshResultsInOriginalOrder()
    {
        var tasks = Tasks();
        var previous = Observations().Reverse().ToImmutableArray();
        var selection = AdapterRetryPolicy.Select(tasks, previous, ["failed"]);
        var retry = new AdapterTaskObservation("failed", AdapterObservationState.Succeeded, "actual_retry", default);
        var current = Observations().SetItem(1, retry);
        var merged = AdapterRetryPolicy.Merge(tasks, previous, selection, current);
        Assert.Equal(previous.Select(item => item.TaskId), merged.Select(item => item.TaskId));
        Assert.Equal(retry, merged.Single(item => item.TaskId == "failed"));
        Assert.Equal("adapter_original_task_results_invalid", Assert.Throws<ArgumentException>(() =>
            AdapterRetryPolicy.Merge(tasks, previous, selection, current.SetItem(0, retry))).Message);
        Assert.Equal("adapter_original_task_results_invalid", Assert.Throws<ArgumentException>(() =>
            AdapterRetryPolicy.Select(tasks, previous, [null!])).Message);
        var oversized = Enumerable.Repeat("failed", 4097).ToImmutableArray();
        Assert.Equal("adapter_original_task_results_invalid", Assert.Throws<ArgumentException>(() =>
            AdapterRetryPolicy.Select(tasks, previous, oversized)).Message);
        var invalid = tasks.SetItem(1, tasks[1] with { Dependencies = [null!], RetryPrerequisites = [] });
        Assert.Equal("adapter_task_graph_invalid", Assert.Throws<ArgumentException>(() =>
            AdapterRetryPolicy.Select(invalid, previous, ["failed"])).Message);
    }

    [Fact(DisplayName = "No Proposed Failed Business Tasks Produces No Configuration Replay")]
    public void StopsEmptyRetries()
    {
        var result = AdapterRetryPolicy.Select(Tasks(), Observations(), []);
        Assert.Empty(result.Targets); Assert.Empty(result.SelectedIds);
    }

    [Fact(DisplayName = "Safe Login Is Replayed After Process Closure Even If It Previously Succeeded While Unprojected Cleanup Retains Its Original Configuration")]
    public void RetainsRestartPrerequisites()
    {
        var tasks = Tasks().Add(new("cleanup", "cleanup", true, true, [], true, AdapterWorkflowRole.Cleanup));
        var previous = Observations().SetItem(0, new("gate", AdapterObservationState.Succeeded, "prior_login", default))
            .Add(new("cleanup", AdapterObservationState.Unknown, "cleanup_unobserved", default));
        var selection = AdapterRetryPolicy.Select(tasks, previous, ["failed"]);
        Assert.Equal(new[] { "gate", "failed" }, selection.SelectedIds);
        Assert.Equal(new[] { "failed" }, selection.Targets);
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks.SetItem(4, tasks[4] with { IsRetrySafe = false }), previous, ["failed"]));
    }

    [Theory(DisplayName = "Native Resume Keeps The Complete Frozen Invocation Including Login And Child Scopes And Rejects Incomplete Or Partial Authority")]
    [InlineData("valid")]
    [InlineData("omitted-login")]
    [InlineData("disabled-member")]
    [InlineData("foreign-member")]
    [InlineData("duplicate-member")]
    [InlineData("unknown-enabled")]
    [InlineData("mixed-projection")]
    [InlineData("partial-child")]
    [InlineData("unsafe-owner")]
    [InlineData("technical-owner")]
    [InlineData("successful-owner")]
    [InlineData("inconsistent-owner")]
    public void BindsNativeResume(string fault)
    {
        ImmutableArray<AdapterTask> tasks =
        [new("login", "Login", true, true, [], false, AdapterWorkflowRole.Technical),
         new("daily", "Daily", true, true, ["login"], true, global::NexusPipeline.Core.Extensions.AdapterWorkflowRole.Business) { NativeResumeScope = ["login", "daily", "child", "completed"] },
         new("child", "Child", true, true, ["daily"], false, global::NexusPipeline.Core.Extensions.AdapterWorkflowRole.Business), new("completed", "Completed", true, true, [], false, global::NexusPipeline.Core.Extensions.AdapterWorkflowRole.Business),
         new("disabled", "Disabled", false, false, [], false, global::NexusPipeline.Core.Extensions.AdapterWorkflowRole.Business)];
        ImmutableArray<AdapterTaskObservation> previous =
        [new("login", AdapterObservationState.Succeeded, "prior_login", default), new("daily", AdapterObservationState.Failed, "parent_failed", default),
         new("child", AdapterObservationState.Unknown, "child_unknown", default), new("completed", AdapterObservationState.Succeeded, "prior_completed", default)];
        ImmutableArray<string> proposed = ["daily"];
        var owner = tasks[1];
        switch (fault)
        {
            case "omitted-login": owner = owner with { NativeResumeScope = ["daily", "child", "completed"] }; break;
            case "disabled-member": owner = owner with { NativeResumeScope = owner.NativeResumeScope.Add("disabled") }; break;
            case "foreign-member": owner = owner with { NativeResumeScope = owner.NativeResumeScope.Add("foreign") }; break;
            case "duplicate-member": owner = owner with { NativeResumeScope = owner.NativeResumeScope.Add("daily") }; break;
            case "unknown-enabled": tasks = tasks.SetItem(4, tasks[4] with { IsEnabled = true }); break;
            case "mixed-projection": tasks = tasks.SetItem(3, tasks[3] with { Projection = Task("completed", []).Projection }); break;
            case "partial-child": previous = previous.SetItem(2, previous[2] with { State = AdapterObservationState.Partial }); break;
            case "unsafe-owner": owner = owner with { IsRetrySafe = false }; break;
            case "technical-owner": owner = owner with { WorkflowRole = AdapterWorkflowRole.Technical }; break;
            case "successful-owner": previous = previous.SetItem(1, previous[1] with { State = AdapterObservationState.Succeeded }); break;
            case "inconsistent-owner":
                tasks = tasks.SetItem(3, tasks[3] with { IsRetrySafe = true, NativeResumeScope = ["completed"] });
                previous = previous.SetItem(3, previous[3] with { State = AdapterObservationState.Failed }); proposed = ["daily", "completed"]; break;
        }
        tasks = tasks.SetItem(1, owner);
        if (fault != "valid") { Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, previous, proposed)); return; }
        var selection = AdapterRetryPolicy.Select(tasks, previous, proposed);
        Assert.Equal(new[] { "daily" }, selection.Targets);
        Assert.Equal(new[] { "login", "daily", "child", "completed" }, selection.SelectedIds);
        var current = previous.Select(item => item with { State = AdapterObservationState.Succeeded, ReasonCode = "current_native" }).ToImmutableArray();
        Assert.All(AdapterRetryPolicy.Merge(tasks, previous, selection, current), item => Assert.Equal("current_native", item.ReasonCode));
    }

    [Theory(DisplayName = "Proven Unstarted Business Continues After A Failure Through Its Safe Startup Prerequisite While Unknown And Partial Work Remain Blocked")]
    [InlineData("failed-business")]
    [InlineData("failed-startup")]
    [InlineData("no-failure")]
    [InlineData("no-proof")]
    [InlineData("partial")]
    public void ContinuesUnstartedWork(string scenario)
    {
        var tasks = Tasks().Add(Task("pending", ["gate"]) with { RetryPrerequisites = ["gate"] });
        var previous = Observations().Add(new("pending", AdapterObservationState.Unknown, "queue_stopped", AdapterCompletion.NotExecuted));
        if (scenario == "failed-startup") previous = previous.SetItem(1, new("failed", AdapterObservationState.Unknown, "queue_stopped", AdapterCompletion.NotExecuted));
        if (scenario == "no-failure") previous = previous.Select(item => item with { State = AdapterObservationState.Unknown, CompletionKind = AdapterCompletion.NotExecuted }).ToImmutableArray();
        if (scenario == "no-proof") previous = previous.SetItem(4, previous[4] with { CompletionKind = null });
        if (scenario == "partial") previous = previous.SetItem(4, previous[4] with { State = AdapterObservationState.Partial, CompletionKind = null });
        if (scenario is "no-failure" or "no-proof" or "partial")
        { Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, previous, ["failed", "pending"])); return; }
        var selection = AdapterRetryPolicy.Select(tasks, previous, ["failed", "pending"]);
        Assert.Equal(new[] { "gate", "failed", "pending" }, selection.SelectedIds);
        var current = previous.Select(item => selection.SelectedIds.Contains(item.TaskId)
            ? item with { State = AdapterObservationState.Succeeded, CompletionKind = AdapterCompletion.Completed } : item).ToImmutableArray();
        var merged = AdapterRetryPolicy.Merge(tasks, previous, selection, current);
        Assert.Equal(previous[2], merged[2]);
        Assert.Equal(AdapterObservationState.Succeeded, merged[4].State);
    }

    private static ImmutableArray<AdapterTask> Tasks() =>
    [Task("gate", [], AdapterWorkflowRole.Technical), Task("failed", ["gate"]) with { RetryPrerequisites = ["gate"] },
        Task("completed", []), Task("technical", [], AdapterWorkflowRole.Technical)];
    private static AdapterTask Task(string id, ImmutableArray<string> dependencies, AdapterWorkflowRole role = AdapterWorkflowRole.Business) =>
        new(id, id, true, true, dependencies, true, role) { Projection = new("main", "config.yaml", new([new ConfigurationProperty(id)])) };
    private static ImmutableArray<AdapterTaskObservation> Observations() =>
    [new("gate", AdapterObservationState.Failed, "explicit", default), new("failed", AdapterObservationState.Failed, "explicit", default),
        new("completed", AdapterObservationState.Succeeded, "completed", AdapterCompletion.Completed),
        new("technical", AdapterObservationState.Unknown, "technical_unknown", default)];
}

public sealed class AdapterRepetitionTests
{
    [Fact(DisplayName = "Retry Replays Login But Carries Completed Business Repetitions Without Repeating Successful Tasks")]
    public void ContinuesRemainingCount()
    {
        var tasks = Tasks(); var previous = Previous();
        var selection = AdapterRetryPolicy.Select(tasks, previous, ["finite", "pending"]);
        Assert.Equal(new[] { "login", "finite", "pending" }, selection.SelectedIds);
        Assert.Equal(new AdapterRepetitionOffset("finite", 1), Assert.Single(AdapterRepetitionPolicy.Offsets(tasks, previous, selection)));
        var current = previous.SetItem(0, new("login", AdapterObservationState.Succeeded, "login_replayed", default))
            .SetItem(1, new("done", AdapterObservationState.Unknown, "not_selected", default))
            .SetItem(2, new("finite", AdapterObservationState.Succeeded, "remaining_completed", AdapterCompletion.Completed) { CompletedRepetitions = 3 })
            .SetItem(3, new("pending", AdapterObservationState.Succeeded, "completed", AdapterCompletion.Completed));
        var merged = AdapterRetryPolicy.Merge(tasks, previous, selection, current);
        Assert.Equal(previous[1], merged[1]);
        Assert.Equal(3, merged[2].CompletedRepetitions);
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, merged, ["finite"]));
    }

    [Theory(DisplayName = "Finite Retry Rejects Missing Invalid Exhausted And Regressing Completed Counts")]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("exhausted")]
    [InlineData("exceeded")]
    [InlineData("success-before-limit")]
    [InlineData("regression")]
    public void RejectsUnprovenProgress(string fault)
    {
        var tasks = Tasks(); var previous = Previous();
        if (fault == "regression")
        {
            var selected = AdapterRetryPolicy.Select(tasks, previous, ["finite"]);
            var current = previous.SetItem(2, previous[2] with { CompletedRepetitions = 0 });
            Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Merge(tasks, previous, selected, current));
            return;
        }
        var count = fault switch { "missing" => (int?)null, "negative" => -1, "exhausted" => 3, "exceeded" => 4, _ => 2 };
        previous = previous.SetItem(2, previous[2] with { CompletedRepetitions = count,
            State = fault == "success-before-limit" ? AdapterObservationState.Succeeded : AdapterObservationState.Failed });
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, previous, ["finite"]));
    }

    [Fact(DisplayName = "Unobserved Retry Preserves Prior Count Without Authorizing Unknown Work To Replay")]
    public void RetainsUnknownProgress()
    {
        var tasks = Tasks(); var previous = Previous();
        var selected = AdapterRetryPolicy.Select(tasks, previous, ["finite"]);
        var current = previous.SetItem(2, new("finite", AdapterObservationState.Unknown, "output_incomplete", default));
        var merged = AdapterRetryPolicy.Merge(tasks, previous, selected, current);
        Assert.Equal(1, merged[2].CompletedRepetitions);
        Assert.Throws<ArgumentException>(() => AdapterRetryPolicy.Select(tasks, merged, ["finite"]));
    }

    [Theory(DisplayName = "Finite Count Authority Requires A Frozen Business Execution Occurrence")]
    [InlineData("technical")]
    [InlineData("unmapped")]
    [InlineData("limit")]
    public void RequiresFrozenOccurrence(string fault)
    {
        var tasks = Tasks(); var task = tasks[2];
        task = fault switch { "technical" => task with { WorkflowRole = AdapterWorkflowRole.Technical },
            "unmapped" => task with { ExecutionTaskId = null }, _ => task with { RepetitionLimit = 101 } };
        Assert.Throws<ArgumentException>(() => AdapterTaskPolicy.Freeze(tasks.SetItem(2, task)));
    }

    private static ImmutableArray<AdapterTask> Tasks() =>
    [Task("login") with { WorkflowRole = AdapterWorkflowRole.Technical }, Task("done"),
        Task("finite") with { RepetitionLimit = 3, Dependencies = ["login"], RetryPrerequisites = ["login"] }, Task("pending")];
    private static AdapterTask Task(string id) => new(id, id, true, true, [], true, global::NexusPipeline.Core.Extensions.AdapterWorkflowRole.Business)
    { ExecutionTaskId = "execution-" + id, Projection = new("main", "", new([new ConfigurationProperty(id)])) };
    private static ImmutableArray<AdapterTaskObservation> Previous() =>
    [new("login", AdapterObservationState.Succeeded, "login_completed", default), new("done", AdapterObservationState.Succeeded, "prior_completed", default),
        new("finite", AdapterObservationState.Failed, "second_failed", default) { CompletedRepetitions = 1 },
        new("pending", AdapterObservationState.Unknown, "queue_stopped", AdapterCompletion.NotExecuted)];
}
