using System.Diagnostics;

/// <summary>
/// Captures redirected process output without filling a single pipe buffer.
/// </summary>
internal static class ProcessOutput
{
    /// <summary>
    /// Reads standard output and standard error concurrently, then waits for the process to exit.
    /// </summary>
    /// <param name="process">A started process with both streams redirected.</param>
    /// <returns>The complete captured standard streams.</returns>
    internal static async Task<(string Stdout, string Stderr)> ReadAllAsync(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        // Start both readers before waiting so a full stderr pipe cannot block stdout draining.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return (await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
