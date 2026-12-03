// VerificationChecks.cs - how a write's result is judged after the commit (PostCommitVerification.cs): each check
// compares what was asked for with what the drawing holds when re-read in a new transaction, and the set's status is
// match (all verified), partial or mismatch; an empty set is "unverified", never a pass. Plain C# with no Autodesk
// types, so the .NET harness checks it. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, Verification.cs),
// written for this plugin.

namespace Civil3DMcpPlugin;

/// <summary>One post-commit check: what, the value asked for, the value re-read, whether they agree, and why not.</summary>
internal sealed record VerificationCheck(string What, object? Requested, object? Actual, bool Verified, string? Note)
{
  /// <summary>Numbers agree within <paramref name="tolerance"/>; NaN or infinity never agrees.</summary>
  public static VerificationCheck Number(string what, double requested, double? actual, double tolerance)
  {
    var comparable = double.IsFinite(requested) && actual is { } value && double.IsFinite(value);
    var verified = comparable && Math.Abs(requested - actual!.Value) <= tolerance;
    return new VerificationCheck(what, requested, actual, verified,
      verified ? null : comparable ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"differs by {Math.Abs(requested - actual!.Value):0.######} (tolerance {tolerance})") : "not a finite number");
  }

  /// <summary>Texts agree, ignoring case unless <paramref name="exactCase"/> (a case-only rename needs it).</summary>
  public static VerificationCheck Text(string what, string? requested, string? actual, bool exactCase = false)
  {
    var verified = requested != null && actual != null
      && string.Equals(requested, actual, exactCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    return new VerificationCheck(what, requested, actual, verified, verified ? null : "differs");
  }

  /// <summary>A yes/no fact the write promised (e.g. "the object exists").</summary>
  public static VerificationCheck Fact(string what, bool holds, string? whyNot = null) =>
    new(what, true, holds, holds, holds ? null : whyNot ?? "not so after the commit");
}

/// <summary>The verdict on a set of checks.</summary>
internal static class VerificationVerdict
{
  /// <summary>"unverified" (no checks), "match", "partial" or "mismatch".</summary>
  public static string Status(IReadOnlyCollection<VerificationCheck> checks)
  {
    if (checks.Count == 0) return "unverified";
    var verified = checks.Count(check => check.Verified);
    return verified == checks.Count ? "match" : verified == 0 ? "mismatch" : "partial";
  }

  /// <summary>The answer's <c>verified</c> block: status, counts, and every check (failed ones first).</summary>
  public static Dictionary<string, object?> ToAnswer(IReadOnlyCollection<VerificationCheck> checks) => new()
  {
    ["status"] = Status(checks),
    ["checks"] = checks.Count,
    ["failed"] = checks.Count(check => !check.Verified),
    ["details"] = checks.OrderBy(check => check.Verified).Select(check => new Dictionary<string, object?>
    {
      ["what"] = check.What,
      ["requested"] = check.Requested,
      ["actual"] = check.Actual,
      ["verified"] = check.Verified,
      ["note"] = check.Note,
    }).ToList(),
    ["how"] = "Re-read from the drawing in a new transaction after the commit.",
  };
}
