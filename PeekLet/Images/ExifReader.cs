using System.Globalization;
using System.Windows.Media.Imaging;

namespace PeekLet.Images;

// The few EXIF facts worth showing, read from the metadata WIC already parsed. Every query may legitimately be absent.
internal static class ExifReader
{
    public static int Orientation(BitmapMetadata? metadata)
    {
        if (metadata is null) return 1;
        foreach (var query in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}", "System.Photo.Orientation" })
        {
            if (Query(metadata, query) is { } value && Convert.ToInt32(value, CultureInfo.InvariantCulture) is >= 1 and <= 8 and var orientation)
                return orientation;
        }
        return 1;
    }

    public static string? Camera(BitmapMetadata? metadata)
    {
        if (metadata is null) return null;
        string? make = null, model = null;
        try { make = metadata.CameraManufacturer?.Trim(); model = metadata.CameraModel?.Trim(); } catch (Exception exception) when (IsBenign(exception)) { }
        if (string.IsNullOrEmpty(model)) return string.IsNullOrEmpty(make) ? null : make;
        return !string.IsNullOrEmpty(make) && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? make + " " + model : model;
    }

    public static string? Taken(BitmapMetadata? metadata)
    {
        if (metadata is null) return null;
        try { return string.IsNullOrWhiteSpace(metadata.DateTaken) ? null : metadata.DateTaken; }
        catch (Exception exception) when (IsBenign(exception)) { return null; }
    }

    // "1/250 s · f/2.8 · ISO 200 · 35 mm"
    public static string? Exposure(BitmapMetadata? metadata)
    {
        if (metadata is null) return null;
        var parts = new List<string>();
        if (Rational(metadata, "/app1/ifd/exif/{ushort=33434}") is { } time && time > 0)
            parts.Add((time >= 1 ? time.ToString("0.#", CultureInfo.InvariantCulture) : "1/" + Math.Round(1 / time).ToString(CultureInfo.InvariantCulture)) + " s");
        if (Rational(metadata, "/app1/ifd/exif/{ushort=33437}") is { } aperture && aperture > 0)
            parts.Add("f/" + aperture.ToString("0.#", CultureInfo.InvariantCulture));
        if (Query(metadata, "/app1/ifd/exif/{ushort=34855}") is { } iso)
            parts.Add("ISO " + Convert.ToInt32(iso is Array array ? array.GetValue(0) : iso, CultureInfo.InvariantCulture));
        if (Rational(metadata, "/app1/ifd/exif/{ushort=37386}") is { } focal && focal > 0)
            parts.Add(focal.ToString("0.#", CultureInfo.InvariantCulture) + " mm");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    // WIC hands a rational over as one 64-bit value: numerator in the low half, denominator in the high half.
    private static double? Rational(BitmapMetadata metadata, string query)
    {
        if (Query(metadata, query) is not ulong packed) return null;
        var numerator = (uint)(packed & 0xFFFFFFFF);
        var denominator = (uint)(packed >> 32);
        return denominator == 0 ? null : (double)numerator / denominator;
    }

    private static object? Query(BitmapMetadata metadata, string query)
    {
        try { return metadata.ContainsQuery(query) ? metadata.GetQuery(query) : null; }
        catch (Exception exception) when (IsBenign(exception)) { return null; }
    }

    private static bool IsBenign(Exception exception)
        => exception is NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException or FormatException or OverflowException or InvalidCastException;
}
