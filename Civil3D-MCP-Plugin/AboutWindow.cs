// The About window of the "Civil 3D MCP" ribbon tab (About button) and the C3DMCPABOUT command: what the plugin is, its
// version, who made it and what it is built on, and the MIT license in full. The license text must stay the same as
// the repository's LICENSE file; tests/ribbon_about.test.ts checks it. The project names and the repository address are
// links that open in the user's browser (fixed addresses only). Plain WPF, built in code (no XAML, no files shipped);
// runs on the main (UI) thread only. No drawing access.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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

  /// <summary>Where this fork lives.</summary>
  internal const string RepositoryUrl = "https://github.com/michaelwachter20/civil3d-mcp-unified";

  /// <summary>The two projects this one is built on (as in LICENSE and THIRD_PARTY_NOTICES.md).</summary>
  internal const string SacredGUrl = "https://github.com/Sacred-G/Civil3D-mcp";
  internal const string BarbosaihanUrl = "https://github.com/barbosaihan/civil3d-mcp";

  /// <summary>One line saying what the plugin does.</summary>
  private const string Purpose =
    "Lets an AI assistant work in the drawing open in Autodesk Civil 3D 2027, with your approval for every change.";

  /// <summary>The one line about Autodesk.</summary>
  private const string NotAutodesk = "Not an Autodesk product; not affiliated with or endorsed by Autodesk.";

  /// <summary>The lines above the license as plain text (the command-line fallback): name, version, maintainer, what
  /// it is built on, where it lives.</summary>
  internal static string Summary =>
    $"Civil 3D MCP {Version}\n" +
    Purpose + "\n" +
    "\n" +
    $"Maintained by {Maintainer}.\n" +
    $"Built on Sacred-G/Civil3D-mcp ({SacredGUrl}) by Steven Bouldin and barbosaihan/civil3d-mcp ({BarbosaihanUrl}) by lisiting01.\n" +
    RepositoryUrl + "\n" +
    "\n" +
    NotAutodesk;

  /// <summary>The same lines for the window, with the project names and the repository address as links.</summary>
  private static TextBlock Header()
  {
    var header = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    header.Inlines.Add(new Bold(new Run($"Civil 3D MCP {Version}")));
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new Run(Purpose));
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new Run($"Maintained by {Maintainer}."));
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new Run("Built on "));
    header.Inlines.Add(Link("Sacred-G/Civil3D-mcp", SacredGUrl));
    header.Inlines.Add(new Run(" by Steven Bouldin and "));
    header.Inlines.Add(Link("barbosaihan/civil3d-mcp", BarbosaihanUrl));
    header.Inlines.Add(new Run(" by lisiting01."));
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(Link(RepositoryUrl, RepositoryUrl));
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new LineBreak());
    header.Inlines.Add(new Run(NotAutodesk));
    return header;
  }

  /// <summary>A link that opens <paramref name="url"/> (one of the fixed addresses above, never caller text) in the
  /// user's browser.</summary>
  private static Hyperlink Link(string text, string url)
  {
    var link = new Hyperlink(new Run(text)) { NavigateUri = new Uri(url), ToolTip = url };
    link.RequestNavigate += (_, e) =>
    {
      try
      {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
      }
      catch (System.Exception exception)
      {
        PluginLog.Warn("About", $"Could not open {e.Uri.AbsoluteUri}: {exception.Message}");
        PluginEntry.Say($"Civil 3D MCP: open {e.Uri.AbsoluteUri} in your browser.");
      }

      e.Handled = true;
    };
    return link;
  }

  /// <summary>Shows the window, owned by Civil 3D's main window so it stays on top of it. Never throws: on any
  /// failure the same text goes to the command line.</summary>
  public static void Show()
  {
    try
    {
      var header = Header();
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
