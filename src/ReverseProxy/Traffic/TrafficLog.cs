using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ReverseProxy.Config;
using ReverseProxy.Hosting;

namespace ReverseProxy.Traffic;

/// <summary>
/// Writes every request to a CSV file per day: logs\traffic-2026-12-29.csv. Requests never wait for the
/// disk. If it can't keep up, lines are left out and counted.
/// </summary>
public sealed class TrafficLog : IAsyncDisposable
{
    private const string Header = "time,utc_offset,client,method,scheme,host,path,status,result,site,server,bytes_received,bytes_sent,duration_ms,detail";
    private const int QueueLength = 50_000;

    private readonly AppPaths _paths;
    private readonly ConfigStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly long _maxFileBytes;
    private readonly Channel<TrafficRecord> _queue;
    private readonly Task _writing;

    private StreamWriter? _file;
    private DateOnly _fileDay;
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;
    private long _dropped;

    public TrafficLog(AppPaths paths, ConfigStore store, TimeProvider time, ILogger<TrafficLog> log, long maxFileBytes = 50 * 1024 * 1024)
    {
        (_paths, _store, _time, _log, _maxFileBytes) = (paths, store, time, log, maxFileBytes);
        _queue = Channel.CreateBounded<TrafficRecord>(
            new BoundedChannelOptions(QueueLength) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite },
            _ => Interlocked.Increment(ref _dropped));
        _writing = Task.Run(WriteAsync);
    }

    /// <summary>Why the log can't be written right now, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Lines left out since the start because the disk could not keep up.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public void Add(TrafficRecord record)
    {
        if (_store.Current.Config.Log.Enabled)
        {
            _queue.Writer.TryWrite(record);
        }
    }

    /// <summary>Writes what is still waiting, then closes the file.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writing;
    }

    internal static string Format(TrafficRecord record)
    {
        var line = new StringBuilder(256);
        line.Append(record.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        Field(record.Time.ToString("zzz", CultureInfo.InvariantCulture));
        Field(record.Client);
        FieldFromVisitor(record.Method);
        Field(record.Scheme);
        FieldFromVisitor(record.Host);
        FieldFromVisitor(record.Path);
        Field(record.Status == 0 ? "" : record.Status.ToString(CultureInfo.InvariantCulture));
        Field(char.ToLowerInvariant(record.Result.ToString()[0]) + record.Result.ToString()[1..]);
        Field(record.Site);
        Field(record.Server);
        Field(record.Received.ToString(CultureInfo.InvariantCulture));
        Field(record.Sent.ToString(CultureInfo.InvariantCulture));
        Field(record.Milliseconds.ToString("0.0", CultureInfo.InvariantCulture));
        Field(record.Detail);
        return line.ToString();

        // Excel treats a cell that starts with one of these as a formula, which could run a command.
        void FieldFromVisitor(string value) =>
            Field(value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" + value : value);

        void Field(string value)
        {
            line.Append(',');
            if (value.AsSpan().IndexOfAny(",\"\r\n") < 0)
            {
                line.Append(value);
                return;
            }

            line.Append('"').Append(value.Replace("\"", "\"\"").Replace('\r', ' ').Replace('\n', ' ')).Append('"');
        }
    }

    private async Task WriteAsync()
    {
        while (await _queue.Reader.WaitToReadAsync())
        {
            try
            {
                while (_queue.Reader.TryRead(out var record))
                {
                    OpenFileFor(record);
                    await _file!.WriteLineAsync(Format(record));
                }

                await _file!.FlushAsync();
                CleanUpNowAndThen();
                Problem = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await CloseAsync();
                if (Problem is null)
                {
                    _log.LogError(AppEvents.TrafficLogFailed, "The traffic log can't be written: {Problem}", ex.Message);
                }

                Problem = ex.Message;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            // Collect for a moment, so a busy proxy writes in blocks instead of line by line.
            if (!_queue.Reader.Completion.IsCompleted)
            {
                await Task.WhenAny(Task.Delay(250), _queue.Reader.Completion);
            }
        }

        await CloseAsync();
    }

    private void OpenFileFor(TrafficRecord record)
    {
        var day = DateOnly.FromDateTime(record.Time.DateTime);
        if (_file is not null && day <= _fileDay && _file.BaseStream.Length < _maxFileBytes)
        {
            return;
        }

        _file?.Dispose();
        _file = null;
        Directory.CreateDirectory(_paths.TrafficLogs);

        // The first file of a day has no number; when it is full, -2 follows, then -3.
        for (var part = 1; ; part++)
        {
            var name = $"traffic-{day:yyyy-MM-dd}{(part == 1 ? "" : $"-{part}")}.csv";
            var stream = new FileStream(Path.Combine(_paths.TrafficLogs, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length >= _maxFileBytes)
            {
                stream.Dispose();
                continue;
            }

            // The byte order mark tells Excel and Windows PowerShell that the file is UTF-8.
            _file = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: stream.Length == 0), bufferSize: 64 * 1024);
            if (stream.Length == 0)
            {
                _file.WriteLine(Header);
            }

            _fileDay = day;
            _lastCleanup = DateTimeOffset.MinValue;
            return;
        }
    }

    private async Task CloseAsync()
    {
        try
        {
            if (_file is not null)
            {
                await _file.DisposeAsync();
            }
        }
        catch (IOException)
        {
            // The disk is full; the lines in the buffer are lost either way.
        }

        _file = null;
    }

    /// <summary>Deletes files that are too old, and the oldest ones when all files together are too big.</summary>
    private void CleanUpNowAndThen()
    {
        var now = _time.GetUtcNow();
        if (now - _lastCleanup < TimeSpan.FromMinutes(10))
        {
            return;
        }

        _lastCleanup = now;
        var settings = _store.Current.Config.Log;
        var oldest = now - TimeSpan.FromDays(settings.KeepDays);
        var roomLeft = settings.MaxTotalMegabytes * 1024L * 1024L;
        foreach (var file in new DirectoryInfo(_paths.TrafficLogs).GetFiles("traffic-*.csv").OrderByDescending(file => file.LastWriteTimeUtc))
        {
            roomLeft -= file.Length;
            var inUse = _file?.BaseStream is FileStream open && open.Name == file.FullName;
            if (!inUse && (roomLeft < 0 || file.LastWriteTimeUtc < oldest.UtcDateTime))
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Open in another program; the next round tries again.
                }
            }
        }
    }
}
