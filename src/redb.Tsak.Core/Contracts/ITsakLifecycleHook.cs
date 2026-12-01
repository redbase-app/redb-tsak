namespace redb.Tsak.Core.Contracts;

/// <summary>
/// Generic lifecycle hook for Tsak startup/shutdown.
/// Registered via DI, called by TsakHostedService in order.
/// </summary>
public interface ITsakLifecycleHook
{
    /// <summary>Execution order: lower starts earlier and stops later (shutdown runs the hooks in reverse order).</summary>
    int Order => 0;

    /// <summary>Called during Tsak startup, before module discovery.</summary>
    Task OnStartingAsync(CancellationToken ct);

    /// <summary>Called during Tsak shutdown, before the contexts are stopped and drained.</summary>
    Task OnStoppingAsync(CancellationToken ct);
}
