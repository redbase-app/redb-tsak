using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using redb.Core;
using redb.Core.Attributes;
using redb.Core.Exceptions;
using redb.Core.Models.Entities;
using redb.Tsak.Contracts;

namespace redb.Tsak.Core.Security;

/// <summary>
/// Props class for API key entries stored as redb objects.
/// </summary>
public class ApiKeyProps
{
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>
    /// Public identifier for revocation/listing. Unique per scheme via <c>[RedbUnique]</c>
    /// (a duplicate id in config surfaces loudly at seeding); nullable so legacy rows
    /// without an id stay outside the unique index. Mirrored to <c>note</c> for display.
    /// </summary>
    [RedbUnique]
    public string? Id { get; set; }

    public string Name { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string Roles { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>
/// Redb-backed API key store. Persists keys across restarts and cluster nodes.
/// The hash lives in <c>ValueUnique</c> — one record per key is enforced by the database
/// (concurrent seeding on several nodes cannot duplicate), and the lookup on every request
/// is a single probe of the unique index. <c>Props.Id</c> carries its own
/// <c>[RedbUnique]</c> key, so revocation resolves the record by one indexed probe too;
/// rotating a key's secret in config (same id, new hash) updates the id's record in place.
/// <c>value_string</c> still mirrors the hash for compatibility.
/// </summary>
public sealed class RedbApiKeyStore : IApiKeyStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RedbApiKeyStore> _logger;
    private readonly SemaphoreSlim _seedLock = new(1, 1);
    private volatile bool _seeded;

    public RedbApiKeyStore(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<RedbApiKeyStore> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// One-time per process: scheme sync, V4 legacy-key backfill, then seeding of pre-hashed
    /// keys from Tsak:Auth:Keys. Serialized and latched only AFTER success — the old code set
    /// the flag first, so a concurrent first request skipped ahead to key lookups that could
    /// not see un-backfilled legacy rows, and one mid-seed exception disabled legacy keys
    /// until restart.
    /// </summary>
    private async Task EnsureSeededAsync(CancellationToken ct = default)
    {
        if (_seeded) return;
        await _seedLock.WaitAsync(ct);
        try
        {
            if (_seeded) return;

            using (var scope = _scopeFactory.CreateScope())
            {
                var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();
                await redb.SyncSchemeAsync<ApiKeyProps>();
                await BackfillLegacyKeysAsync(redb, _logger);
            }

            foreach (var record in ApiKeyConfigReader.Read(_configuration, _logger))
            {
                var existing = await GetByHashInternalAsync(record.KeyHash, ct);
                // The bootstrap record follows its setting: set means active, so one revoked earlier (the
                // setting was removed for a while, or it was revoked through the API) is stored again.
                var reactivate = existing is { Revoked: true } && record.Id == AuthBootstrap.RecordId;
                if (existing is not null && !reactivate) continue;

                await SaveCoreAsync(record, ct);
                _logger.LogInformation("Seeded API key '{Name}' (id={Id}) from config", record.Name, record.Id);
            }

            await RevokeBootstrapKeyLeftBehindAsync();

            _seeded = true;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    /// <summary>
    /// A stored <c>bootstrap</c> record whose setting is gone is revoked: the key of a removed
    /// <c>Tsak:Auth:BootstrapKey</c> must not stay valid in the database.
    /// </summary>
    private async Task RevokeBootstrapKeyLeftBehindAsync()
    {
        if (AuthBootstrap.Key(_configuration) is not null) return;

        using var scope = _scopeFactory.CreateScope();
        var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();
        var obj = await redb.GetByUniqueAsync<ApiKeyProps>(p => p.Id, AuthBootstrap.RecordId);
        if (obj?.Props is null || obj.Props.Revoked) return;

        obj.Props.Revoked = true;
        obj.value_long = 1;
        await redb.SaveAsync(obj);
        _logger.LogWarning(
            "{Setting} is no longer set: the stored key '{Id}' is revoked", AuthBootstrap.KeyName, AuthBootstrap.RecordId);
    }

    /// <summary>
    /// The ONE home of the api-key legacy migration rule: stamp the hash into ValueUnique and
    /// the id from <c>note</c> into <c>Props.Id</c>. Called from the store's own ensure step
    /// (hosts without TsakHostedService) and from TsakHostedService startup.
    /// </summary>
    internal static Task BackfillLegacyKeysAsync(IRedbService redb, ILogger logger) =>
        Services.Storage.TsakUniqueBackfill.RunAsync<ApiKeyProps>(
            redb, o => o.ValueString ?? o.Props?.KeyHash,
            Services.Storage.TsakUniqueBackfill.DuplicatePolicy.DeleteLosers, logger,
            winner =>
            {
                if (winner.Props is not null && string.IsNullOrEmpty(winner.Props.Id))
                    winner.Props.Id = winner.note;
            });

    public async Task<ApiKeyRecord?> GetByHashAsync(string keyHash, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        return await GetByHashInternalAsync(keyHash, ct);
    }

    private async Task<ApiKeyRecord?> GetByHashInternalAsync(string keyHash, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();

        // The lookup is an exact comparison — case-sensitive on PostgreSQL, case-insensitive on SQL Server's
        // default collation. Both sides are normalised to the stored form so the same key behaves the same on
        // every provider: ApiKeyService.HashKey produces uppercase, and so does the config reader.
        keyHash = ApiKeyConfigReader.NormalizeHash(keyHash) ?? keyHash;

        var obj = await redb.Query<ApiKeyProps>()
            .WhereRedb(o => o.ValueUnique == keyHash)
            .FirstOrDefaultAsync();

        return obj is not null ? ToRecord(obj) : null;
    }

    public async Task<IReadOnlyList<ApiKeyRecord>> GetAllAsync(CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        using var scope = _scopeFactory.CreateScope();
        var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();

        var objects = await redb.Query<ApiKeyProps>().ToListAsync();
        return objects.Select(ToRecord).ToList();
    }

    public async Task SaveAsync(ApiKeyRecord record, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        await SaveCoreAsync(record, ct);
    }

    private async Task SaveCoreAsync(ApiKeyRecord record, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();

        RedbObject<ApiKeyProps> Compose() => new()
        {
            name = record.Name,
            ValueUnique = record.KeyHash,
            value_string = record.KeyHash,
            value_long = record.Revoked ? 1 : 0,
            note = record.Id,
            Props = ToProps(record)
        };

        try
        {
            await redb.SaveByUniqueAsync(Compose());
        }
        catch (RedbUniqueViolationException uve) when (uve.Kind == RedbUniqueViolationKind.Property)
        {
            // First-class discrimination by the core: an ObjectKey race is retried by the
            // core itself, so what reaches us classified as Property is the [RedbUnique] Id
            // index — the id already exists under a DIFFERENT hash, i.e. key rotation (same id,
            // new secret in config). Update the id's record in place — the row swaps its hash
            // key; pre-fix this threw into the auth path and the rotated key never worked.
            var existing = string.IsNullOrEmpty(record.Id)
                ? null
                : await redb.GetByUniqueAsync<ApiKeyProps>(p => p.Id, record.Id);
            if (existing is null)
                throw;

            _logger.LogInformation("API key id '{Id}' rotated: replacing its stored hash", record.Id);
            var updated = Compose();
            updated.id = existing.id;
            await redb.SaveAsync(updated);
        }
    }

    public async Task<bool> RevokeAsync(string id, CancellationToken ct = default)
    {
        // Revocation of a legacy key depends on the backfill having stamped Props.Id — this was
        // the one method that skipped the ensure step.
        await EnsureSeededAsync(ct);
        using var scope = _scopeFactory.CreateScope();
        var redb = scope.ServiceProvider.GetRequiredService<IRedbService>();

        var obj = await redb.GetByUniqueAsync<ApiKeyProps>(p => p.Id, id);
        if (obj is null) return false;

        obj.Props!.Revoked = true;
        obj.value_long = 1;
        await redb.SaveAsync(obj);
        return true;
    }

    // ── Mapping helpers ──────────────────────────────────────────────

    private static ApiKeyRecord ToRecord(RedbObject<ApiKeyProps> obj)
    {
        var props = obj.Props!;
        return new ApiKeyRecord
        {
            Id = props.Id ?? obj.note ?? "",
            KeyHash = props.KeyHash,
            Name = props.Name,
            UserId = props.UserId,
            Roles = props.Roles,
            CreatedAt = props.CreatedAt,
            ExpiresAt = props.ExpiresAt,
            Revoked = props.Revoked
        };
    }

    private static ApiKeyProps ToProps(ApiKeyRecord record) => new()
    {
        KeyHash = record.KeyHash,
        Id = string.IsNullOrEmpty(record.Id) ? null : record.Id,
        Name = record.Name,
        UserId = record.UserId,
        Roles = record.Roles,
        CreatedAt = record.CreatedAt,
        ExpiresAt = record.ExpiresAt,
        Revoked = record.Revoked
    };
}
