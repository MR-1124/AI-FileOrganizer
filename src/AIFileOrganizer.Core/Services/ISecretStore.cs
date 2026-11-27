namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Outcome status when reading a protected credential from <see cref="ISecretStore"/>.
/// </summary>
public enum SecretReadStatus
{
    Found = 0,
    NotFound = 1,
    Corrupted = 2,
    AccessDenied = 3,
    PlatformUnsupported = 4,
    Error = 5
}

/// <summary>
/// Result of reading a secret. Never includes secret material in <see cref="Message"/>.
/// </summary>
public sealed record SecretReadResult(
    SecretReadStatus Status,
    string? SecretValue,
    string Message)
{
    public bool IsFound => Status == SecretReadStatus.Found && !string.IsNullOrEmpty(SecretValue);
}

/// <summary>
/// Result of saving or deleting a secret.
/// </summary>
public sealed record SecretStoreOperationResult(
    bool Succeeded,
    SecretReadStatus Status,
    string Message);

/// <summary>
/// Windows-protected credential storage abstraction.
/// Never stores plaintext secrets in settings JSON, SQLite, or logs.
/// </summary>
public interface ISecretStore
{
    Task<SecretStoreOperationResult> SaveSecretAsync(
        string secretKey,
        string secretValue,
        CancellationToken cancellationToken = default);

    Task<SecretReadResult> GetSecretAsync(
        string secretKey,
        CancellationToken cancellationToken = default);

    Task<SecretStoreOperationResult> DeleteSecretAsync(
        string secretKey,
        CancellationToken cancellationToken = default);

    Task<bool> HasSecretAsync(
        string secretKey,
        CancellationToken cancellationToken = default);
}
