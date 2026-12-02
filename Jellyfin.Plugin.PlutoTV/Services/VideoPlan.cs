using System.Globalization;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// How the plugin's ffmpeg handles the picture: copied as it is, or re-encoded to one fixed size.
/// </summary>
/// <remarks>
/// Pluto switches picture size between programmes (often 1080p) and ads (often 720p). Players that receive the
/// stream untouched cope with that, but when Jellyfin itself has to transcode (a client that cannot play the
/// stream as it is), some hardware encoders, such as the Raspberry Pi's, jam at the switch. Re-encoding here
/// gives Jellyfin one constant size and frame rate, at the cost of encoding every frame.
/// </remarks>
public sealed class VideoPlan
{
    public const string Copy = "Copy";
    public const string Encode720 = "720p";
    public const string Encode1080 = "1080p";

    private VideoPlan()
    {
    }

    /// <summary>Copy, 720p or 1080p.</summary>
    public string Mode { get; private init; } = Copy;

    /// <summary>The ffmpeg encoder used, such as libx264 or h264_vaapi; "copy" when not re-encoding.</summary>
    public string Encoder { get; private init; } = "copy";

    /// <summary>True when a hardware encoder is used (so a software fallback is possible).</summary>
    public bool Hardware { get; private init; }

    /// <summary>Arguments that must come before the input (hardware device set-up).</summary>
    public IReadOnlyList<string> BeforeInput { get; private init; } = Array.Empty<string>();

    /// <summary>Video arguments for the output.</summary>
    public IReadOnlyList<string> Output { get; private init; } = new[] { "-c:v", "copy" };

    public static VideoPlan CopyPlan { get; } = new();

    /// <summary>Picks the plan for a mode, using Jellyfin's hardware encoder settings unless <paramref name="software"/>.</summary>
    public static VideoPlan Create(string? mode, EncodingOptions? encoding, bool software = false)
    {
        int width, height;
        string bitrate;
        if (string.Equals(mode, Encode720, StringComparison.OrdinalIgnoreCase))
        {
            (width, height, bitrate) = (1280, 720, "3500k");
        }
        else if (string.Equals(mode, Encode1080, StringComparison.OrdinalIgnoreCase))
        {
            (width, height, bitrate) = (1920, 1080, "6000k");
        }
        else
        {
            return CopyPlan;
        }

        var maxrate = bitrate;
        var bufsize = string.Create(CultureInfo.InvariantCulture, $"{int.Parse(bitrate[..^1], CultureInfo.InvariantCulture) * 2}k");

        // Every piece is scaled into the same frame (letterboxed if its shape differs) at a steady 30 fps.
        var fit = string.Create(
            CultureInfo.InvariantCulture,
            $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30");
        var rate = new[] { "-b:v", bitrate, "-maxrate", maxrate, "-bufsize", bufsize, "-g", "60" };

        var type = software || encoding == null || !encoding.EnableHardwareEncoding
            ? HardwareAccelerationType.none
            : encoding.HardwareAccelerationType;
        var renderNode = string.IsNullOrWhiteSpace(encoding?.VaapiDevice) ? "/dev/dri/renderD128" : encoding!.VaapiDevice;
        var qsvNode = string.IsNullOrWhiteSpace(encoding?.QsvDevice) ? renderNode : encoding!.QsvDevice;

        return type switch
        {
            HardwareAccelerationType.vaapi => Hw(
                mode!, "h264_vaapi",
                new[] { "-init_hw_device", "vaapi=va:" + renderNode, "-filter_hw_device", "va" },
                fit + ",format=nv12,hwupload", rate),
            HardwareAccelerationType.qsv => Hw(
                mode!, "h264_qsv",
                new[] { "-init_hw_device", "vaapi=va:" + qsvNode, "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs" },
                fit + ",format=nv12,hwupload=extra_hw_frames=64", rate.Concat(new[] { "-preset", "veryfast" })),
            HardwareAccelerationType.v4l2m2m => Hw(
                mode!, "h264_v4l2m2m", Array.Empty<string>(), fit + ",format=yuv420p",
                rate.Concat(new[] { "-num_capture_buffers", "32" })),
            HardwareAccelerationType.nvenc => Hw(mode!, "h264_nvenc", Array.Empty<string>(), fit + ",format=yuv420p", rate),
            HardwareAccelerationType.rkmpp => Hw(mode!, "h264_rkmpp", Array.Empty<string>(), fit + ",format=nv12", rate),
            HardwareAccelerationType.videotoolbox => Hw(mode!, "h264_videotoolbox", Array.Empty<string>(), fit + ",format=nv12", rate),
            HardwareAccelerationType.amf => Hw(mode!, "h264_amf", Array.Empty<string>(), fit + ",format=nv12", rate),
            _ => new VideoPlan
            {
                Mode = mode!,
                Encoder = "libx264",
                Output = new[] { "-vf", fit + ",format=yuv420p", "-c:v", "libx264", "-preset", "veryfast", "-profile:v", "high" }
                    .Concat(rate).Concat(new[] { "-sc_threshold", "0" }).ToArray()
            }
        };
    }

    private static VideoPlan Hw(string mode, string encoder, string[] beforeInput, string filter, IEnumerable<string> rate) => new()
    {
        Mode = mode,
        Encoder = encoder,
        Hardware = true,
        BeforeInput = beforeInput,
        Output = new[] { "-vf", filter, "-c:v", encoder }.Concat(rate).ToArray()
    };
}
