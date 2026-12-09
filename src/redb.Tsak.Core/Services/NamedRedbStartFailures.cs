using System.Collections.Concurrent;

namespace redb.Tsak.Core.Services;

/// <summary>
/// What went wrong with the named redb instances of the contexts at their start, kept for the health check: an instance
/// whose schema bootstrap failed (it is registered and may work once the database answers), and an instance that was
/// not registered because its database refused the start. A line of the log at start is easy to miss; this stays until
/// the context is removed or built again.
/// </summary>
internal sealed class NamedRedbStartFailures
{
    /// <param name="Registered">False when the instance was not registered at all.</param>
    /// <param name="Kind">
    /// The type of the failure. Its message stays in the log: a health answer may be read without authorization (the
    /// readiness probe), and a message of a driver names the database host.
    /// </param>
    internal sealed record Failure(string ContextName, string InstanceName, bool Registered, string Kind);

    private readonly ConcurrentDictionary<(string Context, string Instance), Failure> _failures = new();

    internal void Report(string contextName, string instanceName, bool registered, Exception failure) =>
        _failures[(contextName.ToLowerInvariant(), instanceName.ToLowerInvariant())] =
            new Failure(contextName, instanceName, registered, failure.GetType().Name);

    /// <summary>Forgets a context: it was removed, or is about to be built again.</summary>
    internal void Clear(string contextName)
    {
        var key = contextName.ToLowerInvariant();
        foreach (var entry in _failures.Keys.Where(k => k.Context == key))
            _failures.TryRemove(entry, out _);
    }

    internal IReadOnlyList<Failure> Current =>
        _failures.Values
            .OrderBy(f => f.ContextName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.InstanceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
