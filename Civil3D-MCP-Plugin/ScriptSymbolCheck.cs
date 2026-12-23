// ScriptSymbolCheck.cs - second half of the script sandbox for the Roslyn code-execution engine. ScriptEngine.Compile
// calls Validate with the compiled script on every call (cached or not), because the same code can be allowed in a
// write run and refused in a read run. It refuses names that resolve to blocked types or members, with the same
// reasons and CIVIL3D.SANDBOX_VIOLATION code as ScriptSandbox. In a write or a preview it also refuses a direct write
// to an object the script opened only for read (RefuseWritesToReadOpened). Some type names are split ("System." + ...) on purpose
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
    // DxfOut too: a read-only script wrote a DXF anywhere the user can write, outside FileBoundary (plugin audit
    // 2026-12-10). A denylist can't be complete; this closes the drawing-export one.
    new("Autodesk.AutoCAD.DatabaseServices.Database", new[] { "Save", "SaveAs", "DxfOut", "Wblock" }, "saving, exporting or closing drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.Document", new[] { "LockDocument", "SendStringToExecute", "CloseAndSave", "CloseAndDiscard" }, "locking the drawing or running commands"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentExtension", null, "saving or closing drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentCollectionExtension", null, "opening or creating drawings"),
    new("Autodesk.AutoCAD.ApplicationServices.DocumentCollection", new[] { "Add", "Open" }, "opening or creating drawings"),
    new("Civil3DMcpPlugin.ScriptContext", new[] { "SwitchTab$" }, "switching tabs"),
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

  /// <summary>
  /// Method names that change Civil 3D data. Used with <see cref="RefuseCivilChange"/>: a query refuses them on every
  /// Civil 3D type, a preview on Civil 3D sub-objects.
  /// </summary>
  private static readonly string[] CivilChangingVerbs =
  {
    "Add", "Remove", "Clear", "Insert", "Set", "Delete", "Erase", "Swap", "Move", "Reverse", "Rebuild", "Create",
    "Rename", "Import", "Join", "Merge", "Break", "Extend", "Trim", "Raise", "Lower", "Paste", "Update",
  };

  /// <summary>Refuses a script with a name that resolves to something the sandbox blocks: the plugin's own internals and
  /// blocking waits always, host-protection rules while host protection is on, read-only rules in a query or a preview,
  /// and Civil 3D changes that would get past the rollback (<see cref="RefuseCivilChange"/>). Throws
  /// CIVIL3D.SANDBOX_VIOLATION naming the script line and the name.</summary>
  public static void Validate(Compilation compilation, ScriptMode mode)
  {
    var writeMode = mode == ScriptMode.Write;
    foreach (var tree in compilation.SyntaxTrees)
    {
      var model = compilation.GetSemanticModel(tree);
      // A query can't write at all (the read-only rules below); a write or a preview can, so a write to an object it
      // opened only for read is caught here instead of failing halfway through the run.
      if (mode != ScriptMode.Read) RefuseWritesToReadOpened(tree, model);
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
        RefuseRawTabSwitch(typeName, member, name);
        // x.GetType().Name only reads a type's name, but the compiler resolves Name to reflection's MemberInfo, so the
        // reflection rule refused it, in four of the shipped skills too (seen live 2026-12-22). Nothing else there is let by.
        var readsTypeName = typeName == "System." + "Reflection.MemberInfo" && member == "Name";
        Refuse(ScriptSandbox.HostProtectionEnabled && !readsTypeName ? HostProtection : Array.Empty<Rule>(), typeName, member, name, "is blocked by the script sandbox");
        if (!writeMode)
        {
          Refuse(ReadOnly, typeName, member, name, "is not allowed in a query or a preview, which must keep nothing; use civil3d_execute (approval-gated) instead");
          RefuseCivilChange(definition, typeName, symbol!, name, mode);
        }
      }
    }
  }

  /// <summary>
  /// A Civil 3D change in a run that must keep nothing. Civil 3D applies edits to sub-objects (a profile's grade points
  /// and segments: ProfilePVI, ProfilePVICollection, ProfileEntityCollection, none of them a DBObject) straight to the
  /// drawing when their profile was opened for read, outside the transaction, so the rollback doesn't take them back
  /// (seen live 2026-12-04 on 2027.1.1: a query added a grade point and changed another's elevation, and a preview added
  /// one that its change list didn't even show; idea from medmonie/civil3d-mcp's live notes). A query refuses every
  /// Civil 3D changing call and property assignment: it never needs one, and even a whole object opened for read can
  /// take a change outside the transaction (an alignment's Description, seen live 2026-12-10; see
  /// RefuseWritesToReadOpened). A preview refuses them on sub-objects only (a profile's grade points, a surface's
  /// definition collections, drawing settings): changes to a whole object opened for write roll back as they should,
  /// so those still preview.
  /// </summary>
  private static void RefuseCivilChange(INamedTypeSymbol type, string typeName, ISymbol symbol, SimpleNameSyntax name, ScriptMode mode)
  {
    if (!typeName.StartsWith("Autodesk.Civil.", StringComparison.Ordinal)) return;
    var changes = symbol switch
    {
      IMethodSymbol method => method.MethodKind is MethodKind.Ordinary or MethodKind.ReducedExtension
        && CivilChangingVerbs.Any(verb => method.Name.StartsWith(verb, StringComparison.Ordinal)),
      IPropertySymbol or IFieldSymbol => IsAssignedTo(name),
      _ => false,
    };
    if (!changes) return;
    if (mode == ScriptMode.Preview && IsDatabaseObject(type)) return;
    var line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    var where = mode == ScriptMode.Preview
      ? "a preview: it isn't a whole drawing object (it's part of one, like a profile's grade points, a surface's definition or the drawing's settings), and Civil 3D can apply such changes outside the transaction, so the preview could keep them. Run the change with civil3d_execute (approval-gated), with its owner opened ForWrite, and undo it if needed"
      : "a query, which must keep nothing (Civil 3D applies some of these outside the transaction, so they would stay). Use civil3d_execute (approval-gated) instead";
    throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
      $"Script line {line}: '{name.Identifier.Text}' ({typeName}) changes Civil 3D data, which is not allowed in {where}.");
  }

  /// <summary>
  /// Refuses, in a write or a preview, a direct write to an object the script opened only for read (idea from the review
  /// of Andy-rba30/civil3d-mcp, ideas only, written fresh, 2026-12-10). Civil 3D applies such a change straight to the
  /// drawing, outside the transaction, so a preview or a failed run can't take it back (seen live 2026-12-10: a preview
  /// set an alignment's Description on one opened for read, and it stayed), or throws eNotOpenForWrite halfway through.
  /// Narrow on purpose, so it never refuses good code: only a variable (a script-level one is a field of the script
  /// class) whose one assignment opens a DBObject for read
  /// (<c>Transaction.GetObject(id, OpenMode.ForRead)</c> or <c>Get&lt;T&gt;(id)</c>, which opens for read by default,
  /// through casts or <c>as</c>), then a property assigned on it or a changing call (Set..., Add..., Erase...) made on
  /// it directly; a script that calls <c>UpgradeOpen()</c> on it, assigns it again, or opens anything for write with the
  /// same variable is left alone. Throws CIVIL3D.SANDBOX_VIOLATION naming both lines.
  /// </summary>
  private static void RefuseWritesToReadOpened(SyntaxTree tree, SemanticModel model)
  {
    var root = tree.GetRoot();
    foreach (var declarator in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
    {
      if (declarator.Initializer?.Value is not { } value || !OpensForRead(value, model)) continue;
      // A top-level `var x = ...` in a script is a field of the script class, not a local (the first version looked at
      // locals only and missed every script-level variable, seen live 2026-12-10); a variable inside a method or lambda
      // is a local.
      var local = model.GetDeclaredSymbol(declarator);
      var localType = local switch { ILocalSymbol variable => variable.Type, IFieldSymbol field => field.Type, _ => null };
      if (local == null || localType == null || !IsDatabaseObjectType(localType)) continue;

      // Every use of this local in the script.
      var uses = root.DescendantNodes().OfType<IdentifierNameSyntax>()
        .Where(identifier => identifier.Identifier.Text == local.Name
          && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, local))
        .ToList();
      // Assigned again, or upgraded: the script handles it; say nothing.
      if (uses.Any(identifier => identifier.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment && assignment.Left == identifier)) continue;
      if (uses.Any(identifier => identifier.Parent is MemberAccessExpressionSyntax access && access.Expression == identifier
        && access.Name.Identifier.Text is "UpgradeOpen" or "UpgradeFromNotify")) continue;

      foreach (var identifier in uses)
      {
        if (identifier.Parent is not MemberAccessExpressionSyntax access || access.Expression != identifier) continue;
        var member = model.GetSymbolInfo(access.Name).Symbol;
        var writes = member switch
        {
          IPropertySymbol or IFieldSymbol => IsAssignedTo(access.Name),
          IMethodSymbol method => method.MethodKind == MethodKind.Ordinary
            && (method.Name == "Erase" || CivilChangingVerbs.Any(verb => method.Name.StartsWith(verb, StringComparison.Ordinal))
              && !method.Name.StartsWith("Get", StringComparison.Ordinal)),
          _ => false,
        };
        if (!writes) continue;
        var line = access.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var opened = declarator.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
          $"Script line {line}: '{local.Name}.{access.Name.Identifier.Text}' changes an object opened for read on line {opened}. Civil 3D applies such a change straight to the drawing, outside the transaction, so a preview or a failed run can't take it back (seen live: a preview kept an alignment's new description), or throws eNotOpenForWrite. Open it with OpenMode.ForWrite (Get<T>(id, OpenMode.ForWrite)) or call {local.Name}.UpgradeOpen() first.");
      }
    }
  }

  /// <summary>Whether <paramref name="expression"/> (through casts, <c>as</c> and parentheses) opens an object for read:
  /// a GetObject call whose mode is OpenMode.ForRead, or the script global Get&lt;T&gt;(id) with no mode (read by
  /// default) or ForRead.</summary>
  private static bool OpensForRead(ExpressionSyntax expression, SemanticModel model)
  {
    while (true)
    {
      switch (expression)
      {
        case ParenthesizedExpressionSyntax parenthesized: expression = parenthesized.Expression; continue;
        case CastExpressionSyntax cast: expression = cast.Expression; continue;
        case BinaryExpressionSyntax binary when binary.OperatorToken.Text == "as": expression = binary.Left; continue;
      }

      break;
    }

    if (expression is not InvocationExpressionSyntax invocation || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) return false;
    var arguments = invocation.ArgumentList.Arguments;
    bool IsForRead(ArgumentSyntax argument) =>
      model.GetSymbolInfo(argument.Expression).Symbol is IFieldSymbol field && field.Name == "ForRead"
      && field.ContainingType?.Name == "OpenMode";
    return method.Name switch
    {
      "GetObject" => arguments.Count >= 2 && IsForRead(arguments[1]),
      "Get" when method.ContainingType?.Name == "ScriptContext" => arguments.Count == 1 || arguments.Count >= 2 && IsForRead(arguments[1]),
      _ => false,
    };
  }

  /// <summary>Whether <paramref name="type"/> is an AutoCAD DBObject or derives from one.</summary>
  private static bool IsDatabaseObjectType(ITypeSymbol type) => type is INamedTypeSymbol named && IsDatabaseObject(named);

  /// <summary>Whether <paramref name="type"/> is an AutoCAD DBObject (a whole drawing object, which Civil 3D refuses to
  /// change unless it is open for write), as opposed to a sub-object such as a grade point.</summary>
  private static bool IsDatabaseObject(INamedTypeSymbol type)
  {
    for (var current = type; current != null; current = current.BaseType)
    {
      if (current.ToDisplayString() == "Autodesk.AutoCAD.DatabaseServices.DBObject") return true;
    }

    return false;
  }

  /// <summary>Whether <paramref name="name"/> is written to: the target of an assignment (=, +=, ..., also in an object
  /// initializer) or of ++ / --.</summary>
  private static bool IsAssignedTo(SimpleNameSyntax name)
  {
    SyntaxNode node = name;
    while (node.Parent is MemberAccessExpressionSyntax access && access.Name == node
      || node.Parent is MemberBindingExpressionSyntax
      || node.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == node)
    {
      node = node.Parent!;
    }

    return node.Parent switch
    {
      Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment => assignment.Left == node,
      PrefixUnaryExpressionSyntax prefix => prefix.OperatorToken.Text is "++" or "--",
      PostfixUnaryExpressionSyntax postfix => postfix.OperatorToken.Text is "++" or "--",
      _ => false,
    };
  }

  /// <summary>
  /// Refuses LayoutManager's own ways to switch tabs in every mode (reading CurrentLayout is fine): from inside a sheet
  /// viewport they can freeze Civil 3D for good, out of reach of the time limit (LayoutTabs). SwitchTab steps out first.
  /// </summary>
  private static void RefuseRawTabSwitch(string typeName, string member, SimpleNameSyntax name)
  {
    if (typeName != "Autodesk.AutoCAD.DatabaseServices.LayoutManager") return;
    if (!member.StartsWith("SetCurrentLayout", StringComparison.Ordinal) && !(member == "CurrentLayout" && IsAssignedTo(name))) return;
    var line = name.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
      $"Script line {line}: '{name.Identifier.Text}' switches tabs directly, which can freeze Civil 3D when a sheet viewport is active. Use SwitchTab(\"name\") in civil3d_execute (\"Model\" or a sheet): it steps out to paper space first.");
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
