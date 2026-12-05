using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Keen.VRage.Core.Services.Data;

namespace SE2CoopMod;

internal delegate void PacketSpanCallback(GameServiceUser remotePeer, ReadOnlySpan<byte> payload);

internal interface IPacketPumpSource
{
    /// <summary>
    /// Attempts to read the next atomic packet from the underlying transport.
    /// The implementation must dispose any native message handle before returning,
    /// and the ReadOnlySpan passed to <paramref name="onPacket"/> must not escape the callback.
    /// </summary>
    bool TryReadNext(PacketSpanCallback onPacket);
}

internal readonly record struct PacketPumpOptions(
    double BudgetMs = 16.0,
    int MaxQueuedPackets = 64,
    int MaxQueuedBytes = 4 * 1024 * 1024)
{
    public static PacketPumpOptions Default => new(40.0, 128, 4 * 1024 * 1024);
}

internal readonly record struct PacketPumpRunReport(
    long Generation,
    int PacketsProcessed,
    int BytesProcessed,
    int ChunksProcessed,
    int QueuedPacketsRemaining,
    int QueuedBytesRemaining,
    double TotalMs,
    double ReadCopyMs,
    double ProcessMs,
    double OldestQueuedAgeMs,
    double MaxSinglePacketMs,
    bool StoppedByBudget,
    bool StoppedByCapacity,
    bool ContinuationNeeded,
    int GenerationDrops,
    int ProcessErrors,
    int OversizedSinglePackets);

/// <summary>
/// Decoupled, bounded FIFO packet pump for Channel-1 replication messages.
/// Separates intake, budget enforcement, owned payload lifetime, and session/transport generation
/// from engine-specific transport adapters so behavior is deterministically testable.
/// </summary>
internal sealed class CoopPacketPump : IDisposable
{
    private sealed class QueuedPacket
    {
        public GameServiceUser RemotePeer;
        public byte[]? Buffer;
        public int Length;
        public long EnqueueTicks;
        public long Generation;
    }

    private readonly object _lock = new();
    private readonly Queue<QueuedPacket> _queue = new();
    private readonly PacketPumpOptions _options;
    private readonly Func<long> _getTicks;
    private readonly long _ticksPerSecond;

    private int _queuedBytes;
    private long _generation = 1;
    private bool _disposed;

    // Cumulative diagnostic counters (monotonic across pump calls, reset on ResetDiagnostics)
    private long _totalBudgetStops;
    private long _totalCapacityStops;
    private long _totalContinuations;
    private long _totalGenerationDrops;
    private long _totalProcessErrors;
    private long _totalOversizedSinglePackets;

    public CoopPacketPump(
        PacketPumpOptions? options = null,
        Func<long>? getTimestampTicks = null,
        long? ticksPerSecond = null)
    {
        _options = options ?? PacketPumpOptions.Default;
        if (_options.BudgetMs <= 0) throw new ArgumentOutOfRangeException(nameof(options), "BudgetMs must be > 0.");
        if (_options.MaxQueuedPackets <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxQueuedPackets must be > 0.");
        if (_options.MaxQueuedBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxQueuedBytes must be > 0.");

        _getTicks = getTimestampTicks ?? Stopwatch.GetTimestamp;
        _ticksPerSecond = ticksPerSecond ?? Stopwatch.Frequency;
        if (_ticksPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(ticksPerSecond), "ticksPerSecond must be > 0.");
    }

    public long CurrentGeneration
    {
        get { lock (_lock) { return _generation; } }
    }

    public int QueuedPacketCount
    {
        get { lock (_lock) { return _queue.Count; } }
    }

    public int QueuedByteCount
    {
        get { lock (_lock) { return _queuedBytes; } }
    }

    public (long BudgetStops, long CapacityStops, long Continuations, long GenerationDrops, long ProcessErrors, long OversizedSinglePackets) GetDiagnosticCounters()
    {
        return (
            Interlocked.Read(ref _totalBudgetStops),
            Interlocked.Read(ref _totalCapacityStops),
            Interlocked.Read(ref _totalContinuations),
            Interlocked.Read(ref _totalGenerationDrops),
            Interlocked.Read(ref _totalProcessErrors),
            Interlocked.Read(ref _totalOversizedSinglePackets));
    }

    public void ResetDiagnosticCounters()
    {
        Interlocked.Exchange(ref _totalBudgetStops, 0);
        Interlocked.Exchange(ref _totalCapacityStops, 0);
        Interlocked.Exchange(ref _totalContinuations, 0);
        Interlocked.Exchange(ref _totalGenerationDrops, 0);
        Interlocked.Exchange(ref _totalProcessErrors, 0);
        Interlocked.Exchange(ref _totalOversizedSinglePackets, 0);
    }

    /// <summary>
    /// Advances the session/transport generation and releases all previously queued buffers immediately.
    /// Safe to call multiple times (idempotent).
    /// </summary>
    public int InvalidateSession()
    {
        int dropped = 0;
        lock (_lock)
        {
            _generation++;
            while (_queue.Count > 0)
            {
                QueuedPacket pkt = _queue.Dequeue();
                ReturnPacketBufferLocked(pkt);
                dropped++;
            }
            _queuedBytes = 0;
        }
        if (dropped > 0)
        {
            Interlocked.Add(ref _totalGenerationDrops, dropped);
        }
        return dropped;
    }

    /// <summary>
    /// Drops and returns all queued packets belonging to <paramref name="peer"/> while preserving
    /// strict FIFO order of all other valid peers' packets.
    /// </summary>
    public int InvalidatePeer(GameServiceUser peer)
    {
        int dropped = 0;
        lock (_lock)
        {
            int count = _queue.Count;
            for (int i = 0; i < count; i++)
            {
                QueuedPacket pkt = _queue.Dequeue();
                if (pkt.RemotePeer.Equals(peer))
                {
                    ReturnPacketBufferLocked(pkt);
                    dropped++;
                }
                else
                {
                    _queue.Enqueue(pkt);
                }
            }
        }
        if (dropped > 0)
        {
            Interlocked.Add(ref _totalGenerationDrops, dropped);
        }
        return dropped;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            while (_queue.Count > 0)
            {
                QueuedPacket pkt = _queue.Dequeue();
                ReturnPacketBufferLocked(pkt);
            }
            _queuedBytes = 0;
        }
    }

    /// <summary>
    /// Executes one bounded pump tick:
    /// 1) Drains previously queued FIFO packets while budget allows (at least 1 packet if queue is non-empty).
    /// 2) Reads from <paramref name="source"/> only while budget and capacity allow; stops reading native messages
    ///    immediately when budget or capacity is reached so remaining messages wait safely in the native transport.
    /// </summary>
    public PacketPumpRunReport Pump(
        IPacketPumpSource source,
        Func<GameServiceUser, ReadOnlySpan<byte>, int> processPacket,
        Action<Exception>? onProcessError = null)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (processPacket == null) throw new ArgumentNullException(nameof(processPacket));

        long runStart = _getTicks();
        long readCopyTicks = 0;
        long processTicks = 0;
        long maxSingleTicks = 0;

        int packetsProcessed = 0;
        int bytesProcessed = 0;
        int chunksProcessed = 0;
        int generationDrops = 0;
        int processErrors = 0;
        int oversizedSingles = 0;
        bool stoppedByBudget = false;
        bool stoppedByCapacity = false;
        long runGeneration;

        lock (_lock)
        {
            if (_disposed)
            {
                return new PacketPumpRunReport(
                    _generation, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, false, 0, 0, 0);
            }
            runGeneration = _generation;
        }

        try
        {
            // Phase 1: Drain queued FIFO packets first (never allow new native packets to overtake queued ones)
            while (true)
            {
                QueuedPacket? next = null;
                lock (_lock)
                {
                    if (_disposed || _generation != runGeneration)
                    {
                        break;
                    }
                    if (_queue.Count > 0)
                    {
                        if (packetsProcessed > 0 && TicksToMs(_getTicks() - runStart) >= _options.BudgetMs)
                        {
                            stoppedByBudget = true;
                            break;
                        }
                        next = _queue.Dequeue();
                    }
                }

                if (next == null)
                    break;

                if (next.Generation != runGeneration)
                {
                    lock (_lock) { ReturnPacketBufferLocked(next); }
                    generationDrops++;
                    continue;
                }

                try
                {
                    byte[]? buf = next.Buffer;
                    if (buf != null)
                    {
                        long pStart = _getTicks();
                        try
                        {
                            int chunks = processPacket(next.RemotePeer, new ReadOnlySpan<byte>(buf, 0, next.Length));
                            chunksProcessed += chunks;
                        }
                        catch (Exception ex)
                        {
                            processErrors++;
                            onProcessError?.Invoke(ex);
                        }
                        finally
                        {
                            long pElapsed = _getTicks() - pStart;
                            processTicks += pElapsed;
                            if (pElapsed > maxSingleTicks) maxSingleTicks = pElapsed;
                        }
                        packetsProcessed++;
                        bytesProcessed += next.Length;
                    }
                }
                finally
                {
                    lock (_lock) { ReturnPacketBufferLocked(next); }
                }
            }

            // Phase 2: Read from native source only if queue is empty and budget is not exhausted.
            // Stopping TryReadNext leaves remaining packets safely in SteamNetworkingSockets' channel-1 queue.
            while (!stoppedByBudget && !stoppedByCapacity)
            {
                lock (_lock)
                {
                    if (_disposed || _generation != runGeneration)
                        break;

                    if (_queue.Count > 0)
                    {
                        stoppedByCapacity = true;
                        break;
                    }
                }

                if (packetsProcessed > 0 && TicksToMs(_getTicks() - runStart) >= _options.BudgetMs)
                {
                    stoppedByBudget = true;
                    break;
                }

                bool readAny = false;
                long rStart = _getTicks();
                try
                {
                    readAny = source.TryReadNext((peer, payload) =>
                    {
                        long copyDone = _getTicks();
                        readCopyTicks += (copyDone - rStart);

                        if (payload.Length > _options.MaxQueuedBytes)
                        {
                            oversizedSingles++;
                        }

                        // Check if generation changed before processing
                        bool validGen;
                        lock (_lock)
                        {
                            validGen = !_disposed && _generation == runGeneration;
                        }
                        if (!validGen)
                        {
                            generationDrops++;
                            return;
                        }

                        long pStart = _getTicks();
                        try
                        {
                            int chunks = processPacket(peer, payload);
                            chunksProcessed += chunks;
                        }
                        catch (Exception ex)
                        {
                            processErrors++;
                            onProcessError?.Invoke(ex);
                        }
                        finally
                        {
                            long pElapsed = _getTicks() - pStart;
                            processTicks += pElapsed;
                            if (pElapsed > maxSingleTicks) maxSingleTicks = pElapsed;
                        }
                        packetsProcessed++;
                        bytesProcessed += payload.Length;
                    });
                }
                catch (Exception ex)
                {
                    processErrors++;
                    onProcessError?.Invoke(ex);
                    break;
                }

                if (!readAny)
                {
                    readCopyTicks += (_getTicks() - rStart);
                    break;
                }
            }
        }
        finally
        {
            if (stoppedByBudget) Interlocked.Increment(ref _totalBudgetStops);
            if (stoppedByCapacity) Interlocked.Increment(ref _totalCapacityStops);
            if (generationDrops > 0) Interlocked.Add(ref _totalGenerationDrops, generationDrops);
            if (processErrors > 0) Interlocked.Add(ref _totalProcessErrors, processErrors);
            if (oversizedSingles > 0) Interlocked.Add(ref _totalOversizedSinglePackets, oversizedSingles);
        }

        long endTicks = _getTicks();
        int remainingPackets;
        int remainingBytes;
        double oldestAgeMs = 0;

        lock (_lock)
        {
            remainingPackets = _queue.Count;
            remainingBytes = _queuedBytes;
            if (_queue.Count > 0)
            {
                oldestAgeMs = Math.Max(0, TicksToMs(endTicks - _queue.Peek().EnqueueTicks));
            }
        }

        bool continuation = stoppedByBudget || stoppedByCapacity || remainingPackets > 0;
        if (continuation)
        {
            Interlocked.Increment(ref _totalContinuations);
        }

        return new PacketPumpRunReport(
            Generation: runGeneration,
            PacketsProcessed: packetsProcessed,
            BytesProcessed: bytesProcessed,
            ChunksProcessed: chunksProcessed,
            QueuedPacketsRemaining: remainingPackets,
            QueuedBytesRemaining: remainingBytes,
            TotalMs: Math.Max(0, TicksToMs(endTicks - runStart)),
            ReadCopyMs: Math.Max(0, TicksToMs(readCopyTicks)),
            ProcessMs: Math.Max(0, TicksToMs(processTicks)),
            OldestQueuedAgeMs: oldestAgeMs,
            MaxSinglePacketMs: Math.Max(0, TicksToMs(maxSingleTicks)),
            StoppedByBudget: stoppedByBudget,
            StoppedByCapacity: stoppedByCapacity,
            ContinuationNeeded: continuation,
            GenerationDrops: generationDrops,
            ProcessErrors: processErrors,
            OversizedSinglePackets: oversizedSingles);
    }

    /// <summary>
    /// Explicitly buffers a pre-read packet into the bounded FIFO queue (for callers/tests that
    /// already hold a packet and need bounded ownership deferral).
    /// Returns false without copying if capacity (packets or bytes) would be exceeded,
    /// except for a single valid oversized packet when the queue is currently empty.
    /// </summary>
    public bool TryEnqueueDeferred(GameServiceUser remotePeer, ReadOnlySpan<byte> payload, long expectedGeneration = 0)
    {
        lock (_lock)
        {
            if (_disposed)
                return false;
            if (expectedGeneration != 0 && expectedGeneration != _generation)
            {
                Interlocked.Increment(ref _totalGenerationDrops);
                return false;
            }

            bool isOversized = payload.Length > _options.MaxQueuedBytes;
            if (isOversized)
            {
                if (_queue.Count > 0)
                {
                    Interlocked.Increment(ref _totalCapacityStops);
                    return false;
                }
                Interlocked.Increment(ref _totalOversizedSinglePackets);
            }
            else
            {
                if (_queue.Count >= _options.MaxQueuedPackets || (_queuedBytes + payload.Length) > _options.MaxQueuedBytes)
                {
                    Interlocked.Increment(ref _totalCapacityStops);
                    return false;
                }
            }

            byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, payload.Length));
            if (payload.Length > 0)
            {
                payload.CopyTo(buf);
            }

            _queue.Enqueue(new QueuedPacket
            {
                RemotePeer = remotePeer,
                Buffer = buf,
                Length = payload.Length,
                EnqueueTicks = _getTicks(),
                Generation = _generation
            });
            _queuedBytes += payload.Length;
            return true;
        }
    }

    private void ReturnPacketBufferLocked(QueuedPacket pkt)
    {
        byte[]? buf = pkt.Buffer;
        if (buf != null)
        {
            pkt.Buffer = null;
            _queuedBytes = Math.Max(0, _queuedBytes - pkt.Length);
            ArrayPool<byte>.Shared.Return(buf);
        }
        pkt.Length = 0;
    }

    private double TicksToMs(long ticks)
    {
        return ticks * 1000.0 / _ticksPerSecond;
    }
}
