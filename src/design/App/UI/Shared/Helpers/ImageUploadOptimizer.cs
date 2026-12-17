using System;
using System.IO;
using SkiaSharp;

namespace App.UI.Shared.Helpers;

/// <summary>
/// Shrinks a picked image before it is uploaded as a project banner or avatar.
/// Measured 2026-12-17: the 12 mainnet projects served 14.5 MB of profile images (one 6.2 MB PNG banner,
/// a 1.8 MB PNG avatar) that every visitor downloads on first paint of Find Projects, while the app renders
/// banners at 640 px and avatars at 128 px. Upload-time resizing is the only place the size can be fixed once.
/// </summary>
public static class ImageUploadOptimizer
{
    /// <summary>Longest side kept for banners (rendered at ≤1280 px in the detail view).</summary>
    public const int BannerMaxSide = 1600;

    /// <summary>Longest side kept for avatars (rendered at ≤256 px).</summary>
    public const int AvatarMaxSide = 512;

    /// <summary>WebP quality; visually lossless for photos and logos at this size.</summary>
    private const int WebpQuality = 85;

    /// <summary>Files already this small are uploaded untouched (keeps original format, avoids a lossy pass).</summary>
    private const int KeepBelowBytes = 150 * 1024;

    public readonly record struct OptimizedImage(byte[] Bytes, string ContentType, int Width, int Height, bool Changed);

    /// <summary>
    /// Returns a resized WebP copy when the image is larger than <paramref name="maxSide"/> or heavier than
    /// 150 KB; otherwise returns the input unchanged. Animated GIFs and undecodable data are returned as-is
    /// so the upload still proceeds with the original file.
    /// </summary>
    public static OptimizedImage Optimize(byte[] bytes, string contentType, int maxSide)
    {
        if (bytes.Length == 0 || string.Equals(contentType, "image/gif", StringComparison.OrdinalIgnoreCase))
            return new OptimizedImage(bytes, contentType, 0, 0, false);

        try
        {
            using var codec = SKCodec.Create(new MemoryStream(bytes));
            if (codec == null)
                return new OptimizedImage(bytes, contentType, 0, 0, false);

            var info = codec.Info;
            var longest = Math.Max(info.Width, info.Height);
            if (longest <= maxSide && bytes.Length <= KeepBelowBytes)
                return new OptimizedImage(bytes, contentType, info.Width, info.Height, false);

            using var source = SKBitmap.Decode(codec);
            if (source == null)
                return new OptimizedImage(bytes, contentType, info.Width, info.Height, false);

            var scale = longest > maxSide ? (double)maxSide / longest : 1.0;
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));

            using var resized = scale < 1.0
                ? source.Resize(new SKImageInfo(width, height, source.ColorType, source.AlphaType), SKSamplingOptions.Default)
                : source;
            if (resized == null)
                return new OptimizedImage(bytes, contentType, info.Width, info.Height, false);

            using var image = SKImage.FromBitmap(resized);
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, WebpQuality);
            if (encoded == null || encoded.Size >= bytes.Length)
                return new OptimizedImage(bytes, contentType, info.Width, info.Height, false);

            return new OptimizedImage(encoded.ToArray(), "image/webp", width, height, true);
        }
        catch
        {
            return new OptimizedImage(bytes, contentType, 0, 0, false);
        }
    }
}
