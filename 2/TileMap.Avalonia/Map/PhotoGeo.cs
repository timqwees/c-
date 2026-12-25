using System;
using System.Linq;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace TileMapAvalonia.Map;

/// <summary>Чтение GPS-координат из EXIF фотографии (JPEG/TIFF/PNG/HEIC).</summary>
public static class PhotoGeo
{
    public static LatLon? TryRead(string path)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(path);
            GpsDirectory? gps = directories.OfType<GpsDirectory>().FirstOrDefault();
            GeoLocation? location = gps?.GetGeoLocation();

            if (location == null)
            {
                return null;
            }

            double latitude = location.Value.Latitude;
            double longitude = location.Value.Longitude;

            if (double.IsNaN(latitude) || double.IsNaN(longitude) ||
                latitude is < -90 or > 90 || longitude is < -180 or > 180)
            {
                return null;
            }

            if (Math.Abs(latitude) < 0.000001 && Math.Abs(longitude) < 0.000001)
            {
                return null;
            }

            return new LatLon(latitude, longitude);
        }
        catch
        {
            return null;
        }
    }
}
