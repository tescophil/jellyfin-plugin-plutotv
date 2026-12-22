// CopyOnRetry.cs - shared by tescophil's Jellyfin Live TV plugins; the same file is copied unchanged into each plugin.
//
// Why it exists
// - Browsers can't play a plain MPEG-TS stream, so Jellyfin repackages these channels as HLS with the video copied,
//   which costs next to nothing.
// - When playback hits any error, Jellyfin's web player opens the stream again with allowVideoStreamCopy=false. For a
//   stream that was already being repackaged it goes straight to that, without trying a fresh copy first. Jellyfin then
//   re-encodes the video in full until the channel is closed: about two cores of a Raspberry Pi 4, for one hiccup.
//
// What it does, for the plugin's own channels only
// - First retry (video copy off, audio copy still on): the video is copied again, on a fresh stream.
// - Second retry (the player turns audio copy off too): copied again if the last copy ran for a while, as that was
//   another hiccup. If the copy failed soon after it started, the player really can't play it, and Jellyfin re-encodes.
// - Nothing else is touched. Jellyfin still makes its own checks (codec, level, size, bitrate, burnt-in subtitles), so a
//   stream that needs re-encoding for any other reason still gets it.

using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.LiveTv;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.LiveTvRetry;

/// <summary>Decides, for each playback of a channel, whether a retry that asks for re-encoding gets a copy instead.</summary>
public sealed class RetryPolicy
{
    /// <summary>A copy that lasted at least this long was playing properly, so what ended it was a hiccup.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Forget = TimeSpan.FromDays(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, (bool Copy, DateTime Seen)> _decided = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime Started, DateTime Seen)> _copies = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether to copy the video after all. The player asks for the same playlist every few seconds, so the answer for
    /// one playback never changes.
    /// </summary>
    /// <param name="playSessionId">The playback (each retry gets a new one).</param>
    /// <param name="viewer">The stream and device, the same for every retry.</param>
    /// <param name="audioCopyOff">True when the player turned audio copying off too: its second retry.</param>
    /// <param name="now">The time now (UTC).</param>
    /// <param name="first">True the first time this playback is seen.</param>
    /// <returns>True to copy the video, false to leave the request alone.</returns>
    public bool Copy(string playSessionId, string viewer, bool audioCopyOff, DateTime now, out bool first)
    {
        lock (_lock)
        {
            first = !_decided.TryGetValue(playSessionId, out var d);
            if (first)
            {
                Prune(now);

                // Both off with no first retry before it isn't the player's fallback (it can be a server setting).
                d.Copy = !audioCopyOff || (_copies.TryGetValue(viewer, out var last) && now - last.Started >= Settled);
                if (d.Copy)
                {
                    _copies[viewer] = (now, now);
                }
            }
            else if (_copies.TryGetValue(viewer, out var c))
            {
                _copies[viewer] = (c.Started, now);
            }

            _decided[playSessionId] = (d.Copy, now);
            return d.Copy;
        }
    }

    private void Prune(DateTime now)
    {
        foreach (var k in _decided.Where(p => now - p.Value.Seen > Forget).Select(p => p.Key).ToList())
        {
            _decided.Remove(k);
        }

        foreach (var k in _copies.Where(p => now - p.Value.Seen > Forget).Select(p => p.Key).ToList())
        {
            _copies.Remove(k);
        }
    }
}

/// <summary>Applies <see cref="RetryPolicy"/> to Jellyfin's live HLS requests for one plugin's channels (the playlist itself and the
/// master playlist that leads to it, which describes what the video will be).</summary>
public sealed class CopyOnRetryFilter : IActionFilter
{
    private const string VideoCopy = "allowVideoStreamCopy";
    private const string AudioCopy = "allowAudioStreamCopy";

    private readonly string _playlistPath;
    private readonly Action<string, string>? _report;
    private readonly RetryPolicy _policy = new();

    /// <summary>Initializes a new instance of the <see cref="CopyOnRetryFilter"/> class.</summary>
    /// <param name="playlistPath">Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</param>
    /// <param name="report">Called with a message and the channel's name, for the plugin's own activity log.</param>
    public CopyOnRetryFilter(string playlistPath, Action<string, string>? report = null)
    {
        _playlistPath = playlistPath;
        _report = report;
    }

    /// <inheritdoc />
    public void OnActionExecuting(ActionExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = context.ActionArguments;
        if (!args.TryGetValue(VideoCopy, out var video) || video is not false
            || !context.ActionDescriptor.RouteValues.TryGetValue("action", out var action) || action is not ("GetLiveHlsStream" or "GetMasterHlsVideoPlaylist")
            || !args.TryGetValue("liveStreamId", out var l) || l is not string liveStreamId || liveStreamId.Length == 0
            || !args.TryGetValue("playSessionId", out var p) || p is not string playSessionId || playSessionId.Length == 0)
        {
            return;
        }

        var services = context.HttpContext.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger<CopyOnRetryFilter>();
#pragma warning disable CA1031 // Whatever goes wrong here, playback must carry on the way Jellyfin does it by itself.
        try
        {
            var stream = services.GetRequiredService<IMediaSourceManager>().GetLiveStreamInfo(liveStreamId);
            if (stream is null || !Ours(services, stream.TunerHostId))
            {
                return;
            }

            var device = args.TryGetValue("deviceId", out var dev) ? dev as string : null;
            var audioOff = args.TryGetValue(AudioCopy, out var audio) && audio is false;
            var copy = _policy.Copy(playSessionId, liveStreamId + "|" + device, audioOff, DateTime.UtcNow, out var first);
            if (copy)
            {
                args[VideoCopy] = true;
            }

            if (first)
            {
                var item = args.TryGetValue("itemId", out var i) && i is Guid id
                    ? services.GetRequiredService<ILibraryManager>().GetItemById(id)?.Name
                    : null;
                var message = copy
                    ? "The player had a problem and asked for the video to be re-encoded; copying it again instead"
                    : "The player can't play the copied video; letting Jellyfin re-encode it";
                logger.LogInformation("{Channel}: {Message}", item ?? "Live TV", message);
                _report?.Invoke(message, item ?? string.Empty);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check a live stream retry; leaving it to Jellyfin");
        }
#pragma warning restore CA1031
    }

    /// <inheritdoc />
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    private bool Ours(IServiceProvider services, string? tunerId)
    {
        if (string.IsNullOrEmpty(tunerId))
        {
            return false;
        }

        var options = (LiveTvOptions)services.GetRequiredService<IConfigurationManager>().GetConfiguration("livetv");
        return (options.TunerHosts ?? []).Any(t =>
            string.Equals(t.Id, tunerId, StringComparison.OrdinalIgnoreCase)
            && (t.Url ?? string.Empty).Contains(_playlistPath, StringComparison.OrdinalIgnoreCase));
    }
}
