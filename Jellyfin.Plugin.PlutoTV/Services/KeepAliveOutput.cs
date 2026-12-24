using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// The stream sent to Jellyfin, kept alive while Pluto is slow.
/// </summary>
/// <remarks>
/// Jellyfin copies a Live TV stream into a file, and the reader its own ffmpeg uses gives up (end of stream) when that
/// file has not grown for 30 seconds. Playback then freezes for good, even though the plugin carries on once Pluto
/// answers again. So whenever nothing has been sent for a few seconds, MPEG-TS null packets (PID 0x1FFF, which every
/// reader skips) are sent instead, keeping the file growing until real data comes back. Real data is only ever
/// written in whole 188-byte packets, so a null packet never lands in the middle of one.
/// </remarks>
public sealed class KeepAliveOutput : IAsyncDisposable
{
    private const int PacketSize = 188;

    private static readonly byte[] NullPackets = MakeNullPackets(7);

    private readonly Stream _output;
    private readonly ILogger _logger;
    private readonly string _label;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private readonly byte[] _carry = new byte[PacketSize];
    private int _carryLength;
    private long _lastWrite = Environment.TickCount64;
    private bool _started;
    private bool _holding;
    private bool _longWait;

    // Pluto delivers in bursts, so waits of a few seconds happen all the time and only matter for troubleshooting.
    private static readonly TimeSpan WorthLogging = TimeSpan.FromSeconds(10);

    /// <param name="idleAfter">How long nothing may be sent before null packets are sent instead.</param>
    public KeepAliveOutput(Stream output, ILogger logger, string label, CancellationToken ct, TimeSpan? idleAfter = null)
    {
        _output = output;
        _logger = logger;
        _label = label;
        IdleAfter = idleAfter ?? TimeSpan.FromSeconds(3);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>How long nothing may be sent before null packets are sent instead.</summary>
    public TimeSpan IdleAfter { get; }

    /// <summary>Null-packet bursts sent so far.</summary>
    public int KeepAlives { get; private set; }

    private static byte[] MakeNullPackets(int count)
    {
        var data = new byte[PacketSize * count];
        for (var i = 0; i < count; i++)
        {
            var p = data.AsSpan(i * PacketSize, PacketSize);
            p.Fill(0xFF);
            p[0] = 0x47;
            p[1] = 0x1F;
            p[2] = 0xFF;
            p[3] = 0x10; // payload only, continuity counter 0 (ignored for null packets)
        }

        return data;
    }

    /// <summary>Drops a partial packet left over from an ffmpeg that has stopped, before the next one starts.</summary>
    public void NewSource() => _carryLength = 0;

    /// <summary>Sends <paramref name="data"/>, holding back any incomplete packet at its end until the rest arrives.</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_carryLength > 0)
            {
                var need = Math.Min(PacketSize - _carryLength, data.Length);
                data[..need].CopyTo(_carry.AsMemory(_carryLength));
                _carryLength += need;
                data = data[need..];
                if (_carryLength < PacketSize)
                {
                    return;
                }

                await _output.WriteAsync(_carry, ct).ConfigureAwait(false);
                _carryLength = 0;
            }

            var whole = data.Length - (data.Length % PacketSize);
            if (whole > 0)
            {
                await _output.WriteAsync(data[..whole], ct).ConfigureAwait(false);
            }

            data[whole..].CopyTo(_carry);
            _carryLength = data.Length - whole;
            await _output.FlushAsync(ct).ConfigureAwait(false);
            _started = true;
            var idleFor = Environment.TickCount64 - Interlocked.Exchange(ref _lastWrite, Environment.TickCount64);
            if (_holding)
            {
                _holding = false;
                _logger.Log(
                    _longWait ? LogLevel.Information : LogLevel.Debug,
                    "Pluto stream {Channel}: data flowing again after {Seconds:0.0}s ({Count} keep-alives so far)",
                    _label,
                    idleFor / 1000.0,
                    KeepAlives);
                _longWait = false;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (!_started || Environment.TickCount64 - Interlocked.Read(ref _lastWrite) < IdleAfter.TotalMilliseconds)
                {
                    continue;
                }

                // If a real write is under way (Jellyfin is slow to take it), there's nothing to keep alive.
                if (!await _lock.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    continue;
                }

                try
                {
                    // Never in the middle of a packet: the held-back part of one stays held back.
                    await _output.WriteAsync(NullPackets, ct).ConfigureAwait(false);
                    await _output.FlushAsync(ct).ConfigureAwait(false);
                    KeepAlives++;
                    if (!_holding)
                    {
                        _holding = true;
                        _logger.LogDebug(
                            "Pluto stream {Channel}: nothing to send for {Seconds}s; keeping Jellyfin's stream open until Pluto catches up",
                            _label,
                            (int)IdleAfter.TotalSeconds);
                    }

                    var idleFor = Environment.TickCount64 - Interlocked.Read(ref _lastWrite);
                    if (!_longWait && idleFor >= WorthLogging.TotalMilliseconds)
                    {
                        _longWait = true;
                        _logger.LogInformation(
                            "Pluto stream {Channel}: nothing to send for {Seconds}s; keeping Jellyfin's stream open until Pluto catches up",
                            _label,
                            idleFor / 1000);
                    }
                }
                finally
                {
                    _lock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Jellyfin closed the stream; the main loop sees that too and stops.
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _stop.Dispose();
        _lock.Dispose();
    }
}
