// ProfileViewBands.cs - fills in the bands of a profile view after a band set is applied, for profileViewCreate and
// profileViewBandSet (ProfileEditCommands.cs). Civil 3D's API applies the set without choosing the profiles its bands
// show and can leave their labels off (its own window does both), so the bands were drawn empty and the answer said
// success. Idea from medmonie's server (ideas only: PolyForm Noncommercial, no code read across); 2026-12-29.
// Measured on 2027 the same day: the import puts the alignment's first profile in BOTH profile slots, and a second
// import on the same view keeps the old label group, which is then deleted with the old bands at the commit.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;

namespace Civil3DMcpPlugin;

/// <summary>Chooses the profiles and labels of a profile view's bands and lists the bands.</summary>
internal static class ProfileViewBands
{
  /// <summary>
  /// Call right after a band set was applied. Gives every profile data band its two profiles (1 the ground, 2 the design)
  /// and every vertical geometry band the design profile, and turns labels on where band set
  /// <paramref name="bandSetStyleId"/> has them on. Without a name, the alignment's only ground or only design profile is
  /// used; when there are several (or none) Civil 3D's own pick stays and the note says so. Returns the answer's
  /// <c>bands</c> (read back) and <c>bandNote</c> (what to check, null when nothing is). CIVIL3D.OBJECT_NOT_FOUND for an
  /// unknown profile name.
  /// </summary>
  internal static (List<Dictionary<string, object?>> Bands, string? Note) Fill(
    Transaction transaction, ProfileView view, ObjectId bandSetStyleId, string? groundName, string? designName)
  {
    var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, view.AlignmentId, OpenMode.ForRead);
    var profiles = alignment.GetProfileIds().Cast<ObjectId>()
      .Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead)).ToList();
    ObjectId Choose(string? name, ProfileType type)
    {
      if (!string.IsNullOrWhiteSpace(name)) return CivilObjectUtils.FindProfileByName(alignment, transaction, name, OpenMode.ForRead).ObjectId;
      var ofType = profiles.Where(profile => profile.ProfileType == type).Take(2).ToList();
      return ofType.Count == 1 ? ofType[0].ObjectId : ObjectId.Null;
    }

    var ground = Choose(groundName, ProfileType.EG);
    var design = Choose(designName, ProfileType.FG);
    var set = CivilObjectUtils.GetRequiredObject<ProfileViewBandSetStyle>(transaction, bandSetStyleId, OpenMode.ForRead);

    static bool Missing(ObjectId id) => id.IsNull || id.IsErased;
    var labelled = 0;
    // Off, then on again from a fresh read: that makes a new label group, which outlives the commit.
    void FillRows(Func<ProfileViewBandItemCollection> read, Action<ProfileViewBandItemCollection> write, ProfileViewBandSetItemCollection styled)
    {
      var off = read();
      if (off.Count == 0) return;
      for (var i = 0; i < off.Count; i++) off[i].ShowLabels = false;
      write(off);

      var rows = read();
      for (var i = 0; i < rows.Count; i++)
      {
        var row = rows[i];
        if (row.BandType == BandType.ProfileData)
        {
          if (!ground.IsNull) row.Profile1Id = ground;
          if (!design.IsNull) row.Profile2Id = design;
        }
        else if (row.BandType == BandType.VerticalGeometry && !design.IsNull)
        {
          row.Profile1Id = design;
        }

        if (i < styled.Count && styled[i].BandType == row.BandType && styled[i].ShowLabels)
        {
          row.ShowLabels = true;
          labelled++;
        }
      }

      write(rows);
    }

    FillRows(view.Bands.GetBottomBandItems, view.Bands.SetBottomBandItems, set.GetBottomBandSetItems());
    FillRows(view.Bands.GetTopBandItems, view.Bands.SetTopBandItems, set.GetTopBandSetItems());
    if (labelled > 0)
    {
      PostCommitVerification.ExpectFact<ProfileView>(view.ObjectId, $"labels on in {labelled} band(s)", saved =>
        saved.Bands.GetBottomBandItems().Concat(saved.Bands.GetTopBandItems()).Count(row => row.ShowLabels) >= labelled);
    }

    // Read back from the view, not from the rows just set.
    string? NameOf(ObjectId id) => Missing(id) ? null : CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead));
    var bands = new List<Dictionary<string, object?>>();
    var empty = 0;
    var usesGround = false;
    var usesDesign = false;
    foreach (var (location, rows) in new[] { ("bottom", view.Bands.GetBottomBandItems()), ("top", view.Bands.GetTopBandItems()) })
    {
      for (var i = 0; i < rows.Count; i++)
      {
        var row = rows[i];
        var usesProfiles = row.BandType is BandType.ProfileData or BandType.VerticalGeometry;
        usesGround |= row.BandType == BandType.ProfileData;
        usesDesign |= usesProfiles;
        if (row.BandType == BandType.ProfileData ? Missing(row.Profile1Id) || Missing(row.Profile2Id) : usesProfiles && Missing(row.Profile1Id)) empty++;
        bands.Add(new Dictionary<string, object?>
        {
          ["location"] = location,
          ["index"] = i,
          ["type"] = row.BandType.ToString(),
          ["style"] = NameOf(row.BandStyleId),
          ["profile1"] = usesProfiles ? NameOf(row.Profile1Id) : null,
          ["profile2"] = row.BandType == BandType.ProfileData ? NameOf(row.Profile2Id) : null,
          ["showLabels"] = row.ShowLabels,
        });
      }
    }

    // Civil 3D fills an unchosen slot with the alignment's first profile, so the band would label the wrong heights.
    var unsure = new List<string>();
    if (usesGround && ground.IsNull) unsure.Add("ground");
    if (usesDesign && design.IsNull) unsure.Add("design");
    if (unsure.Count == 0 && empty == 0) return (bands, null);
    var names = profiles.Count == 0 ? "none yet" : string.Join(", ", profiles.Select(profile => profile.Name));
    var why = unsure.Count == 0
      ? $"{empty} band(s) have no profile for one of their values, so those labels stay empty."
      : $"The alignment has no single {string.Join(" or ", unsure)} profile to pick, so the bands show Civil 3D's own pick there (see profile1 and profile2), which can be the wrong profile.";
    return (bands, $"{why} Apply the band set again with bandGroundProfile and bandDesignProfile (profiles of '{alignment.Name}': {names}).");
  }
}
