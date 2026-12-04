using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace SE2CoopMod;

internal enum PerfMetricKind
{
    /// <summary>Monotonic interval between ProcessFromRemote pump calls (not a standalone render/input latency metric).</summary>
    FrameGapMs = 0,
    MoveToDcsWaitMs = 1,
    MoveToDcsCallbackMs = 2,
    OreSyncBgGenMs = 3,
    OreSyncCommitMs = 4,
    OreSyncUnloadMs = 5,
    OreSyncDiagMs = 6,
    NetProcessFromRemoteMs = 7,
    NetPacketsPerTick = 8,
    NetBytesPerTick = 9,
    NetChunksPerTick = 10,
    ControlStateAgeMs = 11,
    PumpReadCopyMs = 12,
    PumpProcessMs = 13,
    PumpOldestAgeMs = 14,
    PumpMaxSinglePacketMs = 15,
    MotionArrivalGapMs = 16,
    PoseCorrectionDistM = 17,
    PoseCorrectionAngleDeg = 18
}

internal readonly record struct PerfSummarySnapshot(
    int SampleCount,
    double P50,
    double P95,
    double P99,
    double Max);

internal readonly record struct StallTraceEntry(
    long TimestampTicks,
    string Source,
    double DurationMs,
    int GcGen0Delta,
    int GcGen1Delta,
    int GcGen2Delta,
    int PendingNetPackets);

/// <summary>
/// Lightweight, default-disabled performance diagnostics using monotonic Stopwatch timestamps
/// and fixed-size ring buffers. Performs zero file I/O on input, UI, render, or simulation ticks.
/// </summary>
internal static class CoopPerfDiagnostics
{
    private const int MetricCount = 19;
    private const int RingCapacity = 256;
    private const int StallRingCapacity = 64;
    private const double DefaultStallThresholdMs = 50.0;

    private sealed class MetricRing
    {
        public readonly object Sync = new();
        public readonly double[] Samples = new double[RingCapacity];
        public int WriteIndex;
        public int Count;
        public double Max;
    }

    private static readonly MetricRing[] _rings = CreateRings();
    private static readonly object _stallLock = new();
    private static readonly StallTraceEntry[] _stalls = new StallTraceEntry[StallRingCapacity];
    private static int _stallWriteIdx;
    private static int _stallCount;

    private static volatile bool _enabled;
    private static long _lastSummaryLogTicks;
    private static long _lastTickTimestamp;
    private static int _lastGc0;
    private static int _lastGc1;
    private static int _lastGc2;
    private static int _pendingNetworkPackets;

    // Input / ControlData state tracking (monotonic clock domain)
    private static long _lastInputSampleTicks;
    private static bool _lastMoveNeutral = true;
    private static long _lastMotionArrivalTicks;
    private static long _stallCountTotal;

    public static bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public static int PendingNetworkPackets => Volatile.Read(ref _pendingNetworkPackets);

    private static MetricRing[] CreateRings()
    {
        var arr = new MetricRing[MetricCount];
        for (int i = 0; i < MetricCount; i++)
            arr[i] = new MetricRing();
        return arr;
    }

    public static void Reset()
    {
        for (int i = 0; i < MetricCount; i++)
        {
            MetricRing r = _rings[i];
            lock (r.Sync)
            {
                Array.Clear(r.Samples, 0, r.Samples.Length);
                r.WriteIndex = 0;
                r.Count = 0;
                r.Max = 0;
            }
        }
        lock (_stallLock)
        {
            Array.Clear(_stalls, 0, _stalls.Length);
            _stallWriteIdx = 0;
            _stallCount = 0;
        }
        _lastMotionArrivalTicks = 0;
        Interlocked.Exchange(ref _stallCountTotal, 0);
        Volatile.Write(ref _pendingNetworkPackets, 0);
        Volatile.Write(ref _lastTickTimestamp, 0);
    }

    public static void SetPendingNetworkPackets(int count)
    {
        Volatile.Write(ref _pendingNetworkPackets, count < 0 ? 0 : count);
    }

    public static double TicksToMs(long elapsedTicks)
    {
        return elapsedTicks * 1000.0 / Stopwatch.Frequency;
    }

    public static void RecordSample(PerfMetricKind kind, double value)
    {
        if (!_enabled)
            return;

        MetricRing ring = _rings[(int)kind];
        lock (ring.Sync)
        {
            ring.Samples[ring.WriteIndex] = value;
            ring.WriteIndex = (ring.WriteIndex + 1) % RingCapacity;
            if (ring.Count < RingCapacity) ring.Count++;
            if (value > ring.Max) ring.Max = value;
        }
    }

    public static void RecordDurationTicks(PerfMetricKind kind, long startTimestamp, string? stallSource = null)
    {
        if (!_enabled || startTimestamp <= 0)
            return;

        double ms = TicksToMs(Stopwatch.GetTimestamp() - startTimestamp);
        RecordSample(kind, ms);

        if (stallSource != null && ms >= DefaultStallThresholdMs)
        {
            RecordStall(stallSource, ms);
        }
    }

    public static void RecordMainTickGap()
    {
        if (!_enabled)
            return;

        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Exchange(ref _lastTickTimestamp, now);
        if (prev <= 0)
        {
            _lastGc0 = GC.CollectionCount(0);
            _lastGc1 = GC.CollectionCount(1);
            _lastGc2 = GC.CollectionCount(2);
            return;
        }

        double gapMs = TicksToMs(now - prev);
        RecordSample(PerfMetricKind.FrameGapMs, gapMs);
        if (gapMs >= DefaultStallThresholdMs)
        {
            RecordStall("ClientTickGap", gapMs);
        }
    }

    public static void RecordControlState(bool isNeutral, long stateTimestampTicks)
    {
        if (!_enabled)
            return;

        long now = Stopwatch.GetTimestamp();
        if (stateTimestampTicks > 0)
        {
            double ageMs = Math.Max(0.0, TicksToMs(now - stateTimestampTicks));
            RecordSample(PerfMetricKind.ControlStateAgeMs, ageMs);
        }
        Volatile.Write(ref _lastInputSampleTicks, now);
        _lastMoveNeutral = isNeutral;
    }

    public static bool LastObservedMoveNeutral => _lastMoveNeutral;

    private static void RecordStall(string source, double durationMs)
    {
        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);
        int d0 = Math.Max(0, gc0 - Interlocked.Exchange(ref _lastGc0, gc0));
        int d1 = Math.Max(0, gc1 - Interlocked.Exchange(ref _lastGc1, gc1));
        int d2 = Math.Max(0, gc2 - Interlocked.Exchange(ref _lastGc2, gc2));

        var entry = new StallTraceEntry(
            Stopwatch.GetTimestamp(),
            source,
            durationMs,
            d0,
            d1,
            d2,
            Volatile.Read(ref _pendingNetworkPackets));

        lock (_stallLock)
        {
            _stalls[_stallWriteIdx] = entry;
            _stallWriteIdx = (_stallWriteIdx + 1) % StallRingCapacity;
            if (_stallCount < StallRingCapacity) _stallCount++;
        }
        Interlocked.Increment(ref _stallCountTotal);
    }

    public static PerfSummarySnapshot GetSummary(PerfMetricKind kind)
    {
        MetricRing ring = _rings[(int)kind];
        double[] copy;
        int n;
        double max;
        lock (ring.Sync)
        {
            n = ring.Count;
            max = ring.Max;
            if (n == 0)
                return new PerfSummarySnapshot(0, 0, 0, 0, 0);
            copy = new double[n];
            Array.Copy(ring.Samples, copy, n);
        }

        Array.Sort(copy);
        double p50 = copy[Math.Min(n - 1, (int)(n * 0.50))];
        double p95 = copy[Math.Min(n - 1, (int)(n * 0.95))];
        double p99 = copy[Math.Min(n - 1, (int)(n * 0.99))];
        return new PerfSummarySnapshot(n, p50, p95, p99, max);
    }

    public static void RecordMotionArrivalAndPoseDelta(double correctionDistMeters, double correctionAngleDeg, long nowTicks)
    {
        if (!_enabled)
            return;

        long prev = Interlocked.Exchange(ref _lastMotionArrivalTicks, nowTicks);
        if (prev != 0 && nowTicks > prev)
        {
            RecordSample(PerfMetricKind.MotionArrivalGapMs, TicksToMs(nowTicks - prev));
        }
        if (correctionDistMeters >= 0)
        {
            RecordSample(PerfMetricKind.PoseCorrectionDistM, correctionDistMeters);
        }
        if (correctionAngleDeg >= 0)
        {
            RecordSample(PerfMetricKind.PoseCorrectionAngleDeg, correctionAngleDeg);
        }
    }

    public static void RecordPacketPumpRun(in PacketPumpRunReport report)
    {
        SetPendingNetworkPackets(report.QueuedPacketsRemaining);
        if (!_enabled)
            return;

        RecordSample(PerfMetricKind.NetProcessFromRemoteMs, report.TotalMs);
        RecordSample(PerfMetricKind.PumpReadCopyMs, report.ReadCopyMs);
        RecordSample(PerfMetricKind.PumpProcessMs, report.ProcessMs);
        RecordSample(PerfMetricKind.PumpOldestAgeMs, report.OldestQueuedAgeMs);
        RecordSample(PerfMetricKind.PumpMaxSinglePacketMs, report.MaxSinglePacketMs);

        if (report.PacketsProcessed > 0)
        {
            RecordSample(PerfMetricKind.NetPacketsPerTick, report.PacketsProcessed);
            RecordSample(PerfMetricKind.NetBytesPerTick, report.BytesProcessed);
            RecordSample(PerfMetricKind.NetChunksPerTick, report.ChunksProcessed);
        }
        if (report.TotalMs >= DefaultStallThresholdMs)
        {
            RecordStall("ProcessFromRemote", report.TotalMs);
        }
    }

    public static void MaybeLogSummaryThrottled(Action<string> log, int intervalSeconds = 15)
    {
        if (!_enabled)
            return;

        long now = Stopwatch.GetTimestamp();
        long prev = Volatile.Read(ref _lastSummaryLogTicks);
        if (prev != 0 && TicksToMs(now - prev) < intervalSeconds * 1000.0)
            return;

        if (Interlocked.CompareExchange(ref _lastSummaryLogTicks, now, prev) != prev)
            return;

        PerfSummarySnapshot gap = GetSummary(PerfMetricKind.FrameGapMs);
        PerfSummarySnapshot dcsWait = GetSummary(PerfMetricKind.MoveToDcsWaitMs);
        PerfSummarySnapshot dcsCb = GetSummary(PerfMetricKind.MoveToDcsCallbackMs);
        PerfSummarySnapshot oreGen = GetSummary(PerfMetricKind.OreSyncBgGenMs);
        PerfSummarySnapshot oreCommit = GetSummary(PerfMetricKind.OreSyncCommitMs);
        PerfSummarySnapshot netProc = GetSummary(PerfMetricKind.NetProcessFromRemoteMs);
        PerfSummarySnapshot netSingle = GetSummary(PerfMetricKind.PumpMaxSinglePacketMs);
        PerfSummarySnapshot netAge = GetSummary(PerfMetricKind.PumpOldestAgeMs);
        PerfSummarySnapshot motionGap = GetSummary(PerfMetricKind.MotionArrivalGapMs);
        PerfSummarySnapshot poseDist = GetSummary(PerfMetricKind.PoseCorrectionDistM);
        PerfSummarySnapshot poseAng = GetSummary(PerfMetricKind.PoseCorrectionAngleDeg);
        PerfSummarySnapshot ctrlAge = GetSummary(PerfMetricKind.ControlStateAgeMs);

        var sb = new StringBuilder(448);
        sb.Append($"[PerfDiag] Stalls={Interlocked.Read(ref _stallCountTotal)} NetPending={PendingNetworkPackets} ");
        sb.Append($"PumpGap(p95={gap.P95:F1}/max={gap.Max:F1}ms) ");
        sb.Append($"DCSWait(p95={dcsWait.P95:F1}/max={dcsWait.Max:F1}ms) ");
        sb.Append($"DCSCb(p95={dcsCb.P95:F1}/max={dcsCb.Max:F1}ms) ");
        sb.Append($"OreBg(p95={oreGen.P95:F1}/max={oreGen.Max:F1}ms) ");
        sb.Append($"OreCommit(p95={oreCommit.P95:F1}/max={oreCommit.Max:F1}ms) ");
        sb.Append($"NetProc(p95={netProc.P95:F1}/max={netProc.Max:F1}ms,pktMax={netSingle.Max:F1}ms,ageMax={netAge.Max:F1}ms) ");
        sb.Append($"MotionGap(p95={motionGap.P95:F1}/max={motionGap.Max:F1}ms) ");
        sb.Append($"PoseDelta(max={poseDist.Max:F3}m/{poseAng.Max:F2}deg) ");
        sb.Append($"CtrlAge(p95={ctrlAge.P95:F1}/max={ctrlAge.Max:F1}ms)");
        log(sb.ToString());
    }
}
