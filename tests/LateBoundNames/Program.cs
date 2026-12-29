// Late-bound name check: the plugin reads some Civil 3D members by name, as strings, through the reflection helpers
// (Civil3DCompatibility.GetPropertyValue, CivilObjectUtils.GetAnyDouble, InvokeMethod, GetComProperty, ...). A name the
// installed Civil 3D doesn't have compiles fine and then quietly reads nothing: the 2026-12-10 plugin audit found three
// (Corridor "IsValid", pressure pipe "CoverDepth", ...), each a check that never fired. This tool lists every such
// call in Civil3D-MCP-Plugin/*.cs and looks its name up among the public members of Civil 3D 2027's managed and
// interop DLLs, read with System.Reflection.Metadata (nothing is loaded or run). A name found in no type is reported;
// a call that tries several names (fallbacks for other releases) is reported only when none of them exists. Found
// somewhere doesn't prove it's on the right type, so `--where` lists the types that have each name, for a reviewer.
// Fallback names kept on purpose are listed, with why, in known-fallbacks.txt next to this file.
//
// Usage: dotnet run --project tests/LateBoundNames -- [repoRoot] [--install "C:\Program Files\Autodesk\AutoCAD 2027"] [--where]
// Exit code 1 when a name is missing everywhere, 2 when the DLLs can't be found.
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

var arguments = args.ToList();
var where = arguments.Remove("--where");
var install = @"C:\Program Files\Autodesk\AutoCAD 2027";
var installIndex = arguments.IndexOf("--install");
if (installIndex >= 0 && installIndex + 1 < arguments.Count)
{
  install = arguments[installIndex + 1];
  arguments.RemoveRange(installIndex, 2);
}

var repo = arguments.Count > 0 ? arguments[0] : FindRepoRoot(Directory.GetCurrentDirectory());
var pluginFolder = Path.Combine(repo, "Civil3D-MCP-Plugin");
if (!Directory.Exists(pluginFolder))
{
  Console.Error.WriteLine($"No Civil3D-MCP-Plugin folder under '{repo}'. Pass the repository root.");
  return 2;
}

var dlls = ReferenceDlls(install).ToList();
if (!dlls.Any(path => Path.GetFileName(path).Equals("AeccDbMgd.dll", StringComparison.OrdinalIgnoreCase)))
{
  Console.Error.WriteLine($"Civil 3D 2027's DLLs weren't found under '{install}'. Pass --install <AutoCAD 2027 folder>.");
  return 2;
}

// name -> the types that have a public member of that name
var members = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
foreach (var dll in dlls) ReadMembers(dll, members);
Console.WriteLine($"Read {members.Count} member names from {dlls.Count} DLLs under {install}.");

// Names kept on purpose (fallbacks after a name that exists), each with its reason: known-fallbacks.txt.
var knownPath = Path.Combine(repo, "tests", "LateBoundNames", "known-fallbacks.txt");
var known = File.Exists(knownPath)
  ? File.ReadAllLines(knownPath).Select(line => line.Split('#')[0].Trim()).Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal)
  : new HashSet<string>(StringComparer.Ordinal);

var calls = FindCalls(pluginFolder).ToList();
var missing = 0;
foreach (var call in calls)
{
  var found = call.Names.Where(members.ContainsKey).ToList();
  if (found.Count == 0 && call.Names.All(known.Contains))
  {
    if (where) Console.WriteLine($"known    {call.File}:{call.Line}  {string.Join(", ", call.Names)} (a fallback, known-fallbacks.txt)");
  }
  else if (found.Count == 0)
  {
    missing++;
    Console.WriteLine($"MISSING  {call.File}:{call.Line}  {call.Helper}({string.Join(", ", call.Names.Select(name => $"\"{name}\""))})");
  }
  else if (where)
  {
    foreach (var name in found)
    {
      var types = members[name];
      Console.WriteLine($"ok       {call.File}:{call.Line}  \"{name}\" on {string.Join(", ", types.Take(6))}{(types.Count > 6 ? $" (+{types.Count - 6})" : "")}");
    }
  }
}

Console.WriteLine($"{calls.Count} late-bound calls checked; {missing} with a name Civil 3D 2027 doesn't have anywhere.");
return missing == 0 ? 0 : 1;

static string FindRepoRoot(string start)
{
  for (var folder = new DirectoryInfo(start); folder != null; folder = folder.Parent)
  {
    if (Directory.Exists(Path.Combine(folder.FullName, "Civil3D-MCP-Plugin"))) return folder.FullName;
  }

  return start;
}

// The plugin's references (AutoCAD and Civil 3D managed DLLs) and the COM interop DLLs GetComProperty reaches.
static IEnumerable<string> ReferenceDlls(string install)
{
  if (!Directory.Exists(install)) yield break;
  foreach (var pattern in new[] { "acdbmgd.dll", "acmgd.dll", "accoremgd.dll", "Autodesk.AutoCAD.Interop*.dll" })
  {
    foreach (var path in Directory.EnumerateFiles(install, pattern)) yield return path;
  }

  foreach (var sub in new[] { "C3D", "ACA" })
  {
    var folder = Path.Combine(install, sub);
    if (!Directory.Exists(folder)) continue;
    foreach (var pattern in new[] { "Aecc*Mgd.dll", "AecBaseMgd.dll", "Autodesk.AECC.Interop*.dll", "Autodesk.Aec.Interop*.dll" })
    {
      foreach (var path in Directory.EnumerateFiles(folder, pattern)) yield return path;
    }
  }
}

static void ReadMembers(string dll, Dictionary<string, SortedSet<string>> members)
{
  try
  {
    using var stream = File.OpenRead(dll);
    using var pe = new PEReader(stream);
    if (!pe.HasMetadata) return;
    var reader = pe.GetMetadataReader();
    foreach (var typeHandle in reader.TypeDefinitions)
    {
      var type = reader.GetTypeDefinition(typeHandle);
      var typeName = reader.GetString(type.Name);
      void Add(StringHandle handle)
      {
        var name = reader.GetString(handle);
        // Accessors are listed by their property names; COM interop keeps get_/set_ methods too.
        if (name.StartsWith("get_", StringComparison.Ordinal) || name.StartsWith("set_", StringComparison.Ordinal)) name = name[4..];
        if (!members.TryGetValue(name, out var types)) members[name] = types = new SortedSet<string>(StringComparer.Ordinal);
        types.Add(typeName);
      }

      foreach (var handle in type.GetProperties()) Add(reader.GetPropertyDefinition(handle).Name);
      foreach (var handle in type.GetMethods()) Add(reader.GetMethodDefinition(handle).Name);
      foreach (var handle in type.GetFields()) Add(reader.GetFieldDefinition(handle).Name);
      foreach (var handle in type.GetEvents()) Add(reader.GetEventDefinition(handle).Name);
    }
  }
  catch (BadImageFormatException)
  {
    // A native DLL that matched a pattern: nothing to read.
  }
}

// Calls of the reflection helpers with a string literal for the member name. For the helpers that try several names
// in turn every literal is a candidate; for the rest only the first literal is the name (later ones are arguments).
static IEnumerable<(string File, int Line, string Helper, List<string> Names)> FindCalls(string pluginFolder)
{
  var candidates = new HashSet<string>(StringComparer.Ordinal) { "GetAnyDouble", "GetAnyString", "GetAnyBool", "TryInvokeCandidates" };
  var helpers = new Regex(
    @"\b(GetPropertyValue|GetIndexedPropertyValue|TrySetProperty|InvokeMethod|GetComProperty|GetStringProperty|GetDoubleProperty|GetBoolProperty|GetAnyDouble|GetAnyString|GetAnyBool|TryInvokeCandidates)\s*(<[^>()]*>)?\s*\(",
    RegexOptions.Compiled);
  var literal = new Regex("\"([A-Za-z_][A-Za-z0-9_]*)\"", RegexOptions.Compiled);
  var sources = Directory.EnumerateFiles(pluginFolder, "*.cs").Concat(Directory.EnumerateFiles(Path.Combine(pluginFolder, "Extras"), "*.cs"));
  foreach (var path in sources.OrderBy(path => path, StringComparer.Ordinal))
  {
    var lines = File.ReadAllLines(path);
    for (var index = 0; index < lines.Length; index++)
    {
      var text = lines[index];
      var trimmed = text.TrimStart();
      if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
      foreach (Match match in helpers.Matches(text))
      {
        // The call's own text, to the end of the statement (a call can run onto the next line).
        var rest = text[(match.Index + match.Length)..];
        var next = index + 1;
        while (!rest.Contains(';') && !rest.Contains('{') && next < lines.Length && next < index + 4) rest += " " + lines[next++].Trim();
        var cut = rest.IndexOfAny(new[] { ';', '{' });
        if (cut >= 0) rest = rest[..cut];
        // Stop at the next helper call on the same line: its literals are its own.
        var nested = helpers.Match(rest);
        if (nested.Success) rest = rest[..nested.Index];
        var names = literal.Matches(rest).Select(found => found.Groups[1].Value).ToList();
        if (names.Count == 0) continue; // a name passed in a variable, or the helper's own definition
        if (!candidates.Contains(match.Groups[1].Value)) names = names.Take(1).ToList();
        yield return (Path.GetFileName(path), index + 1, match.Groups[1].Value, names);
      }
    }
  }
}
