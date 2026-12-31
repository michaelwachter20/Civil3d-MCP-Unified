// HiddenText.cs - "Hide text and pictures" on the ribbon's AI Limits panel: what the AI doesn't get to read while it is on.
// Requests that exist to read words or pictures, or that could read anything (C#, AutoCAD commands, the command line), are
// refused; in the other answers that carry words from the drawing those words are replaced by "[hidden]". Names, layers,
// numbers and point codes still show, which the button's tooltip says: the AI can't work without them. No Civil 3D types,
// so the .NET harness tests it (tests/FileBoundaryHarness/ApprovedIdeasChecks.cs).
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>Which requests are refused, and which words are taken out, while the user hides text and pictures.</summary>
internal static class HiddenText
{
  public const string Mark = "[hidden]";

  private static readonly HashSet<string> Refused = new(StringComparer.Ordinal)
  {
    "getViewImage", "findDrawingText", "executeCode", "queryCode", "scriptRun", "runAcadCommand", "getCommandLine",
  };

  private static readonly Dictionary<string, string[]> Masked = new(StringComparer.Ordinal)
  {
    ["replaceDrawingText"] = ["text", "after"],
    ["listBlockAttributes"] = ["value"],
    ["setBlockAttributes"] = ["before"],
    ["listLabels"] = ["styleContents", "override"],
    ["setLabelText"] = ["styleContents", "override"],
  };

  /// <summary>Why <paramref name="method"/> can't run now, or null when it can.</summary>
  public static string? Refusal(string method) => Refused.Contains(method)
    ? "The user has \"Hide text and pictures\" on (AI Limits on the Civil 3D MCP ribbon tab), so pictures, the drawing's words, and C# or AutoCAD commands, which could read them, are closed to you. Nothing ran. The dedicated civil3d_* tools still work; ask the user to turn it off if this is needed."
    : null;

  /// <summary>True when an answer of <paramref name="method"/> holds words to take out.</summary>
  public static bool Masks(string method) => Masked.ContainsKey(method);

  /// <summary>The answer with the drawing's words replaced; empty and missing ones stay as they are.</summary>
  public static void Mask(string method, JsonNode? answer)
  {
    if (Masked.TryGetValue(method, out var names)) Walk(answer, names);
  }

  private static void Walk(JsonNode? node, string[] names)
  {
    if (node is JsonArray list)
    {
      foreach (var item in list) Walk(item, names);
    }
    else if (node is JsonObject row)
    {
      foreach (var name in row.Select(pair => pair.Key).ToList())
      {
        if (names.Contains(name) && row[name] is JsonValue value && value.TryGetValue<string>(out var text))
        {
          if (text.Length > 0) row[name] = Mark;
        }
        else
        {
          Walk(row[name], names);
        }
      }
    }
  }
}