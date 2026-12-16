using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pucksley.Plugins.Speech.Openspline;

/// <summary>
/// Stops a process the plugin started (a shell running the start command) and what it runs, politely
/// first: on Linux its programs get SIGTERM, so Openspline shuts down its GPU worker and frees the
/// memory itself; anything still running after the grace period is killed.
/// </summary>
internal static class GracefulStop
{
    const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    static extern int Kill(int pid, int signal);

    /// <summary>Stops <paramref name="process"/> and its children; true if it went at the polite request.</summary>
    public static async Task<bool> StopAsync(Process process, TimeSpan grace, CancellationToken cancel)
    {
        try
        {
            if (process.HasExited) return true;
            if (OperatingSystem.IsLinux())
            {
                // The shell itself doesn't pass SIGTERM on (and would quit before Openspline had finished),
                // so the request goes to what it runs, and the shell ends after them. Children that made
                // their own process group (Openspline's GPU worker) are left to their parent to stop.
                var targets = Children(process.Id);
                foreach (var pid in targets.Count > 0 ? targets : [process.Id]) Kill(pid, SigTerm);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                cts.CancelAfter(grace);
                try
                {
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
            }
            process.Kill(entireProcessTree: true);
            return false;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return process.HasExited;
        }
    }

    /// <summary>The descendants of <paramref name="root"/> in its own process group, from /proc.</summary>
    internal static List<int> Children(int root)
    {
        var parents = new Dictionary<int, (int Parent, int Group)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                // "pid (name) state ppid pgrp …": the name may hold spaces and brackets, so read after the last ')'
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                parents[pid] = (int.Parse(fields[1]), int.Parse(fields[2]));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { }
        }
        if (!parents.TryGetValue(root, out var top)) return [];
        var found = new List<int>();
        var queue = new Queue<int>([root]);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var (pid, info) in parents)
            {
                if (info.Parent != parent || info.Group != top.Group) continue;
                found.Add(pid);
                queue.Enqueue(pid);
            }
        }
        return found;
    }
}
