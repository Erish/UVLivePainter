using UVLivePainter.Core;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace UVLivePainter;

/// <summary>Texture image decode/encode through WIC
/// (Windows.Graphics.Imaging): PNG/JPG/BMP in, PNG out with alpha.</summary>
internal static class ImageFileIo
{
    public static async Task<TextureBitmap> OpenTextureAsync(StorageFile file)
    {
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        var pixels = pixelData.DetachPixelData();
        return new TextureBitmap(
            (int)decoder.OrientedPixelWidth,
            (int)decoder.OrientedPixelHeight, pixels);
    }

    public static async Task SavePngAsync(TextureBitmap bitmap, StorageFile file)
    {
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        stream.Size = 0;
        var encoder = await BitmapEncoder.CreateAsync(
            BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            (uint)bitmap.Width, (uint)bitmap.Height,
            96, 96, bitmap.Pixels);
        await encoder.FlushAsync();
    }
}
