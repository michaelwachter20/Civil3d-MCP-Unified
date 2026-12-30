// Harness checks for the script rules that keep Civil 3D alive (ScriptSymbolCheck.RefuseHostCrash, RefuseUnaskedTriangles
// and the preview rule for a sample line's LockToStation), run on real compilations against a small made-up Civil 3D, and
// for which DBMOD bits count as unsaved (UnsavedContent). Called once from Program.cs; throws on the first failure.
// No Civil 3D needed; the names below are the ones the rules look for in the 2027 DLLs.

using Civil3DMcpPlugin;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Civil3DMcpPlugin
{
  /// <summary>As in ScriptEngine.cs, which needs Civil 3D.</summary>
  internal enum ScriptMode { Write, Read, Preview }
}

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class ScriptCrashChecks
{
  private const string MadeUpCivil3D = """
    namespace Autodesk.AutoCAD.DatabaseServices
    {
      public enum OpenMode { ForRead, ForWrite }
      public class DBObject { public void UpgradeOpen() { } public void Erase() { } }
      public class Entity : DBObject { }
      public class Layout : DBObject { public string LayoutName { get; set; } }
      public class LayoutManager { public static LayoutManager Current => null; public void DeleteLayout(string name) { } public void RenameLayout(string from, string to) { } }
      public class Transaction { public DBObject GetObject(int id, OpenMode mode) => null; public object[] GetAllObjects() => null; }
    }
    namespace Autodesk.Civil.DatabaseServices
    {
      using Autodesk.AutoCAD.DatabaseServices;
      public class Feature : Entity { public bool IsEditable => true; public static bool IsEditableFeature(int id) => true; }
      public class Profile : Feature { public bool IsReferenceObject => true; }
      public class Alignment : Feature { }
      public class Point { public bool IsHidden => true; }
      public class Subassembly : Entity { public Point[] Points => null; }
      public class SampleLine : Entity { public bool LockToStation { get; set; } public string Description { get; set; } }
      public static class QTOUtility { public static bool GenerateXMLReport() => true; }
      public class CogoPoint : Entity { public uint PointNumber { get; set; } }
      public class CogoPointCollection { public int SetPointNumber(int id, uint number) => id; public static uint ImportPoints(string file) => 0; public bool Contains(uint number) => true; }
      public class Triangle { }
      public class TinSurfaceTriangleCollection : System.Collections.Generic.IEnumerable<Triangle>
      {
        public int Count => 0;
        public System.Collections.Generic.IEnumerator<Triangle> GetEnumerator() => null;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null;
      }
      public class TinSurface : Entity
      {
        public TinSurfaceTriangleCollection GetTriangles(bool hidden) => null;
        public TinSurfaceTriangleCollection Triangles => null;
        public object GetGeneralProperties() => null;
      }
    }
    namespace Autodesk.Civil.DatabaseServices.Styles
    {
      public class AssemblyStyle : Autodesk.AutoCAD.DatabaseServices.DBObject { public object GetDisplayStylePlan() => null; }
      public class SurfaceStyle : Autodesk.AutoCAD.DatabaseServices.DBObject { public object GetDisplayStylePlan() => null; }
    }
    """;

  private static readonly MetadataReference[] Framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
    .Split(Path.PathSeparator)
    .Where(path => Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll" or "System.Linq.dll" or "System.Collections.dll")
    .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
    .ToArray();

  private static readonly MetadataReference Civil = Emit();

  /// <summary>Runs every check.</summary>
  public static void Run()
  {
    // A profile's IsEditable, however it is reached; an alignment's is fine.
    Refused("Profile p = null; var x = p.IsEditable;", ScriptMode.Write, "IsReferenceObject");
    Refused("Profile p = null; var x = p?.IsEditable;", ScriptMode.Read, "IsReferenceObject");
    Refused("Feature f = null; var x = f.IsEditable;", ScriptMode.Read, "Alignment");
    Refused("object o = null; var x = o is Profile { IsEditable: true };", ScriptMode.Read, "IsReferenceObject");
    Allowed("Alignment a = null; var x = a.IsEditable;", ScriptMode.Read);
    Allowed("Profile p = null; var x = p.IsReferenceObject;", ScriptMode.Read);
    Refused("var x = Feature.IsEditableFeature(1);", ScriptMode.Write, "IsReferenceObject");
    Refused("QTOUtility.GenerateXMLReport();", ScriptMode.Write, "civil3d_quantity_takeoff");

    // These open the Duplicate Point Number window when a number is taken; the point's own PointNumber gives an error.
    Refused("CogoPointCollection c = null; c.SetPointNumber(1, 5);", ScriptMode.Write, "PointNumber = number");
    Refused("System.Func<int, uint, int> f = new CogoPointCollection().SetPointNumber; f(1, 5);", ScriptMode.Write, "Duplicate Point Number");
    Refused("CogoPointCollection.ImportPoints(\"a.txt\");", ScriptMode.Write, "import_file");
    Allowed("CogoPointCollection c = null; var p = (CogoPoint)t.GetObject(1, OpenMode.ForWrite); if (!c.Contains(5)) p.PointNumber = 5;", ScriptMode.Write);

    // Needs the owner open for write: never in a query, in a write or preview only when the script opens for write.
    const string hidden = "var s = (Subassembly)t.GetObject(1, OpenMode.{0}); var x = s.Points[0].IsHidden;";
    Refused(hidden.Replace("{0}", "ForWrite"), ScriptMode.Read, "opened for write");
    Refused(hidden.Replace("{0}", "ForRead"), ScriptMode.Write, "opened for write");
    Allowed(hidden.Replace("{0}", "ForWrite"), ScriptMode.Preview);
    Refused("AssemblyStyle s = null; s.GetDisplayStylePlan();", ScriptMode.Read, "assembly style");
    Allowed("SurfaceStyle s = null; s.GetDisplayStylePlan();", ScriptMode.Read);

    Refused("foreach (var o in t.GetAllObjects()) { }", ScriptMode.Read, "GetAllObjects");

    // The triangles of a surface that may have none.
    Refused("TinSurface s = null; foreach (var x in s.GetTriangles(false)) { }", ScriptMode.Read, "triangles.Count > 0");
    Refused("TinSurface s = null; var n = s.Triangles.Count();", ScriptMode.Read, "triangles.Count > 0"); // LINQ walks it
    Allowed("TinSurface s = null; var all = s.GetTriangles(false); if (all.Count > 0) foreach (var x in all) { }", ScriptMode.Read);
    Allowed("TinSurface s = null; s.GetGeneralProperties(); foreach (var x in s.Triangles) { }", ScriptMode.Write);

    // Kept after a preview's rollback.
    const string locked = "var s = (SampleLine)t.GetObject(1, OpenMode.ForWrite); s.LockToStation = true;";
    Refused(locked, ScriptMode.Preview, "LockToStation");
    Allowed(locked, ScriptMode.Write);
    Allowed("var s = (SampleLine)t.GetObject(1, OpenMode.ForWrite); s.Description = \"x\";", ScriptMode.Preview);

    // Deleting a layout: a rollback leaves the tab without its sheet, so it is refused everywhere, however it is reached.
    foreach (var mode in new[] { ScriptMode.Write, ScriptMode.Preview, ScriptMode.Read })
    {
      Refused("LayoutManager.Current.DeleteLayout(\"C-101\");", mode, "_.-LAYOUT");
      Refused("System.Action<string> d = LayoutManager.Current.DeleteLayout; d(\"C-101\");", mode, "_.-LAYOUT");
      Refused("((Layout)t.GetObject(1, OpenMode.ForWrite)).Erase();", mode, "_.-LAYOUT");
    }

    Allowed("LayoutManager.Current.RenameLayout(\"C-101\", \"C-102\");", ScriptMode.Preview);
    Allowed("var e = (Entity)t.GetObject(1, OpenMode.ForWrite); e.Erase();", ScriptMode.Preview);

    // DBMOD: a zoom on the model tab is nothing; on a sheet a changed window is unsaved, a changed view only before a write.
    Assert(UnsavedContent.Reported(8 | 16, onModelTab: true) == 0 && UnsavedContent.BeforeWrite(8 | 16, onModelTab: true) == 0, "A zoom on the model tab counts as unsaved.");
    Assert(UnsavedContent.Reported(8, onModelTab: false) == 8, "A changed viewport window on a sheet reads as saved.");
    Assert(UnsavedContent.Reported(16, onModelTab: false) == 0, "Zooming around a sheet cancels approvals.");
    Assert(UnsavedContent.BeforeWrite(16, onModelTab: false) == 16, "A backup misses a changed view on a sheet.");
    Assert(UnsavedContent.Reported(1 | 4 | 32, onModelTab: true) == 37, "Changed objects, variables or fields read as saved.");
  }

  private static string? Refusal(string script, ScriptMode mode)
  {
    var tree = CSharpSyntaxTree.ParseText("using System.Linq; using Autodesk.AutoCAD.DatabaseServices; using Autodesk.Civil.DatabaseServices; using Autodesk.Civil.DatabaseServices.Styles;\n"
      + "class Script { void Run(Transaction t) { " + script + " } }");
    var compilation = CSharpCompilation.Create("script", new[] { tree }, Framework.Append(Civil), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    var error = compilation.GetDiagnostics().FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    Assert(error == null, $"The test script doesn't compile: {script}: {error}");
    try
    {
      ScriptSymbolCheck.Validate(compilation, mode);
      return null;
    }
    catch (JsonRpcDispatchException exception)
    {
      return exception.Message;
    }
  }

  private static void Refused(string script, ScriptMode mode, string says)
  {
    var message = Refusal(script, mode);
    Assert(message != null && message.Contains(says, StringComparison.Ordinal), $"Expected a refusal with '{says}' in {mode} for: {script}. Got: {message ?? "allowed"}");
  }

  private static void Allowed(string script, ScriptMode mode)
  {
    var message = Refusal(script, mode);
    Assert(message == null, $"Refused in {mode}: {script}: {message}");
  }

  private static MetadataReference Emit()
  {
    using var stream = new MemoryStream();
    var result = CSharpCompilation.Create("MadeUpCivil3D", new[] { CSharpSyntaxTree.ParseText(MadeUpCivil3D) }, Framework,
      new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(stream);
    Assert(result.Success, $"The made-up Civil 3D doesn't compile: {string.Join(" | ", result.Diagnostics.Take(3))}");
    return MetadataReference.CreateFromImage(stream.ToArray());
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
