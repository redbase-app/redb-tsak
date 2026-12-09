namespace redb.Tsak.Core.Monitoring;

/// <summary>
/// Configuration for the metrics collection subsystem.
/// Bound from Tsak:Metrics section.
/// </summary>
public class MetricsOptions
{
    /// <summary>
    /// Interval in seconds between metric collection ticks. Default 10.
    /// </summary>
    public int CollectionIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Hours of history to keep in the circular buffer. Default 12.
    /// Together with CollectionIntervalSeconds determines buffer capacity:
    /// 12h × 3600 / 10 = 4320 points.
    /// </summary>
    public int HistoryHours { get; set; } = 12;

    /// <summary>
    /// Cluster nodes only: seconds between two writes of the node's metrics record to redb, read by
    /// <c>GET /api/cluster/metrics</c>. Default 60; 0 turns the writing off.
    /// </summary>
    public int ClusterReportIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Computed max data points for the circular buffer.
    /// </summary>
    internal int MaxPoints => HistoryHours * 3600 / Math.Max(1, CollectionIntervalSeconds);
}
