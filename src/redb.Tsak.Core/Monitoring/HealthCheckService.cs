using redb.Route.Core;
using redb.Tsak.Core.Contracts;
using redb.Tsak.Contracts;

namespace redb.Tsak.Core.Monitoring;

/// <summary>
/// Result of a health check evaluation (internal mutable model).
/// </summary>
public class HealthEvaluation
{
    public HealthStatus Status { get; set; }
    public string Description { get; set; } = "";
    public Dictionary<string, HealthStatus> Checks { get; set; } = new();

    /// <summary>
    /// What a check found, by the key it reports under in <see cref="Checks"/>: set by a check that is not healthy and
    /// can say why (the schema problems of a redb database, say). A check with nothing to explain leaves no entry.
    /// </summary>
    public Dictionary<string, string> Details { get; set; } = new();

    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Evaluates overall system health based on context state and pluggable <see cref="IHealthContributor"/> checks.
/// </summary>
public class HealthCheckService
{
    private readonly ITsakContextManager _contextManager;
    private readonly MetricsService _metricsService;
    private readonly IEnumerable<IHealthContributor> _contributors;
    private readonly IEnumerable<IModuleHealthContributor> _moduleContributors;
    private readonly RouteWatchdogService? _watchdog;

    public HealthCheckService(
        ITsakContextManager contextManager,
        MetricsService metricsService,
        IEnumerable<IHealthContributor> contributors,
        IEnumerable<IModuleHealthContributor> moduleContributors,
        RouteWatchdogService? watchdog = null)
    {
        _contextManager = contextManager;
        _metricsService = metricsService;
        _contributors = contributors;
        _moduleContributors = moduleContributors;
        _watchdog = watchdog;
    }

    /// <summary>
    /// Backward-compatible constructor without module contributors. New code should pass
    /// <see cref="IModuleHealthContributor"/> enumerations explicitly.
    /// </summary>
    public HealthCheckService(
        ITsakContextManager contextManager,
        MetricsService metricsService,
        IEnumerable<IHealthContributor> contributors,
        RouteWatchdogService? watchdog = null)
        : this(contextManager, metricsService, contributors, Array.Empty<IModuleHealthContributor>(), watchdog)
    {
    }

    /// <summary>
    /// Run all health checks and return aggregated result.
    /// <para>
    /// <b>Note:</b> this synchronous overload does NOT execute <see cref="IModuleHealthContributor"/>
    /// probes (which are async by contract). Use <see cref="EvaluateAsync"/> to include them.
    /// </para>
    /// </summary>
    public HealthEvaluation Evaluate()
    {
        var result = new HealthEvaluation();

        CheckContexts(result);
        CheckRoutes(result);
        CheckMetrics(result);

        foreach (var contributor in _contributors)
            contributor.Contribute(result);

        if (_watchdog is not null)
            CheckWatchdog(result);

        Aggregate(result);
        return result;
    }

    /// <summary>
    /// Worst status wins. The description names the result and, for each check that is not healthy and explains
    /// itself, what it found, so a readiness failure (<c>Tsak:Health:DegradedNotReady</c>) says why.
    /// </summary>
    private static void Aggregate(HealthEvaluation result)
    {
        result.Status = result.Checks.Values.DefaultIfEmpty(HealthStatus.Healthy).Max();

        var summary = result.Status switch
        {
            HealthStatus.Healthy => "All checks passed",
            HealthStatus.Degraded => "Some checks degraded",
            HealthStatus.Unhealthy => "One or more checks failed",
            _ => "Unknown"
        };

        var explained = result.Checks
            .Where(c => c.Value != HealthStatus.Healthy && result.Details.ContainsKey(c.Key))
            .Select(c => $"{c.Key}: {result.Details[c.Key]}")
            .ToList();
        result.Description = explained.Count == 0 ? summary : summary + ". " + string.Join(" ", explained);
    }

    /// <summary>
    /// Async variant of <see cref="Evaluate"/> that additionally awaits all registered
    /// <see cref="IModuleHealthContributor"/> probes and merges them under <c>module:{name}</c>
    /// keys. Probe exceptions are caught and translated to <see cref="HealthStatus.Unhealthy"/>
    /// — a buggy probe never crashes the health endpoint.
    /// </summary>
    public async Task<HealthEvaluation> EvaluateAsync(CancellationToken ct = default)
    {
        var result = Evaluate();
        await RunModuleContributorsAsync(result, ct).ConfigureAwait(false);

        // Re-aggregate after module checks may have added entries.
        Aggregate(result);
        return result;
    }

    private async Task RunModuleContributorsAsync(HealthEvaluation result, CancellationToken ct)
    {
        foreach (var contributor in _moduleContributors)
        {
            HealthStatus status;
            try
            {
                status = await contributor.CheckHealthAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Buggy probe → Unhealthy, but don't propagate.
                status = HealthStatus.Unhealthy;
            }

            var key = "module:" + contributor.ModuleName;
            // Tie-break: worst status wins if two contributors share the same module name.
            if (result.Checks.TryGetValue(key, out var existing) && existing > status)
                continue;
            result.Checks[key] = status;
        }
    }

    private void CheckContexts(HealthEvaluation result)
    {
        var contexts = _contextManager.GetAllContexts();

        if (contexts.Count == 0)
        {
            result.Checks["contexts"] = HealthStatus.Degraded;
            return;
        }

        var running = contexts.Count(c => c.Context.IsStarted);
        if (running == contexts.Count)
            result.Checks["contexts"] = HealthStatus.Healthy;
        else if (running > 0)
            result.Checks["contexts"] = HealthStatus.Degraded;
        else
            result.Checks["contexts"] = HealthStatus.Unhealthy;
    }

    /// <summary>How many Errored routes the <c>routes</c> check names; the rest are counted.</summary>
    public const int MaxListedRoutes = 10;

    /// <summary>
    /// A route of a started context that is <c>Errored</c> makes the <c>routes</c> check Unhealthy and is named in its
    /// details: its consumer failed to start and waits for the context's start retry
    /// (<c>RedbRoute:ConsumerStartRetry</c>), or the retries ran out, so the route takes no messages. Apache Camel's
    /// supervising route controller reports such a route DOWN in both phases; as there,
    /// <c>RedbRoute:ConsumerStartRetry:UnhealthyOnRestarting</c> and <c>UnhealthyOnExhausted</c> set to <c>false</c>
    /// report the phase Degraded instead. Liveness does not read this check: a broker that is down must not restart the
    /// node. A stopped context is the <c>contexts</c> check's.
    /// </summary>
    private void CheckRoutes(HealthEvaluation result)
    {
        var errored = new List<string>();
        var unhealthy = false;
        foreach (var (name, context) in _contextManager.GetAllContexts())
        {
            if (!context.IsStarted)
                continue;
            foreach (var route in context.Routes)
            {
                if (route.Status != RouteStatus.Errored)
                    continue;
                errored.Add(name + "/" + route.RouteId);
                unhealthy |= context is not RouteContext routeContext || routeContext.IsErroredRouteUnhealthy(route);
            }
        }

        if (errored.Count == 0)
        {
            result.Checks["routes"] = HealthStatus.Healthy;
            return;
        }

        result.Checks["routes"] = unhealthy ? HealthStatus.Unhealthy : HealthStatus.Degraded;
        var listed = string.Join(", ", errored.Take(MaxListedRoutes));
        result.Details["routes"] = errored.Count > MaxListedRoutes
            ? $"{errored.Count} route(s) Errored: {listed} and {errored.Count - MaxListedRoutes} more."
            : $"{errored.Count} route(s) Errored: {listed}.";
    }

    private void CheckMetrics(HealthEvaluation result)
    {
        var latest = _metricsService.GetLatest();
        if (latest is null)
        {
            // No metrics collected yet — degraded (just started)
            result.Checks["metrics"] = HealthStatus.Degraded;
            return;
        }

        // Memory pressure check: > 90% of system memory is unhealthy
        if (latest.Memory.WorkingSetMB > 0 && latest.Memory.SystemMemoryUsageMB > 0)
        {
            // This is a rough heuristic; only flags extreme states
            var gcPressure = GC.CollectionCount(2) > 0 &&
                             latest.GarbageCollector.Gen2Collections > 100;
            result.Checks["metrics"] = gcPressure ? HealthStatus.Degraded : HealthStatus.Healthy;
        }
        else
        {
            result.Checks["metrics"] = HealthStatus.Healthy;
        }
    }

    private void CheckWatchdog(HealthEvaluation result)
    {
        if (!_watchdog!.IsEnabled)
        {
            result.Checks["watchdog"] = HealthStatus.Healthy;
            return;
        }

        var state = _watchdog.GetState();

        if (state.HungExchanges > 0)
            result.Checks["watchdog"] = HealthStatus.Unhealthy;
        else if (state.SuspectedExchanges > 0)
            result.Checks["watchdog"] = HealthStatus.Degraded;
        else
            result.Checks["watchdog"] = HealthStatus.Healthy;
    }
}
