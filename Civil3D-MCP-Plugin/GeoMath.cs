// GeoMath.cs - the arithmetic of CoordinateSystemCommands.georeferenceReport: grid convergence, grid scale factor,
// elevation factor and combined factor at a point, from small steps transformed by Civil 3D. No Autodesk types and no
// drawing access, so tests/FileBoundaryHarness compiles this file and checks it without Civil 3D.
using System;

namespace Civil3DMcpPlugin;

/// <summary>
/// Georeference factors from three grid points Civil 3D gives back for one geographic point and two small steps
/// (north and east of it). Civil 3D's GeoCoordinateSystem doesn't expose its ellipsoid's radii, so the radii of
/// curvature are on GRS80 (NAD83's ellipsoid; WGS84 differs from it in the ninth decimal of a scale factor).
/// </summary>
public static class GeoMath
{
  /// <summary>GRS80 semi-major axis, metres.</summary>
  public const double SemiMajor = 6378137.0;

  /// <summary>GRS80 flattening.</summary>
  public const double Flattening = 1 / 298.257222101;

  private static readonly double E2 = Flattening * (2 - Flattening);

  /// <summary>The meridian radius M and prime-vertical radius N (metres) at latitude <paramref name="latitudeDegrees"/>.</summary>
  public static (double Meridian, double PrimeVertical) Radii(double latitudeDegrees)
  {
    var phi = latitudeDegrees * Math.PI / 180;
    var w = Math.Sqrt(1 - E2 * Math.Sin(phi) * Math.Sin(phi));
    return (SemiMajor * (1 - E2) / (w * w * w), SemiMajor / w);
  }

  /// <summary>
  /// The convergence angle in degrees from the grid offset (<paramref name="dx"/>, <paramref name="dy"/>) of a small
  /// step due north: geodetic azimuth = grid azimuth + convergence. Positive where true north lies west of grid north
  /// (east of a Transverse Mercator central meridian).
  /// </summary>
  public static double ConvergenceDegrees(double dx, double dy) => -Math.Atan2(dx, dy) * 180 / Math.PI;

  /// <summary>
  /// The grid (point) scale factor: grid length of a small step over its length on the ellipsoid. The north step of
  /// <paramref name="stepDegrees"/> in latitude is M·Δφ long on the ellipsoid, the east step N·cos φ·Δλ; for a
  /// conformal projection both give the same factor, so their mean is returned. Grid lengths are in metres.
  /// </summary>
  public static double GridScaleFactor(double northGridMetres, double eastGridMetres, double latitudeDegrees, double stepDegrees)
  {
    var (m, n) = Radii(latitudeDegrees);
    var step = stepDegrees * Math.PI / 180;
    var north = northGridMetres / (m * step);
    var east = eastGridMetres / (n * Math.Cos(latitudeDegrees * Math.PI / 180) * step);
    return (north + east) / 2;
  }

  /// <summary>
  /// The elevation (sea-level) factor R / (R + h) for ellipsoid height <paramref name="ellipsoidHeightMetres"/>, with
  /// R the Gaussian mean radius √(M·N) at the latitude. Multiply a ground distance by it to bring it to the ellipsoid.
  /// </summary>
  public static double ElevationFactor(double ellipsoidHeightMetres, double latitudeDegrees)
  {
    var (m, n) = Radii(latitudeDegrees);
    var r = Math.Sqrt(m * n);
    return r / (r + ellipsoidHeightMetres);
  }
}
