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
/// </remarks>
public class StreamRemuxer
{
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<StreamRemuxer> _logger;

    public StreamRemuxer(IMediaEncoder encoder, ILogger<StreamRemuxer> logger)
    {
        _encoder = encoder;
        _logger = logger;
    }

    public bool Available => !string.IsNullOrWhiteSpace(_encoder.EncoderPath);

    /// <summary>The ffmpeg arguments, kept separate so they can be read and tested on their own.</summary>
    public static IReadOnlyList<string> BuildArguments(string url, string userAgent) => new[]
    {
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error",
        "-user_agent", userAgent,
        "-rw_timeout", "15000000",
        "-fflags", "+genpts+discardcorrupt",
        "-i", url,
        // ffmpeg's own pick: the highest-resolution variant and one audio track. Drop Pluto's ID3/SCTE data
        // tracks and subtitles.
        "-dn", "-sn",
        "-c:v", "copy",
        "-c:a", "aac", "-b:a", "192k", "-af", "aresample=async=1",
        // Treat any timestamp jump over a second as a join to smooth out, not as real time passing.
        "-dts_delta_threshold", "1",
        "-max_muxing_queue_size", "2048",
        "-f", "mpegts", "-mpegts_flags", "+resend_headers",
        "pipe:1"
    };

    /// <summary>Copies the remuxed stream to <paramref name="output"/> until the client goes away or the stream ends.</summary>
    public async Task CopyToAsync(string url, string userAgent, Stream output, string label, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _encoder.EncoderPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in BuildArguments(url, userAgent))
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        _logger.LogInformation("Pluto stream started for {Channel} (ffmpeg pid {Pid})", label, proc.Id);

        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(output, 188 * 512, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The viewer stopped watching (Jellyfin closed the connection).
        }
        finally
        {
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
        }

        var errors = (await stderr.ConfigureAwait(false)).Trim();
        if (ct.IsCancellationRequested || errors.Length == 0)
        {
            _logger.LogInformation("Pluto stream stopped for {Channel}", label);
        }
        else
        {
            _logger.LogWarning(
                "Pluto stream for {Channel} ended (ffmpeg exit {Code}): {Errors}",
                label,
                proc.ExitCode,
                HealthChecker.Sanitize(errors.Length > 600 ? errors[^600..] : errors));
        }
    }
}
