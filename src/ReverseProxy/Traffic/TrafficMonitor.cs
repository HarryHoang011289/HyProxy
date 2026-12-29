namespace ReverseProxy.Traffic;

/// <summary>Keeps the latest requests and some counters in memory for the admin page.</summary>
public sealed class TrafficMonitor(TimeProvider time)
{
    private const int Remembered = 1000;
    public const int Slices = 60;
    public const int SecondsPerSlice = 10;

    private readonly Lock _lock = new();
    private readonly TrafficRecord[] _latest = new TrafficRecord[Remembered];
    private readonly Slice[] _slices = new Slice[Slices];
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

            var number = SliceNumber(time.GetUtcNow());
            ref var slice = ref _slices[number % Slices];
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
            var now = SliceNumber(time.GetUtcNow());
            var history = new TrafficCount[Slices];
            for (var i = 0; i < Slices; i++)
            {
                var number = now - Slices + 1 + i;
                var slice = number >= 0 ? _slices[number % Slices] : default;
                history[i] = slice.Number == number
                    ? new TrafficCount(number * SecondsPerSlice, slice.Ok, slice.Blocked, slice.Failed)
                    : new TrafficCount(number * SecondsPerSlice, 0, 0, 0);
            }

            return history;
        }
    }

    private static long SliceNumber(DateTimeOffset moment) => moment.ToUnixTimeSeconds() / SecondsPerSlice;

    private struct Slice
    {
        public long Number;
        public int Ok, Blocked, Failed;
    }
}

/// <param name="Start">Start of the ten seconds, in Unix seconds.</param>
public readonly record struct TrafficCount(long Start, int Ok, int Blocked, int Failed);
