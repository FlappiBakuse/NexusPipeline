namespace NexusPipeline.Platform.Storage.Secrets;

public enum SecretPreparationPoint { CiphertextFlushed, Published }
public interface ISecretPreparationObserver { void Reached(SecretPreparationPoint point, Guid operationId); }
