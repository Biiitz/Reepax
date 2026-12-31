using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Reepax.Helpers;

/// <summary>Composites the monochrome glyphs into one reusable WPF image.</summary>
internal sealed class AsciiFieldSurface
{
    private readonly record struct Sample(int X, int Y, int Ink, int Glow);
    private readonly Sample[][] _stamps = new Sample[4][];
    private readonly int[] _colors = new int[256];
    private readonly int _pitch;
    private readonly int _side;
    private readonly double _glyphSize;
    private WriteableBitmap? _bitmap;
    private int[] _pixels = [];
    private Int32Rect _area;

    internal AsciiFieldSurface(double dpi, Color color)
    {
        var atlas = new AsciiGlyphAtlas(dpi, color);
        _pitch = Math.Max(1, (int)Math.Round(AsciiGlyphAtlas.CellSize * dpi));
        _glyphSize = _pitch * AsciiGlyphAtlas.ImageSize / AsciiGlyphAtlas.CellSize;
        _side = (int)Math.Ceiling(_glyphSize);
        for (int glyph = 0; glyph < 2; glyph++)
        {
            var glow = Pixels(atlas.Glow[glyph]);
            _stamps[glyph] = MakeStamp(Pixels(atlas.Sharp[glyph]), glow);
            _stamps[glyph + 2] = MakeStamp(Pixels(atlas.Soft[glyph]), glow);
        }
        // Alpha from the atlas already includes the theme's glyph opacity.
        for (int a = 0; a < _colors.Length; a++)
            _colors[a] = (a << 24) | ((color.R * a + 127) / 255 << 16) |
                ((color.G * a + 127) / 255 << 8) | (color.B * a + 127) / 255;
    }

    private byte[] Pixels(ImageSource image)
    {
        var source = (BitmapSource)image;
        if (_glyphSize != source.PixelWidth)
        {
            // At 125% a 34-DIP glyph spans 42.5 pixels. Keep its original footprint.
            double inset = (_side - _glyphSize) / 2;
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
                context.DrawImage(source, new Rect(inset, inset, _glyphSize, _glyphSize));
            var scaled = new RenderTargetBitmap(_side, _side, 96, 96, PixelFormats.Pbgra32);
            scaled.Render(visual);
            source = scaled;
        }
        var data = new byte[_side * _side * 4];
        source.CopyPixels(data, _side * 4, 0);
        return data;
    }

    private Sample[] MakeStamp(byte[] ink, byte[] glow)
    {
        var samples = new List<Sample>();
        for (int i = 0; i < _side * _side; i++)
        {
            int alpha = 4 * i + 3;
            if (ink[alpha] != 0 || glow[alpha] != 0)
                samples.Add(new Sample(i % _side, i / _side, ink[alpha], glow[alpha]));
        }
        return samples.ToArray();
    }

    internal void BeginFrame(int columns, int rows)
    {
        int width = (columns - 1) * _pitch + _side;
        int height = (rows - 1) * _pitch + _side;
        _area = new Int32Rect(0, 0, width, height);
        if (_bitmap == null || width > _bitmap.PixelWidth || height > _bitmap.PixelHeight)
        {
            // Reserve a few more rows and columns for live resizing.
            int capacityWidth = (width + 255) & ~255;
            int capacityHeight = (height + 127) & ~127;
            _pixels = new int[checked(capacityWidth * capacityHeight)];
            _bitmap = new WriteableBitmap(capacityWidth, capacityHeight, 96, 96, PixelFormats.Pbgra32, null);
        }
        else Array.Clear(_pixels, 0, _area.Width * height);
    }

    internal void Draw(int column, int row, int glyph, bool soft, double opacity, bool glowing)
    {
        int start = (row * _area.Width + column) * _pitch;
        int ink = (int)Math.Round(opacity * (soft ? 0.75 : 1) * 65536);
        int glow = glowing ? (int)Math.Round(opacity * 0.3 * 65536) : 0;
        var pixels = _pixels;
        int stride = _area.Width;
        foreach (var sample in _stamps[glyph + (soft ? 2 : 0)])
        {
            int alpha = (sample.Ink * ink + 32768) >> 16;
            int halo = (sample.Glow * glow + 32768) >> 16;
            if ((alpha | halo) == 0) continue;
            int index = start + sample.Y * stride + sample.X;
            // Source-over, with all layers sharing one theme color.
            int under = pixels[index] >>> 24;
            if (under != 0) halo += (under * (255 - halo) + 127) / 255;
            if (halo != 0) alpha += (halo * (255 - alpha) + 127) / 255;
            pixels[index] = _colors[alpha];
        }
    }

    internal void Present(DrawingContext context, double cellSize)
    {
        var bitmap = _bitmap!;
        bitmap.WritePixels(_area, _pixels, _area.Width * 4, 0, 0);
        double scale = cellSize / _pitch;
        double offset = (cellSize - _side * scale) / 2;
        context.DrawImage(bitmap, new Rect(offset, offset, bitmap.PixelWidth * scale, bitmap.PixelHeight * scale));
    }
}
