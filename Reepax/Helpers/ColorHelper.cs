using System;
using System.Windows.Media;

namespace Reepax.Helpers;

public static class ColorHelper
{
    // Keep near-black and near-white samples visible on either theme without tinting the chosen color.
    internal static bool NeedsSwatchEdge(Color color) =>
        color is { R: < 64, G: < 64, B: < 64 } or { R: > 212, G: > 212, B: > 212 };

    // Hue alone is unreliable for near-neutral colors. Handle those and the light/dark variants first.
    internal static string ShadeName(Color color)
    {
        ToHsv(color, out double hue, out double saturation, out double value);
        if (value < 0.075) return "Black";
        if (saturation < 0.075)
            return value switch { < 0.34 => "DarkGray", < 0.7 => "Gray", < 0.95 => "LightGray", _ => "White" };

        bool dark = value < 0.56;
        bool pastel = saturation < 0.43 && value >= 0.75;
        return hue switch
        {
            < 12 or >= 348 when pastel => "Rose",
            < 12 or >= 348 when dark => "DarkRed",
            < 12 or >= 348 => value > 0.85 && saturation < 0.67 ? "Coral" : "Red",
            < 48 when value < 0.72 => "Brown",
            <= 60 when pastel => hue < 30 ? "Peach" : "Beige",
            < 21 when saturation < 0.8 => "Coral",
            < 41 => "Orange",
            < 78 when value < 0.7 => "Olive",
            < 52 => "Gold",
            < 68 => "Yellow",
            < 94 => "Lime",
            < 150 when dark => "DarkGreen",
            < 143 => pastel ? "LightGreen" : "Green",
            < 165 when value > 0.72 => "Mint",
            < 185 when value < 0.45 => "Petrol",
            < 185 when dark => "Teal",
            < 203 when dark => "Petrol",
            < 175 => "Teal",
            < 192 => "Cyan",
            < 250 when dark => "DarkBlue",
            < 215 when saturation is >= 0.38 and < 0.8 && value > 0.72 => "SkyBlue",
            < 250 when pastel => "LightBlue",
            < 249 => "Blue",
            < 308 when pastel => "Lavender",
            < 282 when dark => "Indigo",
            < 285 => "Violet",
            < 317 => dark ? "Purple" : "Magenta",
            _ => dark ? "Burgundy" : pastel ? "Rose" : "Pink"
        };
    }

    public static Color GetContrastForeground(Color background)
    {
        static double Linear(byte value)
        {
            double channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
        double luminance = 0.2126 * Linear(background.R) + 0.7152 * Linear(background.G) + 0.0722 * Linear(background.B);
        return (luminance + 0.05) / 0.05 >= 1.05 / (luminance + 0.05) ? Colors.Black : Colors.White;
    }

    public static Color FromHsv(double hue, double saturation, double value)
    {
        hue = Math.Clamp(hue, 0, 360);
        if (hue >= 360) hue = 0;
        saturation = Math.Clamp(saturation, 0, 1);
        value = Math.Clamp(value, 0, 1);

        int hi = Convert.ToInt32(Math.Floor(hue / 60.0)) % 6;
        double f = hue / 60.0 - Math.Floor(hue / 60.0);

        double v = value * 255.0;
        byte vByte = (byte)Math.Clamp(Math.Round(v), 0, 255);
        byte pByte = (byte)Math.Clamp(Math.Round(v * (1.0 - saturation)), 0, 255);
        byte qByte = (byte)Math.Clamp(Math.Round(v * (1.0 - f * saturation)), 0, 255);
        byte tByte = (byte)Math.Clamp(Math.Round(v * (1.0 - (1.0 - f) * saturation)), 0, 255);

        return hi switch
        {
            0 => Color.FromRgb(vByte, tByte, pByte),
            1 => Color.FromRgb(qByte, vByte, pByte),
            2 => Color.FromRgb(pByte, vByte, tByte),
            3 => Color.FromRgb(pByte, qByte, vByte),
            4 => Color.FromRgb(tByte, pByte, vByte),
            _ => Color.FromRgb(vByte, pByte, qByte)
        };
    }

    public static void ToHsv(Color color, out double hue, out double saturation, out double value)
    {
        ToHsv(color, 0.0, out hue, out saturation, out value);
    }

    public static void ToHsv(Color color, double fallbackHue, out double hue, out double saturation, out double value)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        hue = fallbackHue;
        if (delta > 0.00001)
        {
            if (Math.Abs(max - r) < 0.00001)
                hue = (g - b) / delta % 6;
            else if (Math.Abs(max - g) < 0.00001)
                hue = (b - r) / delta + 2;
            else
                hue = (r - g) / delta + 4;

            hue *= 60;
            if (hue < 0) hue += 360;
        }

        saturation = max < 0.00001 ? 0 : delta / max;
        value = max;
    }

    public static string ToHex(Color color)
    {
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    public static bool TryParseHex(string hex, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        hex = hex.Trim();
        if (!hex.StartsWith("#")) hex = "#" + hex;
        if (hex.Length != 7 && hex.Length != 9) return false;

        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
