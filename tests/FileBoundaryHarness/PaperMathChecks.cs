// Harness checks for PaperMath, the paper and PDF arithmetic PdfPublisher uses to put each sheet on the right PDF
// paper and to check the finished file: paper sizes from DWG To PDF's media names, the same-size and smallest-fit
// choices, the fit wording, plot-scale text and the page sizes read back from a PDF. Program.cs calls
// PaperMathChecks.Run(); the first failed check throws, which fails the harness run.

using Civil3DMcpPlugin;

/// <summary>Offline checks of PaperMath (run by Program.cs).</summary>
public static class PaperMathChecks
{
  // Part of the list DWG To PDF.pc3 offers in Civil 3D 2027 (read live 2026-12-10).
  private static readonly string[] Media =
  {
    "ANSI_A_(11.00_x_8.50_Inches)", "ANSI_A_(8.50_x_11.00_Inches)", "ANSI_B_(11.00_x_17.00_Inches)",
    "ANSI_B_(17.00_x_11.00_Inches)", "ANSI_D_(22.00_x_34.00_Inches)", "ANSI_D_(34.00_x_22.00_Inches)",
    "ANSI_full_bleed_D_(34.00_x_22.00_Inches)", "ARCH_D_(24.00_x_36.00_Inches)", "ARCH_D_(36.00_x_24.00_Inches)",
    "ARCH_expand_D_(36.00_x_24.00_Inches)", "ARCH_full_bleed_D_(24.00_x_36.00_Inches)",
    "ARCH_full_bleed_D_(36.00_x_24.00_Inches)", "ISO_A1_(841.00_x_594.00_MM)", "ARCH_E1_(30.00_x_42.00_Inches)",
    "ARCH_full_bleed_E1_(30.00_x_42.00_Inches)", "ISO_full_bleed_B1_(707.00_x_1000.00_MM)",
  };

  private static (double, double) Inches(double width, double height) => (width * 25.4, height * 25.4);

  /// <summary>Drawing content per page, as DWG To PDF stores it (read live 2026-12-10: an empty layout's page has one
  /// 27-byte stream, a sheet several streams of KB): direct and indirect /Length, several streams, no /Contents.</summary>
  private static void CheckEmptyPages()
  {
    const string pdf = "%PDF-1.5\n"
      + "17 0 obj << /Length 4221 /Filter /FlateDecode >> stream\n...\nendstream\nendobj\n"
      + "66 0 obj << /Length 80 0 R /Filter /FlateDecode >> stream\n...\nendstream\nendobj\n"
      + "80 0 obj 220421\nendobj\n"
      + "68 0 obj << /Length 27 /Filter /FlateDecode >> stream\nx\nendstream\nendobj\n"
      + "70 0 obj << /Type /Pages /Kids [71 0 R 72 0 R 73 0 R] /Count 3 /MediaBox [0 0 612 792] >>\nendobj\n"
      + "71 0 obj << /Type /Page /Parent 70 0 R /Contents [17 0 R\n66 0 R\n] >>\nendobj\n"
      + "72 0 obj << /Type /Page /Parent 70 0 R /Contents [68 0 R] >>\nendobj\n"
      + "73 0 obj << /Type /Page /Parent 70 0 R >>\nendobj\n";
    var bytes = PaperMath.ReadPdfPageContentBytesFromText(pdf);
    Assert(bytes != null && bytes.Count == 3, "Three pages must be read.");
    Assert(bytes![0] == 4221 + 220421, "The sheet's content is its two streams, one with an indirect length.");
    Assert(bytes[1] == 27 && bytes[1] < PaperMath.EmptyPageBytes, "The empty layout's 27 bytes count as empty.");
    Assert(bytes[2] == 0, "A page with no /Contents is empty.");
    Assert(bytes[0] >= PaperMath.EmptyPageBytes, "A real sheet isn't empty.");
  }

  /// <summary>Runs every check; throws InvalidOperationException on the first that fails.</summary>
  public static void Run()
  {
    CheckSizes();
    CheckChoice();
    CheckFitAndScale();
    CheckPdfPages();
    CheckEmptyPages();
    CheckOffSheet();
  }

  private static void CheckOffSheet()
  {
    // An 11 x 8.5 sheet whose limits start at the margins (-0.25, -0.25), as the Letter layouts have them.
    var sheet = (-0.25, -0.25, 10.75, 8.25);
    Assert(!PaperMath.RunsOff((5.25, 4.0, 8, 6), sheet), "An 8 x 6 viewport in the middle is on the sheet.");
    Assert(PaperMath.RunsOff((0, 0, 8, 6), sheet), "An 8 x 6 viewport centred at 0,0 (the old default) runs off it.");
    Assert(PaperMath.RunsOff((5.25, 4.0, 12, 6), sheet), "A viewport wider than the sheet runs off it.");
    Assert(!PaperMath.RunsOff((5.25, 4.0, 11, 8.5), sheet), "One the sheet's exact size is on it.");
  }

  private static void CheckSizes()
  {
    var b = PaperMath.MediaSizeMm("ANSI_B_(17.00_x_11.00_Inches)")!.Value;
    Assert(Math.Abs(b.Width - 431.8) < 0.01 && Math.Abs(b.Height - 279.4) < 0.01, "ANSI B is 17 x 11 in.");
    var a1 = PaperMath.MediaSizeMm("ISO_A1_(841.00_x_594.00_MM)")!.Value;
    Assert(a1.Width == 841 && a1.Height == 594, "ISO A1 is read in mm.");
    Assert(PaperMath.MediaSizeMm("psk:NorthAmericaLetter") == null, "A plotter's own name carries no size.");
    Assert(PaperMath.SameSize(Inches(8.5, 11), Inches(11, 8.5)), "Sizes compare either way round.");
    Assert(!PaperMath.SameSize(Inches(8.5, 11), Inches(8.5, 14)), "Letter isn't Legal.");
  }

  private static void CheckChoice()
  {
    // Seen live 2026-12-10: a plotter's Letter (215.9 x 279.4 mm) went on 11x17; DWG To PDF calls it ANSI_A.
    Assert(PaperMath.SameSizeMedia(Media, (215.9, 279.4)) == "ANSI_A_(8.50_x_11.00_Inches)", "Letter matches ANSI A, same way round.");
    Assert(PaperMath.SameSizeMedia(Media, Inches(36, 24)) == "ARCH_D_(36.00_x_24.00_Inches)", "36 x 24 is ARCH D.");
    Assert(PaperMath.SameSizeMedia(Media, Inches(32, 24)) == null, "No 32 x 24 paper.");
    // A size the device lacks goes on the smallest paper it fits on, full bleed of equal size (no margins).
    Assert(PaperMath.SmallestHolding(Media, Inches(32, 24)) == "ARCH_full_bleed_D_(36.00_x_24.00_Inches)", "32 x 24 on 36 x 24 full bleed.");
    Assert(PaperMath.SmallestHolding(Media, Inches(24, 32)) == "ARCH_full_bleed_D_(24.00_x_36.00_Inches)", "24 x 32 on the upright one.");
    Assert(PaperMath.SmallestHolding(Media, Inches(30, 20)) == "ANSI_full_bleed_D_(34.00_x_22.00_Inches)", "30 x 20 on 34 x 22.");
    Assert(PaperMath.SmallestHolding(Media, Inches(60, 40)) == null, "Nothing holds 60 x 40 here.");
    Assert(PaperMath.SmallestHolding(Media, (0, 0)) == null, "An unknown size chooses nothing.");
    // Seen live 2026-12-10: an Arch E2 sheet (26 x 38) went on metric ISO B1; an inch sheet takes an inch paper first.
    Assert(PaperMath.SmallestHolding(Media, Inches(26, 38)) == "ARCH_full_bleed_E1_(30.00_x_42.00_Inches)", "Arch E2 on ARCH E1, not ISO B1.");
    Assert(PaperMath.SmallestHolding(Media, Inches(26, 38), inches: false) == "ISO_full_bleed_B1_(707.00_x_1000.00_MM)", "A mm sheet takes the mm paper.");
  }

  private static void CheckFitAndScale()
  {
    Assert(PaperMath.DescribeFit(Inches(32, 24), PaperMath.MediaSizeMm("ARCH_D_(36.00_x_24.00_Inches)")).StartsWith("the whole sheet"), "32 x 24 fits 36 x 24.");
    Assert(PaperMath.DescribeFit(Inches(36, 24), PaperMath.MediaSizeMm("ANSI_B_(17.00_x_11.00_Inches)")).Contains("cut off"), "36 x 24 on 11x17 is cut off.");
    Assert(PaperMath.DescribeFit(Inches(36, 24), null) == "it may not fit the page", "Unknown paper size.");
    Assert(PaperMath.ScaleText(1) == "1:1" && PaperMath.ScaleText(0.5) == "1:2" && PaperMath.ScaleText(2) == "2:1", "Scale text.");
    Assert(PaperMath.ScaleText(null) == "unknown" && PaperMath.ScaleText(0) == "unknown", "No scale.");
  }

  private static void CheckPdfPages()
  {
    // Two pages: one with its own MediaBox, one taking the page tree's (as a PDF may write them).
    const string pdf = "%PDF-1.6\n1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n"
      + "2 0 obj << /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 /MediaBox [0 0 2592 1728] >> endobj\n"
      + "3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R >> endobj\n"
      + "4 0 obj << /Type /Page /Parent 2 0 R /Contents 6 0 R >> endobj\n"
      + "7 0 obj << /Type /PageLabel >> endobj\n";
    var sizes = PaperMath.ReadPdfPageSizesFromText(pdf);
    Assert(sizes is { Count: 2 }, "Two page objects (the page tree and labels aren't pages).");
    Assert(sizes![0] == (612, 792), "Letter page from its own MediaBox.");
    Assert(sizes[1] == (2592, 1728), "36 x 24 page from the page tree's MediaBox.");
    Assert(PaperMath.ReadPdfPageSizesFromText("%PDF-1.7\n1 0 obj << /Type /ObjStm /N 3 >> stream ... endstream endobj") == null,
      "Pages inside compressed object streams can't be read: null, not zero pages.");
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
