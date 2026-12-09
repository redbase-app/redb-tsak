using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using redb.Tsak.Client;
using redb.Tsak.Contracts;
using redb.Tsak.Web.Pro;

namespace redb.Tsak.Web.Services;

/// <summary>
/// Standalone implementation of <see cref="INodeClientProvider"/>.
/// Reads node URLs from config (<c>Tsak:Web:Nodes[]</c> or <c>Tsak:Web:StandaloneUrl</c> fallback).
/// No redb, no database — pure config-driven.
/// <para>
/// A node's status comes from a call to the node: <c>GET /api/health/live</c>, the probe the worker answers
/// without a key. The answer is kept for <c>Tsak:Web:NodeProbe:CacheSeconds</c> (default 5), so a page that
/// loads the topology on every refresh does not call the node each time; the call waits at most
/// <c>Tsak:Web:NodeProbe:TimeoutSeconds</c> (default 2).
/// </para>
/// </summary>
public sealed class StandaloneClientProvider : INodeClientProvider
{
    private const string ProbePath = "api/health/live";

    /// <summary>The worker's setting of its bootstrap API key; read here only when no node list is configured.</summary>
    private const string BootstrapKeyName = "Tsak:Auth:BootstrapKey";

    private readonly IConfiguration _configuration;
    private readonly ILogger<StandaloneClientProvider> _logger;
    private readonly ConcurrentDictionary<string, TsakApiClient> _clients = new();
    private readonly ConcurrentDictionary<string, TsakApiClient> _controlClients = new();
    private readonly HttpClient _probeHttp;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _probeCache;
    private readonly object _probeLock = new();
    private Task? _probeInFlight;
    private DateTimeOffset _probedAt;
    private ClusterTopology? _topology;
    private volatile bool _hasNodeList;

    public StandaloneClientProvider(
        IConfiguration configuration,
        ILogger<StandaloneClientProvider> logger)
    {
        _configuration = configuration;
        _logger = logger;
        _probeTimeout = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Tsak:Web:NodeProbe:TimeoutSeconds", 2)));
        _probeCache = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("Tsak:Web:NodeProbe:CacheSeconds", 5)));
        _probeHttp = new HttpClient { Timeout = _probeTimeout };
    }

    /// <inheritdoc />
    public bool IsCluster => false;

    /// <inheritdoc />
    public ClusterTopology? Topology => _topology;

    /// <summary>The nodes of the configuration, as the topology lists them. No call to a node.</summary>
    public IReadOnlyList<NodeInfo> ConfiguredNodes => EnsureTopology().Nodes;

    /// <inheritdoc />
    public async Task<ClusterTopology> LoadTopologyAsync(bool forceRefresh = false)
    {
        var topology = EnsureTopology();
        await ProbeAsync(topology, forceRefresh);
        return topology;
    }

    /// <summary>
    /// The topology of the configuration. A node starts as not online with no reason given: its status is not
    /// known until the first probe.
    /// </summary>
    private ClusterTopology EnsureTopology()
    {
        if (_topology is { } existing)
            return existing;

        var nodes = new List<NodeInfo>();

        // Try Tsak:Web:Nodes[] array first
        var nodesSection = _configuration.GetSection("Tsak:Web:Nodes");
        if (nodesSection.Exists())
        {
            var children = nodesSection.GetChildren().ToList();
            foreach (var child in children)
            {
                var id = child["Id"] ?? $"node-{children.IndexOf(child) + 1}";
                var url = child["Url"];
                if (string.IsNullOrEmpty(url)) continue;

                nodes.Add(new NodeInfo
                {
                    NodeId = id,
                    Hostname = id,
                    ApiEndpoint = url,
                    Status = NodeStatus.Offline,
                    StartedAt = DateTimeOffset.UtcNow
                });
            }
        }

        // Fallback: Tsak:Web:StandaloneUrl (single node, backward compatibility)
        _hasNodeList = nodes.Count > 0;
        if (nodes.Count == 0)
        {
            var standaloneUrl = _configuration["Tsak:Web:StandaloneUrl"] ?? "http://localhost:9090";
            nodes.Add(new NodeInfo
            {
                NodeId = "default",
                Hostname = "localhost",
                ApiEndpoint = standaloneUrl,
                Status = NodeStatus.Offline,
                StartedAt = DateTimeOffset.UtcNow
            });
        }

        var topology = new ClusterTopology
        {
            ClusterName = "standalone",
            Nodes = nodes,
            Groups = [],
            Assignments = [],
            Leader = null
        };

        var winner = Interlocked.CompareExchange(ref _topology, topology, null) ?? topology;
        if (ReferenceEquals(winner, topology))
            _logger.LogDebug("Standalone topology loaded: {NodeCount} node(s)", nodes.Count);
        return winner;
    }

    /// <summary>
    /// Probes every node unless the last probe is fresh. Concurrent callers share one round of calls.
    /// </summary>
    private Task ProbeAsync(ClusterTopology topology, bool forceRefresh)
    {
        lock (_probeLock)
        {
            if (_probeInFlight is { IsCompleted: false } running)
                return running;
            if (!forceRefresh && _probedAt != default && DateTimeOffset.UtcNow - _probedAt < _probeCache)
                return Task.CompletedTask;
            return _probeInFlight = ProbeAllAsync(topology);
        }
    }

    private async Task ProbeAllAsync(ClusterTopology topology)
    {
        await Task.WhenAll(topology.Nodes.Select(ProbeNodeAsync));
        _probedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// One call to the node's liveness probe. Online and a new last heartbeat only on a success answer; otherwise
    /// the node is offline, the last heartbeat stays the time of the last answer, and the reason is kept.
    /// </summary>
    private async Task ProbeNodeAsync(NodeInfo node)
    {
        string? reason;
        try
        {
            var uri = new Uri(node.ApiEndpoint.TrimEnd('/') + "/" + ProbePath);
            using var response = await _probeHttp.GetAsync(uri);
            reason = response.IsSuccessStatusCode
                ? null
                : $"answered HTTP {(int)response.StatusCode} to /{ProbePath}";
        }
        catch (TaskCanceledException)
        {
            reason = $"no answer from {node.ApiEndpoint} within {_probeTimeout.TotalSeconds:0} s";
        }
        catch (HttpRequestException ex)
        {
            reason = $"cannot reach {node.ApiEndpoint}: {(ex.InnerException ?? ex).Message}";
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            reason = $"'{node.ApiEndpoint}' is not a valid address";
        }

        if (reason is null)
        {
            node.Status = NodeStatus.Online;
            node.LastHeartbeat = DateTimeOffset.UtcNow;
            node.StatusReason = null;
            return;
        }

        if (node.Status == NodeStatus.Online || node.StatusReason is null)
            _logger.LogWarning("Node {NodeId} is not reachable: {Reason}", LogValue.Of(node.NodeId), reason);
        node.Status = NodeStatus.Offline;
        node.StatusReason = reason;
    }

    /// <inheritdoc />
    public TsakApiClient? GetClient(string nodeId) => Resolve(nodeId, _clients, controlTimeout: false);

    /// <inheritdoc />
    public TsakApiClient? GetControlClient(string nodeId) => Resolve(nodeId, _controlClients, controlTimeout: true);

    private TsakApiClient? Resolve(string nodeId, ConcurrentDictionary<string, TsakApiClient> cache, bool controlTimeout)
    {
        if (cache.TryGetValue(nodeId, out var client))
            return client;

        // Deep link on a fresh process: the config topology is cheap — build it now instead
        // of returning a dead page until another page happens to load it.
        var node = EnsureTopology().Nodes.FirstOrDefault(n => n.NodeId == nodeId);
        if (node is null || string.IsNullOrEmpty(node.ApiEndpoint))
        {
            _logger.LogWarning("GetClient({NodeId}): node not found in standalone config", LogValue.Of(nodeId));
            return null;
        }

        // Check for per-node ApiKey in config
        var nodesSection = _configuration.GetSection("Tsak:Web:Nodes");
        string? apiKey = null;
        if (nodesSection.Exists())
        {
            foreach (var child in nodesSection.GetChildren())
            {
                if (child["Id"] == nodeId || child["Url"] == node.ApiEndpoint)
                {
                    apiKey = child["ApiKey"];
                    break;
                }
            }
        }

        // No node list: the one worker at StandaloneUrl. The dashboard then presents the worker's bootstrap key
        // when its own configuration carries it, which it does where both run from one environment (the stack
        // image): one variable turns authentication on for the worker and lets the dashboard through.
        if (!_hasNodeList)
        {
            var bootstrapKey = _configuration[BootstrapKeyName];
            if (!string.IsNullOrWhiteSpace(bootstrapKey))
                apiKey = bootstrapKey;
        }

        // GetOrAdd so a racing second resolve never leaks the losing client's sockets.
        // Control clients get the patient timeout.
        var timeout = controlTimeout
            ? TimeSpan.FromSeconds(_configuration.GetValue("Tsak:Web:ControlTimeoutSeconds", 60))
            : (TimeSpan?)null;
        return cache.GetOrAdd(nodeId, _ => new TsakApiClient(node.ApiEndpoint, apiKey, timeout));
    }

    /// <inheritdoc />
    public Task<bool> RemoveNodeAsync(string nodeId) => Task.FromResult(false);

    public Task<bool> SetCordonedAsync(string nodeId, bool cordoned) => Task.FromResult(false);

    public void Dispose()
    {
        foreach (var cache in new[] { _clients, _controlClients })
        {
            foreach (var client in cache.Values)
                client.Dispose();
            cache.Clear();
        }
        _probeHttp.Dispose();
    }
}
