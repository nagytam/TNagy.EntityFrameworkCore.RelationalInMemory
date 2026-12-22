using System.Text;

namespace TNagy.EntityFrameworkCore.RelationalInMemory;

/// <summary>
/// Measures the data a context sends to the database (outgoing) and receives from it (incoming), in bytes, and the
/// current transfer speed in megabytes per second.
/// </summary>
/// <remarks>
/// <para>
/// Outgoing bytes of a statement are the UTF-8 size of its SQL text plus the size of each parameter value. Incoming bytes
/// are the size of each value in the rows the statement returns. A statement is counted when it finishes, whether it
/// succeeds or fails; a failed statement still counts its outgoing bytes, and a statement refused before it runs, by
/// an excessive-statement check, counts nothing. Protocol overhead, such as column names and packet headers, is not counted.
/// </para>
/// <para>
/// A megabyte is 1,000,000 bytes. The current speed is the number of bytes transferred in the last <see cref="Window"/>,
/// divided by the window length, so it falls back to zero when the context goes idle. The window is read from
/// <c>timeProvider</c>, which defaults to the system clock; pass a manual clock to control the speed in a test.
/// </para>
/// <para>
/// The meter belongs to the options instance that carries it, so every context created from the same options adds to
/// the same totals. Members are thread-safe.
/// </para>
/// </remarks>
public sealed class TransferMeter
{
    /// <summary>The number of bytes in one megabyte, as the speed properties use it.</summary>
    public const long BytesPerMegabyte = 1_000_000;

    /// <summary>The window used when none is given.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Queue<Sample> _window = new();
    private long _bytesSent;
    private long _bytesReceived;

    /// <summary>Creates a meter that measures speed over <paramref name="window"/>, read from <paramref name="timeProvider"/>.</summary>
    /// <param name="window">The length of the window the current speed is measured over. Defaults to one second.</param>
    /// <param name="timeProvider">The clock of the window. Defaults to the system clock.</param>
    /// <exception cref="ArgumentOutOfRangeException">The window is not positive.</exception>
    public TransferMeter(TimeSpan? window = null, TimeProvider? timeProvider = null)
    {
        Window = window ?? DefaultWindow;
        if (Window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The window must be positive.");
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The length of the window the current speed is measured over.</summary>
    public TimeSpan Window { get; }

    /// <summary>The total bytes sent to the database since the meter was created or last reset.</summary>
    public long BytesSent
    {
        get
        {
            lock (_gate)
            {
                return _bytesSent;
            }
        }
    }

    /// <summary>The total bytes received from the database since the meter was created or last reset.</summary>
    public long BytesReceived
    {
        get
        {
            lock (_gate)
            {
                return _bytesReceived;
            }
        }
    }

    /// <summary>The speed of outgoing data over the current window, in megabytes per second.</summary>
    public double OutgoingMegabytesPerSecond => WindowSent() / Window.TotalSeconds / BytesPerMegabyte;

    /// <summary>The speed of incoming data over the current window, in megabytes per second.</summary>
    public double IncomingMegabytesPerSecond => WindowReceived() / Window.TotalSeconds / BytesPerMegabyte;

    /// <summary>
    /// The combined speed in megabytes per second: <see cref="OutgoingMegabytesPerSecond"/> plus
    /// <see cref="IncomingMegabytesPerSecond"/>, both measured over the same window.
    /// </summary>
    public double TotalMegabytesPerSecond => OutgoingMegabytesPerSecond + IncomingMegabytesPerSecond;

    /// <summary>Sets the totals to zero and forgets the window.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _bytesSent = 0;
            _bytesReceived = 0;
            _window.Clear();
        }
    }

    /// <summary>Adds one statement's transfer. Called by the command when a statement finishes.</summary>
    internal void Add(long sent, long received)
    {
        lock (_gate)
        {
            _bytesSent += sent;
            _bytesReceived += received;
            var now = _timeProvider.GetUtcNow();
            if (sent > 0 || received > 0)
            {
                _window.Enqueue(new Sample(now, sent, received));
            }

            Prune(now);
        }
    }

    /// <summary>The outgoing bytes of the samples still inside the window.</summary>
    private long WindowSent()
    {
        lock (_gate)
        {
            Prune(_timeProvider.GetUtcNow());
            long total = 0;
            foreach (var sample in _window)
            {
                total += sample.Sent;
            }

            return total;
        }
    }

    /// <summary>The incoming bytes of the samples still inside the window.</summary>
    private long WindowReceived()
    {
        lock (_gate)
        {
            Prune(_timeProvider.GetUtcNow());
            long total = 0;
            foreach (var sample in _window)
            {
                total += sample.Received;
            }

            return total;
        }
    }

    /// <summary>Drops the samples that are no longer inside the window. The caller holds the lock.</summary>
    private void Prune(DateTimeOffset now)
    {
        while (_window.Count > 0 && now - _window.Peek().At >= Window)
        {
            _window.Dequeue();
        }
    }

    private readonly record struct Sample(DateTimeOffset At, long Sent, long Received);

    /// <summary>The number of bytes a value occupies on the wire, by its CLR type. Null and DBNull occupy none.</summary>
    internal static long SizeOf(object? value) => value switch
    {
        null or DBNull => 0,
        string s => Encoding.UTF8.GetByteCount(s),
        byte[] bytes => bytes.Length,
        bool or byte or sbyte => 1,
        short or ushort or char => 2,
        int or uint or float or Enum => 4,
        long or ulong or double or DateTime or TimeSpan => 8,
        DateTimeOffset => 10,
        Guid or decimal => 16,
        _ => Encoding.UTF8.GetByteCount(value.ToString() ?? string.Empty),
    };

    /// <summary>The incoming bytes of a result: the size of every value in its rows.</summary>
    internal static long SizeOfRows(IEnumerable<object?[]> rows)
    {
        long total = 0;
        foreach (var row in rows)
        {
            foreach (var value in row)
            {
                total += SizeOf(value);
            }
        }

        return total;
    }
}
