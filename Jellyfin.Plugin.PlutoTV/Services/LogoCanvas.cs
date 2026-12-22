using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Turns a channel logo into a programme picture that looks the same for every channel: a 16:9 card with a plain
/// background and the logo centred inside a fixed margin. Jellyfin fills programme cards edge to edge, so a logo
/// used as it is was cropped (tall logos) or ran into the edges (logos with no space around them).
/// <para>
/// Empty transparent space around the logo is trimmed first, so logos that come with their own padding end up the
/// same size as logos that don't. Dark logos get a light background so they stay visible.
/// </para>
/// <para>
/// There is also a tall 2:3 card for films, because Jellyfin's Movies list shows poster-shaped cards and cut the
/// sides off the 16:9 one.
/// </para>
/// Uses SkiaSharp, which Jellyfin itself ships and loads; the plugin does not bring its own copy. If it can't be
/// used, <see cref="Render(byte[], bool)"/> returns null and the logo is saved as it is.
/// </summary>
public static class LogoCanvas
{
    /// <summary>Bumped whenever the look changes, so saved pictures get new file names and Jellyfin reloads them.</summary>
    public const int Version = 2;

    private const int Width = 640;
    private const int Height = 360;
    private const int TallWidth = 400;
    private const int TallHeight = 600;

    /// <summary>Largest share of the card the logo may cover, across and down.</summary>
    private const float MaxWidthShare = 0.70f;
    private const float MaxHeightShare = 0.56f;
    private const float MaxTallWidthShare = 0.80f;
    private const float MaxTallHeightShare = 0.50f;
    private const float CornerRadius = 10f;

    private static readonly SKColor DarkBackground = new(0x26, 0x26, 0x26);
    private static readonly SKColor LightBackground = new(0xE8, 0xE8, 0xE8);

    /// <summary>The logo on a card as PNG, or null when the picture can't be read or SkiaSharp isn't there.</summary>
    /// <param name="logo">The logo's picture file.</param>
    /// <param name="tall">Whether to make the tall 2:3 card for films instead of the 16:9 one.</param>
    /// <returns>The card, or null.</returns>
    public static byte[]? Render(byte[] logo, bool tall = false)
    {
        try
        {
            return RenderCore(logo, tall);
        }
        catch (Exception)
        {
            // Includes SkiaSharp failing to load (FileNotFoundException, TypeInitializationException, DllNotFoundException).
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[]? RenderCore(byte[] logo, bool tall)
    {
        using var decoded = SKBitmap.Decode(logo);
        if (decoded == null || decoded.Width < 2 || decoded.Height < 2)
        {
            return null;
        }

        // Work on a copy no bigger than needed, in a known pixel format.
        var shrink = Math.Min(1f, 1600f / Math.Max(decoded.Width, decoded.Height));
        var info = new SKImageInfo(
            Math.Max(1, (int)(decoded.Width * shrink)),
            Math.Max(1, (int)(decoded.Height * shrink)),
            SKColorType.Rgba8888,
            SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        if (!decoded.ScalePixels(bitmap, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
        {
            return null;
        }

        var (bounds, luminance) = Measure(bitmap);
        if (bounds.IsEmpty)
        {
            return null;
        }

        var (cardWidth, cardHeight) = tall ? (TallWidth, TallHeight) : (Width, Height);
        var (widthShare, heightShare) = tall ? (MaxTallWidthShare, MaxTallHeightShare) : (MaxWidthShare, MaxHeightShare);
        using var surface = SKSurface.Create(new SKImageInfo(cardWidth, cardHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(luminance < 0.22 ? LightBackground : DarkBackground);

        var scale = Math.Min(cardWidth * widthShare / bounds.Width, cardHeight * heightShare / bounds.Height);
        var w = bounds.Width * scale;
        var h = bounds.Height * scale;
        var dest = SKRect.Create((cardWidth - w) / 2f, (cardHeight - h) / 2f, w, h);

        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.Save();
        canvas.ClipRoundRect(new SKRoundRect(dest, CornerRadius * Math.Min(1f, scale)), SKClipOperation.Intersect, true);
        canvas.DrawImage(image, SKRect.Create(bounds.Left, bounds.Top, bounds.Width, bounds.Height), dest, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        canvas.Restore();

        using var snapshot = surface.Snapshot();
        using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }

    /// <summary>The box around the logo's visible pixels, and their average brightness (0 black to 1 white).</summary>
    private static (SKRectI Bounds, double Luminance) Measure(SKBitmap bitmap)
    {
        var pixels = bitmap.GetPixelSpan();
        int w = bitmap.Width, h = bitmap.Height;
        int left = w, top = h, right = -1, bottom = -1;
        double sum = 0, weight = 0;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var i = row + (x * 4);
                var a = pixels[i + 3];
                if (a <= 16)
                {
                    continue;
                }

                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
                var alpha = a / 255.0;
                sum += alpha * ((0.2126 * pixels[i]) + (0.7152 * pixels[i + 1]) + (0.0722 * pixels[i + 2])) / 255.0;
                weight += alpha;
            }
        }

        return right < 0
            ? (SKRectI.Empty, 0)
            : (new SKRectI(left, top, right + 1, bottom + 1), weight > 0 ? sum / weight : 0);
    }
}
