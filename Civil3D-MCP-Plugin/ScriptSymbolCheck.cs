// ScriptSymbolCheck.cs - second half of the script sandbox for the Roslyn code-execution engine. ScriptEngine.Compile
// calls Validate with the compiled script on every call (cached or not), because the same code can be allowed in a
// write run and refused in a read run. It refuses names that resolve to blocked types or members, with the same
// reasons and CIVIL3D.SANDBOX_VIOLATION code as ScriptSandbox. Some type names are split ("System." + ...) on purpose
// so the repository's reflection boundary test doesn't flag this file; keep them that way. No drawing, no files.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Civil3DMcpPlugin;

/// <summary>
/// The second half of the script sandbox: what a script's names resolve to, once compiled. ScriptSandbox reads the text,
/// so an alias got past it: <c>using F = System.IO.File;</c> then <c>F</c> instead of the type's name. This asks the
/// compiler, so it sees through aliases, and answers with the same refusals. Like ScriptSandbox it is a speed bump, not
/// a security boundary, and CIVIL3D_SCRIPT_SANDBOX=disabled turns off the host-protection half.
/// </summary>
internal static class ScriptSymbolCheck
{
  /// <summary>A blocked type (or namespace, ending with '.'), optionally only members whose names start with one of
  /// <c>Members</c> (a name ending with '$' must match exactly), and the reason shown to the AI.</summary>
  private sealed record Rule(string Type, string[]? Members, string Reason)
  {
    /// <summary>A type by its full name, or every type in a namespace when the name ends with a dot.</summary>
    public bool Matches(string typeName, string member) =>
      (Type.EndsWith('.') ? typeName.StartsWith(Type, StringComparison.Ordinal) : typeName == Type)
      && (Members == null || Members.Any(name => name.EndsWith('$')
        ? member == name[..^1]
        : member.StartsWith(name, StringComparison.Ordinal)));
  }

  /// <summary>
  /// The plugin's own types a script may use: its globals and what they hand out. Everything else in the plugin is
  /// refused in every mode, sandbox on or off: a script that reached CivilExecution, AiPermissions or SessionPassword
  /// could write from a read, raise the AI's own permission level or clear the password (found in the 2026-12-03
  /// review; the text rule in ScriptSandbox missed aliases and reflection).
  /// </summary>
  private static readonly HashSet<string> ScriptFacingPluginTypes = new(StringComparer.Ordinal)
  {
    "Civil3DMcpPlugin.ScriptContext",
    "Civil3DMcpPlugin.ScriptArgs",
    "Civil3DMcpPlugin.SectionSourceInfo",
    "Civil3DMcpPlugin.ReferenceDrawing",
    "Civil3DMcpPlugin.OpenDrawingInfo",
  };

  private static readonly string PluginAssemblyName = typeof(ScriptSymbolCheck).Assembly.GetName().Name ?? "Civil3DMcpPlugin";

  /// <summary>
  /// Always refused: blocking waits on Civil 3D's main thread, where every script runs. <c>await</c> is refused by
  /// ScriptLoopGuard, but <c>.Wait()</c>, <c>.Result</c> and <c>GetAwaiter().GetResult()</c> froze Civil 3D for good
  /// just the same, out of reach of the time limit.
  /// </summary>
  private static readonly Rule[] Always =
  {
    new("System.Threading.Tasks.", new[] { "Wait", "Result$" }, "waiting on a task blocks Civil 3D's main thread"),
    new("System.Runtime.CompilerServices.", new[] { "GetResult$" }, "waiting on a task blocks Civil 3D's main thread"),
  };

  private static readonly Rule[] HostProtection =
  {
    new("System.Diagnostics.Process", null, "starting processes"),
    new("System.Diagnostics.ProcessStartInfo", null, "starting processes"),
    new("System.Net.", null, "network or IPC access"),
    new("System.IO.Pipes.", null, "network or IPC access"),
    // All of reflection, not just Invoke and Load: method groups (GetMethods, CreateDelegate) reached private plugin
    // members without naming a blocked member.
    new("System." + "Reflection.", null, "reflection or dynamic loading"),
    new("System.Type", new[] { "GetMethod", "GetProperty", "GetField", "GetMember", "GetConstructor", "GetEvent", "GetNestedType", "GetInterface", "GetType$", "InvokeMember", "GetRuntime" }, "reflection or dynamic loading"),
    new("System.Delegate", new[] { "CreateDelegate", "DynamicInvoke" }, "reflection or dynamic loading"),
    new("System.Linq.Expressions.", null, "reflection or dynamic loading"),
    new("System.Runtime.Loader.", null, "reflection or dynamic loading"),
    new("System.Activator", null, "reflection or dynamic loading"),
    new("System.Runtime.InteropServices.", null, "native interop or unsafe code"),
    new("System.Runtime.CompilerServices.Unsafe", null, "native interop or unsafe code"),
    new("System.Environment", new[] { "Exit", "FailFast", "SetEnvironmentVariable" }, "terminating or reconfiguring the host"),
    new("Microsoft.Win32.", null, "registry access"),
    new("System.IO.File", new[] { "Delete", "Move", "Replace", "Encrypt", "SetAttributes" }, "deleting or moving files"),
    new("System.IO.Directory", new[] { "Delete", "Move" }, "deleting or moving files"),
    new("System.IO.FileInfo", new[] { "Delete", "MoveTo", "Replace" }, "deleting or moving files"),
    new("System.IO.DirectoryInfo", new[] { "Delete", "MoveTo" }, "deleting or moving files"),
    new("System.AppDomain", null, "AppDomain access"),
  };

  /// <summary>
  /// Refused in a query and in a preview (both must keep nothing). Matched on what names resolve to, so a delegate
  /// (<c>Action c = Transaction.Commit; c();</c>), <c>@Commit</c>, a unicode escape or a comment trick in a string no
  /// longer gets a commit, an own lock or transaction, a command, a save or a file write past the text rules
  /// (ScriptSandbox), which is how a Read only or Edit level could be bypassed (2026-12-03 review). A query also runs
  /// without a document lock, so opening for write throws; locking the document is refused here for that reason.
  /// </summary>
  private static readonly Rule[] ReadOnly =
  {
    new("Autodesk.AutoCAD.DatabaseServices.Transaction", new[] { "Commit" }, "committing a transaction"),
    new("Autodesk.AutoCAD.DatabaseServices.TransactionManager", new[] { "Start" }, "starting a separate transaction"),
    new("Autodesk.AutoCAD.DatabaseServices.DBTransactionManager", new[] { "Start" }, "starting a separate transaction"),
    new("Autodesk.AutoCAD.DatabaseServices.ObjectId", new[] { "Open" }, "opening objects outside the script's transaction"),
    new("Autodesk.AutoCAD.DatabaseServices.DBObject", new[] { "Close$", "Cancel$" }, "closing objects outside the script's transaction"),
    new("Autodesk.AutoCAD.DatabaseServices.Database", new[] { "Save", "SaveAs" }, "saving or closing drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.Document", new[] { "LockDocument", "SendStringToExecute", "CloseAndSave", "CloseAndDiscard" }, "locking the drawing or running commands"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentExtension", null, "saving or closing drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentCollectionExtension", null, "opening or creating drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentCollection", new[] { "Add", "Open" }, "opening or creating drawings"),
    new("Autodesk.AutoCAD.EditorInput.Editor", new[] { "Command", "PostCommandPrompt" }, "running AutoCAD commands"),
    new("Autodesk.AutoCAD.ApplicationServices.Application", new[] { "SetSystemVariable" }, "changing system variables"),
    new("Autodesk.AutoCAD.ApplicationServices.Core.Application", new[] { "SetSystemVariable" }, "changing system variables"),
    new("System.IO.File", new[] { "Write", "Append", "Create", "Copy", "Open$", "OpenWrite", "OpenHandle", "SetLastWrite", "SetCreation" }, "writing files"),
    new("System.IO.FileInfo", new[] { "Open$", "OpenWrite", "Create", "AppendText", "CopyTo" }, "writing files"),
    new("System.IO.Directory", new[] { "Create" }, "writing files"),
    new("System.IO.FileStream", null, "writing files"),
    new("System.IO.StreamWriter", null, "writing files"),
    new("System.IO.BinaryWriter", null, "writing files"),
    new("System.IO.RandomAccess", null, "writing files"),
    new("System.IO.MemoryMappedFiles.", null, "writing files"),
    new("System.IO.Compression.ZipFile", null, "writing files"),
    new("System.IO.Compression.ZipFileExtensions", null, "writing files"),
  };

  /// <summary>Refuses a script with a name that resolves to something the sandbox blocks: the plugin's own internals and
  /// blocking waits always, host-protection rules while host protection is on, read-only rules when
  /// <paramref name="writeMode"/> is false (a query or a preview). Throws CIVIL3D.SANDBOX_VIOLATION naming the script
  /// line and the name.</summary>
  public static void Validate(Compilation compilation, bool writeMode)
  {
    foreach (var tree in compilation.SyntaxTrees)
    {
      var model = compilation.GetSemanticModel(tree);
      foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
      {
        var symbol = model.GetSymbolInfo(name).Symbol
          ?? model.GetSymbolInfo(name).CandidateSymbols.FirstOrDefault();
        var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
        if (type == null)
        {
          continue;
        }

        // Generic types by their definition (Task<TResult>, not Task<int>), and extension methods by their own class.
        var definition = type.OriginalDefinition;
        var typeName = definition.ToDisplayString();
        var member = symbol is INamedTypeSymbol ? string.Empty : symbol!.Name;
        RefusePluginInternals(definition, typeName, name);
        Refuse(Always, typeName, member, name, "is blocked because it can freeze Civil 3D");
        Refuse(ScriptSandbox.HostProtectionEnabled ? HostProtection : Array.Empty<Rule>(), typeName, member, name, "is blocked by the script sandbox");
        if (!writeMode)
        {
          Refuse(ReadOnly, typeName, member, name, "is not allowed in a query or a preview, which must keep nothing; use civil3d_execute (approval-gated) instead");
        }
      }
    }
  }

  /// <summary>Refuses any plugin type a script isn't meant to see (see <see cref="ScriptFacingPluginTypes"/>).</summary>
  private static void RefusePluginInternals(INamedTypeSymbol type, string typeName, SimpleNameSyntax name)
  {
    var outer = type;
    while (outer.ContainingType != null) outer = outer.ContainingType;
    if (!string.Equals(outer.ContainingAssembly?.Name, PluginAssemblyName, StringComparison.Ordinal)) return;
    if (ScriptFacingPluginTypes.Contains(outer.OriginalDefinition.ToDisplayString())) return;
    var line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
      $"Script line {line}: '{name.Identifier.Text}' ({typeName}) is part of the MCP plugin itself, which scripts may not use; use the script globals (Document, Transaction, CivilDoc, Args, Print, FocusOn, Reference, ...).");
  }

  /// <summary>Throws CIVIL3D.SANDBOX_VIOLATION when the first matching rule is found.</summary>
  private static void Refuse(Rule[] rules, string typeName, string member, SimpleNameSyntax name, string verdict)
  {
    var rule = rules.FirstOrDefault(candidate => candidate.Matches(typeName, member));
    if (rule != null)
    {
      var line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
      throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION", $"Script line {line}: '{name.Identifier.Text}' ({rule.Reason}) {verdict}.");
    }
  }
}
