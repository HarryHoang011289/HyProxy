namespace ReverseProxy.Traffic;

/// <summary>Keeps the latest requests and some counters in memory for the admin page.</summary>
public sealed class TrafficMonitor(TimeProvider time)
{
    private const int Remembered = 1000;
    public const int Slices = 60;
    public const int SecondsPerSlice = 10;

    private readonly Lock _lock = new();
    private readonly TrafficRecord[] _latest = new TrafficRecord[Remembered];
    private readonly Window _live = new(Slices, SecondsPerSlice);
    private readonly Window _hour = new(60, 60);
    private readonly Window _day = new(96, 15 * 60);
    private long _count;
    private int _inProgress;

    public DateTimeOffset Started { get; } = time.GetUtcNow();

    /// <summary>Requests being handled at this moment, including open WebSockets.</summary>
    public int InProgress => Volatile.Read(ref _inProgress);

    public void Begin() => Interlocked.Increment(ref _inProgress);

    public void End() => Interlocked.Decrement(ref _inProgress);

    public TrafficRecord Add(TrafficRecord record)
    {
        lock (_lock)
        {
            record = record with { Id = ++_count };
            _latest[(_count - 1) % Remembered] = record;

            var now = time.GetUtcNow().ToUnixTimeSeconds();
            _live.Add(record, now);
            _hour.Add(record, now);
            _day.Add(record, now);
            return record;
        }
    }

    /// <summary>Requests after the given number, oldest first, but no more than the latest <paramref name="limit"/>.</summary>
    public IReadOnlyList<TrafficRecord> After(long id, int limit)
    {
        lock (_lock)
        {
            var available = Math.Min(Math.Min(_count, Remembered), limit);
            var first = Math.Max(id, _count - available);
            if (first >= _count)
            {
                return [];
            }

            var records = new TrafficRecord[_count - first];
            for (var i = 0; i < records.Length; i++)
            {
                records[i] = _latest[(first + i) % Remembered];
            }

            return records;
        }
    }

    /// <summary>Counts for the last ten minutes, in steps of ten seconds, oldest first.</summary>
    public IReadOnlyList<TrafficCount> History()
    {
        lock (_lock)
        {
            return _live.Read(time.GetUtcNow().ToUnixTimeSeconds()).Counts;
        }
    }

    internal TrafficMetrics Metrics()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            return new TrafficMetrics(_hour.Read(now), _day.Read(now));
        }
    }

    // Fixed-size buckets keep memory use independent of traffic volume.
    private sealed class Window(int size, int seconds)
    {
        private readonly Slice[] _slices = new Slice[size];

        public void Add(TrafficRecord record, long now)
        {
            var number = now / seconds;
            ref var slice = ref _slices[number % size];
            if (slice.Number != number)
            {
                slice = new Slice { Number = number };
            }

            switch (record.Result)
            {
                case TrafficResult.Forwarded when record.Status < 500:
                case TrafficResult.Redirected:
                case TrafficResult.VisitorLeft:
                    slice.Ok++;
                    break;
                case TrafficResult.Blocked or TrafficResult.Refused or TrafficResult.NoSite:
                    slice.Blocked++;
                    break;
                default:
                    slice.Failed++;
                    break;
            }

            slice.Bytes += record.Received + record.Sent;
            if (record.Method.Length > 0)
            {
                slice.Requests++;
                slice.Duration += record.Milliseconds;
            }
        }

        public TrafficWindow Read(long now)
        {
            var history = new TrafficCount[size];
            long bytes = 0, requests = 0;
            double duration = 0;
            for (var i = 0; i < size; i++)
            {
                var number = now / seconds - size + 1 + i;
                var slice = number >= 0 ? _slices[number % size] : default;
                if (slice.Number != number)
                {
                    slice = default;
                }

                history[i] = new TrafficCount(number * seconds, slice.Ok, slice.Blocked, slice.Failed);
                bytes += slice.Bytes;
                requests += slice.Requests;
                duration += slice.Duration;
            }

            return new TrafficWindow(history, bytes, requests, requests == 0 ? 0 : duration / requests);
        }
    }

    private struct Slice
    {
        public long Number, Bytes, Requests;
        public double Duration;
        public int Ok, Blocked, Failed;
    }
}

internal sealed record TrafficMetrics(TrafficWindow Hour, TrafficWindow Day);
internal sealed record TrafficWindow(TrafficCount[] Counts, long Bytes, long Requests, double MeanMilliseconds);

/// <param name="Start">Start of the bucket, in Unix seconds.</param>
public readonly record struct TrafficCount(long Start, int Ok, int Blocked, int Failed);
