using System.Diagnostics;
using System.Text;

namespace Ostrich.Backup;

public sealed record ToolResult(int ExitCode, string Output)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Runs the PostgreSQL command-line tools.</summary>
public sealed class PgTools(BackupOptions options)
{
    public string Exe(string name) => Path.Combine(options.PgBin, OperatingSystem.IsWindows() ? name + ".exe" : name);

    public async Task<ToolResult> RunAsync(string tool, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct,
        IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(Exe(tool))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (options.ReplicationPassword is { } pw) psi.Environment["PGPASSWORD"] = pw;
        psi.Environment["PGCONNECT_TIMEOUT"] = "15";
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;

        var output = new StringBuilder();
        using var p = new Process { StartInfo = psi };
        // pg_ctl start leaves postgres running with our output pipes inherited (Windows), so
        // the pipes may never close: wait for the process itself, then briefly for its output.
        var outDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => exited.TrySetResult();
        p.OutputDataReceived += (_, e) => { if (e.Data is null) outDone.TrySetResult(); else lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is null) errDone.TrySetResult(); else lock (output) output.AppendLine(e.Data); };
        if (!File.Exists(psi.FileName)) return new ToolResult(-1, $"{psi.FileName} not found. Check PgBin in {BackupOptions.OptionsPath}.");
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await exited.Task.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            return new ToolResult(-2, $"{tool} did not finish within {timeout}. {output}");
        }
        await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
        lock (output) return new ToolResult(p.ExitCode, output.ToString().Trim());
    }

    public string[] ConnectionArgs() =>
        ["-h", options.PgHost, "-p", options.PgPort.ToString(), "-U", options.ReplicationUser, "-w"];
}
