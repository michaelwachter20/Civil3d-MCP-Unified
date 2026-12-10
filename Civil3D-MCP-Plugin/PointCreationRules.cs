// What counts as the AI making or deleting COGO points, for the "points only when the user asks" rule.
// PointCreationGate asks the user in a Civil 3D window before such work runs; this file only decides whether the
// work touches points: C# code (civil3d_execute, saved scripts; ScriptCommands) that calls Add* or Remove*/Clear on
// the CogoPoints collection or a variable holding it, hands the collection to other code, or erases a CogoPoint, and
// the AutoCAD commands that make points (acad_command). IMPORTPOINTS is not listed: that is Civil 3D's own importer.
// A text check, so it errs toward asking. No Autodesk or WPF types, so tests/FileBoundaryHarness compiles and tests
// it without Civil 3D; no drawing or file access.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>
/// What counts as the AI making or deleting COGO points, for PointCreationGate: a script calling CogoPoints.Add or
/// CogoPoints.Remove, and Civil 3D's point-making commands. Kept apart from the gate (no Autodesk or window types) so
/// the file-boundary harness tests it without Civil 3D.
/// </summary>
public static class PointCreationRules
{
  // The point collection itself, or a variable holding it (`var pts = CivilDoc.CogoPoints;`,
  // `CogoPointCollection pts = ...`), so `pts.Add(...)` counts as well as `CivilDoc.CogoPoints.Add(...)`. An Add on
  // anything else (a list, an ObjectIdCollection) does not: before, any Add in a script that also used CogoPoints asked
  // "create points?", even for a script that only deleted points and listed point groups.
  // Any assignment whose value is the collection itself (not a member of it), however it is reached:
  // `= CivilDocument.GetCivilDocument(Database).CogoPoints;`, `= CivilDoc?.CogoPoints;`, `= ... as CogoPointCollection;`
  // slipped past the plain dotted path this used to need, so points were made or deleted with no window (plugin audit
  // 2026-12-10).
  private static readonly Regex Alias = new(@"\b(\w+)\s*=[^;=]*\bCogoPoints\b(?!\s*\??\s*\.)[^;]*;|\bCogoPointCollection\s+(\w+)\b", RegexOptions.Compiled);

  // The collection handed on to other code (a method argument, a tuple): what is done with it there can't be seen, so
  // it errs toward asking. A foreach over it (`in CivilDoc.CogoPoints)`) is only reading.
  private static readonly Regex HandedOn = new(@"(?<!\bin\s+[\w\.]*)\bCogoPoints\s*[,)]", RegexOptions.Compiled);

  // A CogoPoint object erased directly, or anything erased in code that walks the collection (`foreach (ObjectId id in
  // CivilDoc.CogoPoints) ... .Erase()`; `\bCogoPoint\b` didn't match the word CogoPoints): deletes a point too. It
  // errs toward asking (plugin audit 2026-12-10).
  private static readonly Regex ErasesPoint = new(@"\bCogoPoints?\b[\s\S]*\.\s*Erase\s*\(", RegexOptions.Compiled);

  // Civil 3D's point-making commands (not IMPORTPOINTS: that is its own importer, with its own dialog).
  private static readonly HashSet<string> CreateCommands = new(StringComparer.OrdinalIgnoreCase)
  {
    "CREATEPOINTS", "AECCCREATEPOINTS", "CREATEPOINTMANUAL", "AECCCREATEPOINTMANUAL", "CREATEPOINTSPOLYLINEVERTICES",
  };

  /// <summary>"CogoPoints" plus every variable name the code assigns the collection to.</summary>
  private static IEnumerable<string> CollectionNames(string code) =>
    new[] { "CogoPoints" }.Concat(Alias.Matches(code).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));

  /// <summary>True when the code calls one of <paramref name="methods"/> (a regex alternation) on the collection or
  /// one of its aliases.</summary>
  private static bool CallsOnCollection(string code, string methods) =>
    // "?." and a method group (`Func<...> add = CivilDoc.CogoPoints.Add;`) count too: both made points without asking.
    CollectionNames(code).Any(name => Regex.IsMatch(code, $@"\b{Regex.Escape(name)}\s*\??\s*\.\s*(?:{methods})\b(?!\s*[\w.])"));

  /// <summary>True when <paramref name="code"/> (a script) makes COGO points.</summary>
  public static bool ScriptAddsPoints(string code) => CallsOnCollection(code, @"Add\w*") || HandedOn.IsMatch(code);

  /// <summary>True when <paramref name="code"/> (a script) deletes COGO points.</summary>
  public static bool ScriptRemovesPoints(string code) => CallsOnCollection(code, @"Remove\w*|Clear") || ErasesPoint.IsMatch(code);

  /// <summary>True when <paramref name="commandName"/> (without its _ . - prefixes) is one of Civil 3D's
  /// point-making commands: the listed ones, and any CREATEPOINT... / CREATEPT... command (CREATEPOINTAUTOMATIC,
  /// CREATEPOINTONGRID, CREATEPOINTSTATIONOFFSET, ...: five names were listed, so the rest asked nothing; plugin audit
  /// 2026-12-10), with or without the AECC prefix, except point groups and point clouds.</summary>
  public static bool IsCreateCommand(string commandName)
  {
    if (CreateCommands.Contains(commandName)) return true;
    var name = commandName.StartsWith("AECC", StringComparison.OrdinalIgnoreCase) ? commandName[4..] : commandName;
    var creates = name.StartsWith("CREATEPOINT", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CREATEPT", StringComparison.OrdinalIgnoreCase);
    return creates
      && !name.StartsWith("CREATEPOINTGROUP", StringComparison.OrdinalIgnoreCase)
      && !name.StartsWith("CREATEPOINTCLOUD", StringComparison.OrdinalIgnoreCase);
  }
}
