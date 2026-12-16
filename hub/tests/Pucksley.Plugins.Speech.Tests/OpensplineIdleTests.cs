using System.Diagnostics;
using Pucksley.Plugins.Speech.Openspline;
using Pucksley.Sdk;
using Pucksley.TestSupport;
using static Pucksley.Plugins.Speech.Tests.TestPlugins;

namespace Pucksley.Plugins.Speech.Tests;

/// <summary>
/// The talking face stops Openspline when it goes unused (freeing the GPU) and starts it again when
/// it's next needed: the idle timer, waking on demand, and never two starts at once.
/// </summary>
public class OpensplineIdleTests
{
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(double minutes) => Now += TimeSpan.FromMinutes(minutes);
    }

    /// <summary>A stand-in for Openspline: counts starts and stops, and can hold either until released.</summary>
    sealed class FakeService
    {
        public int Starts, Stops, Running = 1, MostAtOnce = 1;
        public TaskCompletionSource? HoldStart, HoldStop;
        public Exception? StartFails;
        public readonly List<string> Events = [];

        public async Task StopAsync(CancellationToken cancel)
        {
            lock (Events) Events.Add("stop begins");
            Interlocked.Increment(ref Stops);
            if (HoldStop is not null) await HoldStop.Task;
            Interlocked.Decrement(ref Running);
            lock (Events) Events.Add("stop ends");
        }

        public async Task StartAsync()
        {
            lock (Events) Events.Add("start begins");
            Interlocked.Increment(ref Starts);
            int now = Interlocked.Increment(ref Running);
            lock (Events) MostAtOnce = Math.Max(MostAtOnce, now);
            if (HoldStart is not null) await HoldStart.Task;
            if (StartFails is not null)
            {
                Interlocked.Decrement(ref Running);
                throw StartFails;
            }
            lock (Events) Events.Add("start ends");
        }
    }

    static (IdleUnload Idle, FakeService Service, Clock Clock) Make(int minutes = 15)
    {
        var clock = new Clock();
        var service = new FakeService();
        var idle = new IdleUnload(service.StopAsync, service.StartAsync, clock) { After = minutes > 0 ? TimeSpan.FromMinutes(minutes) : null };
        return (idle, service, clock);
    }

    [Fact]
    public void The_setting_is_on_the_form_with_fifteen_minutes_by_default()
    {
        Assert.Equal(15, new OpensplineSettings().IdleUnloadMinutes);
        var setting = typeof(OpensplineSettings).GetProperty(nameof(OpensplineSettings.IdleUnloadMinutes))!
            .GetCustomAttributes(typeof(SettingAttribute), false).Cast<SettingAttribute>().Single();
        Assert.False(setting.Advanced);
        Assert.Contains("0", setting.Help);
    }

    [Fact]
    public async Task It_sleeps_once_unused_for_the_set_time_and_not_before()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(14.9);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
        Assert.False(idle.IsAsleep);

        clock.Advance(0.1);
        Assert.True(await idle.SleepIfIdleAsync(Ct));
        Assert.True(idle.IsAsleep);
        Assert.Equal(1, service.Stops);

        // Asleep already: no second stop
        clock.Advance(60);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
        Assert.Equal(1, service.Stops);
    }

    [Fact]
    public async Task Zero_minutes_keeps_it_running()
    {
        var (idle, service, clock) = Make(0);
        clock.Advance(60 * 24);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
        Assert.Equal(0, service.Stops);
    }

    [Fact]
    public async Task Speech_going_to_the_face_starts_the_wait_again()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(10);
        idle.Touch();
        clock.Advance(10);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
        clock.Advance(5);
        Assert.True(await idle.SleepIfIdleAsync(Ct));
        Assert.Equal(1, service.Stops);
    }

    [Fact]
    public async Task A_reply_in_progress_keeps_it_awake_however_long_it_lasts()
    {
        var (idle, service, clock) = Make(15);
        var reply = idle.Use();
        clock.Advance(30);
        Assert.False(await idle.SleepIfIdleAsync(Ct));

        // The wait starts when the reply ends (and ending twice counts once)
        reply.Dispose();
        reply.Dispose();
        clock.Advance(14);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
        clock.Advance(1);
        Assert.True(await idle.SleepIfIdleAsync(Ct));
        Assert.Equal(1, service.Stops);
    }

    [Fact]
    public async Task Waking_starts_it_again_and_returns_once_it_is_ready()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(15);
        await idle.SleepIfIdleAsync(Ct);

        service.HoldStart = new TaskCompletionSource();
        var wake = idle.WakeAsync(Ct);
        await Wait.UntilAsync(() => service.Starts == 1);
        await Task.Delay(50, Ct);
        Assert.False(wake.IsCompleted);   // still loading: the reply waits for it
        Assert.True(idle.IsAsleep);

        service.HoldStart.SetResult();
        await wake;
        Assert.False(idle.IsAsleep);
        Assert.Equal(1, service.Starts);

        // Awake: waking again does nothing, and the idle wait starts from the wake
        await idle.WakeAsync(Ct);
        Assert.Equal(1, service.Starts);
        clock.Advance(14);
        Assert.False(await idle.SleepIfIdleAsync(Ct));
    }

    [Fact]
    public async Task Many_replies_at_once_start_it_only_once()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(15);
        await idle.SleepIfIdleAsync(Ct);

        service.HoldStart = new TaskCompletionSource();
        var wakes = Enumerable.Range(0, 20).Select(_ => Task.Run(() => idle.WakeAsync(Ct), Ct)).ToArray();
        await Wait.UntilAsync(() => service.Starts == 1);
        await Task.Delay(50, Ct);
        service.HoldStart.SetResult();
        await Task.WhenAll(wakes);

        Assert.Equal(1, service.Starts);
        Assert.Equal(1, service.MostAtOnce);
    }

    [Fact]
    public async Task A_reply_while_it_is_still_stopping_waits_for_the_stop_then_starts_it()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(15);
        service.HoldStop = new TaskCompletionSource();
        var sleeping = idle.SleepIfIdleAsync(Ct);
        await Wait.UntilAsync(() => service.Stops == 1);

        var wake = idle.WakeAsync(Ct);
        await Task.Delay(100, Ct);
        Assert.Equal(0, service.Starts);   // not while the old one is still going

        service.HoldStop.SetResult();
        Assert.True(await sleeping);
        await wake;
        Assert.Equal(["stop begins", "stop ends", "start begins", "start ends"], service.Events);
        Assert.Equal(1, service.MostAtOnce);
    }

    [Fact]
    public async Task One_reply_giving_up_does_not_stop_the_wake_for_the_others()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(15);
        await idle.SleepIfIdleAsync(Ct);

        service.HoldStart = new TaskCompletionSource();
        using var impatient = new CancellationTokenSource();
        var first = idle.WakeAsync(impatient.Token);
        var second = idle.WakeAsync(Ct);
        impatient.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        service.HoldStart.SetResult();
        await second;
        Assert.False(idle.IsAsleep);
        Assert.Equal(1, service.Starts);
    }

    [Fact]
    public async Task A_wake_that_fails_tells_the_reply_and_leaves_it_awake_to_retry()
    {
        var (idle, service, clock) = Make(15);
        clock.Advance(15);
        await idle.SleepIfIdleAsync(Ct);

        service.StartFails = new PluginException("Openspline didn't start again");
        var e = await Assert.ThrowsAsync<PluginException>(() => idle.WakeAsync(Ct));
        Assert.Contains("didn't start", e.Message);
        Assert.False(idle.IsAsleep);   // the plugin goes back to its usual reconnecting

        // It isn't stuck: it can sleep (and wake) again later
        clock.Advance(15);
        Assert.True(await idle.SleepIfIdleAsync(Ct));
        service.StartFails = null;
        await idle.WakeAsync(Ct);
        Assert.Equal(2, service.Starts);
    }

    [Fact]
    public async Task Its_own_copy_is_asked_to_stop_and_ends_its_work_itself()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Stopping politely (SIGTERM) is how it's done on Linux.");
        var dir = Directory.CreateTempSubdirectory("pucksley-openspline-stop-");
        try
        {
            // Like the start command: a shell running a program that tidies up when asked to stop
            var marker = Path.Combine(dir.FullName, "tidied");
            var script = Path.Combine(dir.FullName, "serve.sh");
            await File.WriteAllTextAsync(script, $"trap 'echo yes > \"{marker}\"; exit 0' TERM\nwhile :; do sleep 0.1; done\n", Ct);
            using var shell = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", $"sh \"{script}\" > /dev/null 2>&1"]) { UseShellExecute = false })!;
            await Wait.UntilAsync(() => GracefulStop.Children(shell.Id).Count > 0);

            Assert.True(await GracefulStop.StopAsync(shell, TimeSpan.FromSeconds(10), Ct));
            Assert.True(shell.HasExited);
            Assert.True(File.Exists(marker), "the program wasn't asked to stop (killed instead?)");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_copy_that_ignores_the_request_is_killed_after_the_grace_period()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Stopping politely (SIGTERM) is how it's done on Linux.");
        using var shell = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "sh -c \"trap '' TERM; while :; do sleep 0.1; done\" > /dev/null 2>&1"]) { UseShellExecute = false })!;
        await Wait.UntilAsync(() => GracefulStop.Children(shell.Id).Count > 0);
        var children = GracefulStop.Children(shell.Id);

        Assert.False(await GracefulStop.StopAsync(shell, TimeSpan.FromMilliseconds(500), Ct));
        Assert.True(shell.HasExited);
        await Wait.UntilAsync(() => children.All(pid => !Directory.Exists($"/proc/{pid}") || File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ")));
    }
}
