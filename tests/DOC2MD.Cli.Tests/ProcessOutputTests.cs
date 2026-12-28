using System.Diagnostics;
using Xunit;

public sealed class ProcessOutputTests
{
    [Fact]
    public async Task ReadAllAsync_CompletesWhenStandardErrorProducesALargeVolume()
    {
        using var process = StartLargeStderrProcess();
        process.Start();

        var readTask = ProcessOutput.ReadAllAsync(process);
        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(15)));

        Assert.Same(readTask, completed);
        var (stdout, stderr) = await readTask;
        Assert.Equal("ok", stdout.Trim());
        Assert.True(stderr.Length > 100_000, $"Expected a large stderr payload, got {stderr.Length} characters.");
        Assert.Equal(0, process.ExitCode);
    }

    private static Process StartLargeStderrProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "powershell";
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add("[Console]::Error.Write(('e' * 200000)); [Console]::Out.Write('ok')");
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("python3 -c \"import sys; sys.stderr.write('e'*200000); sys.stdout.write('ok')\"");
        }

        return new Process { StartInfo = startInfo };
    }
}
