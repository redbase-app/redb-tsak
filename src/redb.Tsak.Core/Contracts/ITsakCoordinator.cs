namespace redb.Tsak.Core.Contracts;

/// <summary>
/// Orchestrates module-to-context mapping.
/// Subscribes to registry events and creates/updates/removes contexts accordingly.
/// Equivalent of lt.tsak ModuleContextCoordinator.
/// </summary>
public interface ITsakCoordinator
{
    /// <summary>
    /// Initializes the coordinator and subscribes to registry events.
    /// Must be called before any modules are registered.
    /// </summary>
    /// <param name="registry">Module registry to subscribe to.</param>
    void Initialize(ITsakModuleRegistry registry);

    /// <summary>
    /// Handles a batch of newly added modules (e.g. from static providers).
    /// Creates contexts and initializes modules according to the module mapping config.
    /// </summary>
    /// <param name="modules">Modules to process.</param>
    /// <returns>
    /// The modules that did not come up. A module's own failure never throws out of the coordinator
    /// (a bad module must not crash the node); callers that must react read the report.
    /// </returns>
    Task<ModuleActivationReport> ProcessBatchAsync(IReadOnlyList<ITsakModule> modules);

    /// <summary>
    /// Handles a single newly added module.
    /// </summary>
    /// <param name="module">Module to process.</param>
    /// <returns>
    /// The modules that did not come up — for a named context, any module of that context. A module's
    /// own failure never throws out of the coordinator; callers that must react read the report.
    /// </returns>
    Task<ModuleActivationReport> ProcessModuleAddedAsync(ITsakModule module);

    /// <summary>
    /// Handles module removal — stops and cleans up the associated context.
    /// </summary>
    /// <param name="moduleName">Name of the removed module.</param>
    Task ProcessModuleRemovedAsync(string moduleName);

    /// <summary>
    /// Handles module update — restarts the associated context with the new version.
    /// </summary>
    /// <param name="module">Updated module.</param>
    Task ProcessModuleUpdatedAsync(ITsakModule module);

    /// <summary>
    /// Whether this module, in this version, was initialized on the node into a context that is started now.
    /// A caller that only has to make sure the module runs (a cluster assignment) skips
    /// <see cref="ProcessModuleAddedAsync"/> then, which would take the running context down first.
    /// The default answers <c>false</c>, so an implementation without it keeps the previous behavior.
    /// </summary>
    /// <param name="module">Module to look up, by name and version.</param>
    bool IsModuleRunning(ITsakModule module) => false;

    /// <summary>
    /// Why this module is not running: the error of its last attempt to initialize, or to start its context.
    /// <c>null</c> once the module has come up, after it is removed, and for a module that never failed.
    /// The default answers <c>null</c>, so an implementation without it keeps the previous behavior.
    /// </summary>
    /// <param name="moduleName">Name of the module.</param>
    string? GetActivationError(string moduleName) => null;

    /// <summary>
    /// Waits until every enqueued registry-event has been processed by the background consumer.
    /// Lets startup (and tests) wait for topology changes to settle instead of racing the handlers.
    /// </summary>
    Task WaitForIdleAsync(CancellationToken ct = default);
}
