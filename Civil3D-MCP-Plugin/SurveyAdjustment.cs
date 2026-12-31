// SurveyAdjustment.cs - a horizontal least-squares adjustment of survey angles, azimuths and distances, for
// SurveyCommands.CheckSurveyNetworkAsync: Civil 3D's survey interface can't run its own (only the Survey tab can), so this
// works the numbers out as a check and changes nothing. Plane coordinates, one length unit throughout, azimuths clockwise
// from north in radians. No Autodesk types: tests/FileBoundaryHarness checks it against worked-out figures.
namespace Civil3DMcpPlugin;

internal static class SurveyAdjustment
{
  /// <summary>
  /// One measurement from <c>At</c> to <c>To</c>: an angle (clockwise from <c>Back</c> to <c>To</c>), an azimuth or a
  /// distance, with its expected error (one sigma, radians or length).
  /// </summary>
  internal sealed record Measurement(string Kind, int At, int To, int Back, double Value, double Sigma)
  {
    public const string Angle = "angle", Azimuth = "azimuth", Distance = "distance";
  }

  /// <summary>An adjusted point: where it ends up, how far it moved from the start, and its expected error east and north.</summary>
  internal sealed record Adjusted(int Point, double Easting, double Northing, double ShiftEast, double ShiftNorth, double SigmaEast, double SigmaNorth);

  /// <summary>What a measurement misses the adjusted points by (measured minus adjusted), and that as a number of its own sigmas,
  /// allowing for how well the others check it; null when nothing else checks it.</summary>
  internal sealed record Residual(Measurement Of, double Miss, double? Sigmas);

  /// <summary><c>ReferenceFactor</c> near 1 means the misses are as big as expected; <c>Low</c> and <c>High</c> are its 95 % limits.</summary>
  internal sealed record Outcome(
    IReadOnlyList<Adjusted> Points, IReadOnlyList<Residual> Residuals, int Redundancy, double ReferenceFactor, double Low, double High, int Rounds);

  /// <summary>
  /// Adjusts the points in <paramref name="free"/>, holding every other one of <paramref name="start"/> where it is.
  /// Throws InvalidOperationException, saying why in plain words, when the measurements don't fix every free point or the
  /// rounds don't settle (start coordinates far off, or a gross mistake).
  /// </summary>
  internal static Outcome Solve(IReadOnlyDictionary<int, (double E, double N)> start, IReadOnlyCollection<int> free, IReadOnlyList<Measurement> measurements)
  {
    var order = free.Distinct().OrderBy(point => point).ToList();
    var column = order.Select((point, index) => (point, index)).ToDictionary(one => one.point, one => 2 * one.index);
    var size = 2 * order.Count;
    if (size == 0) throw new InvalidOperationException("no point is free to adjust: every point measured more than once is a control point");
    var now = start.ToDictionary(one => one.Key, one => one.Value);
    double[,]? inverse = null;
    var rounds = 0;
    for (; ; )
    {
      if (++rounds > 25) throw new InvalidOperationException("the points kept moving after 25 rounds: the coordinates to start from are far off, or a measurement is grossly wrong");
      var normal = new double[size, size];
      var right = new double[size];
      foreach (var one in measurements)
      {
        var row = Row(one, now, column, out var computed);
        var miss = Miss(one, computed);
        var weight = 1 / (one.Sigma * one.Sigma);
        foreach (var (i, a) in row)
        {
          right[i] += weight * a * miss;
          foreach (var (j, b) in row) normal[i, j] += weight * a * b;
        }
      }

      inverse = Invert(normal, order);
      var largest = 0.0;
      for (var index = 0; index < order.Count; index++)
      {
        double east = 0, north = 0;
        for (var j = 0; j < size; j++)
        {
          east += inverse[2 * index, j] * right[j];
          north += inverse[2 * index + 1, j] * right[j];
        }

        var (e, n) = now[order[index]];
        now[order[index]] = (e + east, n + north);
        largest = Math.Max(largest, Math.Abs(east) + Math.Abs(north));
      }

      if (largest < 1e-7) break;
      if (!double.IsFinite(largest)) throw new InvalidOperationException("the points ran away: the coordinates to start from are far off, or a measurement is grossly wrong");
    }

    var redundancy = measurements.Count - size;
    var residuals = new List<Residual>();
    var sum = 0.0;
    foreach (var one in measurements)
    {
      var row = Row(one, now, column, out var computed);
      var miss = Miss(one, computed);
      sum += miss * miss / (one.Sigma * one.Sigma);
      // How much of this measurement the others check: 0 when the point hangs on it alone.
      var spread = row.Sum(a => row.Sum(b => a.Factor * inverse[a.Column, b.Column] * b.Factor));
      var checkedPart = 1 - spread / (one.Sigma * one.Sigma);
      residuals.Add(new Residual(one, miss, checkedPart > 1e-6 ? miss / (one.Sigma * Math.Sqrt(checkedPart)) : null));
    }

    var factor = redundancy > 0 ? Math.Sqrt(sum / redundancy) : 0;
    var (low, high) = redundancy > 0 ? (Math.Sqrt(ChiSquare(redundancy, -1.959964) / redundancy), Math.Sqrt(ChiSquare(redundancy, 1.959964) / redundancy)) : (0, 0);
    var points = order.Select((point, index) => new Adjusted(
      point, now[point].E, now[point].N, now[point].E - start[point].E, now[point].N - start[point].N,
      Math.Sqrt(inverse[2 * index, 2 * index]), Math.Sqrt(inverse[2 * index + 1, 2 * index + 1]))).ToList();
    return new Outcome(points, residuals, Math.Max(redundancy, 0), factor, low, high, rounds);
  }

  /// <summary>The azimuth from one point to another, clockwise from north, 0 to a full turn.</summary>
  internal static double Azimuth((double E, double N) from, (double E, double N) to)
  {
    var azimuth = Math.Atan2(to.E - from.E, to.N - from.N);
    return azimuth < 0 ? azimuth + 2 * Math.PI : azimuth;
  }

  internal static double Distance((double E, double N) from, (double E, double N) to) => Math.Sqrt(Math.Pow(to.E - from.E, 2) + Math.Pow(to.N - from.N, 2));

  private static double Miss(Measurement one, double computed) => one.Kind == Measurement.Distance ? one.Value - computed : Math.IEEERemainder(one.Value - computed, 2 * Math.PI);

  /// <summary>How the measurement changes with each free coordinate, and its value at the points as they are now.</summary>
  private static List<(int Column, double Factor)> Row(
    Measurement one, IReadOnlyDictionary<int, (double E, double N)> now, IReadOnlyDictionary<int, int> column, out double computed)
  {
    var row = new List<(int Column, double Factor)>();
    void Add(int point, double east, double north)
    {
      if (!column.TryGetValue(point, out var at)) return;
      Put(at, east);
      Put(at + 1, north);
    }

    void Put(int at, double factor)
    {
      var there = row.FindIndex(item => item.Column == at);
      if (there < 0) row.Add((at, factor));
      else row[there] = (at, row[there].Factor + factor);
    }

    void AddDirection(int to, double sign)
    {
      var (e, n) = (now[to].E - now[one.At].E, now[to].N - now[one.At].N);
      var square = e * e + n * n;
      Add(to, sign * n / square, -sign * e / square);
      Add(one.At, -sign * n / square, sign * e / square);
    }

    if (one.Kind == Measurement.Distance)
    {
      var length = computed = Distance(now[one.At], now[one.To]);
      var (e, n) = ((now[one.To].E - now[one.At].E) / length, (now[one.To].N - now[one.At].N) / length);
      Add(one.To, e, n);
      Add(one.At, -e, -n);
      return row;
    }

    computed = Azimuth(now[one.At], now[one.To]);
    AddDirection(one.To, 1);
    if (one.Kind == Measurement.Angle)
    {
      computed -= Azimuth(now[one.At], now[one.Back]);
      AddDirection(one.Back, -1);
    }

    return row;
  }

  /// <summary>Gauss-Jordan with the largest pivot. A pivot that all but vanishes is a point the measurements leave loose.</summary>
  private static double[,] Invert(double[,] matrix, IReadOnlyList<int> order)
  {
    var size = matrix.GetLength(0);
    // Scaled so every diagonal is 1: angles and distances differ by many powers of ten.
    var scale = new double[size];
    for (var i = 0; i < size; i++)
    {
      if (!(matrix[i, i] > 0)) throw Loose(order[i / 2]);
      scale[i] = 1 / Math.Sqrt(matrix[i, i]);
    }

    var work = new double[size, size];
    var inverse = new double[size, size];
    for (var i = 0; i < size; i++)
    {
      inverse[i, i] = 1;
      for (var j = 0; j < size; j++) work[i, j] = matrix[i, j] * scale[i] * scale[j];
    }

    // Symmetric and positive when every point is fixed, so the diagonal can be the pivot.
    for (var pivot = 0; pivot < size; pivot++)
    {
      var value = work[pivot, pivot];
      if (!(value > 1e-11)) throw Loose(order[pivot / 2]);
      for (var j = 0; j < size; j++)
      {
        work[pivot, j] /= value;
        inverse[pivot, j] /= value;
      }

      for (var i = 0; i < size; i++)
      {
        if (i == pivot || work[i, pivot] == 0) continue;
        var factor = work[i, pivot];
        for (var j = 0; j < size; j++)
        {
          work[i, j] -= factor * work[pivot, j];
          inverse[i, j] -= factor * inverse[pivot, j];
        }
      }
    }

    for (var i = 0; i < size; i++) for (var j = 0; j < size; j++) inverse[i, j] *= scale[i] * scale[j];
    return inverse;
  }

  private static InvalidOperationException Loose(int point) =>
    new($"the measurements don't fix point {point}: it needs an angle and a distance, or two of either from different points, tied to at least two control points (or one and an azimuth)");

  /// <summary>The chi-square value at a normal deviate <paramref name="z"/> (Wilson and Hilferty), good to about 1 % from 3 degrees of freedom.</summary>
  private static double ChiSquare(int freedom, double z)
  {
    var part = 2.0 / (9 * freedom);
    return freedom * Math.Pow(Math.Max(0, 1 - part + z * Math.Sqrt(part)), 3);
  }
}