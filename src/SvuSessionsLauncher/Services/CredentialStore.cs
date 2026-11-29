using System.IO;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Stores the "remember my password" secret. Implementations must encrypt at
/// rest; passwords are never written in plain text.
/// </summary>
public interface ICredentialStore
{
    void Save(string username, string password);
    string? Load(string username);
    void Remove(string username);
}

/// <summary>
/// Windows DPAPI-backed credential store. Secrets are encrypted with
/// <see cref="System.Security.Cryptography.ProtectedData"/> scoped to the
/// current user, so another account on the same machine cannot read them.
/// </summary>
public sealed class DpapiCredentialStore : ICredentialStore
{
    private static readonly byte[] Entropy = "SVU.Sessions.Launcher.v2"u8.ToArray();
    private readonly string _storePath;

    /// <summary>Uses the live per-user credential file.</summary>
    public DpapiCredentialStore()
        : this(AppPaths.CredentialsFile)
    {
    }

    /// <summary>
    /// Stores credentials at an explicit file. Kept separate so the audit
    /// harness can exercise clear, corrupt, and atomic-replace behavior
    /// without touching the live profile.
    /// </summary>
    internal DpapiCredentialStore(string storePath)
    {
        _storePath = storePath;
    }

    public void Save(string username, string password)
    {
        if (string.IsNullOrEmpty(username) || password is null)
        {
            return;
        }

        var table = ReadAll();
        try
        {
            var protectedBytes = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(password), Entropy,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            table[username] = Convert.ToBase64String(protectedBytes);
            WriteAll(table);
        }
        catch (Exception ex)
        {
            // A broken DPAPI profile must not fail a sign-in that the service
            // already accepted. The password simply is not remembered; log the
            // failure without the secret so the cause is still visible.
            Log.Write($"credential save failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public string? Load(string username)
    {
        if (string.IsNullOrEmpty(username))
        {
            return null;
        }

        var table = ReadAll();
        if (!table.TryGetValue(username, out var encoded))
        {
            return null;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(encoded);
            var plain = System.Security.Cryptography.ProtectedData.Unprotect(
                protectedBytes, Entropy,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public void Remove(string username)
    {
        if (string.IsNullOrEmpty(username))
        {
            return;
        }

        var table = ReadAll();
        if (table.Remove(username))
        {
            WriteAll(table);
        }
    }

    private Dictionary<string, string> ReadAll()
    {
        try
        {
            if (File.Exists(_storePath))
            {
                var json = File.ReadAllText(_storePath);
                var parsed = System.Text.Json.JsonSerializer
                    .Deserialize<Dictionary<string, string>>(json);
                if (parsed is not null)
                {
                    // A hand-edited file can hold the same account in two
                    // casings. The parsed map keeps both, and a case-insensitive
                    // map would throw on the duplicate, wiping every credential
                    // on the next save. Fold them last-wins instead.
                    var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in parsed)
                    {
                        table[pair.Key] = pair.Value;
                    }

                    return table;
                }
            }
        }
        catch
        {
            // Fall through to an empty table.
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private void WriteAll(Dictionary<string, string> table)
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(table);
            AtomicFile.WriteAllText(_storePath, json);
        }
        catch
        {
            // Best-effort persistence.
        }
    }
}
