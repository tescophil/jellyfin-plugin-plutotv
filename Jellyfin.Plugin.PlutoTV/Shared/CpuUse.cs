// CpuUse.cs - shared by tescophil's Jellyfin plugins (BBC, Pluto TV, Plex TV, Stream Monitor); the same file is copied
// unchanged into each plugin.
//
// Every figure is a percent of the whole machine, all cores together (100% = every core busy), over about the last 10
// seconds: live streams arrive in bursts every few seconds, so a shorter look can land between two of them and show
// next to nothing. CPU counters only ever count up, so a figure needs two readings. When there is no recent one to
// compare with (a page has just been opened), the figures are not ready yet, and the page says so until it asks again.
// Comparing with the counters' start instead would give the average since the machine or the process started, which
// says nothing about now.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Shared.Cpu;

/// <summary>One ffmpeg process.</summary>
/// <param name="Pid">Its process id.</param>
/// <param name="Percent">Its CPU use.</param>
/// <param name="CommandLine">Its command line; empty where that can't be read (not Linux).</param>
public sealed record FfmpegUse(int Pid, double Percent, string CommandLine);

/// <summary>CPU use over about the last 10 seconds.</summary>
/// <param name="Ready">False when there is nothing recent to compare with yet: every figure is then empty or 0.</param>
/// <param name="Machine">The whole machine, or null where that isn't available (not Linux).</param>
/// <param name="Jellyfin">The Jellyfin server process, without its ffmpegs.</param>
/// <param name="Ffmpegs">Every ffmpeg running.</param>
public sealed record CpuReading(bool Ready, double? Machine, double? Jellyfin, IReadOnlyList<FfmpegUse> Ffmpegs)
{
    /// <summary>The CPU use of one ffmpeg, or null when it isn't running, was only just started, or nothing is ready.</summary>
    /// <param name="pid">Its process id.</param>
    /// <returns>The percent, or null.</returns>
    public double? Of(int? pid) => !Ready ? null : Ffmpegs.FirstOrDefault(f => f.Pid == pid)?.Percent;
}

/// <summary>Reads CPU use.</summary>
public static partial class CpuUse
{
    /// <summary>Readings closer together than this share one result, so several open pages don't make it jumpy.</summary>
    private static readonly TimeSpan Reuse = TimeSpan.FromSeconds(2);

    /// <summary>The time to average over, when there are readings that far back.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(9);

    /// <summary>A reading older than this says too little about now to compare with. Pages ask at least once a minute.</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(65);

    private static readonly object Lock = new();
    private static readonly ConcurrentDictionary<string, string> Channels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Counters> Earlier = new();
    private static CpuReading? _reading;

    /// <summary>CPU use now.</summary>
    /// <returns>The reading; not <see cref="CpuReading.Ready"/> when nothing has asked in the last minute.</returns>
    public static CpuReading Read()
    {
        lock (Lock)
        {
            if (_reading != null && Earlier.Count > 0 && Stopwatch.GetElapsedTime(Earlier[^1].At) < Reuse)
            {
                return _reading;
            }

            var now = Count();
            Earlier.RemoveAll(c => Stopwatch.GetElapsedTime(c.At, now.At) > Stale);
            var from = Earlier.FindLastIndex(c => Stopwatch.GetElapsedTime(c.At, now.At) >= Window);
            if (from > 0)
            {
                Earlier.RemoveRange(0, from);
            }

            _reading = Compare(Earlier.Count > 0 ? Earlier[0] : null, now, Environment.ProcessorCount);
            Earlier.Add(now);
            return _reading;
        }
    }

    /// <summary>
    /// Notes which channel Jellyfin gets from an address, so <see cref="Playback"/> can tell whose ffmpeg is whose.
    /// </summary>
    /// <param name="channel">Any name for the channel.</param>
    /// <param name="addresses">The channel's address as Jellyfin's tuner may have it.</param>
    public static void Opened(string channel, params string[] addresses)
    {
        // Jellyfin's M3U tuner names a stream after the MD5 of its address.
        foreach (var address in addresses)
        {
            Channels[address.GetMD5().ToString("N", CultureInfo.InvariantCulture)] = channel;
        }
    }

    /// <summary>
    /// The CPU use of the ffmpegs Jellyfin itself runs to play each channel: re-encoding or repackaging it for the
    /// player. They read Jellyfin's own copy of the stream, so the plugin's address isn't on their command line.
    /// </summary>
    /// <param name="reading">The reading.</param>
    /// <param name="sources">Jellyfin's open streams.</param>
    /// <returns>The percent by the name given to <see cref="Opened"/>.</returns>
    public static IReadOnlyDictionary<string, double> Playback(CpuReading reading, IMediaSourceManager sources)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(sources);
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in reading.Ffmpegs)
        {
            var match = LiveStreamFile().Match(f.CommandLine);
            if (match.Success
                && sources.GetLiveStreamInfoByUniqueId(match.Groups[1].Value)?.MediaSource?.Id is { } id
                && Channels.TryGetValue(id, out var channel))
            {
                result[channel] = result.GetValueOrDefault(channel) + f.Percent;
            }
        }

        return result;
    }

    /// <summary>Works out the use between two counts.</summary>
    internal static CpuReading Compare(Counters? before, Counters after, int cores)
    {
        if (before == null)
        {
            return new CpuReading(false, null, null, after.Ffmpegs.Values.Select(p => new FfmpegUse(p.Pid, 0, p.CommandLine)).ToList());
        }

        var seconds = Stopwatch.GetElapsedTime(before.At, after.At).TotalSeconds;
        double Percent(TimeSpan used) => seconds <= 0 ? 0 : Math.Clamp(used.TotalSeconds / seconds / cores * 100, 0, 100);

        double? machine = null;
        if (before.Machine is { } m0 && after.Machine is { } m1 && m1.Total > m0.Total)
        {
            machine = Math.Clamp(100.0 * (m1.Busy - m0.Busy) / (m1.Total - m0.Total), 0, 100);
        }

        double? jellyfin = before.Jellyfin is { } j0 && after.Jellyfin is { } j1 ? Percent(j1 - j0) : null;

        // An ffmpeg that wasn't there before has done all its work since.
        var ffmpegs = after.Ffmpegs.Values.Select(p => new FfmpegUse(
            p.Pid,
            Percent(before.Ffmpegs.TryGetValue(p.Pid, out var old) && old.Started == p.Started ? p.Used - old.Used : p.Used),
            p.CommandLine)).ToList();
        return new CpuReading(true, machine, jellyfin, ffmpegs);
    }

    private static Counters Count()
    {
        TimeSpan? jellyfin = null;
        try
        {
            using var self = Process.GetCurrentProcess();
            jellyfin = self.TotalProcessorTime;
        }
        catch (Exception ex) when (Unreadable(ex))
        {
        }

        var ffmpegs = new Dictionary<int, ProcessCount>();
        Process[] list = [];
        try
        {
            list = Process.GetProcessesByName("ffmpeg");
        }
        catch (Exception ex) when (Unreadable(ex))
        {
        }

        foreach (var p in list)
        {
            try
            {
                ffmpegs[p.Id] = new ProcessCount(p.Id, p.StartTime, p.TotalProcessorTime, CommandLine(p.Id));
            }
            catch (Exception ex) when (Unreadable(ex))
            {
                // It ended while we looked.
            }
            finally
            {
                p.Dispose();
            }
        }

        return new Counters(Stopwatch.GetTimestamp(), Machine(), jellyfin, ffmpegs);
    }

    private static string CommandLine(int pid)
    {
        try
        {
            return Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/cmdline")).Replace('\0', ' ');
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return string.Empty;
        }
    }

    private static (long Busy, long Total)? Machine()
    {
        try
        {
            // cpu user nice system idle iowait irq softirq steal ...
            var f = File.ReadLines("/proc/stat").First(l => l.StartsWith("cpu ", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
                .Select(v => long.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            var total = f.Sum();
            return (total - f[3] - (f.Length > 4 ? f[4] : 0), total);
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return null;
        }
    }

    private static bool Unreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException
        or ArgumentException or NotSupportedException or FormatException or OverflowException or IndexOutOfRangeException
        or System.ComponentModel.Win32Exception;

    [GeneratedRegex("/LiveTv/LiveStreamFiles/([0-9a-fA-F]+)/", RegexOptions.CultureInvariant)]
    private static partial Regex LiveStreamFile();

    /// <summary>The CPU time one process has used so far.</summary>
    internal sealed record ProcessCount(int Pid, DateTime Started, TimeSpan Used, string CommandLine);

    /// <summary>Everything's CPU time so far, at one moment.</summary>
    internal sealed record Counters(long At, (long Busy, long Total)? Machine, TimeSpan? Jellyfin, IReadOnlyDictionary<int, ProcessCount> Ffmpegs);
}
