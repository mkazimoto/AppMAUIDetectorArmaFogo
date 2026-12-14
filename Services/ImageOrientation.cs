using SkiaSharp;

namespace ArmaDetector.Services;

internal static class ImageOrientation
{
	public static byte[] Normalize(byte[] encodedImage)
	{
		using var stream = new MemoryStream(encodedImage, writable: false);
		using var codec = SKCodec.Create(stream)
			?? throw new InvalidOperationException("A captura não contém uma imagem válida.");
		using var source = SKBitmap.Decode(codec)
			?? throw new InvalidOperationException("Não foi possível decodificar a captura da câmera.");

		var origin = codec.EncodedOrigin;
		var width = source.Width;
		var height = source.Height;
		var swapsDimensions = origin is SKEncodedOrigin.LeftTop
			or SKEncodedOrigin.RightTop
			or SKEncodedOrigin.RightBottom
			or SKEncodedOrigin.LeftBottom;
		var destinationWidth = swapsDimensions ? height : width;
		var destinationHeight = swapsDimensions ? width : height;
		var (scaleX, skewX, translateX, skewY, scaleY, translateY) = origin switch
		{
			SKEncodedOrigin.Default or SKEncodedOrigin.TopLeft => (1f, 0f, 0f, 0f, 1f, 0f),
			SKEncodedOrigin.TopRight => (-1f, 0f, width, 0f, 1f, 0f),
			SKEncodedOrigin.BottomRight => (-1f, 0f, width, 0f, -1f, height),
			SKEncodedOrigin.BottomLeft => (1f, 0f, 0f, 0f, -1f, height),
			SKEncodedOrigin.LeftTop => (0f, 1f, 0f, 1f, 0f, 0f),
			SKEncodedOrigin.RightTop => (0f, -1f, height, 1f, 0f, 0f),
			SKEncodedOrigin.RightBottom => (0f, -1f, height, -1f, 0f, width),
			SKEncodedOrigin.LeftBottom => (0f, 1f, 0f, -1f, 0f, width),
			_ => throw new InvalidOperationException($"Orientação EXIF não suportada: {origin}.")
		};
		scaleX = -scaleX;
		skewX = -skewX;
		translateX = destinationWidth - translateX;

		using var upright = new SKBitmap(new SKImageInfo(
			destinationWidth,
			destinationHeight,
			source.ColorType,
			source.AlphaType));
		using (var canvas = new SKCanvas(upright))
		{
			canvas.Clear(SKColors.Transparent);
			canvas.SetMatrix(new SKMatrix(
				scaleX, skewX, translateX,
				skewY, scaleY, translateY,
				0, 0, 1));
			canvas.DrawBitmap(source, 0, 0);
		}

		using var image = SKImage.FromBitmap(upright);
		using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95)
			?? throw new InvalidOperationException("Não foi possível salvar a captura na orientação correta.");
		return encoded.ToArray();
	}
}
