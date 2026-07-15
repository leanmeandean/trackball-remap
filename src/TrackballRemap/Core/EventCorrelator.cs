using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace TrackballRemap.Core;

/// <summary>
/// Correlates Raw Input events (which identify the source device) with
/// low-level mouse hook events (which can block input) without a kernel driver.
///
/// Windows serializes each hardware input report into exactly one raw-input
/// notification AND one low-level-hook callback, in order. We therefore keep
/// one FIFO queue per event kind; the raw-input listener pushes, the hook
/// callback pops. Because WM_INPUT delivery and the hook callback run on
/// different threads, the hook briefly spin-waits (a few ms max) for its
/// matching raw entry when it wins the race.
/// </summary>
public sealed class EventCorrelator
{
    private const long StaleMs = 500;          // drop entries older than this
    private const double MatchTimeoutMs = 6.0; // max wait in the hook callback

    private readonly struct Entry
    {
        public readonly IntPtr Device;
        public readonly long TimestampMs;
        public Entry(IntPtr device, long timestampMs) { Device = device; TimestampMs = timestampMs; }
    }

    private readonly ConcurrentQueue<Entry>[] _queues;

    public EventCorrelator()
    {
        _queues = new ConcurrentQueue<Entry>[(int)HookEventKind.Count];
        for (int i = 0; i < _queues.Length; i++)
            _queues[i] = new ConcurrentQueue<Entry>();
    }

    private static long NowMs => Environment.TickCount64;

    /// <summary>Called from the raw-input listener thread for every parsed raw event.</summary>
    public void Push(HookEventKind kind, IntPtr device)
    {
        var q = _queues[(int)kind];
        q.Enqueue(new Entry(device, NowMs));

        // Opportunistic pruning so queues can't grow unbounded if hook-side
        // events are dropped (e.g., hook not yet installed).
        while (q.TryPeek(out var head) && NowMs - head.TimestampMs > StaleMs)
            q.TryDequeue(out _);
    }

    /// <summary>
    /// Called from the hook thread. Returns the source device handle for the
    /// event of the given kind, or null if no raw counterpart arrived in time
    /// (in which case the caller should fail open and pass the event through).
    /// </summary>
    public IntPtr? Match(HookEventKind kind)
    {
        var q = _queues[(int)kind];
        var sw = Stopwatch.StartNew();
        while (true)
        {
            while (q.TryDequeue(out var e))
            {
                if (NowMs - e.TimestampMs > StaleMs) continue; // stale, skip
                return e.Device;
            }
            if (sw.Elapsed.TotalMilliseconds > MatchTimeoutMs)
                return null;
            Thread.SpinWait(200);
        }
    }

    /// <summary>Non-blocking consume used for injected hook events (device is null/zero).</summary>
    public void ConsumeInjected(HookEventKind kind)
    {
        var q = _queues[(int)kind];
        if (q.TryPeek(out var head) && head.Device == IntPtr.Zero)
            q.TryDequeue(out _);
    }

    public void Clear()
    {
        foreach (var q in _queues)
            while (q.TryDequeue(out _)) { }
    }
}
