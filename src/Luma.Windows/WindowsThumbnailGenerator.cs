using System.Runtime.InteropServices.WindowsRuntime;
using Luma.Core;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace Luma.Windows;

/// <summary>Uses installed Windows codecs; unsupported media returns a placeholder result (null).</summary>
public sealed class WindowsThumbnailGenerator : IThumbnailGenerator, IPreviewCompactor
{
    /// <summary>Longest side of a saved preview, and the size above which one is encoded again.</summary>
    private const int LongestSide = 320, SmallBytes = 40 * 1024;

    public bool CanDecode(string extension)
    {
        try
        {
            return BitmapDecoder.GetDecoderInformationEnumerator()
                .Any(codec => codec.FileExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
        }
        // When Windows cannot say, do not hide a whole format.
        catch (Exception) { return true; }
    }

    public async Task<byte[]?> GenerateAsync(string path, int pixels, CancellationToken ct)
    {
        if (pixels is < 32 or > 1024) throw new ArgumentOutOfRangeException(nameof(pixels));
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct);
            // Shell thumbnail handlers are optional (notably on Windows Server). WIC image decoding is a reliable fallback.
            using (var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, (uint)pixels,
                ThumbnailOptions.UseCurrentScale).AsTask(ct))
            {
                if (thumbnail is not null && thumbnail.Type == ThumbnailType.Image && thumbnail.Size > 0)
                {
                    var bytes = await ReadBytes(thumbnail, ct);
                    return bytes is null ? null : await CompactAsync(bytes, ct) ?? bytes;
                }
            }

            using var input = await file.OpenReadAsync().AsTask(ct);
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(ct);
            // Fuzzing & hostile file guard: 100 megapixel ceiling and zero dimension check
            if ((long)decoder.PixelWidth * decoder.PixelHeight > 100_000_000 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;

            var scale = Math.Min(1d, (double)pixels / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);

            return await EncodeAsync(bitmap, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Corrupt, truncated, hostile, or unsupported codecs return null safely without crashing the host process.
            return null;
        }
    }

    /// <summary>Windows often returns uncompressed pictures over 1 MB. A small JPEG looks the same in the gallery.</summary>
    public async Task<byte[]?> CompactAsync(byte[] picture, CancellationToken ct)
    {
        if (picture.Length <= SmallBytes) return picture;
        try
        {
            using var input = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(input.GetOutputStreamAt(0))) { writer.WriteBytes(picture); await writer.StoreAsync().AsTask(ct); }
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(ct);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            var scale = Math.Min(1d, (double)LongestSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
            return IsEmpty(bitmap) ? null : await EncodeAsync(bitmap, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    private static async Task<byte[]?> EncodeAsync(SoftwareBitmap bitmap, CancellationToken ct)
    {
        using var output = new InMemoryRandomAccessStream();
        if (HasTransparency(bitmap))
        {
            // JPEG has no transparency.
            var png = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask(ct);
            png.SetSoftwareBitmap(bitmap);
            await png.FlushAsync().AsTask(ct);
        }
        else
        {
            var quality = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.82f, global::Windows.Foundation.PropertyType.Single) } };
            var jpeg = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, quality).AsTask(ct);
            using var opaque = SoftwareBitmap.CreateCopyFromBuffer(Pixels(bitmap), BitmapPixelFormat.Bgra8, bitmap.PixelWidth, bitmap.PixelHeight, BitmapAlphaMode.Ignore);
            jpeg.SetSoftwareBitmap(opaque);
            await jpeg.FlushAsync().AsTask(ct);
        }
        return await ReadBytes(output, ct);
    }

    private static IBuffer Pixels(SoftwareBitmap bitmap)
    {
        var buffer = new global::Windows.Storage.Streams.Buffer((uint)(4 * bitmap.PixelWidth * bitmap.PixelHeight));
        bitmap.CopyToBuffer(buffer);
        return buffer;
    }

    private static bool HasTransparency(SoftwareBitmap bitmap)
    {
        var bytes = Pixels(bitmap).ToArray();
        for (var i = 3; i < bytes.Length; i += 4) if (bytes[i] != 255) return true;
        return false;
    }

    /// <summary>A fully see-through result lost its colors on the way. The original preview is better.</summary>
    private static bool IsEmpty(SoftwareBitmap bitmap)
    {
        var bytes = Pixels(bitmap).ToArray();
        for (var i = 3; i < bytes.Length; i += 4) if (bytes[i] != 0) return false;
        return true;
    }

    private static async Task<byte[]?> ReadBytes(IRandomAccessStream stream, CancellationToken ct)
    {
        if (stream.Size == 0 || stream.Size > 16 * 1024 * 1024) return null;
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var size = checked((uint)stream.Size);
        if (await reader.LoadAsync(size).AsTask(ct) != size) return null;
        var bytes = new byte[checked((int)size)];
        reader.ReadBytes(bytes);
        return bytes;
    }
}
