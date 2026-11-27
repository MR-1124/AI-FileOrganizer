using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Persistence;

/// <summary>
/// Windows DPAPI (CurrentUser scope) credential store for unpackaged desktop deployments.
/// Encrypts the credential dictionary into an ACL-restricted file in LocalAppData.
/// Note: CurrentUser DPAPI secrets are bound to the signed-in Windows account on this machine and are not portable across users/PCs.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] AppEntropy = "AIFileOrganizer.DPAPI.Vault.v1"u8.ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _vaultFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DpapiSecretStore(string? vaultFilePath = null)
    {
        _vaultFilePath = string.IsNullOrWhiteSpace(vaultFilePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIFileOrganizer",
                "secrets.dpapi")
            : Path.GetFullPath(vaultFilePath);
    }

    public async Task<SecretStoreOperationResult> SaveSecretAsync(
        string secretKey,
        string secretValue,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, "Secret key cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(secretValue))
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, "Credential value cannot be empty.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.PlatformUnsupported, "DPAPI secret storage requires Windows.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (status, map, msg) = await ReadVaultMapInternalAsync(cancellationToken).ConfigureAwait(false);
            if (status is not (SecretReadStatus.Found or SecretReadStatus.NotFound))
            {
                return new SecretStoreOperationResult(false, status, msg);
            }

            map[secretKey.Trim()] = secretValue;
            await WriteVaultMapInternalAsync(map, cancellationToken).ConfigureAwait(false);
            return new SecretStoreOperationResult(true, SecretReadStatus.Found, "Credential saved securely with Windows DPAPI (CurrentUser).");
        }
        catch (UnauthorizedAccessException)
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.AccessDenied, "Access denied while writing credential vault.");
        }
        catch (CryptographicException)
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, "Windows DPAPI encryption failed while saving credential.");
        }
        catch (IOException ex)
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, $"I/O error writing credential vault: {ex.GetType().Name}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecretReadResult> GetSecretAsync(
        string secretKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return new SecretReadResult(SecretReadStatus.Error, null, "Secret key cannot be empty.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SecretReadResult(SecretReadStatus.PlatformUnsupported, null, "DPAPI secret storage requires Windows.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (status, map, msg) = await ReadVaultMapInternalAsync(cancellationToken).ConfigureAwait(false);
            if (status == SecretReadStatus.NotFound)
            {
                return new SecretReadResult(SecretReadStatus.NotFound, null, "No credentials have been saved yet.");
            }

            if (status != SecretReadStatus.Found)
            {
                return new SecretReadResult(status, null, msg);
            }

            if (!map.TryGetValue(secretKey.Trim(), out var value) || string.IsNullOrEmpty(value))
            {
                return new SecretReadResult(SecretReadStatus.NotFound, null, "No credential saved for this provider.");
            }

            return new SecretReadResult(SecretReadStatus.Found, value, "Credential available.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecretStoreOperationResult> DeleteSecretAsync(
        string secretKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, "Secret key cannot be empty.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.PlatformUnsupported, "DPAPI secret storage requires Windows.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (status, map, msg) = await ReadVaultMapInternalAsync(cancellationToken).ConfigureAwait(false);
            if (status == SecretReadStatus.NotFound)
            {
                return new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Credential was not present.");
            }

            if (status != SecretReadStatus.Found)
            {
                return new SecretStoreOperationResult(false, status, msg);
            }

            var removed = map.Remove(secretKey.Trim());
            if (!removed)
            {
                return new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Credential was not present.");
            }

            if (map.Count == 0 && File.Exists(_vaultFilePath))
            {
                File.Delete(_vaultFilePath);
            }
            else
            {
                await WriteVaultMapInternalAsync(map, cancellationToken).ConfigureAwait(false);
            }

            return new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Credential deleted.");
        }
        catch (UnauthorizedAccessException)
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.AccessDenied, "Access denied while updating credential vault.");
        }
        catch (IOException ex)
        {
            return new SecretStoreOperationResult(false, SecretReadStatus.Error, $"I/O error updating credential vault: {ex.GetType().Name}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> HasSecretAsync(string secretKey, CancellationToken cancellationToken = default)
    {
        var result = await GetSecretAsync(secretKey, cancellationToken).ConfigureAwait(false);
        return result.IsFound;
    }

    [SupportedOSPlatform("windows")]
    private async Task<(SecretReadStatus Status, Dictionary<string, string> Map, string Message)> ReadVaultMapInternalAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_vaultFilePath))
        {
            return (SecretReadStatus.NotFound, new Dictionary<string, string>(StringComparer.Ordinal), "Vault not created.");
        }

        byte[] encryptedBytes;
        try
        {
            encryptedBytes = await File.ReadAllBytesAsync(_vaultFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return (SecretReadStatus.AccessDenied, new Dictionary<string, string>(), "Access denied reading credential vault.");
        }
        catch (IOException)
        {
            return (SecretReadStatus.Error, new Dictionary<string, string>(), "Unable to read credential vault file.");
        }

        if (encryptedBytes.Length == 0)
        {
            return (SecretReadStatus.Corrupted, new Dictionary<string, string>(), "Credential vault file is empty or corrupted.");
        }

        byte[]? decryptedBytes = null;
        try
        {
            decryptedBytes = ProtectedData.Unprotect(encryptedBytes, AppEntropy, DataProtectionScope.CurrentUser);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(decryptedBytes, JsonOptions);
            if (map is null)
            {
                return (SecretReadStatus.Corrupted, new Dictionary<string, string>(), "Credential vault format is invalid.");
            }

            return (SecretReadStatus.Found, new Dictionary<string, string>(map, StringComparer.Ordinal), "OK");
        }
        catch (CryptographicException)
        {
            return (SecretReadStatus.Corrupted, new Dictionary<string, string>(),
                "Credential vault could not be decrypted for the current Windows user profile.");
        }
        catch (JsonException)
        {
            return (SecretReadStatus.Corrupted, new Dictionary<string, string>(), "Credential vault contents are corrupted.");
        }
        finally
        {
            if (decryptedBytes is not null)
            {
                CryptographicOperations.ZeroMemory(decryptedBytes);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task WriteVaultMapInternalAsync(
        Dictionary<string, string> map,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_vaultFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        byte[]? plainBytes = null;
        try
        {
            plainBytes = JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions);
            var protectedBytes = ProtectedData.Protect(plainBytes, AppEntropy, DataProtectionScope.CurrentUser);

            var tempPath = $"{_vaultFilePath}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tempPath, protectedBytes, cancellationToken).ConfigureAwait(false);
            ApplyCurrentUserOnlyAcl(tempPath);
            File.Move(tempPath, _vaultFilePath, overwrite: true);
            ApplyCurrentUserOnlyAcl(_vaultFilePath);
        }
        finally
        {
            if (plainBytes is not null)
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyCurrentUserOnlyAcl(string filePath)
    {
        try
        {
            var identity = WindowsIdentity.GetCurrent().User;
            if (identity is null)
            {
                return;
            }

            var fileInfo = new FileInfo(filePath);
            var security = fileInfo.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule existing in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                security.RemoveAccessRule(existing);
            }

            security.AddAccessRule(new FileSystemAccessRule(
                identity,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or PlatformNotSupportedException)
        {
            // Best-effort hardening on filesystems that do not support NTFS ACLs (e.g., exFAT).
        }
    }
}
