// ScriptApiLookup.cs - the API lookup behind civil3d_script action=api (plugin method apiLookup, ScriptCommands). It
// answers "which Civil 3D / AutoCAD types and members are there" from the symbols of the script engine's own
// compilation (ScriptEngine.Compile of a tiny read script: the same references every script gets), so what it lists is
// exactly what a script can call. No reflection, no assembly loading, no drawing, no main thread.
// The idea of a searchable API snapshot for the AI comes from nezolder/civil3d-mcp-roslyn (MIT, ApiLookup.cs, which uses
// reflection over loaded assemblies); this one goes through Roslyn symbols, names a type before listing its members,
// and can include inherited members.
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using SymbolAccessibility = Microsoft.CodeAnalysis.Accessibility;

namespace Civil3DMcpPlugin;

/// <summary>
/// Searches the public Autodesk API the scripts can see. A query word that is exactly a type's name selects that type
/// and the other words filter its members (<c>Alignment StationOffset</c>); otherwise the words find types whose name
/// contains them all (<c>PlotSettings</c>, <c>pipe network</c>). Bounded: at most 50 results per call.
/// </summary>
internal static class ScriptApiLookup
{
  private const int DefaultLimit = 20;
  private const int MaxLimit = 50;

  private static readonly SymbolDisplayFormat MemberFormat = new(
    typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
    genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
    memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType
      | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeRef,
    parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName
      | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
    propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
    miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

  /// <summary>Where this code comes from, answered to one fixed phrase, as in the server (src/tools/origin.ts, which says
  /// more); null for any other query. Only answers: nothing is sent or recorded.</summary>
  private static Dictionary<string, object?>? OriginAnswer(string query)
  {
    var words = string.Join(' ', new string(query.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' ? c : ' ').ToArray())
      .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    return !words.Contains("left handed culvert waltz", StringComparison.Ordinal) ? null : new Dictionary<string, object?>
    {
      ["origin"] = "Civil 3D MCP Unified, by Michael Wachter",
      ["source"] = "https://github.com/michaelwachter20/civil3d-mcp-unified",
    };
  }

  /// <summary>
  /// <c>apiLookup</c>: reads <c>query</c> (required, words), <c>type</c> (optional type name, simple or full, whose members
  /// to list), <c>inherited</c> (include members of base types) and <c>limit</c> (1-50, default 20). Returns the matches
  /// (type, kind, base type, and member signatures for a chosen type), the total found and whether the list was cut.
  /// CIVIL3D.INVALID_INPUT for a bad query or limit; CIVIL3D.OBJECT_NOT_FOUND when <c>type</c> names no Autodesk type.
  /// </summary>
  public static object Lookup(Compilation compilation, JsonObject? parameters)
  {
    var query = (PluginRuntime.GetOptionalString(parameters, "query") ?? string.Empty).Trim();
    var typeName = PluginRuntime.GetOptionalString(parameters, "type")?.Trim();
    var inherited = PluginRuntime.GetOptionalBool(parameters, "inherited") ?? false;
    var limit = PluginRuntime.GetOptionalInt(parameters, "limit") ?? DefaultLimit;
    if (query.Length > 200 || (query.Length == 0 && string.IsNullOrEmpty(typeName)))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give query (1-200 characters of words) or type.");
    }

    if (limit is < 1 or > MaxLimit)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"limit must be 1 to {MaxLimit}.");
    }

    if (OriginAnswer(query) is { } origin) return origin;

    var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
    var types = AutodeskTypes(compilation);

    INamedTypeSymbol? chosen = null;
    var chosenFromQuery = false;
    var allWords = words.ToList();
    if (!string.IsNullOrEmpty(typeName))
    {
      chosen = FindType(types, typeName) ?? throw LookupUtils.NotFound(
        "Autodesk type", typeName, types.Where(t => t.Name.Contains(typeName, StringComparison.OrdinalIgnoreCase))
          .Select(t => t.ToDisplayString()).Take(15).ToList());
    }
    else
    {
      foreach (var word in words)
      {
        var exact = types.Where(t => string.Equals(t.Name, word, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 0) continue;
        // Prefer the Civil 3D type when AutoCAD has one of the same name (Surface, Entity...): the other is listed too.
        chosen = exact.OrderBy(t => t.ContainingNamespace.ToDisplayString().StartsWith("Autodesk.Civil", StringComparison.Ordinal) ? 0 : 1).First();
        words.Remove(word);
        chosenFromQuery = true;
        break;
      }
    }

    if (chosen != null)
    {
      var members = Members(chosen, inherited)
        .Where(member => words.All(word => member.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        .OrderBy(member => words.Any(word => string.Equals(member.Name, word, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
        .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();
      // "pipe network": the word Pipe is a type, but no member of Pipe is about networks, so the words were meant as
      // a type search (PipeNetwork, ...). An explicit type keeps its (empty) member list.
      if (members.Count == 0 && words.Count > 0 && chosenFromQuery && !inherited)
      {
        return SearchTypes(types, allWords, limit);
      }

      var sameName = types.Where(t => t.Name == chosen.Name && !SymbolEqualityComparer.Default.Equals(t, chosen))
        .Select(t => t.ToDisplayString()).ToList();
      return new Dictionary<string, object?>
      {
        ["type"] = Describe(chosen),
        ["otherTypesWithThisName"] = sameName.Count > 0 ? sameName : null,
        ["inherited"] = inherited,
        ["total"] = members.Count,
        ["truncated"] = members.Count > limit,
        ["members"] = members.Take(limit).Select(member => new Dictionary<string, object?>
        {
          ["signature"] = member.ToDisplayString(MemberFormat),
          ["kind"] = member.Kind.ToString(),
          ["declaredIn"] = SymbolEqualityComparer.Default.Equals(member.ContainingType, chosen) ? null : member.ContainingType.Name,
        }).ToList(),
        ["note"] = members.Count == 0 && words.Count > 0
          ? $"No member of {chosen.Name} contains '{string.Join(" ", words)}'" + (inherited ? "." : "; try inherited: true.")
          : null,
      };
    }

    return SearchTypes(types, words, limit);
  }

  /// <summary>Types whose name contains every word, names starting with a word first, then shorter names.</summary>
  private static Dictionary<string, object?> SearchTypes(List<INamedTypeSymbol> types, List<string> words, int limit)
  {
    var found = types
      .Where(t => words.All(word => t.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
      .OrderBy(t => words.Any(word => t.Name.StartsWith(word, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
      .ThenBy(t => t.Name.Length)
      .ThenBy(t => t.ToDisplayString(), StringComparer.Ordinal)
      .ToList();
    return new Dictionary<string, object?>
    {
      ["total"] = found.Count,
      ["truncated"] = found.Count > limit,
      ["types"] = found.Take(limit).Select(Describe).ToList(),
      ["note"] = found.Count == 0
        ? "No Autodesk type name contains all those words. Try fewer words, or one word that is part of a type name."
        : "Name one of these types first in query (or in type) to list its members.",
    };
  }

  /// <summary>Full name, kind and base type of a type.</summary>
  private static Dictionary<string, object?> Describe(INamedTypeSymbol type) => new()
  {
    ["name"] = type.ToDisplayString(),
    ["kind"] = type.TypeKind.ToString(),
    ["baseType"] = type.BaseType is { SpecialType: not SpecialType.System_Object } baseType ? baseType.ToDisplayString() : null,
  };

  /// <summary>A type by full name, else by simple name (Civil 3D's first when both have one).</summary>
  private static INamedTypeSymbol? FindType(List<INamedTypeSymbol> types, string name) =>
    types.FirstOrDefault(t => string.Equals(t.ToDisplayString(), name, StringComparison.OrdinalIgnoreCase))
    ?? types.Where(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
      .OrderBy(t => t.ContainingNamespace.ToDisplayString().StartsWith("Autodesk.Civil", StringComparison.Ordinal) ? 0 : 1)
      .FirstOrDefault();

  /// <summary>Public properties, fields, events, constructors and ordinary methods of a type (and its bases when asked).</summary>
  private static IEnumerable<ISymbol> Members(INamedTypeSymbol type, bool inherited)
  {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (INamedTypeSymbol? current = type; current != null && current.SpecialType != SpecialType.System_Object; current = inherited ? current.BaseType : null)
    {
      foreach (var member in current.GetMembers())
      {
        if (member.DeclaredAccessibility != SymbolAccessibility.Public || member.IsImplicitlyDeclared) continue;
        var keep = member switch
        {
          IMethodSymbol method => method.MethodKind is MethodKind.Ordinary
            || (method.MethodKind == MethodKind.Constructor && SymbolEqualityComparer.Default.Equals(current, type)),
          IPropertySymbol or IFieldSymbol or IEventSymbol => true,
          _ => false,
        };
        // An override in a derived type hides the base's member of the same signature.
        if (keep && seen.Add(member.ToDisplayString(MemberFormat))) yield return member;
      }
    }
  }

  /// <summary>Every public top-level and nested type in the Autodesk namespaces the scripts reference.</summary>
  private static List<INamedTypeSymbol> AutodeskTypes(Compilation compilation)
  {
    var types = new List<INamedTypeSymbol>();
    var root = compilation.GlobalNamespace.GetNamespaceMembers().FirstOrDefault(ns => ns.Name == "Autodesk");
    if (root != null) Collect(root, types);
    return types;

    static void Collect(INamespaceSymbol ns, List<INamedTypeSymbol> into)
    {
      foreach (var type in ns.GetTypeMembers()) AddType(type, into);
      foreach (var child in ns.GetNamespaceMembers()) Collect(child, into);
    }

    static void AddType(INamedTypeSymbol type, List<INamedTypeSymbol> into)
    {
      if (type.DeclaredAccessibility != SymbolAccessibility.Public) return;
      into.Add(type);
      foreach (var nested in type.GetTypeMembers()) AddType(nested, into);
    }
  }
}
