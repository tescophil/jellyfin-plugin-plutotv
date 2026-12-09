using System.Diagnostics;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Turns a Pluto HLS stream into one continuous MPEG-TS byte stream with Jellyfin's own ffmpeg.
/// </summary>
/// <remarks>
/// Pluto stitches programmes, ads and filler together, and the timestamps jump (often backwards) at every
/// join. Jellyfin remuxes live TV with <c>-copyts</c>, so those jumps reach its output: the HLS it writes gets
/// segments hours long or stops producing frames, and clients freeze on the title card. Reading the stream
/// here without <c>-copyts</c> lets ffmpeg smooth every jump, so Jellyfin only ever sees steadily rising
/// timestamps. Video is copied (no CPU cost); audio is re-encoded so it can be stretched over the gaps.
/// <para>
/// ffmpeg does not read Pluto's playlist itself: Pluto's ad clips use different track ids, which ffmpeg treats as
/// new streams its output never follows, so output stops at the first ad. <see cref="HlsFeeder"/> follows the
/// playlist instead and feeds ffmpeg one MPEG-TS stream with fixed track ids (see <see cref="TsRemapper"/>).
/// </para>
/// </remarks>
public class StreamRemuxer
{
    private readonly IMediaEncoder _encoder;
    private readonly IHttpClientFactory _httpFactory;
    private readonly MediaBrowser.Common.Configuration.IApplicationPaths _paths;
    private readonly ILogger<StreamRemuxer> _logger;
    private readonly MediaBrowser.Common.Configuration.IConfigurationManager _config;

    /// <summary>Used instead of the configured video mode when set (for tests).</summary>
    public static string? VideoModeOverride { get; set; }

    private VideoPlan PlanVideo(bool software)
    {
        var mode = VideoModeOverride ?? Plugin.Instance?.Configuration.VideoMode;
        MediaBrowser.Model.Configuration.EncodingOptions? encoding = null;
        try
        {
            encoding = MediaBrowser.Common.Configuration.EncodingConfigurationExtensions.GetEncodingOptions(_config);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Jellyfin's encoding settings; using software encoding");
        }

        return VideoPlan.Create(mode, encoding, software);
    }

    public StreamRemuxer(
        IMediaEncoder encoder,
        IHttpClientFactory httpFactory,
        MediaBrowser.Common.Configuration.IApplicationPaths paths,
        MediaBrowser.Common.Configuration.IConfigurationManager config,
        ILogger<StreamRemuxer> logger)
    {
        _config = config;
        _encoder = encoder;
        _httpFactory = httpFactory;
        _paths = paths;
        _logger = logger;
    }

    private string? CaptureDir(string label)
    {
        if (Plugin.Instance?.Configuration.CaptureStreams != true)
        {
            return null;
        }

        var safe = string.Concat(label.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        var dir = Path.Join(_paths.CachePath, "plutotv-capture", $"{DateTime.Now:yyyyMMdd-HHmmss}-{safe}");
        _logger.LogInformation("Pluto stream {Channel}: saving the stream for troubleshooting in {Dir}", label, dir);
        return dir;
    }

    /// <summary>How long ffmpeg may send nothing, once it has started sending, before it is restarted.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long ffmpeg may take to send its first data.</summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the plugin may wait on Pluto (a slow playlist or segment) without writing anything to ffmpeg before
    /// the stream is restarted on a fresh session. Longer than <see cref="StallTimeout"/>: when ffmpeg has no input
    /// there is nothing a new ffmpeg would do better, and every restart is a break the player has to recover from.
    /// </summary>
    public static TimeSpan PlutoWaitTimeout { get; set; } = TimeSpan.FromSeconds(45);

    public bool Available => !string.IsNullOrWhiteSpace(_encoder.EncoderPath);

    /// <summary>The ffmpeg arguments, kept separate so they can be read and tested on their own.</summary>
    /// <param name="offsetSeconds">Added to every output timestamp, so a restarted ffmpeg carries on where the last one stopped.</param>
    /// <param name="video">How to handle the picture; copied when null.</param>
    public static IReadOnlyList<string> BuildArguments(double offsetSeconds = 0, VideoPlan? video = null)
    {
        video ??= VideoPlan.CopyPlan;
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "warning" };
        args.AddRange(video.BeforeInput);
        args.AddRange(new[]
        {
            // Input: the decrypted, remapped segments HlsFeeder writes to stdin.
            "-f", "mpegts",
            "-fflags", "+genpts+discardcorrupt",
            "-i", "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0?"
        });
        args.AddRange(video.Output);
        args.AddRange(new[]
        {
            "-c:a", "aac", "-b:a", "192k", "-af", "aresample=async=1",
            // The plugin already joins the pieces seamlessly, so ffmpeg must not "correct" timestamps itself: a gap
            // left in one track (an ad with no sound) is real and is filled with silence by aresample instead.
            "-dts_delta_threshold", "100000",
            "-max_muxing_queue_size", "2048"
        });
        if (offsetSeconds > 0)
        {
            args.Add("-output_ts_offset");
            args.Add(offsetSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        }

        args.AddRange(new[] { "-f", "mpegts", "-mpegts_flags", "+resend_headers", "pipe:1" });
        return args;
    }

    /// <summary>
    /// Copies the remuxed stream to <paramref name="output"/> until the client goes away. If ffmpeg stops while
    /// the client is still watching (Pluto ended the playlist, a network error...), a new ffmpeg is started on a
    /// fresh stream URL and its timestamps carry on from the old one, so Jellyfin sees one unbroken feed.
    /// </summary>
    /// <param name="getUrl">Returns a stream URL; the argument is true when a brand-new Pluto session is wanted.</param>
    public async Task CopyToAsync(
        Func<bool, CancellationToken, Task<string>> getUrl, string userAgent, Stream output, string label, CancellationToken ct, ActiveStream? active = null)
    {
        var offset = 0.0;
        var quickFailures = 0;
        var video = PlanVideo(false);
        if (video.Encoder != "copy")
        {
            _logger.LogInformation("Pluto stream {Channel}: re-encoding video to {Mode} with {Encoder}", label, video.Mode, video.Encoder);
            Activity.Add(ActivityKind.Stream, $"Re-encoding video to {video.Mode} with {video.Encoder}", label);
        }

        for (var attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            string url;
            try
            {
                url = await getUrl(attempt > 0, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not open a Pluto session for {Channel}", label);
                Activity.Add(ActivityKind.Error, "Could not open a Pluto session: " + ex.Message, label);
                return;
            }

            var runStarted = Environment.TickCount64;
            var (sent, exitCode, errors) = await RunOnceAsync(url, userAgent, offset, video, output, label, active, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                break;
            }

            _logger.LogWarning(
                "Pluto stream for {Channel}: ffmpeg stopped after {Seconds:0.0}s (exit {Code}){Errors}; restarting it",
                label,
                sent,
                exitCode,
                errors.Length == 0 ? string.Empty : ": " + HealthChecker.Sanitize(errors.Length > 600 ? errors[^600..] : errors));
            Activity.Add(ActivityKind.Warning, FormattableString.Invariant($"ffmpeg stopped after {sent:0.0}s (exit {exitCode}); restarting on a fresh session"), label);

            // The next ffmpeg's first frame lands one frame after this one's last.
            offset += sent + (1 / 30.0);
            quickFailures = sent < 5 ? quickFailures + 1 : 0;
            if (quickFailures > 0 && video.Hardware)
            {
                // The hardware encoder could not start (not available to ffmpeg, wrong device...): use software.
                video = PlanVideo(true);
                _logger.LogWarning(
                    "Pluto stream for {Channel}: the hardware encoder failed; re-encoding with {Encoder} instead", label, video.Encoder);
                Activity.Add(ActivityKind.Warning, $"Hardware encoder failed; using {video.Encoder} instead", label);
            }

            if (quickFailures >= 5)
            {
                _logger.LogError("Pluto stream for {Channel} keeps failing; giving up", label);
                Activity.Add(ActivityKind.Error, "Stream keeps failing; giving up", label);
                break;
            }

            // Never send video faster than real time overall: if this run sent more than it lasted (a playlist that
            // ended and is replayed from its start, for instance), wait out the difference.
            var ahead = sent - ((Environment.TickCount64 - runStarted) / 1000.0);
            var wait = Math.Max(Math.Min(quickFailures, 3), Math.Min(ahead, 30));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, wait)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("Pluto stream stopped for {Channel}", label);
        Activity.Add(ActivityKind.Stream, "Stream stopped", label);
    }

    /// <summary>Runs one ffmpeg. Returns the seconds of media it sent, its exit code and any error lines.</summary>
    private async Task<(double Sent, int ExitCode, string Errors)> RunOnceAsync(
        string url, string userAgent, double offset, VideoPlan video, Stream output, string label, ActiveStream? active, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _encoder.EncoderPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in BuildArguments(offset, video))
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        active?.SetFfmpeg(proc);
        _logger.LogInformation(
            "Pluto stream started for {Channel} (ffmpeg pid {Pid}, offset {Offset:0.0}s)", label, proc.Id, offset);
        Activity.Add(ActivityKind.Stream, offset > 0
            ? FormattableString.Invariant($"ffmpeg restarted (pid {proc.Id}), carrying on from {offset:0.0}s")
            : $"Stream started (ffmpeg pid {proc.Id})", label);

        // Follow Pluto's playlist and feed the segments to ffmpeg. When the playlist ends or fails, ffmpeg's input
        // closes, it finishes and exits, and the caller starts over on a fresh session.
        using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var feeder = new HlsFeeder(
            _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default), _logger, label, CaptureDir(label));
        var feed = Task.Run(async () =>
        {
            var stdin = proc.StandardInput.BaseStream;
            try
            {
                await feeder.RunAsync(url, stdin, feedCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // ffmpeg went away or the viewer stopped watching.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Pluto stream {Channel}: reading the playlist failed", label);
            }
            finally
            {
                try
                {
                    stdin.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }
        });

        var tracker = new TsPtsTracker();
        var errors = new System.Text.StringBuilder();
        var stderr = Task.Run(async () =>
        {
            var logged = 0;
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) != null)
            {
                if (line.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(line, "^[a-z_0-9]+="))
                {
                    // Pluto's joins produce a few expected warnings; log the first ones only so the log stays readable.
                    if (++logged <= 20)
                    {
                        _logger.LogWarning("Pluto stream {Channel} ffmpeg: {Line}", label, HealthChecker.Sanitize(line));
                    }

                    lock (errors)
                    {
                        errors.AppendLine(line);
                        if (errors.Length > 4000)
                        {
                            errors.Remove(0, errors.Length - 2000);
                        }
                    }
                }
            }
        });

        // Watchdog: a live HLS reader can sit waiting for playlist updates that never come without exiting.
        // If ffmpeg sends nothing for a while, stop it so the caller starts a fresh one.
        var lastData = Environment.TickCount64;
        var gotData = false;
        var stalled = false;
        var waitingNoted = false;
        using var done = new CancellationTokenSource();
        var watchdog = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, done.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var limit = Volatile.Read(ref gotData) ? StallTimeout : StartTimeout;
                var now = Environment.TickCount64;
                var quietFor = now - Interlocked.Read(ref lastData);
                if (quietFor <= limit.TotalMilliseconds)
                {
                    waitingNoted = false;
                    continue;
                }

                // ffmpeg has had no new input for as long as it has sent nothing: the plugin is waiting on Pluto, not
                // ffmpeg stuck. Give Pluto longer before starting over.
                // A feeder blocked writing to ffmpeg means ffmpeg stopped reading: that is ffmpeg stuck, not Pluto.
                var noInputFor = now - feeder.LastInput;
                var waitingOnPluto = noInputFor >= quietFor - 2000
                    && !feeder.Stage.StartsWith("writing", StringComparison.Ordinal);
                if (waitingOnPluto && noInputFor < PlutoWaitTimeout.TotalMilliseconds)
                {
                    if (!waitingNoted)
                    {
                        waitingNoted = true;
                        _logger.LogInformation(
                            "Pluto stream for {Channel}: nothing new for ffmpeg for {Seconds}s, still waiting on Pluto ({Stage})",
                            label, (int)(noInputFor / 1000), feeder.Stage);
                        Activity.Add(ActivityKind.Warning, $"Waiting on Pluto: {feeder.Stage}", label);
                    }

                    continue;
                }

                Volatile.Write(ref stalled, true);
                var why = waitingOnPluto
                    ? $"no new data from Pluto for {noInputFor / 1000}s while {feeder.Stage}"
                    : $"no data from ffmpeg for {quietFor / 1000}s (plugin last fed it {noInputFor / 1000}s ago, now {feeder.Stage})";
                _logger.LogWarning("Pluto stream for {Channel}: {Why}; restarting it", label, why);
                Activity.Add(ActivityKind.Warning, $"Watchdog: {why}; restarting it", label);
                try
                {
                    proc.Kill(true);
                }
                catch (InvalidOperationException)
                {
                }

                return;
            }
        });

        try
        {
            var buffer = new byte[188 * 512];
            var stdout = proc.StandardOutput.BaseStream;
            int read;
            while ((read = await stdout.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                Interlocked.Exchange(ref lastData, Environment.TickCount64);
                Volatile.Write(ref gotData, true);
                tracker.Feed(buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The viewer stopped watching (Jellyfin closed the connection), or the watchdog stopped ffmpeg.
        }
        finally
        {
            done.Cancel();
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(true);
                }
                catch (InvalidOperationException)
                {
                }
            }

            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            active?.SetFfmpeg(null);
        }

        await feedCts.CancelAsync().ConfigureAwait(false);
        await feed.ConfigureAwait(false);
        await watchdog.ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        if (Volatile.Read(ref stalled))
        {
            lock (errors)
            {
                errors.AppendLine("stalled (no data)");
            }
        }
        string text;
        lock (errors)
        {
            text = errors.ToString().Trim();
        }

        return (tracker.Duration, proc.ExitCode, text);
    }
}
