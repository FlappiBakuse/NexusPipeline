using NexusPipeline.Core.Automation;

namespace NexusPipeline.Platform.Automation;

public sealed record AutomationControlChange(Guid OperationId, AutomationChanges Changes);
internal sealed record AutomationControlReorder(Guid OperationId, AutomationReorder Reorder);
