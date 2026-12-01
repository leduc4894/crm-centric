namespace Platform.Infrastructure.Secrets;

// Only the binding layer restores IDs from trusted persistence.
public readonly record struct SecretReference
{
    public Guid Id { get; }
    private SecretReference(Guid id) => Id = id;
    public static SecretReference Create() => new(Guid.NewGuid());
    internal static SecretReference Restore(Guid id) => id != Guid.Empty ? new(id) : throw new ArgumentException(nameof(id));
}

public enum SecretDirection { Inbound, Outbound }
public enum SecretStatus { Success, NotFound, Denied, Unavailable, OperatorRequired }

public sealed class SecretResult
{
    internal SecretResult(SecretStatus status, string reason, Guid correlationId, ReadOnlyMemory<byte> value = default)
        => (Status, Reason, CorrelationId, Value) = (status, reason, correlationId, value);

    public SecretStatus Status { get; }
    public string Reason { get; }
    public Guid CorrelationId { get; }
    public ReadOnlyMemory<byte> Value { get; }
}

public interface ISecretStore
{
    Task<SecretResult> ReadAsync(SecretReference reference, CancellationToken ct);
    Task<SecretResult> WriteAsync(SecretReference reference, ReadOnlyMemory<byte> value, CancellationToken ct);
    Task<SecretResult> RevokeAsync(SecretReference reference, CancellationToken ct);
}
