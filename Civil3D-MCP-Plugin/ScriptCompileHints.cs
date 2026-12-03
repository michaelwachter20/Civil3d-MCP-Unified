// ScriptCompileHints.cs - part of the Roslyn code-execution engine. ScriptEngine.CompileCore calls For when a script
// doesn't compile and adds the hints under the compiler's errors, so the AI can fix a misspelt member or a missing
// namespace in the next call instead of spending a round looking it up. Works only on the failed compilation's own
// symbols (the references every script already has): no reflection, no assembly loading, no drawing.
// The idea of fix-pointing compile hints comes from nezolder/civil3d-mcp-roslyn (MIT, ScriptDiagnostics.cs); this is
// written for this engine and resolves names through Roslyn's symbol tables rather than reflection.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SymbolAccessibility = Microsoft.CodeAnalysis.Accessibility;

namespace Civil3DMcpPlugin;

/// <summary>
/// Turns the compiler's "no such member" and "no such name" errors into short hints: the closest member names of the
/// type (inherited ones included), or the namespace that declares a type of that name. Best effort: a hint that can't
/// be worked out is left out, and nothing here can fail the call.
/// </summary>
internal static class ScriptCompileHints
{
  private const int MaxHints = 8;
  private const int MaxSimilarMembers = 5;
  private const int MaxNamespaces = 3;

  /// <summary>Namespace trees searched for a type the script names but didn't import.</summary>
  private static readonly string[] NamespaceRoots = { "Autodesk", "System" };

  /// <summary>
  /// The hints for <paramref name="errors"/> of <paramref name="compilation"/>, at most eight, each once. CS1061 and
  /// CS0117 (no such member) give the closest members; CS0246 and CS0103 (no such type or name) give the namespaces
  /// that declare a public type of that name; CS0118 (a namespace used as a type) gives the type's full name. Empty
  /// when there is nothing useful to say.
  /// </summary>
  public static IReadOnlyList<string> For(Compilation compilation, IEnumerable<Diagnostic> errors)
  {
    var hints = new List<string>();
    try
    {
      foreach (var error in errors)
      {
        if (hints.Count >= MaxHints) break;
        var hint = error.Id switch
        {
          "CS1061" or "CS0117" => MissingMember(compilation, error),
          "CS0246" or "CS0103" => MissingType(compilation, error),
          "CS0118" => NamespaceUsedAsType(compilation, error),
          _ => null,
        };
        if (hint != null && !hints.Contains(hint)) hints.Add(hint);
      }
    }
    catch (Exception)
    {
      // Hints are a help; the compiler's own errors are still reported.
    }

    return hints;
  }

  /// <summary>"Alignment has no member 'StationOfset'. Closest: StationOffset, ..." from the receiver's type.</summary>
  private static string? MissingMember(Compilation compilation, Diagnostic error)
  {
    var tree = error.Location.SourceTree;
    if (tree == null) return null;
    var access = tree.GetRoot()
      .FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true)
      .AncestorsAndSelf()
      .OfType<MemberAccessExpressionSyntax>()
      .FirstOrDefault();
    if (access == null) return null;

    var model = compilation.GetSemanticModel(tree);
    var type = model.GetTypeInfo(access.Expression).Type ?? model.GetSymbolInfo(access.Expression).Symbol as ITypeSymbol;
    if (type == null || type.TypeKind == TypeKind.Error) return null;

    var missing = access.Name.Identifier.ValueText;
    var closest = PublicMemberNames(type)
      .Select(name => (Name: name, Distance: Distance(name, missing)))
      .Where(candidate => IsClose(candidate.Name, missing, candidate.Distance))
      .OrderBy(candidate => candidate.Distance)
      .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
      .Take(MaxSimilarMembers)
      .Select(candidate => candidate.Name)
      .ToList();
    if (closest.Count == 0) return null;

    return $"{type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)} has no member '{missing}'. " +
      $"Closest (inherited included): {string.Join(", ", closest)}.";
  }

  /// <summary>"'PlotFactory' is a type in Autodesk.AutoCAD.PlottingServices: ..." for a name the script didn't import.</summary>
  private static string? MissingType(Compilation compilation, Diagnostic error)
  {
    var tree = error.Location.SourceTree;
    if (tree == null) return null;
    var name = tree.GetRoot()
      .FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true)
      .AncestorsAndSelf()
      .OfType<SimpleNameSyntax>()
      .FirstOrDefault()?
      .Identifier.ValueText;
    if (string.IsNullOrEmpty(name)) return null;

    var namespaces = new List<string>();
    foreach (var root in NamespaceRoots)
    {
      var rootSymbol = compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(ns => ns.Name == root);
      if (rootSymbol != null) CollectNamespacesDeclaring(rootSymbol, name, namespaces);
      if (namespaces.Count >= MaxNamespaces) break;
    }

    if (namespaces.Count == 0) return ClosestTypeNames(compilation, name);
    return $"'{name}' is a type in {string.Join(", ", namespaces.Take(MaxNamespaces))}: write the full name " +
      $"({namespaces[0]}.{name}) or add `using {namespaces[0]};` at the top.";
  }

  /// <summary>
  /// "'Subassembly' is also a namespace: write Autodesk.Civil.DatabaseServices.Subassembly ..." for CS0118, a type name
  /// that an imported namespace of the same name hides (Autodesk.Civil has a Subassembly namespace).
  /// </summary>
  private static string? NamespaceUsedAsType(Compilation compilation, Diagnostic error)
  {
    var tree = error.Location.SourceTree;
    if (tree == null) return null;
    var name = tree.GetRoot()
      .FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true)
      .AncestorsAndSelf()
      .OfType<SimpleNameSyntax>()
      .FirstOrDefault()?
      .Identifier.ValueText;
    if (string.IsNullOrEmpty(name)) return null;

    var namespaces = new List<string>();
    foreach (var root in NamespaceRoots)
    {
      var rootSymbol = compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(ns => ns.Name == root);
      if (rootSymbol != null) CollectNamespacesDeclaring(rootSymbol, name, namespaces);
      if (namespaces.Count >= MaxNamespaces) break;
    }

    if (namespaces.Count == 0) return null;
    var full = $"{namespaces[0]}.{name}";
    return $"'{name}' is also a namespace, which hides the type: write the full name ({full}) or add an alias at the " +
      $"top, e.g. `using {name}Type = {full};`.";
  }

  /// <summary>
  /// "No type 'TinSurfce'. Closest Autodesk types: TinSurface (Autodesk.Civil.DatabaseServices)" for a misspelt type
  /// name: lists the Autodesk namespaces' public type names once (only when the exact name is nowhere) and keeps the
  /// closest.
  /// </summary>
  private static string? ClosestTypeNames(Compilation compilation, string name)
  {
    var root = compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(ns => ns.Name == "Autodesk");
    if (root == null || name.Length < 3) return null;
    var candidates = new List<INamedTypeSymbol>();
    CollectTypes(root, candidates);
    var closest = candidates
      .Select(type => (Type: type, Distance: Distance(type.Name, name)))
      .Where(candidate => candidate.Distance <= Math.Max(1, name.Length / 3))
      .OrderBy(candidate => candidate.Distance)
      .ThenBy(candidate => candidate.Type.Name, StringComparer.Ordinal)
      .Take(MaxSimilarMembers)
      .Select(candidate => $"{candidate.Type.Name} ({candidate.Type.ContainingNamespace.ToDisplayString()})")
      .Distinct()
      .ToList();
    return closest.Count == 0 ? null : $"No type '{name}'. Closest Autodesk types: {string.Join(", ", closest)}.";

    static void CollectTypes(INamespaceSymbol ns, List<INamedTypeSymbol> into)
    {
      into.AddRange(ns.GetTypeMembers().Where(type => type.DeclaredAccessibility == SymbolAccessibility.Public));
      foreach (var child in ns.GetNamespaceMembers()) CollectTypes(child, into);
    }
  }

  /// <summary>Walks namespaces only (cheap: types are looked up by name, never listed) and notes those declaring a
  /// public top-level type called <paramref name="typeName"/>.</summary>
  private static void CollectNamespacesDeclaring(INamespaceSymbol ns, string typeName, List<string> found)
  {
    if (found.Count >= MaxNamespaces) return;
    if (ns.GetTypeMembers(typeName).Any(type => type.DeclaredAccessibility == SymbolAccessibility.Public))
    {
      found.Add(ns.ToDisplayString());
    }

    foreach (var child in ns.GetNamespaceMembers())
    {
      CollectNamespacesDeclaring(child, typeName, found);
    }
  }

  /// <summary>Public property, field, event and ordinary method names of the type, its base types and interfaces.</summary>
  private static IEnumerable<string> PublicMemberNames(ITypeSymbol type)
  {
    var types = new List<ITypeSymbol>();
    for (var current = type; current != null; current = current.BaseType) types.Add(current);
    types.AddRange(type.AllInterfaces);
    return types
      .SelectMany(candidate => candidate.GetMembers())
      .Where(member => member.DeclaredAccessibility == SymbolAccessibility.Public && member.CanBeReferencedByName)
      .Where(member => member is IPropertySymbol or IFieldSymbol or IEventSymbol
        || member is IMethodSymbol { MethodKind: MethodKind.Ordinary })
      .Select(member => member.Name)
      .Distinct(StringComparer.Ordinal);
  }

  /// <summary>Close enough to be the name meant: one contains the other (3+ letters), or a third of the letters differ at most.</summary>
  private static bool IsClose(string candidate, string missing, int distance)
  {
    if (candidate.Length >= 3 && missing.Length >= 3
      && (candidate.Contains(missing, StringComparison.OrdinalIgnoreCase) || missing.Contains(candidate, StringComparison.OrdinalIgnoreCase)))
    {
      return true;
    }

    return distance <= Math.Max(1, missing.Length / 3);
  }

  /// <summary>Case-insensitive edit distance where swapping two neighbouring letters counts as one edit.</summary>
  internal static int Distance(string left, string right)
  {
    var a = left.ToLowerInvariant();
    var b = right.ToLowerInvariant();
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
    for (var j = 0; j <= b.Length; j++) d[0, j] = j;
    for (var i = 1; i <= a.Length; i++)
    {
      for (var j = 1; j <= b.Length; j++)
      {
        var cost = a[i - 1] == b[j - 1] ? 0 : 1;
        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
        if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
        {
          d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
      }
    }

    return d[a.Length, b.Length];
  }
}
