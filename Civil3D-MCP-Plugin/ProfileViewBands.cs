// ProfileViewBands.cs - fills in the bands of a profile view after a band set is applied, for profileViewCreate and
// profileViewBandSet (ProfileEditCommands.cs). Civil 3D's API applies the set without choosing the profiles its bands
// show and can leave their labels off (its own window does both), so the bands were drawn empty and the answer said
// success. Idea from medmonie's server (ideas only: PolyForm Noncommercial, no code read across); 2026-12-29.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;

namespace Civil3DMcpPlugin;

/// <summary>Chooses the profiles and labels of a profile view's bands and lists the bands.</summary>
internal static class ProfileViewBands
{
  /// <summary>
  /// Gives every profile data band its two profiles (1 the ground, 2 the design) and every vertical geometry band the
  /// design profile, where none is set or one is named here, and turns labels on where band set
  /// <paramref name="bandSetStyleId"/> has them on. Without a name, the alignment's only ground or only design profile is
  /// used; when there are several none is guessed. Returns the answer's <c>bands</c> (read back) and <c>bandNote</c>
  /// (what is still missing, null when nothing is). CIVIL3D.OBJECT_NOT_FOUND for an unknown profile name.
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

    var ground = (Id: Choose(groundName, ProfileType.EG), Named: !string.IsNullOrWhiteSpace(groundName));
    var design = (Id: Choose(designName, ProfileType.FG), Named: !string.IsNullOrWhiteSpace(designName));
    var set = CivilObjectUtils.GetRequiredObject<ProfileViewBandSetStyle>(transaction, bandSetStyleId, OpenMode.ForRead);

    static bool Missing(ObjectId id) => id.IsNull || id.IsErased;
    bool FillRows(ProfileViewBandItemCollection rows, ProfileViewBandSetItemCollection styled)
    {
      var changed = false;
      for (var i = 0; i < rows.Count; i++)
      {
        var row = rows[i];
        if (row.BandType == BandType.ProfileData)
        {
          if (!ground.Id.IsNull && (ground.Named || Missing(row.Profile1Id)) && row.Profile1Id != ground.Id) { row.Profile1Id = ground.Id; changed = true; }
          if (!design.Id.IsNull && (design.Named || Missing(row.Profile2Id)) && row.Profile2Id != design.Id) { row.Profile2Id = design.Id; changed = true; }
        }
        else if (row.BandType == BandType.VerticalGeometry
          && !design.Id.IsNull && (design.Named || Missing(row.Profile1Id)) && row.Profile1Id != design.Id)
        {
          row.Profile1Id = design.Id;
          changed = true;
        }

        if (i < styled.Count && styled[i].BandType == row.BandType && styled[i].ShowLabels && !row.ShowLabels)
        {
          row.ShowLabels = true;
          changed = true;
        }
      }

      return changed;
    }

    var bottom = view.Bands.GetBottomBandItems();
    if (FillRows(bottom, set.GetBottomBandSetItems())) view.Bands.SetBottomBandItems(bottom);
    var top = view.Bands.GetTopBandItems();
    if (FillRows(top, set.GetTopBandSetItems())) view.Bands.SetTopBandItems(top);

    // Read back from the view, not from the rows just set.
    string? NameOf(ObjectId id) => Missing(id) ? null : CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead));
    var bands = new List<Dictionary<string, object?>>();
    var empty = 0;
    foreach (var (location, rows) in new[] { ("bottom", view.Bands.GetBottomBandItems()), ("top", view.Bands.GetTopBandItems()) })
    {
      for (var i = 0; i < rows.Count; i++)
      {
        var row = rows[i];
        var usesProfiles = row.BandType is BandType.ProfileData or BandType.VerticalGeometry;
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

    var note = empty == 0
      ? null
      : $"{empty} band(s) still have no profile for one of their values, so those labels stay empty: Civil 3D had no single ground or design profile to pick. " +
        $"Apply the band set again with bandGroundProfile and bandDesignProfile (profiles of '{alignment.Name}': {(profiles.Count == 0 ? "none yet" : string.Join(", ", profiles.Select(profile => profile.Name)))}).";
    return (bands, note);
  }
}
