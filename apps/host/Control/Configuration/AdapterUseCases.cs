using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Host.Control.Configuration;

[SupportedOSPlatform("windows")]
internal sealed class AdapterUseCases(ITaskAdapterPort adapters)
{
    internal async Task<object> ExecuteAsync(AuthenticatedControlRequest request, string action, ControlAdapterCommand body, CancellationToken readCancellation)
    {
        void Current() => request.Require(action is "previewRepair" or "applyRepair" ? ControlCapability.ConfigurationRepair : ControlCapability.ConfigurationRead);
        Current();
        var selection = Selection(body.Selection);
        switch (action)
        {
            case "discover":
                return await adapters.DiscoverAsync(request.SubjectId, selection, readCancellation, Current);
            case "propose":
            {
                var result = await adapters.ProposeConfigurationAsync(request.SubjectId, selection, readCancellation, Current);
                return new { result.Source, result.Diagnostics, result.ProposalDigest,
                    candidates = result.Patches.Select((item, index) => new { index, item.Binding.ResourceId,
                        expectedRevision = item.Binding.Revision, item.Binding.SourceSha256, editCount = item.Edits.Length }).ToArray() };
            }
            case "previewRepair":
                return await adapters.PreviewRepairAsync(request.SubjectId, selection,
                    (int)body.CandidateIndex!.Value, body.ProposalDigest!, readCancellation, Current);
            case "applyRepair":
            {
                var saved = await adapters.ApplyRepairAsync(request.SubjectId, selection,
                    (int)body.CandidateIndex!.Value, body.ProposalDigest!,
                    DateTimeOffset.UtcNow, CancellationToken.None, Current);
                return new { saved.OperationId, saved.Saved.Address.BindingId, saved.Saved.Address.ResourceId,
                    saved.Saved.Revision, saved.HasChanges, saved.IsNew };
            }
            default: throw new ControlRequestException(404, "control_not_found");
        }
    }

    private static AdapterSelection Selection(ControlAdapterCommandSelection value) => new(
        ControlRequestBody.Uuid(value.OperationId), ControlRequestBody.Uuid(value.BindingId),
        value.ExpectedBindingRevision, value.ExtensionId, value.ExpectedInstalledRevision,
        value.Resources.Select(item => new AdapterResourceSelection(item.ResourceId, item.ExpectedRevision, item.RelativePath)).ToImmutableArray(),
        value.ConfigurationIntents?.Select(ConfigurationPatchReader.Decode).ToImmutableArray() ?? []);
}
