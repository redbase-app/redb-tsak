using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace redb.Tsak.Core.Security;

/// <summary>
/// API authentication from one setting: <c>Tsak:Auth:BootstrapKey</c> holds an API key in plain text. When it is
/// set the worker turns key authentication on, computes the hash itself and keeps an administrator key record
/// with the id <c>bootstrap</c>. <c>Tsak:Auth:Enabled</c>, <c>Tsak:Auth:Secret</c> and <c>Tsak:Auth:Keys</c> keep
/// their meaning; none of them is needed for this path.
/// <para>
/// The secret the key hashes are computed with is <c>Tsak:Auth:Secret</c> when it is set. Without it the secret is
/// derived from the bootstrap key, so changing the bootstrap key then invalidates every key issued through the
/// API as well. The derivation is an HMAC of a fixed label keyed with the bootstrap key, so the derived secret
/// and the stored hash of the key are values of two different functions of it.
/// </para>
/// </summary>
internal static class AuthBootstrap
{
    /// <summary>The setting that holds the bootstrap key.</summary>
    public const string KeyName = "Tsak:Auth:BootstrapKey";

    /// <summary>The id of the key record made from the setting. Reserved: an entry of <c>Tsak:Auth:Keys</c> cannot use it.</summary>
    public const string RecordId = "bootstrap";

    /// <summary>The shortest bootstrap key the worker accepts.</summary>
    public const int MinKeyLength = 16;

    private const string SecretKeyName = "Tsak:Auth:Secret";
    private static readonly byte[] SecretLabel = Encoding.UTF8.GetBytes("redb.Tsak/auth-secret/v1");

    /// <summary>The bootstrap key as configured, or null when the setting is absent or blank.</summary>
    public static string? Key(IConfiguration configuration)
    {
        var key = configuration[KeyName];
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    /// <summary>Whether key authentication is on: a bootstrap key turns it on whatever <c>Tsak:Auth:Enabled</c> says.</summary>
    public static bool AuthEnabled(IConfiguration configuration) =>
        Key(configuration) is not null || configuration.GetValue("Tsak:Auth:Enabled", false);

    /// <summary>Whether <c>Tsak:Auth:Enabled</c> is set to false while a bootstrap key is configured.</summary>
    public static bool OverridesExplicitDisable(IConfiguration configuration) =>
        Key(configuration) is not null
        && bool.TryParse(configuration["Tsak:Auth:Enabled"], out var enabled) && !enabled;

    /// <summary>Whether the secret of the key hashes is derived from the bootstrap key (no <c>Tsak:Auth:Secret</c>).</summary>
    public static bool SecretIsDerived(IConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration[SecretKeyName]) && Key(configuration) is not null;

    /// <summary>
    /// The secret the key hashes are computed with: <c>Tsak:Auth:Secret</c>, else the one derived from the
    /// bootstrap key, else null.
    /// </summary>
    public static byte[]? Secret(IConfiguration configuration)
    {
        var secret = configuration[SecretKeyName];
        if (!string.IsNullOrWhiteSpace(secret))
            return Encoding.UTF8.GetBytes(secret);

        return Key(configuration) is { } key
            ? HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), SecretLabel)
            : null;
    }

    /// <summary>
    /// The administrator key record of the bootstrap key, or null when the setting is absent.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The key is shorter than <see cref="MinKeyLength"/> characters, or an entry of <c>Tsak:Auth:Keys</c> uses the
    /// reserved id.
    /// </exception>
    public static ApiKeyRecord? Record(IConfiguration configuration)
    {
        if (Key(configuration) is not { } key)
            return null;

        if (key.Length < MinKeyLength)
            throw new InvalidOperationException(
                $"{KeyName} is {key.Length} character(s) long; it must be at least {MinKeyLength}. " +
                "Set a longer key, or remove the setting to run without it.");

        foreach (var entry in configuration.GetSection("Tsak:Auth:Keys").GetChildren())
        {
            if (string.Equals(entry["Id"]?.Trim(), RecordId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The API key at {entry.Path} uses the id '{RecordId}', which belongs to the key of {KeyName}. " +
                    $"Give the entry another Id, or remove {KeyName}.");
        }

        return new ApiKeyRecord
        {
            Id = RecordId,
            KeyHash = ApiKeyService.HashKey(Secret(configuration)!, key),
            Name = $"Bootstrap key ({KeyName})",
            Roles = TsakRoles.Admin,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
