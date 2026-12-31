// SystemVariableWatch.cs - which AutoCAD system variables an AI run changed. acad_command (ScriptCommands
// .RunAcadCommandAsync) and civil3d_execute / saved write scripts (ScriptEngine.RunFromRequestAsync) take a snapshot
// before the run and report what differs after it (systemVariablesChanged), because system variables aren't part of
// the drawing's transaction: a run can leave the current layer, the osnaps or the dialog switches changed, and a
// failed run keeps them. When a command fails or is left waiting, the dialog switches (FILEDIA, CMDDIA, ATTDIA, ...)
// are put back, so the user isn't left without file dialogs (the mass_save_as skill turns FILEDIA off around SAVEAS).
// Idea from ed-fos/autocad-mcp (Apache-2.0), written for this plugin. Main thread only; never throws.
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>A snapshot of the system variables an AI run commonly changes, and what differs from it later.</summary>
internal sealed class SystemVariableWatch
{
  /// <summary>The variables watched: dialog switches, the current drawing settings a command or script tends to
  /// change, and the layout tab.</summary>
  private static readonly string[] Watched =
  {
    "FILEDIA", "CMDDIA", "ATTDIA", "ATTREQ", "EXPERT", "NOMUTT",
    "CLAYER", "CECOLOR", "CELTYPE", "CELWEIGHT", "TEXTSTYLE", "DIMSTYLE", "CANNOSCALE",
    "OSMODE", "ORTHOMODE", "SNAPMODE", "POLARMODE", "LTSCALE", "PSLTSCALE", "MSLTSCALE",
    "PDMODE", "PDSIZE", "INSUNITS", "CTAB", "TILEMODE",
  };

  /// <summary>The switches that hide dialogs or prompts: put back when a command fails or is left waiting.</summary>
  private static readonly string[] DialogSwitches = { "FILEDIA", "CMDDIA", "ATTDIA", "ATTREQ", "EXPERT", "NOMUTT" };

  private static readonly string[] FileDialogSwitches = { "FILEDIA", "CMDDIA" };

  private readonly Dictionary<string, object?> _before;

  private SystemVariableWatch(Dictionary<string, object?> before) => _before = before;

  /// <summary>Notes the watched variables now.</summary>
  public static SystemVariableWatch Take()
  {
    var before = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in Watched)
    {
      try { before[name] = App.GetSystemVariable(name); }
      catch (Exception) { /* not in this release: not watched */ }
    }

    return new SystemVariableWatch(before);
  }

  /// <summary>The watched variables that differ now, as name -> {before, after}; null when none changed.</summary>
  public Dictionary<string, object?>? Changed()
  {
    var changed = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    foreach (var (name, before) in _before)
    {
      object? after;
      try { after = App.GetSystemVariable(name); }
      catch (Exception) { continue; }
      if (!Equals(Normalize(before), Normalize(after)))
      {
        changed[name] = new Dictionary<string, object?> { ["before"] = Normalize(before), ["after"] = Normalize(after) };
      }
    }

    return changed.Count > 0 ? changed : null;
  }

  /// <summary>Makes commands ask on the command line instead of opening a file or plot window, for an AI run.</summary>
  public static void HideFileDialogs()
  {
    foreach (var name in FileDialogSwitches)
    {
      try { App.SetSystemVariable(name, (short)0); }
      catch (Exception) { /* stays as the user has it */ }
    }
  }

  /// <summary>Puts FILEDIA and CMDDIA back as they were before <see cref="HideFileDialogs"/>.</summary>
  public void RestoreFileDialogs()
  {
    foreach (var name in FileDialogSwitches)
    {
      if (!_before.TryGetValue(name, out var before)) continue;
      try { App.SetSystemVariable(name, before); }
      catch (Exception) { /* reported by Changed() */ }
    }
  }

  /// <summary>Puts back the dialog switches that changed; returns each as name -> the value restored, plus names it
  /// couldn't set (a command still running can refuse) as name -> null. Null when none had changed.</summary>
  public Dictionary<string, object?>? RestoreDialogSwitches()
  {
    var restored = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in DialogSwitches)
    {
      if (!_before.TryGetValue(name, out var before)) continue;
      try
      {
        if (Equals(Normalize(before), Normalize(App.GetSystemVariable(name)))) continue;
        App.SetSystemVariable(name, before);
        restored[name] = Normalize(before);
      }
      catch (Exception)
      {
        restored[name] = null;
      }
    }

    return restored.Count > 0 ? restored : null;
  }

  /// <summary>A plain value for comparing and JSON: numbers as they are, everything else as text.</summary>
  private static object? Normalize(object? value) => value switch
  {
    null => null,
    short or int or long or double or float or bool => value,
    _ => value.ToString(),
  };
}
