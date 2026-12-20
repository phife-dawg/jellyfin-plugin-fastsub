// Reader threads and the read-ahead window.
//
// A fixed number of dedicated threads take the next span from the planner under the run's monitor, read it into a
// pooled buffer outside the monitor, and mark it complete under the monitor. Spans are dispatched strictly in order.
// A span may be dispatched only while fewer than LookaheadSpans spans are in flight AND their buffers, with the new
// one, stay within LookaheadBytes. One span may always be in flight, or nothing could ever be read.
// There is one monitor for the whole run and no per-span event object. The monitor is never held across I/O.

using System;
using System.Threading;
using Jellyfin.Plugin.FastSub.Extraction.IO;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal sealed class SpanReader
{
    private enum SlotState : byte
    {
        Free,
        Reading,
        Done,
        Failed,
    }

    private struct Slot
    {
        public PlannedSpan Span;
        public byte[]? Buffer;
        public int Length;
        public int ClassBytes;
        public SlotState State;
        public ExtractionAbortException? Error;
    }

    private readonly ExtractionRunState _run;
    private readonly SourceReader _reader;
    private readonly SpanBufferPool _pool;
    private readonly Slot[] _ring;
    private readonly long _maxBytes;

    // All of the following are guarded by the run's monitor.
    private SpanPlanner _planner;
    private PlannedSpan _peek;
    private bool _havePeek;
    private int _dispatched;       // number of spans handed to a reader so far; also the index of the next one
    private int _released;         // number of spans the coordinator has released
    private long _bytesInFlight;
    private long _peakBytesInFlight;

    /// <param name="lookaheadBytes">The byte budget of the read-ahead window for this run; null: options.LookaheadBytes.</param>
    public SpanReader(ExtractionRunState run, SourceReader reader, Want[] wants, ExtractionOptions options, long? lookaheadBytes = null)
    {
        _run = run;
        _reader = reader;
        _planner = new SpanPlanner(wants, options);
        _ring = new Slot[Math.Clamp(options.LookaheadSpans, 1, 1024)];
        _maxBytes = Math.Max(1, lookaheadBytes ?? options.LookaheadBytes);
        _pool = new SpanBufferPool(_maxBytes);
    }

    /// <summary>Largest sum of buffer class sizes that was in flight at one moment. For tests.</summary>
    public long PeakBytesInFlight
    {
        get
        {
            lock (_run.Monitor)
            {
                return _peakBytesInFlight;
            }
        }
    }

    /// <summary>
    /// Body of a reader thread. The outermost frame catches everything: an exception that left this thread would end
    /// the server process.
    /// </summary>
    public void ReaderThreadMain()
    {
        try
        {
            ReaderLoop();
        }
        catch (RunStoppedException)
        {
            // The run was cancelled or failed elsewhere; nothing to report.
        }
        catch (Exception e)
        {
            _run.Fail(FallbackReason.InternalError, e);
        }
        finally
        {
            _run.ThreadExited();
        }
    }

    private void ReaderLoop()
    {
        object monitor = _run.Monitor;
        while (true)
        {
            int index;
            PlannedSpan span;
            byte[] buffer;
            lock (monitor)
            {
                while (true)
                {
                    if (_run.StopRequested)
                    {
                        return;
                    }

                    if (!_havePeek)
                    {
                        if (!_planner.TryNext(out _peek))
                        {
                            return;   // every span has been dispatched
                        }

                        _havePeek = true;
                    }

                    // The budget is charged what the pool will really hand out: the span's size class, or an idle
                    // buffer of a larger class when the pool is at its budget (SpanBufferPool.Rent).
                    int classBytes = SpanBufferPool.ClassSize(_peek.End - _peek.Start);
                    int rentBytes = _pool.RentSize(classBytes);
                    int inFlight = _dispatched - _released;
                    if (inFlight < _ring.Length && (inFlight == 0 || _bytesInFlight + rentBytes <= _maxBytes))
                    {
                        buffer = _pool.Rent(classBytes);
                        index = _dispatched;
                        span = _peek;
                        _havePeek = false;
                        _ring[index % _ring.Length] = new Slot { Span = span, Buffer = buffer, ClassBytes = buffer.Length, State = SlotState.Reading };
                        _dispatched++;
                        _bytesInFlight += buffer.Length;
                        if (_bytesInFlight > _peakBytesInFlight)
                        {
                            _peakBytesInFlight = _bytesInFlight;
                        }

                        break;
                    }

                    // Pulsed by Release, by Fail, by the token callback and by other readers. The timeout is only a safety net.
                    Monitor.Wait(monitor, 1000);
                }
            }

            // The read, outside the monitor. A span is read in one call; short at the end of the file is accepted.
            int length = 0;
            ExtractionAbortException? error = null;
            try
            {
                length = _reader.ReadFully(buffer.AsSpan(0, (int)(span.End - span.Start)), span.Start);
            }
            catch (ExtractionAbortException e)
            {
                error = e;   // surfaces when the coordinator reaches this span
            }

            lock (monitor)
            {
                ref Slot slot = ref _ring[index % _ring.Length];
                slot.Length = length;
                slot.Error = error;
                slot.State = error == null ? SlotState.Done : SlotState.Failed;
                Monitor.PulseAll(monitor);
            }
        }
    }

    /// <summary>
    /// Coordinator: waits until span <paramref name="index"/> has been read. Spans must be asked for in order, each
    /// released before the next is waited for. Throws the reader's error for a failed read, RunStoppedException when the
    /// run is stopped.
    /// </summary>
    public PlannedSpan WaitFor(int index, out byte[] buffer, out int length)
    {
        object monitor = _run.Monitor;
        lock (monitor)
        {
            while (true)
            {
                _run.ThrowIfStopping();
                if (index < _dispatched)
                {
                    ref Slot slot = ref _ring[index % _ring.Length];
                    if (slot.State == SlotState.Done)
                    {
                        buffer = slot.Buffer!;
                        length = slot.Length;
                        return slot.Span;
                    }

                    if (slot.State == SlotState.Failed)
                    {
                        throw slot.Error ?? new ExtractionAbortException(FallbackReason.SourceReadFailed, "a span read failed");
                    }
                }

                // Pulsed by readers, by Fail and by the token callback. The timeout is only a safety net.
                Monitor.Wait(monitor, 500);
            }
        }
    }

    /// <summary>Coordinator: the span's last want has been processed. Frees its buffer, its slot and its bytes.</summary>
    public void Release(int index)
    {
        object monitor = _run.Monitor;
        lock (monitor)
        {
            ref Slot slot = ref _ring[index % _ring.Length];
            if (slot.Buffer != null)
            {
                _pool.Return(slot.Buffer);
            }

            _bytesInFlight -= slot.ClassBytes;
            slot = default;
            _released++;
            Monitor.PulseAll(monitor);
        }
    }

    /// <summary>Drops every pooled buffer. Called when the pipeline is over, whatever the result.</summary>
    public void DropBuffers()
    {
        try
        {
            lock (_run.Monitor)
            {
                _pool.Clear();
            }
        }
        catch (Exception)
        {
        }
    }
}
