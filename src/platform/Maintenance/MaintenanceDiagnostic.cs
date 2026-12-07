using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Maintenance;

internal static class MaintenanceDiagnostic
{
    internal static void Record(RuntimeInstance? instance, Guid operationId, string component, string stage, Exception? error,
        Exception? cleanup, int? exitCode)
    {
        if (instance is null || operationId == Guid.Empty) return;
        if (component is not ("startup" or "helper" or "controller" or "restart") || stage.Length is < 1 or > 40 ||
            stage.Any(value => !(char.IsAsciiLetterOrDigit(value) || value == '-'))) throw new ArgumentException("Invalid maintenance stage");
        try
        {
            var code = error is null ? null : error.Message.Length is > 0 and <= 120 &&
                (error.Message.StartsWith("maintenance_", StringComparison.Ordinal) ||
                 error.Message.StartsWith("host_restart_", StringComparison.Ordinal)) && error.Message.All(value =>
                value is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? error.Message : "startup_failed";
            var text = JsonSerializer.Serialize(new { instance.InstanceId, operationId, component, stage, code,
                errorType = error?.GetType().Name, errorCode = error?.HResult,
                calls = error is null ? null : ExecutionFailureTrace.Describe(error, false),
                cleanup = cleanup is null ? null : ExecutionFailureTrace.Describe(cleanup, false), exitCode,
                processId = Environment.ProcessId, recordedAt = DateTimeOffset.UtcNow },
                new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            new RuntimeDiagnosticLog(instance, maintenance: true).Append(text, newLine: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}
