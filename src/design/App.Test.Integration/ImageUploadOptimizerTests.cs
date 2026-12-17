using App.UI.Shared.Helpers;
using FluentAssertions;
using SkiaSharp;
using Xunit;

namespace App.Test.Integration;

/// <summary>
/// Regression context: project banners and avatars were uploaded to Blossom as picked, so the 12 mainnet
/// projects served 14.5 MB of images (a 6.2 MB PNG banner, a 1.8 MB PNG avatar) to every visitor of
/// Find Projects, while the app renders banners at 640 px and avatars at 128 px.
/// </summary>
public class ImageUploadOptimizerTests
{
    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        // Noisy gradient so PNG stays large, like a real photo banner.
        using var paint = new SKPaint
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height),
                new[] { SKColors.Red, SKColors.Blue, SKColors.Green }, SKShaderTileMode.Clamp)
        };
        canvas.DrawRect(0, 0, width, height, paint);
        var rng = new Random(42);
        for (var i = 0; i < width * height / 20; i++)
            bitmap.SetPixel(rng.Next(width), rng.Next(height), new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)));
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    [Fact]
    public void Optimize_ShrinksAnOversizedBannerToTheMaxSideAsWebp()
    {
        var original = Png(4000, 1600);
        original.Length.Should().BeGreaterThan(150 * 1024, "the fixture must be heavier than the keep-as-is threshold");

        var result = ImageUploadOptimizer.Optimize(original, "image/png", ImageUploadOptimizer.BannerMaxSide);

        result.Changed.Should().BeTrue();
        result.ContentType.Should().Be("image/webp");
        result.Width.Should().Be(1600);
        result.Height.Should().Be(640);
        result.Bytes.Length.Should().BeLessThan(original.Length / 4);

        using var codec = SKCodec.Create(new MemoryStream(result.Bytes));
        codec.Info.Width.Should().Be(1600);
        codec.Info.Height.Should().Be(640);
    }

    [Fact]
    public void Optimize_ShrinksAnOversizedAvatarTo512()
    {
        var result = ImageUploadOptimizer.Optimize(Png(1500, 1500), "image/png", ImageUploadOptimizer.AvatarMaxSide);

        result.Changed.Should().BeTrue();
        result.Width.Should().Be(512);
        result.Height.Should().Be(512);
    }

    [Fact]
    public void Optimize_LeavesSmallImagesAndGifsUntouched()
    {
        var small = Png(320, 200);
        small.Length.Should().BeLessThan(150 * 1024);

        var unchanged = ImageUploadOptimizer.Optimize(small, "image/png", ImageUploadOptimizer.BannerMaxSide);
        unchanged.Changed.Should().BeFalse();
        unchanged.Bytes.Should().BeSameAs(small);
        unchanged.ContentType.Should().Be("image/png");

        var gif = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1, 2, 3 };
        var gifResult = ImageUploadOptimizer.Optimize(gif, "image/gif", ImageUploadOptimizer.BannerMaxSide);
        gifResult.Changed.Should().BeFalse();
        gifResult.Bytes.Should().BeSameAs(gif);
    }

    [Fact]
    public void Optimize_ReturnsInputWhenBytesAreNotAnImage()
    {
        var junk = new byte[] { 1, 2, 3, 4, 5 };
        var result = ImageUploadOptimizer.Optimize(junk, "image/png", ImageUploadOptimizer.BannerMaxSide);
        result.Changed.Should().BeFalse();
        result.Bytes.Should().BeSameAs(junk);
    }
}
