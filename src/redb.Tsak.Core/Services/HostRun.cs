namespace redb.Tsak.Core.Services;

/// <summary>
/// The last statement of a Tsak process: runs the host and turns a failure into one line and an exit code.
/// <para>
/// An exception that leaves <c>Main</c> makes the runtime print its "Unhandled exception" dump and abort. In a
/// container, where the process is PID 1, the abort ends as a segmentation fault (exit code 139), which reads as a
/// crash of the runtime, not as "the database is not reachable". The host has already logged the failure with its
/// stack; what is left to say is one line with the cause.
/// </para>
/// </summary>
public static class HostRun
{
    /// <summary>The exit code of a process whose host failed.</summary>
    public const int FailureExitCode = 1;

    /// <summary>
    /// Awaits <paramref name="run"/>; 0 when it returns. When it throws, writes one <c>[FTL]</c> line with the cause
    /// to <paramref name="error"/> (standard error when omitted) and returns <see cref="FailureExitCode"/>.
    /// </summary>
    /// <param name="processName">What the line calls the process, for example "Tsak worker".</param>
    /// <param name="run">The host's run, for example <c>() => host.RunAsync()</c>.</param>
    /// <param name="error">Where the line goes; standard error when <c>null</c>.</param>
    public static async Task<int> RunAsync(string processName, Func<Task> run, TextWriter? error = null)
    {
        try
        {
            await run().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            (error ?? Console.Error).WriteLine(FatalLine(processName, ex));
            return FailureExitCode;
        }
    }

    /// <summary>
    /// One line: the process, then the exception and every inner one as <c>Type: message</c>, outermost first.
    /// Line breaks inside a message become spaces.
    /// </summary>
    public static string FatalLine(string processName, Exception exception)
    {
        var causes = new List<string>();
        for (var ex = Unwrap(exception); ex is not null; ex = ex.InnerException is null ? null : Unwrap(ex.InnerException))
            causes.Add($"{ex.GetType().Name}: {OneLine(ex.Message)}");
        return $"[FTL] {processName} stopped on an error: {string.Join(" <- ", causes)}";
    }

    // An AggregateException with one inner exception adds nothing to the line.
    private static Exception Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } aggregate)
            ex = aggregate.InnerExceptions[0];
        return ex;
    }

    private static string OneLine(string message) =>
        string.Join(' ', message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
