namespace Pucksley.Plugins.Speech.Openspline;

/// <summary>
/// Puts Openspline to sleep (stops it, freeing the GPU's memory) once the face has gone unused for
/// <see cref="After"/>, and wakes it again when it's needed. Only one sleep or wake runs at a time,
/// and a wake runs once however many replies ask for it, so two copies are never started together.
/// </summary>
/// <param name="unloadAsync">Stops the service (and waits until it has gone).</param>
/// <param name="loadAsync">Starts the service and gets the face ready to use; throws if it can't.</param>
internal sealed class IdleUnload(Func<CancellationToken, Task> unloadAsync, Func<Task> loadAsync, TimeProvider? time = null)
{
    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly SemaphoreSlim _switching = new(1, 1);   // a sleep or a wake in progress
    readonly Lock _gate = new();
    DateTimeOffset _lastUse = (time ?? TimeProvider.System).GetUtcNow();
    int _inUse;
    bool _asleep;
    Task? _waking;

    /// <summary>How long unused before it sleeps; null (or zero) never.</summary>
    public TimeSpan? After { get; set; }

    /// <summary>Stopped for being unused (or still stopping, or waking).</summary>
    public bool IsAsleep { get { lock (_gate) return _asleep; } }

    /// <summary>Used just now (a reply's speech going to the face, someone starting to talk): the wait starts again.</summary>
    public void Touch()
    {
        lock (_gate) _lastUse = _time.GetUtcNow();
    }

    /// <summary>In use until disposed (a reply through the face): it doesn't sleep meanwhile.</summary>
    public IDisposable Use()
    {
        lock (_gate)
        {
            _inUse++;
            _lastUse = _time.GetUtcNow();
        }
        return new Release(this);
    }

    bool IdleLocked() =>
        !_asleep && _inUse == 0 && After is { } after && after > TimeSpan.Zero && _time.GetUtcNow() - _lastUse >= after;

    /// <summary>If it has been unused long enough, stops it and returns true.</summary>
    public async Task<bool> SleepIfIdleAsync(CancellationToken cancel)
    {
        lock (_gate)
            if (!IdleLocked()) return false;
        await _switching.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (!IdleLocked()) return false;
                // Asleep from now: a reply that comes along while it stops waits, then wakes it
                _asleep = true;
            }
            await unloadAsync(cancel).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _switching.Release();
        }
    }

    /// <summary>
    /// Wakes it if it's asleep, and returns once it's ready (straight away if it's awake). Every caller
    /// shares one wake; one giving up (<paramref name="cancel"/>) doesn't stop it for the others.
    /// A wake that fails leaves it awake, so the plugin goes back to its usual retrying.
    /// </summary>
    public Task WakeAsync(CancellationToken cancel)
    {
        Task waking;
        lock (_gate)
        {
            if (!_asleep && _waking is null) return Task.CompletedTask;
            waking = _waking ??= RunWakeAsync();
        }
        return waking.WaitAsync(cancel);
    }

    async Task RunWakeAsync()
    {
        await Task.Yield();
        await _switching.WaitAsync().ConfigureAwait(false);   // after a sleep that's still stopping it
        try
        {
            lock (_gate)
                if (!_asleep) return;
            try
            {
                await loadAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _asleep = false;
                    _lastUse = _time.GetUtcNow();
                }
            }
        }
        finally
        {
            lock (_gate) _waking = null;
            _switching.Release();
        }
    }

    sealed class Release(IdleUnload owner) : IDisposable
    {
        int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (owner._gate)
            {
                owner._inUse--;
                owner._lastUse = owner._time.GetUtcNow();
            }
        }
    }
}
