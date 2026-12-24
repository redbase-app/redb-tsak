using Microsoft.Extensions.Configuration;
using redb.Core;
using redb.Route.Abstractions;
using redb.Route.RedbCore;
using redb.Tsak.Core.Contracts;
using redb.Tsak.Core.Services.Storage;

namespace redb.Tsak.Core.Services;

/// <summary>
/// What an operator left behind with start and stop: whether a context starts with the node, and which routes
/// are held stopped or started against their definition. In a cluster (<c>Tsak:Cluster:Enabled</c>) the record
/// belongs to the node the operator acted on — its key carries the node id — so stopping a context on one node
/// leaves the other nodes alone. Outside a cluster the keys are the plain ones, as they always were.
/// <para>
/// Reading goes from the node's own record to the cluster-wide one. A cluster-wide record is what a version
/// before per-node state wrote: it keeps acting on every node that has not written its own record for that
/// context or route, and it goes when the context is removed or its route states are reset.
/// </para>
/// </summary>
public sealed class TsakNodeState
{
    internal const string ContextAutoStartPrefix = "context:autostart:";
    internal const string RouteSuspendedPrefix = "route:suspended:";
    internal const string RouteStartedPrefix = "route:started:";

    private static readonly string[] Kinds = [ContextAutoStartPrefix, RouteSuspendedPrefix, RouteStartedPrefix];

    private readonly ITsakStateStore _store;

    /// <summary><c>node:{nodeId}:</c> in a cluster, empty outside one.</summary>
    private readonly string _nodePrefix;

    public TsakNodeState(ITsakStateStore store, IConfiguration? configuration)
    {
        _store = store;
        _nodePrefix = configuration is not null && configuration.GetValue<bool>("Tsak:Cluster:Enabled")
            ? NodePrefixOf(TsakNodeIdentity.Resolve(configuration))
            : string.Empty;
    }

    /// <summary>The state of the node a controller runs on, from the services of its context.</summary>
    internal static TsakNodeState? From(IRouteContext context) =>
        context.GetService<ITsakStateStore>() is { } store
            ? new TsakNodeState(store, context.GetService<IConfiguration>())
            : null;

    private bool PerNode => _nodePrefix.Length > 0;

    private static string NodePrefixOf(string nodeId) => $"node:{nodeId}:";

    private string RouteKey(string kindPrefix, string contextName, string routeId) =>
        _nodePrefix + kindPrefix + contextName + ":" + routeId;

    // ── Context autostart ──

    /// <summary>The recorded autostart of a context: the node's own record, else the cluster-wide one.</summary>
    public async Task<string?> GetContextAutoStartAsync(string contextName)
    {
        var key = ContextAutoStartPrefix + contextName;
        if (PerNode && await _store.GetAsync(_nodePrefix + key).ConfigureAwait(false) is { } own)
            return own;
        return await _store.GetAsync(key).ConfigureAwait(false);
    }

    public Task SetContextAutoStartAsync(string contextName, bool autoStart) =>
        _store.SetAsync(_nodePrefix + ContextAutoStartPrefix + contextName, autoStart ? "true" : "false");

    // ── Route state ──

    /// <summary>
    /// What the records say about the routes of a context: <c>false</c> held stopped, <c>true</c> started,
    /// <c>null</c> as the definition says. The node's own record wins over the cluster-wide one. A
    /// <c>.Cluster(true)</c> route is no exception: stopped on a node, it is not taken by that node and
    /// runs on another.
    /// </summary>
    public async Task<Func<string, bool?>> LoadRouteStatesAsync(string contextName)
    {
        (HashSet<string> Suspended, HashSet<string> Started)? own =
            PerNode ? await LoadAsync(_nodePrefix, contextName).ConfigureAwait(false) : null;
        var shared = await LoadAsync(string.Empty, contextName).ConfigureAwait(false);

        return routeId => own is not null && Decide(own.Value, routeId) is { } mine ? mine : Decide(shared, routeId);

        static bool? Decide((HashSet<string> Suspended, HashSet<string> Started) records, string routeId) =>
            records.Suspended.Contains(routeId) ? false
            : records.Started.Contains(routeId) ? true
            : null;
    }

    private async Task<(HashSet<string> Suspended, HashSet<string> Started)> LoadAsync(string scope, string contextName)
    {
        var suspendedPrefix = scope + RouteSuspendedPrefix + contextName + ":";
        var startedPrefix = scope + RouteStartedPrefix + contextName + ":";
        var suspended = await _store.GetByPrefixAsync(suspendedPrefix).ConfigureAwait(false);
        var started = await _store.GetByPrefixAsync(startedPrefix).ConfigureAwait(false);
        return (
            new HashSet<string>(suspended.Keys.Select(k => k[suspendedPrefix.Length..]), StringComparer.Ordinal),
            new HashSet<string>(started.Keys.Select(k => k[startedPrefix.Length..]), StringComparer.Ordinal));
    }

    /// <summary>Records that the operator stopped the route: it stays stopped over a restart of its context.</summary>
    public async Task SetRouteSuspendedAsync(string contextName, string routeId)
    {
        await _store.SetAsync(RouteKey(RouteSuspendedPrefix, contextName, routeId), "true").ConfigureAwait(false);
        await _store.RemoveAsync(RouteKey(RouteStartedPrefix, contextName, routeId)).ConfigureAwait(false);
    }

    /// <summary>Records that the operator started the route: it starts with its context whatever its definition says.</summary>
    public async Task SetRouteStartedAsync(string contextName, string routeId)
    {
        await _store.RemoveAsync(RouteKey(RouteSuspendedPrefix, contextName, routeId)).ConfigureAwait(false);
        await _store.SetAsync(RouteKey(RouteStartedPrefix, contextName, routeId), "true").ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the node's records of routes the context no longer has. In a cluster the cluster-wide records
    /// are left alone: another node may run a package version that still has the route.
    /// </summary>
    public async Task<int> RemoveOrphanRouteStatesAsync(string contextName, IReadOnlyCollection<string> routeIds)
    {
        var removed = 0;
        foreach (var kind in new[] { RouteSuspendedPrefix, RouteStartedPrefix })
        {
            var prefix = _nodePrefix + kind + contextName + ":";
            foreach (var key in (await _store.GetByPrefixAsync(prefix).ConfigureAwait(false)).Keys)
            {
                if (routeIds.Contains(key[prefix.Length..]))
                    continue;
                await _store.RemoveAsync(key).ConfigureAwait(false);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>
    /// Removes the route records of a context: the node's own and the cluster-wide ones, so the routes of the
    /// context follow their definitions again.
    /// </summary>
    public async Task ResetRouteStatesAsync(string contextName)
    {
        foreach (var scope in Scopes())
        foreach (var kind in new[] { RouteSuspendedPrefix, RouteStartedPrefix })
        foreach (var key in (await _store.GetByPrefixAsync(scope + kind + contextName + ":").ConfigureAwait(false)).Keys)
            await _store.RemoveAsync(key).ConfigureAwait(false);
    }

    /// <summary>Removes everything recorded for a context: autostart and route records, the node's own and the cluster-wide.</summary>
    public async Task RemoveContextStateAsync(string contextName)
    {
        foreach (var scope in Scopes())
            await _store.RemoveAsync(scope + ContextAutoStartPrefix + contextName).ConfigureAwait(false);
        await ResetRouteStatesAsync(contextName).ConfigureAwait(false);
    }

    /// <summary>Removes the autostart records of anonymous contexts (<c>_dyn_</c> in the name), which never come back.</summary>
    public async Task<int> RemoveAnonymousContextStatesAsync()
    {
        var removed = 0;
        foreach (var scope in Scopes())
        foreach (var key in (await _store.GetByPrefixAsync(scope + ContextAutoStartPrefix).ConfigureAwait(false)).Keys)
        {
            if (!key.Contains("_dyn_", StringComparison.Ordinal))
                continue;
            await _store.RemoveAsync(key).ConfigureAwait(false);
            removed++;
        }
        return removed;
    }

    private IEnumerable<string> Scopes() => PerNode ? [_nodePrefix, string.Empty] : [string.Empty];

    /// <summary>
    /// Removes the state records of a node that is removed from the node registry. The only place a node's
    /// records go without the node itself removing them: a record lives as long as its node id does.
    /// </summary>
    public static async Task<int> RemoveNodeRecordsAsync(IRedbService redb, string clusterName, string nodeId)
    {
        var prefix = clusterName + ":" + NodePrefixOf(nodeId);
        var records = await redb.Query<TsakStateProps>()
            .WhereRedb(o => o.ValueUnique!.StartsWith(prefix))
            .ToListAsync()
            .ConfigureAwait(false);

        var removed = 0;
        foreach (var record in records)
        {
            // The server-side prefix is case-insensitive on some providers, and a node id may itself be the
            // head of another ("a" and "a:b"): only a key that continues with a known kind is this node's.
            if (record.ValueUnique is not { } stored || !stored.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (!Kinds.Any(kind => stored.AsSpan(prefix.Length).StartsWith(kind, StringComparison.Ordinal)))
                continue;
            await redb.DeleteAsync(record).ConfigureAwait(false);
            removed++;
        }
        return removed;
    }
}
