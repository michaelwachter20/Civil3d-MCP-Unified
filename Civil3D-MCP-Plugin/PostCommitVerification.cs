// PostCommitVerification.cs - "never report a write that wasn't verified". While a write handler runs inside
// CivilExecution.WriteAsync it registers what it promised (Expect*: this object's name, this elevation, this object
// exists); after the commit CivilExecution re-reads each one in a NEW open-close transaction and adds the result to the
// answer as `verified` (VerificationChecks.cs), with `verificationWarning` when something differs: the change was made,
// but the drawing doesn't hold what was asked (seen live: a manhole asked for rim 108.99 kept 112.26). An answer that
// names a `handle` is always checked to still exist. Main thread only; a check that throws is a failed check, and
// nothing here can fail the write. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, Verification.cs, WriteFlow.cs).
using Autodesk.AutoCAD.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>The post-commit checks of the write running on this thread.</summary>
internal static class PostCommitVerification
{
  /// <summary>One registered check: re-reads the object and judges the value it finds.</summary>
  private sealed record Pending(ObjectId Id, Func<DBObject?, VerificationCheck> Judge);

  [ThreadStatic] private static List<Pending>? _pending;

  /// <summary>Starts collecting for one write (CivilExecution, before the action).</summary>
  public static void Begin() => _pending = new List<Pending>();

  /// <summary>Drops whatever was collected (the write failed or was rolled back).</summary>
  public static void Abandon() => _pending = null;

  /// <summary>Registers a number the object should hold after the commit, read by <paramref name="read"/>.</summary>
  public static void ExpectNumber<T>(ObjectId id, string what, double requested, Func<T, double> read, double tolerance = 1e-6)
    where T : DBObject
  {
    _pending?.Add(new Pending(id, item => item is T typed
      ? VerificationCheck.Number(what, requested, SafeRead(() => read(typed)), tolerance)
      : VerificationCheck.Fact(what, false, "the object is gone")));
  }

  /// <summary>Registers a text the object should hold (ignoring case unless <paramref name="exactCase"/>).</summary>
  public static void ExpectText<T>(ObjectId id, string what, string requested, Func<T, string?> read, bool exactCase = false)
    where T : DBObject
  {
    _pending?.Add(new Pending(id, item => item is T typed
      ? VerificationCheck.Text(what, requested, SafeText(() => read(typed)), exactCase)
      : VerificationCheck.Fact(what, false, "the object is gone")));
  }

  /// <summary>Registers a fact about the object that should hold (<paramref name="holds"/> gets the re-read object).</summary>
  public static void ExpectFact<T>(ObjectId id, string what, Func<T, bool> holds, string? whyNot = null)
    where T : DBObject
  {
    _pending?.Add(new Pending(id, item => item is T typed
      ? VerificationCheck.Fact(what, SafeRead(() => holds(typed) ? 1d : 0d) == 1d, whyNot)
      : VerificationCheck.Fact(what, false, "the object is gone")));
  }

  /// <summary>
  /// After the commit: re-reads every registered check (and that an answer's <c>handle</c> exists) in a new
  /// open-close transaction and adds <c>verified</c> (and <c>verificationWarning</c> when something differs) to a
  /// dictionary answer. Other answers, and writes that registered nothing and name no handle, are left as they are.
  /// </summary>
  public static T Finish<T>(Database database, T result)
  {
    var pending = _pending;
    _pending = null;
    try
    {
      if (result is not IDictionary<string, object?> answer) return result;
      var checks = new List<VerificationCheck>();
      using var reader = database.TransactionManager.StartOpenCloseTransaction();
      foreach (var check in pending ?? new List<Pending>())
      {
        checks.Add(Run(reader, check));
      }

      if (answer.TryGetValue("handle", out var handleValue) && handleValue is string handleText
        && long.TryParse(handleText, System.Globalization.NumberStyles.HexNumber, null, out var handleNumber))
      {
        var exists = database.TryGetObjectId(new Handle(handleNumber), out var id) && !id.IsNull && !id.IsErased;
        checks.Add(VerificationCheck.Fact($"object {handleText} exists", exists, "the object isn't in the drawing after the commit"));
      }

      reader.Commit();
      if (checks.Count == 0) return result;
      var verified = VerificationVerdict.ToAnswer(checks);
      answer["verified"] = verified;
      if (!Equals(verified["status"], "match"))
      {
        answer["verificationWarning"] =
          "The change was made, but re-reading the drawing found it doesn't hold everything asked for (see verified.details). " +
          "Tell the user and check before building on it.";
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("PostCommitVerification", $"Could not verify the write: {exception.Message}");
    }

    return result;
  }

  private static VerificationCheck Run(Transaction reader, Pending check)
  {
    try
    {
      var item = check.Id.IsNull || check.Id.IsErased ? null : reader.GetObject(check.Id, OpenMode.ForRead, false);
      return check.Judge(item);
    }
    catch (Exception exception)
    {
      return VerificationCheck.Fact("re-read", false, exception.Message);
    }
  }

  private static double? SafeRead(Func<double> read)
  {
    try { return read(); }
    catch (Exception) { return null; }
  }

  private static string? SafeText(Func<string?> read)
  {
    try { return read(); }
    catch (Exception) { return null; }
  }
}
