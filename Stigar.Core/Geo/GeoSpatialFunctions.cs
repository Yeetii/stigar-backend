using Stigar.Core.Models;
using System.Text;

namespace Stigar.Core.Geo;

public static class GeoSpatialFunctions
{
    const double RADIUS_EARTH_M = 6371000;

    public static double Radians(double x)
    {
        return x * Math.PI / 180;
    }

    public static double DistanceTo(
        Coordinate p1, Coordinate p2)
    {
        double lat1 = p1.Lat;
        double lon1 = p1.Lng;
        double lat2 = p2.Lat;
        double lon2 = p2.Lng;

        double dlon = Radians(lon2 - lon1);
        double dlat = Radians(lat2 - lat1);

        double a = (Math.Sin(dlat / 2) * Math.Sin(dlat / 2)) + Math.Cos(Radians(lat1)) * Math.Cos(Radians(lat2)) * (Math.Sin(dlon / 2) * Math.Sin(dlon / 2));
        double angle = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        return angle * RADIUS_EARTH_M; // Result in metres
    }

    public static double DistanceToLine(Coordinate p, IEnumerable<Coordinate> line)
    {
        var distances = new List<double>();
        for (int i = 0; i < line.Count() - 1; i++)
        {
            var distance = DistanceTo(p, line.ElementAt(i));
            distances.Add(distance);
        }
        return distances.Min();
    }

    public static double MaxDistance(IEnumerable<Coordinate> points)
    {
        var distances = new List<double>();
        for (int i = 0; i < points.Count() - 1; i++)
        {
            var distance = DistanceTo(points.ElementAt(i), points.ElementAt(i + 1));
            distances.Add(distance);
        }

        return distances.Max();
    }


    // This function was taken from https://gist.github.com/shinyzhu/4617989 and modified a little
    public static IEnumerable<Coordinate> DecodePolyline(string? encodedPoints)
    {
        if (string.IsNullOrEmpty(encodedPoints))
            yield break;

        var chars = encodedPoints.ToCharArray();
        int index = 0;

        int currentLat = 0;
        int currentLng = 0;
        int next5bits;
        int sum;
        int shifter;

        while (index < chars.Length)
        {
            // calculate next latitude
            sum = 0;
            shifter = 0;
            do
            {
                next5bits = chars[index++] - 63;
                sum |= (next5bits & 31) << shifter;
                shifter += 5;
            } while (next5bits >= 32 && index < chars.Length);

            if (index >= chars.Length)
                break;

            currentLat += (sum & 1) == 1 ? ~(sum >> 1) : sum >> 1;

            //calculate next longitude
            sum = 0;
            shifter = 0;
            do
            {
                next5bits = chars[index++] - 63;
                sum |= (next5bits & 31) << shifter;
                shifter += 5;
            } while (next5bits >= 32 && index < chars.Length);

            if (index >= chars.Length && next5bits >= 32)
                break;

            currentLng += (sum & 1) == 1 ? ~(sum >> 1) : sum >> 1;

            yield return new Coordinate(Convert.ToDouble(currentLng) / 1E5, Convert.ToDouble(currentLat) / 1E5);
        }
    }

    /// <summary>
    /// Encodes coordinates as a Google/Strava polyline at 1e-5 precision — the inverse of
    /// <see cref="DecodePolyline"/>. Returns null for a null or empty sequence so callers
    /// can emit a null wire value for unresolvable geometry.
    /// </summary>
    public static string? EncodePolyline(IEnumerable<Coordinate>? coordinates)
    {
        var points = coordinates?.ToList();
        if (points is null || points.Count == 0)
            return null;

        var builder = new StringBuilder();
        int previousLat = 0;
        int previousLng = 0;

        foreach (var point in points)
        {
            var lat = (int)Math.Round(point.Lat * 1e5, MidpointRounding.AwayFromZero);
            var lng = (int)Math.Round(point.Lng * 1e5, MidpointRounding.AwayFromZero);
            AppendDelta(builder, lat - previousLat);
            AppendDelta(builder, lng - previousLng);
            previousLat = lat;
            previousLng = lng;
        }

        return builder.ToString();
    }

    private static void AppendDelta(StringBuilder builder, int delta)
    {
        // Zig-zag: left-shift and invert negative deltas so the sign rides in bit 0.
        var value = delta < 0 ? ~(delta << 1) : delta << 1;
        do
        {
            var chunk = value & 0x1f;
            value >>= 5;
            if (value != 0)
                chunk |= 0x20;
            builder.Append((char)(chunk + 63));
        } while (value != 0);
    }

    public static Coordinate ShiftCoordinate(Coordinate coordinate, double shiftLonMetres, double shiftLatMetres)
    {
        const float earthCircumferencePoles = 40007863;
        const float metersPerDegreeLat = earthCircumferencePoles / 360;

        double latitude = coordinate.Lat;
        double longitude = coordinate.Lng;

        double latInRadians = Radians(latitude);

        double deltaLat = shiftLatMetres / metersPerDegreeLat;
        double deltaLon = shiftLonMetres / (metersPerDegreeLat * Math.Cos(latInRadians));

        double newLatitude = latitude + deltaLat;
        double newLongitude = longitude + deltaLon;

        return new Coordinate(newLongitude, newLatitude);
    }
}
