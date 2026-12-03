// The About window of the "Civil 3D MCP" ribbon tab (About button) and the C3DMCPABOUT command: what the plugin is, its
// version, who made it and what it is built on, and the MIT license in full. The license text must stay the same as
// the repository's LICENSE file; tests/ribbon_about.test.ts checks it. Plain WPF, built in code (no XAML, no files
// shipped); runs on the main (UI) thread only. No drawing access.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Civil3DMcpPlugin;

/// <summary>About Civil 3D MCP: plugin facts, credits and the MIT license, in a small modal window.</summary>
internal static class AboutWindow
{
  /// <summary>Who maintains this fork (as in LICENSE and the README).</summary>
  internal const string Maintainer = "Michael Wachter";

  /// <summary>The repository's LICENSE, word for word.</summary>
  internal const string LicenseText =
    "MIT License\n" +
    "\n" +
    "Copyright (c) 2025 lisiting01\n" +
    "Copyright (c) 2026 Steven Bouldin (Sacred-G)\n" +
    "Copyright (c) 2026 Michael Wachter\n" +
    "\n" +
    "Permission is hereby granted, free of charge, to any person obtaining a copy\n" +
    "of this software and associated documentation files (the \"Software\"), to deal\n" +
    "in the Software without restriction, including without limitation the rights\n" +
    "to use, copy, modify, merge, publish, distribute, sublicense, and/or sell\n" +
    "copies of the Software, and to permit persons to whom the Software is\n" +
    "furnished to do so, subject to the following conditions:\n" +
    "\n" +
    "The above copyright notice and this permission notice shall be included in all\n" +
    "copies or substantial portions of the Software.\n" +
    "\n" +
    "THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR\n" +
    "IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,\n" +
    "FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE\n" +
    "AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER\n" +
    "LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,\n" +
    "OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE\n" +
    "SOFTWARE.\n";

  /// <summary>The plugin's version, as the assembly carries it (from package.json via GeneratedVersion.props).</summary>
  internal static string Version =>
    typeof(PluginEntry).Assembly.GetName().Version?.ToString(3) ?? "unknown";

  /// <summary>The lines above the license: name, version, maintainer, what it is built on, where it lives.</summary>
  internal static string Summary =>
    $"Civil 3D MCP {Version}\n" +
    "Lets an AI assistant work in the drawing open in Autodesk Civil 3D 2027, with your approval for every change.\n" +
    "\n" +
    $"Maintained by {Maintainer}.\n" +
    "Built on Sacred-G/Civil3D-mcp by Steven Bouldin and barbosaihan/civil3d-mcp by lisiting01.\n" +
    "https://github.com/michaelwachter20/civil3d-mcp-unified\n" +
    "\n" +
    "Not an Autodesk product; not affiliated with or endorsed by Autodesk.";

  /// <summary>Shows the window, owned by Civil 3D's main window so it stays on top of it. Never throws: on any
  /// failure the same text goes to the command line.</summary>
  public static void Show()
  {
    try
    {
      var header = new TextBlock
      {
        Text = Summary,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 12),
      };
      var license = new TextBox
      {
        Text = LicenseText,
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11,
        Height = 230,
      };
      var close = new Button
      {
        Content = "OK",
        Width = 80,
        Margin = new Thickness(0, 12, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Center,
        IsDefault = true,
        IsCancel = true,
      };
      var panel = new StackPanel { Margin = new Thickness(16) };
      panel.Children.Add(header);
      panel.Children.Add(license);
      panel.Children.Add(close);

      var window = new Window
      {
        Title = "About Civil 3D MCP",
        Content = panel,
        Width = 560,
        SizeToContent = SizeToContent.Height,
        ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
      };
      close.Click += (_, _) => window.Close();
      var owner = CivilExecution.MainWindowHandle;
      if (owner != IntPtr.Zero)
      {
        new System.Windows.Interop.WindowInteropHelper(window) { Owner = owner };
      }

      window.ShowDialog();
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("About", $"Could not show the About window: {exception.Message}");
      PluginEntry.Say(Summary + "\n\n" + LicenseText);
    }
  }
}
