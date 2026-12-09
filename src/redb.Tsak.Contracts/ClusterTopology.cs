namespace redb.Tsak.Contracts;

/// <summary>Snapshot of the entire cluster state read from redb.</summary>
public class ClusterTopology
{
    public string ClusterName { get; set; } = "unknown";
    public List<GroupInfo> Groups { get; set; } = [];
    public List<NodeInfo> Nodes { get; set; } = [];

    /// <summary>
    /// Leader of the FIRST group with one — kept for wire compatibility. Leadership is
    /// per-group; use <see cref="Leaders"/> (a single field rendered an
    /// arbitrary group's leader for the whole cluster).
    /// </summary>
    public LeaderInfo? Leader { get; set; }

    /// <summary>Per-group leaders, keyed by group name.</summary>
    public Dictionary<string, LeaderInfo> Leaders { get; set; } = [];

    public List<AssignmentInfo> Assignments { get; set; } = [];
}

/// <summary>Cluster group (geographic or logical partition).</summary>
public class GroupInfo
{
    public string GroupName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

/// <summary>Information about a single node in the topology.</summary>
public class NodeInfo
{
    public string NodeId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string GroupName { get; set; } = string.Empty;

    /// <summary>
    /// The cluster the node belongs to. A database can hold several clusters with equal group names and
    /// node ids; a record written before cluster isolation (4.0.x) carries none.
    /// </summary>
    public string? ClusterName { get; set; }
    public NodeStatus Status { get; set; }

    /// <summary>
    /// Why the node is not online, when the source of the topology knows: the standalone dashboard sets it from
    /// its call to the node (no answer, connection refused, the HTTP status). Null for an online node and when
    /// no reason is known.
    /// </summary>
    public string? StatusReason { get; set; }

    /// <summary>The last time the node was heard of; the default value when it never was.</summary>
    public DateTimeOffset LastHeartbeat { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string ApiEndpoint { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Capabilities { get; set; } = string.Empty;

    /// <summary>Cordoned = takes on no new work (draining/drained). Orthogonal to status.</summary>
    public bool Cordoned { get; set; }

    /// <summary>
    /// Freshness window for <see cref="IsAlive"/>. The topology provider sets it from the
    /// cluster's actual dead-node timeout — a hardcoded 60s rendered healthy nodes "Stale"
    /// whenever an operator legitimately widened the heartbeat cadence.
    /// </summary>
    public int AliveWindowSeconds { get; set; } = 60;

    /// <summary>Node is online and its heartbeat is fresh (within <see cref="AliveWindowSeconds"/>).</summary>
    public bool IsAlive => Status == NodeStatus.Online
        && LastHeartbeat > DateTimeOffset.UtcNow.AddSeconds(-AliveWindowSeconds);
}

/// <summary>Current cluster leader information.</summary>
public class LeaderInfo
{
    public string NodeId { get; set; } = string.Empty;
    public long Epoch { get; set; }
    public DateTimeOffset AcquiredAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Module-to-node assignment in the cluster.</summary>
public class AssignmentInfo
{
    public string ModuleName { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public int State { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
    public string GroupName { get; set; } = string.Empty;
}
