using redb.Tsak.Contracts;

namespace redb.Tsak.Web.Services;

/// <summary>One node as the node switcher lists it.</summary>
/// <param name="NodeId">The node id, as in the address.</param>
/// <param name="Hostname">The node's host name.</param>
/// <param name="GroupName">The cluster group the node belongs to.</param>
/// <param name="IsAlive">Whether the node is up.</param>
/// <param name="IsLeader">Whether the node leads its group.</param>
/// <param name="Version">The node's version.</param>
/// <param name="Cordoned">Whether the node takes no new work.</param>
/// <param name="LastHeartbeat">The node's last heartbeat.</param>
public sealed record NodeSwitchEntry(
    string NodeId, string Hostname, string GroupName, bool IsAlive, bool IsLeader, string Version, bool Cordoned,
    DateTimeOffset LastHeartbeat);

/// <summary>
/// The nodes of the topology in the switcher's order (by group, then by node id), the filter, and the previous and
/// next node of the same group for the <c>[</c> and <c>]</c> keys.
/// </summary>
public static class NodeSwitch
{
    /// <summary>The topology's nodes, ordered by group then node id; a node leads when its group's leader is it.</summary>
    public static IReadOnlyList<NodeSwitchEntry> Entries(ClusterTopology? topology)
    {
        if (topology is null) return [];
        return topology.Nodes
            .Select(n => new NodeSwitchEntry(
                n.NodeId, n.Hostname, n.GroupName, n.IsAlive,
                topology.Leaders.TryGetValue(n.GroupName, out var leader) && leader.NodeId == n.NodeId,
                n.Version, n.Cordoned, n.LastHeartbeat))
            .OrderBy(e => e.GroupName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Whether the switcher is shown at all: only with more than one node.</summary>
    public static bool IsShown(IReadOnlyList<NodeSwitchEntry> entries) => entries.Count > 1;

    /// <summary>The entries whose node id or host name contains <paramref name="filter"/> (any case); all for an empty filter.</summary>
    public static IReadOnlyList<NodeSwitchEntry> Filter(IReadOnlyList<NodeSwitchEntry> entries, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return entries;
        var f = filter.Trim();
        return entries
            .Where(e => e.NodeId.Contains(f, StringComparison.OrdinalIgnoreCase)
                     || e.Hostname.Contains(f, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// The node before (<paramref name="step"/> = -1) or after (+1) <paramref name="current"/> in its group, wrapping
    /// around; null when the group has no other node or <paramref name="current"/> is not listed.
    /// </summary>
    public static string? Neighbour(IReadOnlyList<NodeSwitchEntry> entries, string? current, int step)
    {
        if (current is null) return null;
        var me = entries.FirstOrDefault(e => e.NodeId == current);
        if (me is null) return null;
        var group = entries.Where(e => string.Equals(e.GroupName, me.GroupName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (group.Count < 2) return null;
        var i = group.FindIndex(e => e.NodeId == current);
        return group[((i + step) % group.Count + group.Count) % group.Count].NodeId;
    }

    /// <summary>"3m ago", "2h ago", "4d ago": how long ago a down node was last heard of; "never" for one that never was.</summary>
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        if (at == default) return "never";
        var d = now - at;
        if (d < TimeSpan.FromMinutes(1)) return $"{Math.Max(0, (int)d.TotalSeconds)}s ago";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes}m ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours}h ago";
        return $"{(int)d.TotalDays}d ago";
    }
}
