// Test stubs of the plugin's PluginRuntime argument helpers and LookupUtils.NotFound, so ScriptApiLookup.cs compiles
// into the harness without Civil 3D. Keep the signatures and behaviour in step with Civil3D-MCP-Plugin's real ones.

using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

public static class PluginRuntime
{
  public static string? GetOptionalString(JsonObject? parameters, string name) =>
    parameters?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

  public static bool? GetOptionalBool(JsonObject? parameters, string name) =>
    parameters?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

  public static int? GetOptionalInt(JsonObject? parameters, string name) =>
    parameters?[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}

internal static class LookupUtils
{
  internal static JsonRpcDispatchException NotFound(string what, string name, IEnumerable<string> available, string where = "in this drawing") =>
    new("CIVIL3D.OBJECT_NOT_FOUND", $"{what} '{name}' is not {where}. {NameHints.Describe(name, available)}");
}
