// ViewportMath.cs - where a point of the drawing lands on a sheet through a plan viewport, and back. Used by
// ViewportCommands (convertSheetPoints, and keeping a viewport's middle when it is turned). No Autodesk types, so
// tests/FileBoundaryHarness checks it with worked-out numbers.
namespace Civil3DMcpPlugin;

/// <summary>
/// A plan viewport: its middle on the sheet, its view centre (in the turned view's own axes, from the target), the
/// target in the drawing, the twist in radians and the scale (sheet units per drawing unit).
/// </summary>
internal readonly record struct PlanView(
  double PaperX, double PaperY, double Width, double Height, double ViewX, double ViewY, double TargetX, double TargetY, double Twist, double Scale)
{
  /// <summary>The sheet point where drawing point (x, y) shows.</summary>
  public (double X, double Y) ToPaper(double x, double y)
  {
    var (dx, dy) = (x - TargetX, y - TargetY);
    var (cos, sin) = (Math.Cos(Twist), Math.Sin(Twist));
    return (PaperX + Scale * (dx * cos - dy * sin - ViewX), PaperY + Scale * (dx * sin + dy * cos - ViewY));
  }

  /// <summary>The drawing point that shows at sheet point (x, y).</summary>
  public (double X, double Y) ToWorld(double x, double y)
  {
    var (vx, vy) = ((x - PaperX) / Scale + ViewX, (y - PaperY) / Scale + ViewY);
    var (cos, sin) = (Math.Cos(Twist), Math.Sin(Twist));
    return (TargetX + vx * cos + vy * sin, TargetY - vx * sin + vy * cos);
  }

  /// <summary>Whether sheet point (x, y) is inside the viewport's rectangle (a clipped outline isn't looked at).</summary>
  public bool Holds(double x, double y) =>
    Math.Abs(x - PaperX) <= Width / 2 + 1e-9 && Math.Abs(y - PaperY) <= Height / 2 + 1e-9;
}