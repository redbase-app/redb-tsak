namespace redb.Tsak.Contracts;

public sealed record ClusterStatusResponse
{
    public required bool Enabled { get; init; }
    public string? NodeId { get; init; }
    public bool? IsLeader { get; init; }
    public long? CurrentEpoch { get; init; }
}

public sealed record ClusterNodesResponse
{
    public required bool Enabled { get; init; }
    public required ClusterNodeInfo[] Nodes { get; init; }
}

public sealed record ClusterNodeInfo
{
    public required string NodeId { get; init; }
    public required string Hostname { get; init; }
    public required int Status { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset LastHeartbeat { get; init; }
    public string? ApiEndpoint { get; init; }

    /// <summary>True when the node is cordoned (takes on no new work; draining/drained).</summary>
    public bool Cordoned { get; init; }
}

/// <summary>The answer of <c>GET /api/cluster/metrics</c>: the latest metrics record of every node of the group.</summary>
public sealed record ClusterMetricsResponse
{
    /// <summary>False when the answering node is not a cluster node; <see cref="Nodes"/> is then empty.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Seconds between two writes of the answering node's record; 0 when it does not report.</summary>
    public int ReportIntervalSeconds { get; init; }

    public required ClusterNodeMetrics[] Nodes { get; init; }
}

/// <summary>The latest metrics record a cluster node wrote. A node that does not report has none.</summary>
public sealed record ClusterNodeMetrics
{
    public required string NodeId { get; init; }
    public string ClusterName { get; init; } = "";
    public string GroupName { get; init; } = "";

    /// <summary>When the node wrote the record. An old time means the node stopped or stopped reporting.</summary>
    public required DateTimeOffset CollectedAt { get; init; }

    /// <summary>CPU of the worker process, percent.</summary>
    public double CpuProcess { get; init; }

    /// <summary>CPU of the whole host, percent.</summary>
    public double CpuSystem { get; init; }

    /// <summary>Working set of the worker process, MB.</summary>
    public double MemoryWorkingSetMb { get; init; }

    /// <summary>Managed heap, MB.</summary>
    public double MemoryGcMb { get; init; }

    public int ActiveThreads { get; init; }
    public int GcGen0 { get; init; }
    public int GcGen1 { get; init; }
    public int GcGen2 { get; init; }
    public int ContextCount { get; init; }
    public int ContextsRunning { get; init; }
    public int ModuleContextsAlive { get; init; }
    public int OrphanedModuleContexts { get; init; }
}

public sealed record ClusterCordonResponse
{
    public required string NodeId { get; init; }
    public required bool Cordoned { get; init; }
}

public sealed record ClusterRebalanceResponse
{
    public required bool Rebalanced { get; init; }
    public required long CurrentEpoch { get; init; }
}

public sealed record ClusterNodeRemovedResponse
{
    public required string NodeId { get; init; }
    public required bool Removed { get; init; }
}
