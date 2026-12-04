namespace HachidoriFfxiv;

/// <summary>Shared bounded subprocess runner with stdin writing, stdout/stderr capture, timeout, and guaranteed cleanup.</summary>
internal static class ProcessRunner
{
    public readonly record struct Result(int ExitCode, byte[] Stdout, string Stderr) { public string StdoutText => Encoding.UTF8.GetString(Stdout); }

    public static string RunStdoutSync(string executable, string arguments, int timeoutMs = 5_000, string? label = null)
    {
        using var proc = Process.Start(new ProcessStartInfo(executable, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })
            ?? throw new InvalidOperationException($"{label ?? executable} did not start");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        _ = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs)) { TryKill(proc); throw new TimeoutException($"{label ?? executable} timed out."); }
        return stdoutTask.Wait(1_000) ? stdoutTask.Result : string.Empty;
    }

    public static async Task<Result> RunAsync(
        string executable, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken ct = default,
        Func<Stream, CancellationToken, Task>? writeStdinAsync = null, string? stdinText = null,
        bool captureStdoutBytes = true, int maxStdoutBytes = 32 * 1024 * 1024,
        bool belowNormalPriority = false, string? workingDirectory = null, string? label = null)
    {
        var psi = new ProcessStartInfo(executable) { RedirectStandardInput = writeStdinAsync is not null || stdinText is not null, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"{label ?? executable} did not start");
        if (belowNormalPriority) try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        var token = linked.Token;
        var stdoutTask = captureStdoutBytes ? ReadStreamBoundedAsync(proc.StandardOutput.BaseStream, maxStdoutBytes, token) : DrainStreamAsync(proc.StandardOutput.BaseStream, token);
        var stderrTask = proc.StandardError.ReadToEndAsync(token);

        try
        {
            if (writeStdinAsync is not null)
            {
                await writeStdinAsync(proc.StandardInput.BaseStream, token).ConfigureAwait(false);
                await proc.StandardInput.BaseStream.FlushAsync(token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            else if (stdinText is not null)
            {
                await proc.StandardInput.WriteAsync(stdinText.AsMemory(), token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            await proc.WaitForExitAsync(token).ConfigureAwait(false);
            return new(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { TryKill(proc); throw new TimeoutException($"{label ?? executable} timed out after {timeout.TotalSeconds:0}s."); }
        catch { TryKill(proc); throw; }
    }

    public static string TailError(string stderr, int maxChars = 240)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var tail = lines.Length > 0 ? lines[^1].Trim() : stderr.Trim();
        return tail.Length > maxChars ? tail[..maxChars] : tail;
    }

    private static async Task<byte[]> ReadStreamBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes) throw new InvalidDataException($"Process output exceeded {maxBytes} bytes.");
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> DrainStreamAsync(Stream stream, CancellationToken ct) { var buf = new byte[4096]; while (await stream.ReadAsync(buf, ct).ConfigureAwait(false) > 0) { } return []; }
    private static void TryKill(Process proc) { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } try { proc.WaitForExit(1_000); } catch { } }
}
