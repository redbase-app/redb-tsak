using redb.Tsak.Web.Pro;

namespace redb.Tsak.Web.Services;

/// <summary>
/// What the dashboard's startup line names as the workers it calls.
/// </summary>
public static class DashboardTargets
{
    /// <summary>
    /// The management API addresses the dashboard calls: in standalone mode the nodes of <c>Tsak:Web:Nodes</c>, or
    /// <c>Tsak:Web:StandaloneUrl</c> when there are none; in cluster mode the nodes are read from the cluster records
    /// at run time, so the line says that and names no address.
    /// </summary>
    public static string Describe(INodeClientProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        if (provider.IsCluster)
            return "the nodes registered in the cluster database";

        // The standalone nodes come from configuration alone; the line is written without a call to them.
        var nodes = provider is StandaloneClientProvider standalone
            ? standalone.ConfiguredNodes
            : provider.LoadTopologyAsync().GetAwaiter().GetResult().Nodes;
        return string.Join(", ", nodes.Select(n => $"{n.NodeId} ({n.ApiEndpoint})"));
    }
}
