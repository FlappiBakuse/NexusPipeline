namespace NexusPipeline.Platform.Serialization;

public sealed class ContractReader
{
    public T Read<T>(ReadOnlyMemory<byte> bytes) => StrictJson.ReadContract<T>(bytes.Span);
}
