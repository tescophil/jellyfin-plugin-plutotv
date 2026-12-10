using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// One Pluto stream the plugin is sending to Jellyfin right now, with the ffmpeg it is running (replaced when the
/// watchdog restarts ffmpeg). Dispose it when the stream stops.
/// </summary>
public sealed class ActiveStream : IDisposable
{
    private readonly object _lock = new();
    private Process? _ffmpeg;
    private CpuSampler? _cpu;
    private int _disposed;

    internal ActiveStream(long id, string name, string region, string channelId)
    {
        Id = id;
        Name = name;
        Region = region;
        ChannelId = channelId;
        Started = DateTime.UtcNow;
    }

    public long Id { get; }

    public string Name { get; }

    public string Region { get; }

    public string ChannelId { get; }

    public DateTime Started { get; }

    /// <summary>
    /// When the idle guard last found no one watching this channel and nothing recording it, or null while it is in
    /// use. The guard stops the stream once this is <see cref="Api.PlutoController.UnwatchedLimit"/> old.
    /// </summary>
    public DateTime? IdleSince { get; set; }

    /// <summary>Called by the remuxer when it starts (or stops, with null) an ffmpeg for this stream.</summary>
    public void SetFfmpeg(Process? ffmpeg)
    {
        lock (_lock)
        {
            _ffmpeg = ffmpeg;
            _cpu = ffmpeg == null ? null : new CpuSampler(() => ffmpeg.TotalProcessorTime, ffmpeg.StartTime.ToUniversalTime());
        }
    }

    /// <summary>The ffmpeg's process id and its CPU use (percent of the whole machine), or nulls when none runs.</summary>
    public (int? Pid, double? Cpu) Ffmpeg()
    {
        lock (_lock)
        {
            if (_ffmpeg == null || _cpu == null)
            {
                return (null, null);
            }

            try
            {
                return (_ffmpeg.HasExited ? null : _ffmpeg.Id, _cpu.Percent());
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return (null, null);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ActiveStreams.Remove(Id);
        }
    }
}

/// <summary>
/// Works out a process's CPU use from its total CPU time, as a percent of the whole machine (all cores together,
/// so 100% means every core busy). Between two readings it uses the change since the last one; the first reading
/// is the average since the process started. Readings closer than 2 seconds reuse the last value, so several open
/// settings pages don't make the numbers jumpy.
/// </summary>
public sealed class CpuSampler
{
    private readonly Func<TimeSpan> _cpuTime;
    private readonly object _lock = new();
    private DateTime _lastAt;
    private TimeSpan _lastCpu;
    private double? _lastPercent;

    public CpuSampler(Func<TimeSpan> cpuTime, DateTime startedUtc)
    {
        _cpuTime = cpuTime;
        _lastAt = startedUtc;
        _lastCpu = TimeSpan.Zero;
    }

    public double Percent()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_lastPercent != null && (now - _lastAt).TotalSeconds < 2)
            {
                return _lastPercent.Value;
            }

            var cpu = _cpuTime();
            var wall = (now - _lastAt).TotalSeconds;
            var used = (cpu - _lastCpu).TotalSeconds;
            var percent = wall <= 0 ? 0 : Math.Clamp(used / wall / Environment.ProcessorCount * 100, 0, 100);
            _lastAt = now;
            _lastCpu = cpu;
            _lastPercent = percent;
            return percent;
        }
    }
}

/// <summary>The Pluto streams running right now, for the "streams active" display on the settings page.</summary>
public static class ActiveStreams
{
    private static readonly ConcurrentDictionary<long, ActiveStream> Streams = new();
    private static long _nextId;

    private static readonly Lazy<CpuSampler> JellyfinCpu = new(() =>
    {
        var self = Process.GetCurrentProcess();
        return new CpuSampler(
            () =>
            {
                self.Refresh();
                return self.TotalProcessorTime;
            },
            self.StartTime.ToUniversalTime());
    });

    /// <summary>Records a stream as running; dispose the result when it stops.</summary>
    public static ActiveStream Start(string name, string region, string channelId)
    {
        var id = Interlocked.Increment(ref _nextId);
        var stream = new ActiveStream(id, name, region, channelId);
        Streams[id] = stream;
        return stream;
    }

    internal static void Remove(long id) => Streams.TryRemove(id, out _);

    /// <summary>The running streams, oldest first.</summary>
    public static IReadOnlyList<ActiveStream> List() => Streams.Values.OrderBy(s => s.Started).ToList();

    private static readonly object MachineLock = new();
    private static DateTime _machineAt;
    private static (long Busy, long Total)? _machineLast;
    private static double? _machinePercent;

    /// <summary>
    /// CPU use of the whole machine (percent, all cores together), from /proc/stat. Null where that file isn't
    /// there (not Linux). Readings closer than 2 seconds reuse the last value.
    /// </summary>
    public static double? MachinePercent()
    {
        lock (MachineLock)
        {
            if (_machinePercent != null && (DateTime.UtcNow - _machineAt).TotalSeconds < 2)
            {
                return _machinePercent;
            }

            try
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
                if (line == null)
                {
                    return null;
                }

                // cpu user nice system idle iowait irq softirq steal ...
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                    .Select(v => long.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                var total = f.Take(Math.Min(f.Length, 8)).Sum();
                var idle = f[3] + (f.Length > 4 ? f[4] : 0);
                var now = (Busy: total - idle, Total: total);
                double percent;
                if (_machineLast is { } last && now.Total > last.Total)
                {
                    percent = 100.0 * (now.Busy - last.Busy) / (now.Total - last.Total);
                }
                else
                {
                    percent = now.Total > 0 ? 100.0 * now.Busy / now.Total : 0;
                }

                _machineLast = now;
                _machineAt = DateTime.UtcNow;
                _machinePercent = Math.Clamp(percent, 0, 100);
                return _machinePercent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// CPU use of the whole Jellyfin server process (percent of the machine). The plugin's own work (following the
    /// playlist, decrypting, fixing timestamps) runs inside it and can't be measured on its own.
    /// </summary>
    public static double? JellyfinPercent()
    {
        try
        {
            return JellyfinCpu.Value.Percent();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }
}
