// The part of a run that outlives its coordinator: the stop flag, the first failure, thread accounting, the source
// handle, the heavy-phase slot and the two completion sources.
//
// Rules this file exists to keep:
//   - Nothing here does file I/O while holding the monitor.
//   - Fail and RequestStop only set fields and pulse the monitor; they cannot throw.
//   - Quiesced completes exactly once, when (a) every thread of the run has exited, (b) the source handle is closed,
//     (c) the outcome object, if one was handed out, has been disposed, and (d) the heavy-phase slot is back.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.FastSub.Extraction;

/// <summary>Ends the coordinator's work with a fallback reason. Thrown and caught on the same thread; never leaves it.</summary>
internal sealed class ExtractionAbortException : Exception
{
    public ExtractionAbortException(FallbackReason reason, string detail)
        : base(detail)
    {
        Reason = reason;
        Detail = detail;
    }

    public ExtractionAbortException(FallbackReason reason, string detail, Exception inner)
        : base(detail, inner)
    {
        Reason = reason;
        Detail = detail;
    }

    public FallbackReason Reason { get; }

    public string Detail { get; }
}

/// <summary>Unwinds a thread of the run after the stop flag was set. Thrown and caught on the same thread.</summary>
internal sealed class RunStoppedException : Exception
{
    public RunStoppedException()
        : base("the run was stopped")
    {
    }
}

internal sealed class ExtractionRunState
{
    private readonly SemaphoreSlim? _heavyPhase;
    private readonly TaskCompletionSource<IExtractionOutcome> _outcome =
        new TaskCompletionSource<IExtractionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _quiesced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile bool _stop;
    private volatile bool _cancelRequested;   // set by the token callback, before anything else
    private FallbackReason _failReason;       // guarded by Monitor
    private Exception? _failException;        // guarded by Monitor
    private string? _failDetail;              // guarded by Monitor
    private int _liveThreads;                 // guarded by Monitor
    private int _threadsStarted;              // guarded by Monitor
    private bool _outcomeOutstanding;         // guarded by Monitor
    private bool _quiesceClaimed;             // guarded by Monitor
    private bool _sourceClosing;              // guarded by Monitor
    private bool _holdsSlot;                  // guarded by Monitor
    private ISourceFile? _source;             // guarded by Monitor
    private CancellationToken _token;
    private CancellationTokenRegistration _registration;

    public ExtractionRunState(SemaphoreSlim? heavyPhase)
    {
        _heavyPhase = heavyPhase;
    }

    /// <summary>The one monitor of the run. Readers and the coordinator wait on it and pulse it. Never held across I/O.</summary>
    public object Monitor { get; } = new object();

    public Task<IExtractionOutcome> Outcome => _outcome.Task;

    public Task Quiesced => _quiesced.Task;

    public bool StopRequested => _stop;

    public bool HoldsHeavySlot
    {
        get
        {
            lock (Monitor)
            {
                return _holdsSlot;
            }
        }
    }

    /// <summary>Threads this run has started so far (coordinator included). For statistics and tests.</summary>
    public int ThreadsStarted
    {
        get
        {
            lock (Monitor)
            {
                return _threadsStarted;
            }
        }
    }

    public void ThrowIfStopping()
    {
        if (_stop)
        {
            throw new RunStoppedException();
        }
    }

    // ---- token ----

    /// <summary>
    /// Registers the cancellation callback. Called inside Start, before it returns. If the token is cancelled
    /// already or in this very moment, the callback runs inline, which is fine: it only sets fields.
    /// </summary>
    public void RegisterToken(CancellationToken token)
    {
        _token = token;
        if (token.CanBeCanceled)
        {
            _registration = token.Register(static state => ((ExtractionRunState)state!).OnTokenCancelled(), this, useSynchronizationContext: false);
        }
    }

    // Completes Outcome as Canceled, sets the stop flag and wakes the waiters, every step guarded: a throwing callback
    // on a timer thread would end the process.
    //
    // The order matters: Outcome is completed as Canceled BEFORE the stop flag becomes visible. A thread of the run
    // that sees the flag can then rely on Outcome being complete already. With the two statements the other way round,
    // a coordinator that noticed the flag and finished its clean-up in between would find Outcome still open and
    // publish a failed outcome ("the run was stopped without a reason", InternalError) for what was a cancellation.
    private void OnTokenCancelled()
    {
        try
        {
            _cancelRequested = true;
            _outcome.TrySetCanceled(_token);
#if FASTSUB_TEST_HOOKS
            TestCancelCallbackPause?.Invoke();
#endif
        }
        catch (Exception)
        {
            // Nothing may leave this callback. The stop flag is still set below; a coordinator that then finds Outcome
            // open completes it as Canceled itself (CompleteAsCancelled).
        }

        try
        {
            _stop = true;
            lock (Monitor)
            {
                System.Threading.Monitor.PulseAll(Monitor);
            }
        }
        catch (Exception)
        {
            // Nothing may leave this callback.
        }
    }

    /// <summary>True once the token callback has started. Never reset.</summary>
    public bool CancelRequested => _cancelRequested;

    /// <summary>
    /// For a thread of the run that was stopped by the token and finds Outcome still open (only possible if the callback
    /// could not complete it): ends Outcome as Canceled. Returns false if the token never fired. Cannot throw.
    /// </summary>
    public bool CompleteAsCancelled()
    {
        if (!_cancelRequested)
        {
            return false;
        }

        try
        {
            _outcome.TrySetCanceled(_token);
        }
        catch (Exception)
        {
        }

        return _outcome.Task.IsCompleted;
    }

#if FASTSUB_TEST_HOOKS
    // For tests only: lets a test hold the token callback between its two steps, which is the window the order above
    // closes. The plugin is built without the symbol, so neither the call nor this property exists there.
    internal static Action? TestCancelCallbackPause { get; set; }
#endif

    // ---- failure ----

    /// <summary>
    /// Records the first failure of the run, sets the stop flag and wakes every waiter. Only sets fields and pulses the
    /// monitor: no I/O, no logging, no formatting. Safe to call from any thread, any number of times.
    /// </summary>
    public void Fail(FallbackReason reason, Exception? exception, string? detail = null)
    {
        try
        {
            lock (Monitor)
            {
                if (_failReason == FallbackReason.None)
                {
                    _failReason = reason == FallbackReason.None ? FallbackReason.InternalError : reason;
                    _failException = exception;
                    _failDetail = detail;
                }

                _stop = true;
                System.Threading.Monitor.PulseAll(Monitor);
            }
        }
        catch (Exception)
        {
            _stop = true;
        }
    }

    /// <summary>Makes every thread of the run stop at its next check. Cannot throw.</summary>
    public void StopThreads()
    {
        try
        {
            _stop = true;
            lock (Monitor)
            {
                System.Threading.Monitor.PulseAll(Monitor);
            }
        }
        catch (Exception)
        {
        }
    }

    public bool TryGetFailure(out FallbackReason reason, out Exception? exception, out string? detail)
    {
        lock (Monitor)
        {
            reason = _failReason;
            exception = _failException;
            detail = _failDetail;
            return _failReason != FallbackReason.None;
        }
    }

    // ---- threads ----

    /// <summary>Counts a thread before it is started. Pair with ThreadExited (also when the start itself failed).</summary>
    public void ThreadStarting()
    {
        lock (Monitor)
        {
            _liveThreads++;
            _threadsStarted++;
        }
    }

    /// <summary>The last statement of every thread of the run, in a finally block. Cannot throw.</summary>
    public void ThreadExited()
    {
        try
        {
            lock (Monitor)
            {
                _liveThreads--;
                System.Threading.Monitor.PulseAll(Monitor);
            }

            TryQuiesce();
        }
        catch (Exception)
        {
            // Quiesced never faults; there is nothing else to do here.
        }
    }

    public int LiveThreads
    {
        get
        {
            lock (Monitor)
            {
                return _liveThreads;
            }
        }
    }

    // ---- source handle ----

    public void SetSource(ISourceFile source)
    {
        lock (Monitor)
        {
            _source = source;
        }
    }

    // ---- heavy phase ----

    /// <summary>
    /// Waits for a heavy-phase slot on the calling (coordinator) thread, at most <paramref name="limit"/>, and stops
    /// waiting when the run is stopped. The caller's token is not used here: the run must not touch it after Outcome
    /// has completed, so the wait is sliced and the stop flag is polled.
    /// </summary>
    public void EnterHeavyPhase(TimeSpan limit)
    {
        lock (Monitor)
        {
            if (_holdsSlot)
            {
                return;
            }
        }

        if (_heavyPhase == null)
        {
            return;
        }

        long limitMs = (long)Math.Min(limit.TotalMilliseconds, int.MaxValue);
        long start = Environment.TickCount64;
        while (true)
        {
            ThrowIfStopping();
            long waited = Environment.TickCount64 - start;
            long left = limitMs - waited;
            int slice = (int)Math.Max(0, Math.Min(left, 25));
            bool entered;
            try
            {
                entered = _heavyPhase.Wait(slice);
            }
            catch (Exception e)
            {
                // A disposed semaphore: whoever created it is shutting down. Not a slot.
                throw new ExtractionAbortException(FallbackReason.Busy, "the heavy-phase semaphore is unusable: " + e.GetType().Name, e);
            }

            if (entered)
            {
                lock (Monitor)
                {
                    _holdsSlot = true;
                }

                // If the run was stopped during the wait, the slot goes back when the run quiesces, like any other.
                ThrowIfStopping();
                return;
            }

            if (left <= 0)
            {
                throw new ExtractionAbortException(FallbackReason.Busy, "no heavy-phase slot within " + limitMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms");
            }
        }
    }

    // ---- outcome ----

    /// <summary>
    /// Publishes an outcome object. Returns false if the token callback was first: the caller then treats the run
    /// as cancelled and cleans up. The registration is removed first, so that the run does not touch the token after
    /// Outcome has completed. Unregister does not wait for a callback that is running; if one is, TrySetResult loses.
    /// </summary>
    public bool TryPublish(IExtractionOutcome outcome)
    {
        lock (Monitor)
        {
            _outcomeOutstanding = true;
        }

        try
        {
            _registration.Unregister();
        }
        catch (Exception)
        {
            // An already disposed token source: nothing is registered any more.
        }

        if (_outcome.TrySetResult(outcome))
        {
            return true;
        }

        lock (Monitor)
        {
            _outcomeOutstanding = false;
        }

        return false;
    }

    /// <summary>For a run that never starts a thread: Outcome is already cancelled or already holds its result.</summary>
    public void Unregister()
    {
        try
        {
            _registration.Unregister();
        }
        catch (Exception)
        {
        }
    }

    public bool OutcomeCompleted => _outcome.Task.IsCompleted;

    /// <summary>Called by the outcome object from Dispose. Cannot throw.</summary>
    public void OutcomeDisposed()
    {
        try
        {
            lock (Monitor)
            {
                _outcomeOutstanding = false;
            }

            TryQuiesce();
        }
        catch (Exception)
        {
        }
    }

    // ---- quiescence ----

    private void TryQuiesce()
    {
        while (true)
        {
            ISourceFile? source = null;
            bool quiesce = false;
            bool releaseSlot = false;
            lock (Monitor)
            {
                if (_liveThreads > 0 || _sourceClosing)
                {
                    return;
                }

                if (_source != null)
                {
                    // No thread is left: the source handle can go, whether or not the outcome has been disposed yet.
                    source = _source;
                    _source = null;
                    _sourceClosing = true;
                }
                else if (!_outcomeOutstanding && !_quiesceClaimed)
                {
                    _quiesceClaimed = true;
                    quiesce = true;
                    releaseSlot = _holdsSlot;
                    _holdsSlot = false;
                }
                else
                {
                    return;
                }
            }

            if (source != null)
            {
                try
                {
                    source.Dispose();
                }
                catch (Exception)
                {
                    // A handle that cannot be closed is not something the run can report at this point.
                }

                lock (Monitor)
                {
                    _sourceClosing = false;
                }

                continue;   // look again: the outcome may have been disposed in the meantime
            }

            if (quiesce)
            {
                if (releaseSlot && _heavyPhase != null)
                {
                    try
                    {
                        _heavyPhase.Release();
                    }
                    catch (Exception)
                    {
                        // Disposed or over-released elsewhere: nothing the run can do.
                    }
                }

                _quiesced.TrySetResult();
            }

            return;
        }
    }
}
