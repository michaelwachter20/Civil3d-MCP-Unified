// PaperMath.cs - the paper and PDF arithmetic of PdfPublisher, kept free of AutoCAD so the .NET harness
// (tests/FileBoundaryHarness) can test it: paper sizes read from DWG To PDF's media names, choosing a paper of the
// sheet's size or the smallest one it fits on, how a sheet fits the paper it went on, plot-scale text, and the page
// sizes read back from a finished PDF. PdfPublisher calls these through `using static`. Added 2026-12-10 (review of
// puran-water/autocad-mcp, and the user's ask that every published PDF be the right sheet size and scale).
namespace Civil3DMcpPlugin;

/// <summary>Paper sizes, paper choice, fit and plot-scale text, and PDF page sizes: no AutoCAD types.</summary>
internal static class PaperMath
{
  private static readonly System.Text.RegularExpressions.Regex MediaBoxPattern =
    new(@"/MediaBox\s*\[\s*(-?[\d.]+)\s+(-?[\d.]+)\s+(-?[\d.]+)\s+(-?[\d.]+)\s*\]", System.Text.RegularExpressions.RegexOptions.Compiled);

  private static readonly System.Text.RegularExpressions.Regex PageTypePattern =
    new(@"/Type\s*/Page(?![A-Za-z])", System.Text.RegularExpressions.RegexOptions.Compiled);

  private static readonly System.Text.RegularExpressions.Regex PagesTypePattern =
    new(@"/Type\s*/Pages(?![A-Za-z])", System.Text.RegularExpressions.RegexOptions.Compiled);

  /// <summary>The page sizes of a PDF (PdfPublisher.ReadPdfPageSizes) from its bytes as Latin-1 text.</summary>
  internal static List<(double Width, double Height)>? ReadPdfPageSizesFromText(string text)
  {
    (double Width, double Height)? Box(string chunk)
    {
      var box = MediaBoxPattern.Match(chunk);
      if (!box.Success) return null;
      var invariant = System.Globalization.CultureInfo.InvariantCulture;
      double At(int group) => double.Parse(box.Groups[group].Value, invariant);
      return (Math.Abs(At(3) - At(1)), Math.Abs(At(4) - At(2)));
    }

    (double Width, double Height)? inherited = null;
    var pages = new List<(double Width, double Height)?>();
    foreach (var chunk in text.Split("endobj"))
    {
      if (PagesTypePattern.IsMatch(chunk))
      {
        inherited ??= Box(chunk);
      }
      else if (PageTypePattern.IsMatch(chunk))
      {
        pages.Add(Box(chunk));
      }
    }

    if (pages.Count == 0 || pages.Any(page => page == null && inherited == null)) return null;
    return pages.Select(page => page ?? inherited!.Value).ToList();
  }

  /// <summary>
  /// Below this many bytes of (compressed) drawing content, a PDF page counts as empty. DWG To PDF wrote 27 bytes for a
  /// layout with nothing on it and about 224 KB for a plain test sheet (read live 2026-12-10); a sheet with only a
  /// title block border takes several KB.
  /// </summary>
  internal const long EmptyPageBytes = 256;

  private static readonly System.Text.RegularExpressions.Regex ContentsPattern =
    new(@"/Contents\s*(\[[^\]]*\]|\d+\s+\d+\s+R)", System.Text.RegularExpressions.RegexOptions.Compiled);

  private static readonly System.Text.RegularExpressions.Regex ObjectHeaderPattern =
    new(@"(?<![\d])(\d+)\s+\d+\s+obj\b", System.Text.RegularExpressions.RegexOptions.Compiled);

  /// <summary>
  /// How many bytes of drawing content each page of a PDF holds (the /Length of its /Contents streams, compressed as
  /// stored, an indirect length followed), in the same order as <see cref="ReadPdfPageSizesFromText"/>; null for a page
  /// whose content can't be measured. Null when no page can be read. Idea from the review of
  /// solomonkalema/civil3d-vehicle-tracking-mcp (sheetcheck.py, ideas only; written fresh, 2026-12-10).
  /// </summary>
  internal static List<long?>? ReadPdfPageContentBytesFromText(string text)
  {
    // Object number -> its dictionary text and, for a plain number object, its value.
    var objects = new Dictionary<string, string>(StringComparer.Ordinal);
    var pageChunks = new List<string>();
    foreach (var chunk in text.Split("endobj"))
    {
      var header = ObjectHeaderPattern.Match(chunk);
      if (header.Success) objects[header.Groups[1].Value] = chunk[header.Index..];
      if (PageTypePattern.IsMatch(chunk) && !PagesTypePattern.IsMatch(chunk)) pageChunks.Add(chunk);
    }

    if (pageChunks.Count == 0) return null;

    long? Length(string number)
    {
      if (!objects.TryGetValue(number, out var body)) return null;
      var length = System.Text.RegularExpressions.Regex.Match(body, @"/Length\s+(\d+)(\s+\d+\s+R)?");
      if (!length.Success) return null;
      if (!length.Groups[2].Success) return long.Parse(length.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
      // An indirect length: "n 0 obj 1234".
      if (!objects.TryGetValue(length.Groups[1].Value, out var lengthObject)) return null;
      var value = System.Text.RegularExpressions.Regex.Match(lengthObject, @"obj\s+(\d+)");
      return value.Success ? long.Parse(value.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    return pageChunks.Select(chunk =>
    {
      var contents = ContentsPattern.Match(chunk);
      if (!contents.Success) return (long?)0; // a page with no content at all
      long total = 0;
      foreach (System.Text.RegularExpressions.Match reference in System.Text.RegularExpressions.Regex.Matches(contents.Groups[1].Value, @"(\d+)\s+\d+\s+R"))
      {
        if (Length(reference.Groups[1].Value) is not { } bytes) return null;
        total += bytes;
      }

      return total;
    }).ToList();
  }

  /// <summary>Whether a canonical media name ("ANSI_D_(34.00_x_22.00_Inches)") is landscape (wider than tall); null
  /// when its size can't be read from the name.</summary>
  internal static bool? IsLandscape(string mediaName)
  {
    var size = System.Text.RegularExpressions.Regex.Match(mediaName, @"(\d+(?:\.\d+)?)_x_(\d+(?:\.\d+)?)");
    if (!size.Success) return null;
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    return double.Parse(size.Groups[1].Value, invariant) >= double.Parse(size.Groups[2].Value, invariant);
  }

  /// <summary>The device paper whose size is the layout's (within 1 mm), the same way round first, then turned;
  /// null when none is or the layout's size isn't known.</summary>
  internal static string? SameSizeMedia(IReadOnlyList<string> media, (double Width, double Height) sizeMm)
  {
    if (sizeMm.Width <= 0 || sizeMm.Height <= 0) return null;
    bool Near(double a, double b) => Math.Abs(a - b) <= 1.0;
    var sized = media.Select(name => (name, size: MediaSizeMm(name))).Where(item => item.size != null).ToList();
    return sized.FirstOrDefault(item => Near(item.size!.Value.Width, sizeMm.Width) && Near(item.size.Value.Height, sizeMm.Height)).name
      ?? sized.FirstOrDefault(item => Near(item.size!.Value.Width, sizeMm.Height) && Near(item.size.Value.Height, sizeMm.Width)).name;
  }

  /// <summary>US and ISO papers by the name people use, in mm, the long side first.</summary>
  private static readonly Dictionary<string, (double Long, double Short)> Papers = new(StringComparer.OrdinalIgnoreCase)
  {
    ["LETTER"] = (279.4, 215.9), ["LEGAL"] = (355.6, 215.9), ["TABLOID"] = (431.8, 279.4), ["LEDGER"] = (431.8, 279.4),
    ["ANSIA"] = (279.4, 215.9), ["ANSIB"] = (431.8, 279.4), ["ANSIC"] = (558.8, 431.8), ["ANSID"] = (863.6, 558.8), ["ANSIE"] = (1117.6, 863.6),
    ["ARCHA"] = (304.8, 228.6), ["ARCHB"] = (457.2, 304.8), ["ARCHC"] = (609.6, 457.2), ["ARCHD"] = (914.4, 609.6), ["ARCHE"] = (1219.2, 914.4), ["ARCHE1"] = (1066.8, 762),
    ["A0"] = (1189, 841), ["A1"] = (841, 594), ["A2"] = (594, 420), ["A3"] = (420, 297), ["A4"] = (297, 210),
  };

  /// <summary>
  /// The plotter's paper for what someone asked: its own name, a usual one ("ARCH D", "ANSI B", "A1", "Tabloid"), or a size
  /// ("24x36" in inches, "841 x 594 mm"), the way round asked for. <c>Turned</c> when the plotter only has it the other way
  /// round, so the plot must be turned. Of several, the one named for it, then a full bleed one (no margins). Null when
  /// there is none.
  /// </summary>
  internal static (string Media, bool Turned)? ChoosePaper(IReadOnlyList<string> media, string asked, bool landscape)
  {
    var exact = media.FirstOrDefault(name => string.Equals(name, asked.Trim(), StringComparison.OrdinalIgnoreCase));
    if (exact != null) return (exact, IsLandscape(exact) is { } wide && wide != landscape);
    var plain = new string(asked.Where(char.IsLetterOrDigit).ToArray());
    if (plain.StartsWith("ISO", StringComparison.OrdinalIgnoreCase)) plain = plain[3..];
    if (!Papers.TryGetValue(plain, out var size))
    {
      var typed = System.Text.RegularExpressions.Regex.Match(asked.Trim(), @"^(\d+(?:\.\d+)?)\s*(?:""|in|inches|mm)?\s*[xX]\s*(\d+(?:\.\d+)?)\s*(""|in|inches|mm)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
      if (!typed.Success) return null;
      var invariant = System.Globalization.CultureInfo.InvariantCulture;
      var per = typed.Groups[3].Value.Equals("mm", StringComparison.OrdinalIgnoreCase) ? 1 : 25.4;
      var (one, other) = (double.Parse(typed.Groups[1].Value, invariant) * per, double.Parse(typed.Groups[2].Value, invariant) * per);
      size = (Math.Max(one, other), Math.Min(one, other));
      plain = string.Empty;
    }

    var family = plain.StartsWith("ANSI", StringComparison.OrdinalIgnoreCase) ? "ANSI" : plain.StartsWith("ARCH", StringComparison.OrdinalIgnoreCase) ? "ARCH" : string.Empty;
    string? Of((double Width, double Height) wanted) => media.Select((name, index) => (name, index, size: MediaSizeMm(name)))
      .Where(item => item.size is { } own && Math.Abs(own.Width - wanted.Width) <= 1 && Math.Abs(own.Height - wanted.Height) <= 1)
      .OrderBy(item => family.Length > 0 && item.name.StartsWith(family, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
      .ThenBy(item => item.name.Contains("full_bleed", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(item => item.index)
      .Select(item => item.name).FirstOrDefault();
    var upright = landscape ? size : (size.Short, size.Long);
    if (Of(upright) is { } same) return (same, false);
    return Of((upright.Item2, upright.Item1)) is { } turned ? (turned, true) : null;
  }

  /// <summary>"1:1", "1:2" or "2:1" for paper units per drawing unit; "unknown" for none.</summary>
  internal static string ScaleText(double? ratio) => ratio switch
  {
    null or <= 0 => "unknown",
    var r when Math.Abs(r.Value - 1) <= 1e-6 => "1:1",
    var r when r.Value < 1 => $"1:{(1 / r.Value).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}",
    var r => $"{r.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}:1",
  };

  /// <summary>Whether a sheet viewport (centre, width, height) runs off the sheet (its layout's limits), all in paper
  /// units; a hair over (0.001) counts as on.</summary>
  internal static bool RunsOff((double X, double Y, double Width, double Height) viewport, (double MinX, double MinY, double MaxX, double MaxY) sheet)
  {
    const double slack = 0.001;
    return viewport.X - viewport.Width / 2 < sheet.MinX - slack || viewport.X + viewport.Width / 2 > sheet.MaxX + slack
      || viewport.Y - viewport.Height / 2 < sheet.MinY - slack || viewport.Y + viewport.Height / 2 > sheet.MaxY + slack;
  }

  /// <summary>Whether two sizes (mm) are the same within 1 mm, either way round.</summary>
  internal static bool SameSize((double Width, double Height) a, (double Width, double Height) b) =>
    (Math.Abs(a.Width - b.Width) <= 1 && Math.Abs(a.Height - b.Height) <= 1)
    || (Math.Abs(a.Width - b.Height) <= 1 && Math.Abs(a.Height - b.Width) <= 1);

  /// <summary>The smallest device paper the whole sheet fits on, the same way round first, then turned; of equal size,
  /// a full-bleed one (no margins, so a sheet as tall as the paper isn't trimmed). Papers in the sheet's own units
  /// (inches, or mm with <paramref name="inches"/> false) come first: an Arch E2 sheet went on metric ISO B1 when
  /// ARCH E1 also held it (seen live 2026-12-10). Null when none is big enough or the layout's size isn't known.</summary>
  internal static string? SmallestHolding(IReadOnlyList<string> media, (double Width, double Height) sizeMm, bool inches = true)
  {
    if (sizeMm.Width <= 0 || sizeMm.Height <= 0) return null;
    var unit = inches ? "_Inches)" : "_MM)";
    var ownUnits = media.Where(name => name.EndsWith(unit, StringComparison.OrdinalIgnoreCase)).ToList();
    return SmallestOf(ownUnits, sizeMm) ?? SmallestOf(media, sizeMm);
  }

  private static string? SmallestOf(IReadOnlyList<string> media, (double Width, double Height) sizeMm)
  {
    var sized = media.Select(name => (name, size: MediaSizeMm(name))).Where(item => item.size != null)
      .Select(item => (item.name, width: item.size!.Value.Width, height: item.size.Value.Height)).ToList();
    string? Smallest(Func<(string name, double width, double height), bool> fits) => sized.Where(fits)
      .OrderBy(item => item.width * item.height)
      .ThenBy(item => item.name.Contains("full_bleed", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
      .Select(item => item.name).FirstOrDefault();
    return Smallest(item => item.width >= sizeMm.Width - 1 && item.height >= sizeMm.Height - 1)
      ?? Smallest(item => item.width >= sizeMm.Height - 1 && item.height >= sizeMm.Width - 1);
  }

  /// <summary>A canonical media name's size in mm ("ANSI_B_(17.00_x_11.00_Inches)", "ISO_A3_(420.00_x_297.00_MM)");
  /// null when the name doesn't carry one.</summary>
  internal static (double Width, double Height)? MediaSizeMm(string mediaName)
  {
    var size = System.Text.RegularExpressions.Regex.Match(mediaName, @"(\d+(?:\.\d+)?)_x_(\d+(?:\.\d+)?)_(Inches|MM)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    if (!size.Success) return null;
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    var factor = size.Groups[3].Value.Equals("Inches", StringComparison.OrdinalIgnoreCase) ? 25.4 : 1.0;
    return (double.Parse(size.Groups[1].Value, invariant) * factor, double.Parse(size.Groups[2].Value, invariant) * factor);
  }

  /// <summary>How a layout's paper fits the paper it went on: cut off when it is larger either way round, whole with
  /// blank paper around it when it fits; a plain "it may not fit" when a size isn't known.</summary>
  internal static string DescribeFit((double Width, double Height) layoutMm, (double Width, double Height)? paperMm)
  {
    if (layoutMm.Width <= 0 || layoutMm.Height <= 0 || paperMm is not { } paper) return "it may not fit the page";
    var (longSheet, shortSheet) = (Math.Max(layoutMm.Width, layoutMm.Height), Math.Min(layoutMm.Width, layoutMm.Height));
    var (longPaper, shortPaper) = (Math.Max(paper.Width, paper.Height), Math.Min(paper.Width, paper.Height));
    return longSheet > longPaper + 1 || shortSheet > shortPaper + 1
      ? "the sheet is bigger than that paper, so part of it may be cut off"
      : "the whole sheet is on it, with blank paper around it";
  }
}
