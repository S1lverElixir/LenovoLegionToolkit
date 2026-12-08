using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.System;

public static class CMD
{
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(5);
    public static async Task<(int, string)> RunAsync(string file,
        string arguments,
        bool createNoWindow = true,
        bool waitForExit = true,
        Dictionary<string, string?>? environment = null,
        CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        Log.Instance.Trace($"Running... [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, environment=[{(environment is null ? string.Empty : string.Join(",", environment))}]");

        using var cmd = new Process();
        cmd.StartInfo.UseShellExecute = false;
        cmd.StartInfo.CreateNoWindow = createNoWindow;
        // Do not redirect for fire-and-forget runs: the process outlives this
        // method, and disposing our Process object must not close its pipes.
        var redirectOutput = createNoWindow && waitForExit;
        cmd.StartInfo.RedirectStandardOutput = redirectOutput;
        cmd.StartInfo.RedirectStandardError = redirectOutput;
        cmd.StartInfo.WindowStyle = createNoWindow ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal;
        cmd.StartInfo.FileName = file;
        if (!string.IsNullOrWhiteSpace(arguments))
            cmd.StartInfo.Arguments = arguments;

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                cmd.StartInfo.Environment[key] = value;
        }

        cmd.Start();

        if (!waitForExit)
        {
            Log.Instance.Trace($"Ran [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, environment=[{(environment is null ? string.Empty : string.Join(",", environment))}]");

            return (-1, string.Empty);
        }

        using var timeoutCts = timeout is { } t && t > TimeSpan.Zero
            ? new CancellationTokenSource(ClampTimeout(t))
            : null;
        using var linkedCts = timeoutCts is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);

        var ct = linkedCts?.Token ?? token;

        // Drain output while the process is running. Otherwise a process writing
        // more than the pipe buffer would block forever waiting for us to read.
        var outputTask = redirectOutput ? cmd.StandardOutput.ReadToEndAsync(ct) : Task.FromResult(string.Empty);
        var errorTask = redirectOutput ? cmd.StandardError.ReadToEndAsync(ct) : Task.FromResult(string.Empty);

        try
        {
            await cmd.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var rootExited = cmd.HasExited;

            var killed = TryKill(cmd);
            await DrainAsync(outputTask, errorTask).ConfigureAwait(false);

            if (timeoutCts?.IsCancellationRequested == true && !token.IsCancellationRequested)
            {
                Log.Instance.Trace($"Timed out. [file={file}, argument={arguments}, timeout={timeout}, killed={killed}, rootExited={rootExited}]");

                var message = rootExited
                    ? $"Process exited, but redirected output did not close within {timeout}. [file={file}]"
                    : $"Process did not exit within {timeout}. [file={file}]";
                throw new TimeoutException(message);
            }

            throw;
        }

        // A child process can inherit the redirected handles and keep the pipes
        // open after the root process exits. Always bound this drain: without a
        // timeout or cancellation it would otherwise block forever.
        using (var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            drainCts.CancelAfter(OutputDrainTimeout);

            try
            {
                await Task.WhenAll(outputTask, errorTask).WaitAsync(drainCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Instance.Trace($"Output did not close after process exit, abandoning. [file={file}, argument={arguments}]");
            }
            catch (OperationCanceledException)
            {
                TryKill(cmd);
                throw;
            }
        }

        var exitCode = cmd.ExitCode;
        // Keep whatever each stream managed to capture: one stuck stream must
        // not discard the other one's output.
        var output = outputTask.IsCompletedSuccessfully ? await outputTask.ConfigureAwait(false) : string.Empty;
        var error = errorTask.IsCompletedSuccessfully ? await errorTask.ConfigureAwait(false) : string.Empty;

        if (!string.IsNullOrWhiteSpace(error))
            Log.Instance.Trace($"Process wrote to stderr. [file={file}, argument={arguments}, error={Truncate(error)}]");

        Log.Instance.Trace($"Ran [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, exitCode={exitCode} output={output}]");

        return (exitCode, output);
    }

    private static TimeSpan ClampTimeout(TimeSpan timeout)
    {
        // CancellationTokenSource(TimeSpan) rejects values above int.MaxValue ms.
        const double maxMilliseconds = int.MaxValue - 1;
        return timeout.TotalMilliseconds <= maxMilliseconds
            ? timeout
            : TimeSpan.FromMilliseconds(maxMilliseconds);
    }

    private static bool TryKill(Process process)
    {
        try
        {
            // Best effort. The tree kill can fail once the root process has
            // exited; inherited pipe handles are then released when the
            // Process object is disposed at the end of RunAsync.
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The process exited before we could kill the tree.
            return false;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to kill process.", ex);
            return false;
        }
    }

    private static string Truncate(string value)
    {
        const int maxLength = 500;

        var trimmed = value.TrimEnd();
        return trimmed.Length <= maxLength
            ? trimmed
            : string.Concat(trimmed.AsSpan(0, maxLength), $"... ({trimmed.Length} chars)");
    }

    private static async Task DrainAsync(params Task<string>[] tasks)
    {
        try
        {
            // Do not let a misbehaving child process keep the automation
            // pipeline blocked after the process tree has been killed.
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore, the process was killed.
        }
    }
}
