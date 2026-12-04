using System.Runtime.Versioning;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage.Secrets;

[SupportedOSPlatform("windows")]
internal sealed class PreparedDocumentCommit : IDisposable
{
    internal BoundSecretDocument Source { get; }
    internal byte[] Content { get; }
    internal IReadOnlyDictionary<Guid, SecretPayloadLease> Payloads { get; }
    internal List<SecretFieldRetirement> Retirements { get; } = [];

    internal PreparedDocumentCommit(RuntimeInstance instance, ContractReader contracts, PreparedSecretDocument prepared)
    {
        Source = new SecretDocumentFormat(instance, contracts).Read(prepared.Source.Reference);
        Content = new SecretDocumentFormat(instance, contracts).ReadContent(Source.Document);
        Payloads = prepared.Payloads;
        try
        {
            foreach (var change in Source.Document.Secrets)
            {
                if (change.Retirement is { } retirement)
                    Retirements.Add(SecretFieldRetirement.FromDescription(instance, change.OperationId, change.Before.SecretId!.Value, retirement));
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var retirement in Retirements) retirement.Dispose();
    }
}
