---
name: plan_point_labels
category: workflows
description: Lay out COGO point labels on a plan sheet the way a surveyor hand-places them - survey lines that cross limit/perimeter lines get neat per-type columns stacked clear of the lines (TOP, middle, TOE), repeat shots are listed for a hide group, and every other clash is cleared to the nearest clean spot, measured exactly with in-memory Explode. Labels only; points never move. Suggested saved script name plan-point-labels.
requires_write: true
parameters:
  - name: drawing
    type: string
    required: true
    description: File name of the drawing (guard - the run stops if another drawing is active)
  - name: viewports
    type: string[]
    required: true
    description: Handles of the plan-sheet viewports that show this area (same view); a label shown on any of them counts
  - name: alignment
    type: string
    required: true
    description: Alignment the stations and offsets are measured on
  - name: sides
    type: json
    required: true
    description: Display point group -> -1 (back-station side) or 1 (ahead side), e.g. {"Group A":-1,"Group B":1}
  - name: bandLayers
    type: string[]
    required: true
    description: Words in the layer names of the limit/perimeter lines the survey lines cross
  - name: obstacleLayers
    type: string[]
    required: false
    description: Layer-name starts of other linework labels must not cross (e.g. station ticks)
  - name: outerType
    type: string
    required: false
    description: Display group whose label takes the outermost row among level shots
  - name: keep
    type: string[]
    required: false
    description: Point numbers whose survey line (hand-placed by the user) is left exactly as it is
  - name: repeatFt
    type: number
    required: false
    description: Same group and role within this distance = repeat shot, older one listed to hide (default 2)
  - name: lineFt
    type: number
    required: false
    description: Shots this close to a limit/perimeter line belong to a survey line (default 6)
  - name: slantGapIn
    type: number
    required: false
    description: Clear paper between two label texts when either is drawn at an angle (default 0.03)
  - name: levelGapIn
    type: number
    required: false
    description: Clear paper between two level label texts (default 0.012)
  - name: lineGapIn
    type: number
    required: false
    description: Clear paper between label text and another point's marker or another label's leader (default 0.012)
  - name: dryRun
    type: boolean
    required: false
    description: Report only; everything is rolled back (default true)
---

## When to use
A plan sheet shows several surveys of the same work (e.g. a design limit, a finished-floor survey and a base survey),
each in its own display point group, and the shots taken along survey lines across limit/perimeter lines pile up
there. The interior grid usually reads fine; the edges don't. Proven on a live Civil 3D 2027 sheet (twisted
viewport, ~1000 visible labels): about 3 seconds per run, one undo step. For a general de-overlap of every label on a
sheet, see `declutter_point_labels`.

## Hard rules
- Never move, explode or edit a point. Only label positions change; hiding is a separate step (add the listed
  `hideNums` to the hide group's include list), because a preview may not change point groups.
- A survey line the user placed by hand (`keep`) is the model and is never touched.
- Each survey line shows only TOP, one middle (GRID) and TOE per survey; extra shots are repeats to hide.
- Rules, not spot fixes: when the user points at a bad label, change the rule that put it there, re-run the whole
  sheet, and say so.

## Layout rules (from a user's hand-placed example)
- Each display group has its own side of the survey line (`sides`), the same reach out for the whole column (pushed
  past any sample line), and rows stacked above/below the band of limit lines, a clear gap off them.
- Rows follow the shots' order across the band, so leaders never cross; a shot clearly inside or outside a perimeter
  line keeps its label on its own side. Among shots level with each other, `outerType` takes the outermost row.
- A line with only one type whose column runs into a neighbour uses its empty side; rows taken by a neighbouring
  line's label or leader are skipped.
- Everything else that still clashes moves to the nearest clean spot (own side first, standard reach). A callout
  (MLeader) touching a label slides its text and landing while its arrowhead stays put; if no callout spot is
  clear within 0.6", a stacked label moves instead as a last resort.

## What counts as a clash (all measured exactly, in sheet inches)
- Text on text: level labels need `levelGapIn` (0.012") of clear paper - edge to edge reads as touching on paper;
  when either label is drawn at an angle (a label at its default spot), `slantGapIn` (0.03").
- Text against another point's marker or another label's leader: `lineGapIn` (0.012") clear.
- Text against linework (sample lines, limit lines, `obstacleLayers`): must not cross. No gap on purpose - interior
  grid columns end their text right at the sample line, and a gap there would move a whole column the user likes.
- A leader through text, or crossing another point label's leader.

## Gotchas
- Civil labels and COGO point labels only explode (into throwaway copies; the point is untouched) in the write context: run through `civil3d_execute` or a saved-script
  run, never `civil3d_query`. `dryRun` throws at the end with the report so everything rolls back.
- Exploding a label leaves a few hidden blocks in the drawing unless the transaction is rolled back, and a label on a
  locked layer explodes to nothing: the script explodes inside `RolledBack(...)`, which sees to both. Do the same in new
  code.
- Measure in the sheet's own viewport: MSPACE in that viewport so CANNOSCALE is the sheet scale (1"=1' in paper
  space makes every label the wrong size). After looking at the sheet in paper space, go back to MSPACE first.
- `view_image` refuses a window on a twisted view; zoom in paper space (sheet inches) instead - never zoom inside
  the viewport, that changes the sheet.
- The approval token is bound to the drawing state; an autosave in between expires it - request a new one.
- A marker is an exploded Line at depth 2 or more, or shorter than 0.06"; anything else from a point is its leader.

## How to run
1. Ask for the display point groups and their sides, the limit-line layer words, the alignment, the viewports, and
   the hand-placed survey line to keep.
2. Activate the sheet's viewport (MSPACE). Dry run and report: `lines`, `lineLabels`, `clashFixes`, `hide`,
   `stuck`, `calloutLog`, `remaining`.
3. Run with `dryRun: false`, add the `hide` list to the hide group, then look at the sheet (paper-space zoom +
   `view_image`) where the user pointed. Tell the user to QSAVE.

## Script
```csharp
// plan-point-labels: lay out COGO point labels on a plan sheet the user's way, then clear every remaining clash.
// LABELS ONLY: points are never moved or edited. Extras are listed in `hide` for the hide group (a separate run
// adds them; a preview may not change point groups).
// 1. Repeats: shots of the same display type and role (TOP, TOE, PERI, GRID*) within repeatFt of each other: the
//    newest survey (date in the layer name, then point number) stays shown, the others are listed to hide.
// 2. Survey lines: TOP/TOE/PERI/GRID shots within lineFt of a visible limit/perimeter line (bandLayers), chained by
//    station (mergeFt) and offset (gapFt), are one line. Each display type gets a column on its side (sides), a uniform
//    reach out (past any sample line), and rows stacked above/below the band of lines there,
//    clearIn clear of it: shots clearly inside/outside the band label on their own side, shots on it keep the stacks
//    even; rows follow the shots' order across the band (leaders never cross); among shots level with each other
//    the outerType group takes the outermost row.
//    A line with one type whose column runs into a neighbour uses its empty side. Rows taken by a neighbouring line's
//    label or leader are skipped. Lines holding a `keep` point are left alone.
// 3. Every other label that still touches text, a leader, a marker, a sample line, a limit/perimeter line, a station
//    label or a callout (text keeps a clear gap from other text, markers and leaders) moves to the nearest clean spot (own side first, standard reach), measured exactly
//    (in-memory Explode). A callout (MLeader) still touching a label slides its text and landing; its arrowhead stays.
// dryRun (default true) reports and rolls everything back. Run with civil3d_execute/script run: Civil labels and COGO
// points only explode in the write context.
// Positions are shared by every sheet; visibility is the union of the given viewports (a label shown on any sheet counts).
// Asking Civil 3D for a label's pieces leaves hidden blocks in the drawing, and gives none for a label on a locked layer:
// measure in a transaction that is taken back, with the locked layers unlocked for just that long.
var lockedLayers = Get<LayerTable>(Database.LayerTableId).Cast<ObjectId>().Where(l => Get<LayerTableRecord>(l).IsLocked && !Get<LayerTableRecord>(l).IsDependent).ToList();
void RolledBack(System.Action measure) { using (var undone = Database.TransactionManager.StartTransaction()) { foreach (var l in lockedLayers) ((LayerTableRecord)undone.GetObject(l, OpenMode.ForWrite)).IsLocked = false; measure(); } }
bool Locked(ObjectId id) => lockedLayers.Contains(Get<Autodesk.AutoCAD.DatabaseServices.Entity>(id).LayerId);   // measured like any other, never moved
if (!Document.Name.EndsWith(Args.GetString("drawing"), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Active drawing is " + Document.Name);
var vps = Args.GetStringList("viewports").Select(h => Get<Viewport>(FromHandle(h))).ToList();
var vp = vps[0];
var al = Get<Alignment>(CivilDoc.GetAlignmentIds().Cast<ObjectId>().First(i => Get<Alignment>(i).Name == Args.GetString("alignment")));
double repeatFt = Args.GetDouble("repeatFt", 2), lineFt = Args.GetDouble("lineFt", 6), mergeFt = Args.GetDouble("mergeFt", 3), gapFt = Args.GetDouble("gapFt", 8);
double anchorIn = Args.GetDouble("anchorIn", 0.115), clearIn = Args.GetDouble("clearIn", 0.025), pitchIn = Args.GetDouble("pitchIn", 0.095);
double hIn = 0.0766, gapIn = 0.025, wIn = 0.226; const double tol = 0.004;
double slantGapIn = Args.GetDouble("slantGapIn", 0.03), levelGapIn = Args.GetDouble("levelGapIn", 0.012), lineGapIn = Args.GetDouble("lineGapIn", 0.012);
// sides: display point group -> -1 (back-station side) or +1 (ahead side); bandLayers: words in the names of the layers of
// the limit/perimeter lines the survey lines cross; obstacleLayers: layer-name starts of other linework labels must not
// touch (e.g. station ticks); outerType: display group whose label takes the outermost row among level shots.
var sideOf = Args.Get<Dictionary<string, int>>("sides");
var bandWords = Args.GetStringList("bandLayers").Select(x => x.ToUpperInvariant()).ToList();
var obstacleStarts = Args.GetStringList("obstacleLayers").Select(x => x.ToUpperInvariant()).ToList();
var outerType = Args.GetString("outerType", "");
var keep = new HashSet<uint>(Args.GetStringList("keep").Select(uint.Parse));
var w2d = (Matrix3d.Rotation(-vp.TwistAngle, vp.ViewDirection, vp.ViewTarget) * Matrix3d.Displacement(vp.ViewTarget - Point3d.Origin) * Matrix3d.PlaneToWorld(vp.ViewDirection)).Inverse();
var d2w = w2d.Inverse();
Point2d S(Point3d p) { var d = new Point3d(p.X, p.Y, 0).TransformBy(w2d); return new Point2d(vp.CenterPoint.X + (d.X - vp.ViewCenter.X) * vp.CustomScale, vp.CenterPoint.Y + (d.Y - vp.ViewCenter.Y) * vp.CustomScale); }
Point3d W(Point2d q, double z) { var d = new Point3d(vp.ViewCenter.X + (q.X - vp.CenterPoint.X) / vp.CustomScale, vp.ViewCenter.Y + (q.Y - vp.CenterPoint.Y) / vp.CustomScale, 0).TransformBy(d2w); return new Point3d(d.X, d.Y, z); }
bool InVp(Point2d q) => Math.Abs(q.X - vp.CenterPoint.X) < vp.Width / 2 && Math.Abs(q.Y - vp.CenterPoint.Y) < vp.Height / 2;
Point2d AtSO(double s, double o) { double x = 0, y = 0; al.PointLocation(s, o, ref x, ref y); return S(new Point3d(x, y, 0)); }
var lt = Get<LayerTable>(Database.LayerTableId);
var frozenSets = vps.Select(v => new HashSet<ObjectId>(v.GetFrozenLayers().Cast<ObjectId>())).ToList();
bool LayerVisible(ObjectId lid) { var l = Get<LayerTableRecord>(lid); if (l.IsFrozen || l.IsOff) return false; return frozenSets.Any(f => !f.Contains(lid)); }
bool LayerNameVisible(string n) => !string.IsNullOrEmpty(n) && lt.Has(n) && LayerVisible(lt[n]);

// ---- shown points ----
var groups = new List<(string name, bool ov, ObjectId ls, HashSet<uint> nums)>();
foreach (ObjectId gid in CivilDoc.PointGroups) { var g = Get<PointGroup>(gid); groups.Add((g.Name, g.IsPointLabelStyleOverridden, g.PointLabelStyleId, new HashSet<uint>(g.GetPointNumbers()))); }
var labelLayerVis = new Dictionary<ObjectId, bool>();
var shown = new List<Pt>();
foreach (ObjectId id in CivilDoc.CogoPoints) {
  var p = Get<CogoPoint>(id); var q = S(p.Location); if (!InVp(q) || !LayerVisible(p.LayerId)) continue;
  string grp = ""; var ls = p.LabelStyleId;
  foreach (var g in groups) if (g.ov && g.nums.Contains(p.PointNumber)) { grp = g.name; ls = g.ls; break; }
  if (ls.IsNull) continue;
  if (!labelLayerVis.TryGetValue(ls, out var lv)) labelLayerVis[ls] = lv = LayerNameVisible(Get<Autodesk.Civil.DatabaseServices.Styles.LabelStyle>(ls).Properties.Label.Layer.Value);
  if (!lv) continue;
  double s = 0, o = 0; try { al.StationOffset(p.Easting, p.Northing, ref s, ref o); } catch { }
  var m = System.Text.RegularExpressions.Regex.Match(p.Layer, @"(\d{4}) (\d{2}) (\d{2})");
  var code = (p.RawDescription ?? "").Split('/')[0].Trim().ToUpperInvariant();
  if (Locked(id)) keep.Add(p.PointNumber);   // on a locked layer: stays where it is
  shown.Add(new Pt { Id = id, Num = p.PointNumber, Type = grp, P = q, S = s, O = o, Desc = p.RawDescription, Date = m.Success ? m.Value : "",
    Role = code.StartsWith("GRID") ? "MID" : code.StartsWith("PERI") ? "PERI" : code, W = p.Location });
}

// ---- 1. repeats ----
var hide = new HashSet<Pt>();
foreach (var g in shown.Where(p => p.Role != "").GroupBy(p => p.Type + "|" + p.Role))
  foreach (var p in g.OrderByDescending(x => x.Date).ThenByDescending(x => x.Num)) {
    if (hide.Contains(p)) continue;
    foreach (var o in g) if (o != p && !hide.Contains(o) && !keep.Contains(o.Num) && new Point2d(o.W.X, o.W.Y).GetDistanceTo(new Point2d(p.W.X, p.W.Y)) <= repeatFt
      && (string.Compare(o.Date, p.Date) < 0 || (o.Date == p.Date && o.Num < p.Num))) hide.Add(o);
  }
shown.RemoveAll(p => hide.Contains(p) && !keep.Contains(p.Num));

// ---- linework ----
var bandCurves = new List<Curve>(); var sampleSegs = new List<(Point2d a, Point2d b)>(); var lineSegs = new List<(Point2d a, Point2d b, string what)>();
foreach (ObjectId id in ModelSpace) {
  var e = Get<Autodesk.AutoCAD.DatabaseServices.Entity>(id);
  if (e is SampleLine sl) { Point2d? prev = null; foreach (SampleLineVertex v in sl.Vertices) { var q = S(v.Location); if (prev != null) { sampleSegs.Add((prev.Value, q)); lineSegs.Add((prev.Value, q, "sample line")); } prev = q; } continue; }
  if (!(e is Curve c) || e is Alignment || !LayerVisible(e.LayerId) || !Get<LayerTableRecord>(e.LayerId).IsPlottable) continue;
  var u = e.Layer.ToUpperInvariant();
  bool band = bandWords.Any(w => u.Contains(w));
  if (!band && !obstacleStarts.Any(w => u.StartsWith(w))) continue;
  if (band) bandCurves.Add(c);
  if (c is Polyline pl) { for (int i = 0; i < pl.NumberOfVertices - (pl.Closed ? 0 : 1); i++) { var a = S(pl.GetPoint3dAt(i)); var b = S(pl.GetPoint3dAt((i + 1) % pl.NumberOfVertices)); if (InVp(a) || InVp(b)) lineSegs.Add((a, b, e.Layer)); } }
  else if (c is Line ln) lineSegs.Add((S(ln.StartPoint), S(ln.EndPoint), e.Layer));
}
double DistToBand(Point3d w) { double best = double.MaxValue; var p0 = new Point3d(w.X, w.Y, 0); foreach (var c in bandCurves) { try { var q = c.GetClosestPointTo(p0, Vector3d.ZAxis, false); best = Math.Min(best, new Point2d(q.X, q.Y).GetDistanceTo(new Point2d(w.X, w.Y))); } catch { } } return best; }
(double lo, double hi) Band(double x0, double x1, double y0) {
  double lo = double.MaxValue, hi = double.MinValue;
  for (double x = x0; x <= x1 + 1e-9; x += 0.01)
    using (var ln = new Line(W(new Point2d(x, y0 - 0.12), 0), W(new Point2d(x, y0 + 0.12), 0)))
      foreach (var c in bandCurves) { var pts = new Point3dCollection(); try { c.IntersectWith(ln, Intersect.OnBothOperands, new Plane(), pts, IntPtr.Zero, IntPtr.Zero); } catch { }
        foreach (Point3d q in pts) { var y = S(q).Y; lo = Math.Min(lo, y); hi = Math.Max(hi, y); } }
  return lo == double.MaxValue ? (y0, y0) : (lo, hi);
}

// ---- 2. survey lines ----
var cand = shown.Where(p => sideOf.ContainsKey(p.Type) && new[] { "TOP", "TOE", "PERI", "MID" }.Contains(p.Role) && Math.Abs(p.O) > 5 && DistToBand(p.W) <= lineFt).ToList();
var lines = new List<List<Pt>>();
foreach (var side in new[] { -1, 1 }) {
  var rest = cand.Where(c => Math.Sign(c.O) == side).ToList();
  while (rest.Count > 0) {
    var line = new List<Pt> { rest[0] }; rest.RemoveAt(0);
    bool grew = true;
    while (grew) { grew = false;
      foreach (var p in rest.ToList()) if (line.Any(q => Math.Abs(q.S - p.S) <= mergeFt && Math.Abs(q.O - p.O) <= gapFt)) { line.Add(p); rest.Remove(p); grew = true; } }
    lines.Add(line);
  }
}
lines = lines.OrderBy(l => Math.Sign(l[0].O)).ThenBy(l => l.Average(p => p.S)).ToList();   // station order: of two lines a few feet apart the first takes the inner rows
var keptLines = lines.Where(l => l.Any(p => keep.Contains(p.Num))).ToList();
lines.RemoveAll(l => keptLines.Contains(l));
double LineS(List<Pt> l) => l.Average(p => p.S);
double LineO(List<Pt> l) => l.Average(p => p.O);
double LineY(List<Pt> l) => l.Average(p => p.P.Y);

var moves = new List<(Pt p, Point2d a)>();
var placedBoxes = new List<(double x0, double x1, double y0, double y1)>();
var placedLeads = new List<(Point2d a, Point2d b)>();
Point2d[] Rect((double x0, double x1, double y0, double y1) r) => new[] { new Point2d(r.x0, r.y0), new Point2d(r.x1, r.y0), new Point2d(r.x1, r.y1), new Point2d(r.x0, r.y1) };
(double x0, double x1, double y0, double y1) TextBox(Point2d a, int side) => side < 0 ? (a.X - gapIn - wIn, a.X - gapIn, a.Y - hIn / 2, a.Y + hIn / 2) : (a.X + gapIn, a.X + gapIn + wIn, a.Y - hIn / 2, a.Y + hIn / 2);
double? XAt((Point2d a, Point2d b) sg, double y) { if (Math.Abs(sg.b.Y - sg.a.Y) < 1e-9 || y < Math.Min(sg.a.Y, sg.b.Y) || y > Math.Max(sg.a.Y, sg.b.Y)) return null; return sg.a.X + (sg.b.X - sg.a.X) * (y - sg.a.Y) / (sg.b.Y - sg.a.Y); }
Col MakeCol(List<Pt> l, List<Pt> items, int sx, double cy) {
  double px = sx < 0 ? items.Min(p => p.P.X) : items.Max(p => p.P.X);
  bool HitsSample(double r) { double t0 = px + sx * (r + gapIn), t1 = px + sx * (r + gapIn + wIn); double a = Math.Min(t0, t1) - 0.015, b = Math.Max(t0, t1) + 0.015;
    foreach (var sg in sampleSegs) for (double y = cy - 0.35; y <= cy + 0.35; y += 0.05) { var x = XAt(sg, y); if (x != null && x >= a && x <= b) return true; }
    return false; }
  double reach = anchorIn; while (HitsSample(reach) && reach < 0.35) reach += 0.01;
  double t0 = px + sx * (reach + gapIn), t1 = px + sx * (reach + gapIn + wIn);
  return new Col { Line = l, Items = items, Sx = sx, Px = px, Reach = reach, X0 = Math.Min(t0, t1), X1 = Math.Max(t0, t1) };
}
var cols = new List<Col>();
foreach (var l in lines) {
  double s0 = LineS(l), o0 = LineO(l); var c0 = AtSO(s0, o0); int ahead = Math.Sign(AtSO(s0 + 10, o0).X - c0.X);
  foreach (var grp in l.GroupBy(p => sideOf[p.Type])) cols.Add(MakeCol(l, grp.ToList(), grp.Key * ahead, LineY(l)));
}
bool Clash(Col a, Col b) => a != b && Math.Sign(a.Line[0].O) == Math.Sign(b.Line[0].O) && Math.Abs(LineS(a.Line) - LineS(b.Line)) > 2 * mergeFt + 2 && Math.Abs(LineY(a.Line) - LineY(b.Line)) < 0.3 && a.X0 < b.X1 + 0.01 && a.X1 > b.X0 - 0.01;
foreach (var c in cols.ToList()) {
  if (!cols.Contains(c) || !cols.Any(o => Clash(c, o))) continue;
  var single = new[] { c }.Concat(cols.Where(o => Clash(c, o))).FirstOrDefault(x => cols.Count(y => y.Line == x.Line) == 1);
  if (single == null) continue;
  var f = MakeCol(single.Line, single.Items, -single.Sx, LineY(single.Line));
  if (cols.Any(o => o != single && Clash(f, o))) continue;
  if (shown.Any(p => !single.Line.Contains(p) && p.P.X > f.X0 - 0.03 && p.P.X < f.X1 + 0.03 && Math.Abs(p.P.Y - LineY(single.Line)) < 0.3)) continue;
  cols[cols.IndexOf(single)] = f;
}
foreach (var col in cols) {
  var l = col.Line; var items = col.Items; int sx = col.Sx; double px = col.Px, reach = col.Reach;
  double s0 = LineS(l), y0 = LineY(l);
  int inSign = Math.Sign(AtSO(s0, 0).Y - y0);
  double colA = px + sx * 0.02, colB = px + sx * (reach + gapIn + wIn);
  var (lo, hi) = Band(Math.Min(colA, colB), Math.Max(colA, colB), y0);
  double mid = (lo + hi) / 2;
  double D(Pt p) => (p.P.Y - mid) * inSign;
  bool Clear(Pt p) => (p.P.Y - (inSign > 0 ? hi : lo)) * inSign > 0.005 || ((inSign > 0 ? lo : hi) - p.P.Y) * inSign > 0.005;
  // every shot labels on the side of the band it sits on (a shot outside a perimeter line keeps its label outside)
  var ins = items.Where(p => D(p) >= 0).ToList(); var outs = items.Except(ins).ToList();
  while (ins.Count - outs.Count > 1) { var mv = ins.Where(p => !Clear(p)).OrderBy(D).FirstOrDefault(); if (mv == null) break; ins.Remove(mv); outs.Add(mv); }
  while (outs.Count - ins.Count > 1) { var mv = outs.Where(p => !Clear(p)).OrderByDescending(D).FirstOrDefault(); if (mv == null) break; outs.Remove(mv); ins.Add(mv); }
  double Dk(Pt p) => D(p) + (p.Type == outerType ? 0.012 : 0);
  var inOrder = ins.OrderBy(Dk).ToList(); var outOrder = outs.OrderByDescending(D).ToList();
  double edgeIn = inSign > 0 ? hi : lo, edgeOut = inSign > 0 ? lo : hi;
  double ax = px + sx * reach;
  void Stack(List<Pt> order, double edge, int dir) {
    int k = 0;
    foreach (var it in order) {
      Point2d a;
      while (true) {
        a = new Point2d(ax, edge + dir * (clearIn + hIn / 2 + k * pitchIn)); var b = TextBox(a, sx);
        var elbow = new Point2d(a.X - sx * 0.05, a.Y);
        var lead = new[] { (it.P + (elbow - it.P).GetNormal() * 0.03, elbow), (elbow, a) };
        bool free = !placedBoxes.Any(o => o.x0 < b.x1 + 0.01 && o.x1 > b.x0 - 0.01 && o.y0 < b.y1 + 0.01 && o.y1 > b.y0 - 0.01)
          && !lead.Any(s => placedBoxes.Any(o => SegQuad(s, Rect(o)))) && !placedLeads.Any(s => SegQuad(s, Rect(b)));
        if (free || k > 8) break; k++; }
      moves.Add((it, a)); placedBoxes.Add(TextBox(a, sx));
      var el = new Point2d(a.X - sx * 0.05, a.Y); placedLeads.Add((it.P + (el - it.P).GetNormal() * 0.03, el)); placedLeads.Add((el, a)); k++;
    }
  }
  Stack(inOrder, edgeIn, inSign);
  Stack(outOrder, edgeOut, -inSign);
}
foreach (var (p, a) in moves) { var cp = Get<CogoPoint>(p.Id, OpenMode.ForWrite); if (cp.IsLabelDragged) cp.ResetLabelLocation(); cp.LabelLocation = W(a, cp.Elevation); }
var lineIds = new HashSet<ObjectId>(moves.Select(m => m.p.Id).Concat(keptLines.SelectMany(l => l.Select(p => p.Id))));

// ---- 3. exact geometry of everything on the sheet ----
var geo = new List<G>();
void Walk(Autodesk.AutoCAD.DatabaseServices.Entity e, G g, int depth) {
  var parts = new DBObjectCollection(); try { e.Explode(parts); } catch { return; }
  foreach (Autodesk.AutoCAD.DatabaseServices.DBObject o in parts) {
    if (o is BlockReference br && depth < 4) Walk(br, g, depth + 1);
    else if (o is MText mt) { var b = mt.GetBoundingPoints().Cast<Point3d>().Select(S).ToArray(); g.Quads.Add(new[] { b[0], b[1], b[3], b[2] }); }
    else if (o is Leader ld) for (int i = 0; i + 1 < ld.NumVertices; i++) g.Segs.Add((S(ld.VertexAt(i)), S(ld.VertexAt(i + 1))));
    else if (o is Polyline pl) for (int i = 0; i + 1 < pl.NumberOfVertices; i++) g.Segs.Add((S(pl.GetPoint3dAt(i)), S(pl.GetPoint3dAt(i + 1))));
    else if (o is Line ln) { var a = S(ln.StartPoint); var b = S(ln.EndPoint); if (g.Pt != null && (depth >= 2 || a.GetDistanceTo(b) < 0.06)) g.Marker.Add((a, b)); else g.Segs.Add((a, b)); }
    o.Dispose(); } }
G ExplodePt(Pt p) { var g = new G { Pt = p, P = p.P, Name = $"{p.Num} ({p.Desc})" }; var cp = Get<CogoPoint>(p.Id); RolledBack(() => Walk(cp, g, 0)); g.Bounds(); return g; }
foreach (var p in shown) geo.Add(ExplodePt(p));
foreach (ObjectId id in ModelSpace) {
  var e = Get<Autodesk.AutoCAD.DatabaseServices.Entity>(id);
  if (!(e is MLeader || e is MText) || !LayerVisible(e.LayerId)) continue;
  Point2d c; try { var ex = e.GeometricExtents; c = S(new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0)); } catch { continue; }
  if (Math.Abs(c.X - vp.CenterPoint.X) > vp.Width / 2 + 1 || Math.Abs(c.Y - vp.CenterPoint.Y) > vp.Height / 2 + 1) continue;
  var g = new G { Name = e is MText mt0 ? "text '" + mt0.Text + "'" : "callout '" + ((MLeader)e).MText.Text.Trim() + "'", Ml = e is MLeader ? id : ObjectId.Null };
  if (e is MLeader) RolledBack(() => Walk(e, g, 0)); else { var bp = ((MText)e).GetBoundingPoints().Cast<Point3d>().Select(S).ToArray(); g.Quads.Add(new[] { bp[0], bp[1], bp[3], bp[2] }); }
  g.Bounds(); geo.Add(g);
}
var lineGeo = new G { Name = "lines" }; foreach (var s in lineSegs) lineGeo.Lines.Add((s.a, s.b));
string LineName((Point2d a, Point2d b) s) => lineSegs.First(x => x.a == s.a && x.b == s.b).what;

(Point2d a, Point2d b) TrimAt((Point2d a, Point2d b) s, G o) { if (o.Pt == null) return s; var v = s.b - s.a; if (v.Length < 1e-9) return s; if (s.a.GetDistanceTo(o.P) < 1e-6) return (s.a + v.GetNormal() * Math.Min(0.03, v.Length), s.b); return s; }
// conflicts of one point label's geometry (quads, leader) with everything else
List<string> Problems(G me, List<Point2d[]> quads, List<(Point2d a, Point2d b)> leads, bool stopAtFirst, List<G> pool = null, List<(Point2d a, Point2d b)> linePool = null) {
  var res = new List<string>();
  var allp = quads.SelectMany(q => q).Concat(leads.SelectMany(s => new[] { s.a, s.b })).ToList();
  if (allp.Count == 0) return res;
  double x0 = allp.Min(p => p.X) - 0.05, x1 = allp.Max(p => p.X) + 0.05, y0 = allp.Min(p => p.Y) - 0.05, y1 = allp.Max(p => p.Y) + 0.05;
  var myLeads = leads.Select(s => TrimAt(s, me)).ToList();
  foreach (var o in pool ?? geo) {
    if (o == me || o.X1 < x0 || o.X0 > x1 || o.Y1 < y0 || o.Y0 > y1) continue;
    var oLeads = o.Segs.Select(s => TrimAt(s, o)).ToList();
    foreach (var q in quads) {
      if (o.Quads.Any(q2 => QuadQuad(q, q2))) res.Add($"text on {o.Name} text");
      if (oLeads.Any(s => SegQuad(s, q, lineGapIn))) res.Add($"text under {o.Name} leader");
      if (o.Marker.Any(s => SegQuad(s, q, lineGapIn))) res.Add($"text on {o.Name} marker");
    }
    if (myLeads.Any(s => o.Quads.Any(q2 => SegQuad(s, q2, lineGapIn)))) res.Add($"leader through {o.Name} text");
    if (o.Pt != null && myLeads.Any(s => oLeads.Any(t => SegSeg(s.a, s.b, t.a, t.b)))) res.Add($"leader crosses {o.Name} leader");
    if (stopAtFirst && res.Count > 0) return res;
  }
  foreach (var q in quads) foreach (var s in linePool ?? lineGeo.Lines) { if (Math.Max(s.a.X, s.b.X) < x0 || Math.Min(s.a.X, s.b.X) > x1 || Math.Max(s.a.Y, s.b.Y) < y0 || Math.Min(s.a.Y, s.b.Y) > y1) continue; if (SegQuad(s, q)) { res.Add($"text on {LineName(s)}"); if (stopAtFirst) return res; } }
  return res;
}

// ---- 4. clear the rest: nearest clean spot ----
var fixedLog = new List<string>(); var stuck = new List<string>();
// first pass leaves the survey-line stacks alone; the last (after callouts slid) may move a stacked label as a last resort
void ClearPass(bool includeLines) {
for (int pass = 0; pass < 3; pass++) {
  var bad = geo.Where(g => g.Pt != null && (includeLines || !lineIds.Contains(g.Pt.Id)) && !keep.Contains(g.Pt.Num) && Problems(g, g.Quads, g.Segs, true).Count > 0).ToList();
  if (bad.Count == 0) break;
  stuck.Clear();
  foreach (var me in bad.OrderBy(g => g.Pt.Date).ThenBy(g => g.Pt.Num)) {
    if (Problems(me, me.Quads, me.Segs, true).Count == 0) continue;
    var cp = Get<CogoPoint>(me.Pt.Id); var mp = me.P;
    double w = wIn; if (me.Quads.Count > 0) { var q0 = me.Quads[0]; w = Math.Max(q0[0].GetDistanceTo(q0[1]), q0[1].GetDistanceTo(q0[2])); }
    double st = me.Pt.S; int ahead = Math.Sign(AtSO(st + 10, me.Pt.O).X - AtSO(st, me.Pt.O).X);
    int pref = sideOf.TryGetValue(me.Pt.Type, out var sd) ? sd * ahead : -ahead;
    (double cost, Point2d a)? best = null;
    var pool = geo.Where(o => o.X1 > mp.X - 0.8 && o.X0 < mp.X + 0.8 && o.Y1 > mp.Y - 0.8 && o.Y0 < mp.Y + 0.8).ToList();
    var linePool = lineGeo.Lines.Where(s => Math.Max(s.a.X, s.b.X) > mp.X - 0.8 && Math.Min(s.a.X, s.b.X) < mp.X + 0.8 && Math.Max(s.a.Y, s.b.Y) > mp.Y - 0.8 && Math.Min(s.a.Y, s.b.Y) < mp.Y + 0.8).ToList();
    var cands = new List<(double cost, int sx, double dx, double dy)>();
    foreach (var sx in new[] { pref, -pref }) for (double dx = 0.07; dx <= 0.30001; dx += 0.01) for (double dy = -0.30; dy <= 0.30001; dy += 0.01)
      cands.Add((Math.Sqrt(Math.Pow(dx - anchorIn, 2) + dy * dy) + (sx != pref ? 0.05 : 0), sx, dx, dy));
    foreach (var c in cands.OrderBy(c => c.cost)) {
      var a = new Point2d(mp.X + c.sx * c.dx, mp.Y + c.dy);
      var box = Rect(TextBox(new Point2d(a.X, a.Y), c.sx)); if (c.sx < 0) box = Rect((a.X - gapIn - w, a.X - gapIn, a.Y - hIn / 2, a.Y + hIn / 2)); else box = Rect((a.X + gapIn, a.X + gapIn + w, a.Y - hIn / 2, a.Y + hIn / 2));
      var elbow = new Point2d(a.X - c.sx * 0.05, a.Y);
      var lead = new List<(Point2d a, Point2d b)> { (mp, elbow), (elbow, a) };
      if (Problems(me, new List<Point2d[]> { box }, lead, true, pool, linePool).Count == 0) { best = (c.cost, a); break; }
    }
    if (best == null) { stuck.Add(me.Name + ": " + string.Join("; ", Problems(me, me.Quads, me.Segs, false).Distinct())); continue; }
    var cw = Get<CogoPoint>(me.Pt.Id, OpenMode.ForWrite); if (cw.IsLabelDragged) cw.ResetLabelLocation(); cw.LabelLocation = W(best.Value.a, cw.Elevation);
    var ng = ExplodePt(me.Pt); geo[geo.IndexOf(me)] = ng;
    fixedLog.Add($"{me.Pt.Num} {Math.Round(cp.Elevation, 2)}");
  }
}
}
ClearPass(false);

// ---- 4b. callouts whose leader or text still touches a point label: slide text + landing, arrowhead fixed ----
var calloutLog = new List<string>();
int CalloutHits(G c, Point2d arrow) {
  var segs = c.Segs.Select(s => s.a.GetDistanceTo(arrow) < 1e-4 ? (s.a + (s.b - s.a).GetNormal() * Math.Min(0.02, (s.b - s.a).Length), s.b) : s).ToList();
  int n = 0;
  foreach (var o in geo) {
    if (o.Pt == null || o.X1 < c.X0 - 0.05 || o.X0 > c.X1 + 0.05 || o.Y1 < c.Y0 - 0.05 || o.Y0 > c.Y1 + 0.05) continue;
    var oLeads = o.Segs.Select(s => TrimAt(s, o)).ToList();
    if (c.Quads.Any(q => o.Quads.Any(q2 => QuadQuad(q, q2)) || oLeads.Any(s => SegQuad(s, q, lineGapIn)) || o.Marker.Any(s => SegQuad(s, q, lineGapIn)))
      || segs.Any(s => o.Quads.Any(q2 => SegQuad(s, q2, lineGapIn)) || oLeads.Any(t => SegSeg(s.Item1, s.Item2, t.a, t.b)))) n++;
  }
  return n;
}
foreach (var cg in geo.Where(g => g.Ml != ObjectId.Null && !Locked(g.Ml)).ToList()) {
  var ml = Get<MLeader>(cg.Ml); var arrow = S(ml.GetFirstVertex(0));
  if (CalloutHits(cg, arrow) == 0) continue;
  var p0 = ml.TextLocation; var s0 = S(p0); (double cost, Vector3d v)? best = null;
  for (double dx = -0.6; dx <= 0.6001; dx += 0.02) for (double dy = -0.4; dy <= 0.4001; dy += 0.02) {
    double cost = Math.Sqrt(dx * dx + dy * dy); if (best != null && cost >= best.Value.cost) continue;
    var v = W(new Point2d(s0.X + dx, s0.Y + dy), p0.Z) - W(s0, p0.Z);
    using (var cl = (MLeader)ml.Clone()) { cl.MoveMLeader(v, MoveType.MoveContentAndDoglegPoints); if (S(cl.GetFirstVertex(0)).GetDistanceTo(arrow) > 1e-4) continue;
      var tg = new G { Name = cg.Name }; RolledBack(() => Walk(cl, tg, 0)); tg.Bounds(); if (CalloutHits(tg, arrow) == 0) best = (cost, v); }
  }
  if (best == null) { calloutLog.Add(cg.Name + ": no clear spot within 0.6\""); continue; }
  var mw = Get<MLeader>(cg.Ml, OpenMode.ForWrite); mw.MoveMLeader(best.Value.v, MoveType.MoveContentAndDoglegPoints);
  var ng = new G { Name = cg.Name, Ml = cg.Ml }; RolledBack(() => Walk(mw, ng, 0)); ng.Bounds(); geo[geo.IndexOf(cg)] = ng;
  calloutLog.Add($"{cg.Name}: text moved {best.Value.cost:0.00}\"");
}

ClearPass(true);

// ---- 5. final check ----
var remaining = geo.Where(g => g.Pt != null).Select(g => (g, pr: Problems(g, g.Quads, g.Segs, false).Distinct().ToList())).Where(x => x.pr.Count > 0).Select(x => x.g.Name + ": " + string.Join("; ", x.pr)).ToList();
var report = new { shown = shown.Count, hideCount = hide.Count, hide = hide.Select(h => $"{h.Num} {h.Desc} {h.Date}"), hideNums = hide.Select(h => h.Num.ToString()), lines = lines.Count, lineLabels = moves.Count, clashFixes = fixedLog.Distinct().Count(), fixedLog, stuck, calloutLog, remainingCount = remaining.Count, remaining = remaining.Take(80).ToList() };
// dryRun: report, then throw so the whole transaction rolls back (nothing kept)
if (Args.GetBool("dryRun", true)) throw new InvalidOperationException("DRY RUN (nothing kept): " + System.Text.Json.JsonSerializer.Serialize(new { report.shown, report.hideCount, report.hide, report.lines, report.lineLabels, report.clashFixes, report.fixedLog, report.stuck, report.calloutLog, report.remainingCount, report.remaining }));
FocusOn(moves.Select(m => W(m.a, 0)).ToList());
return report;

// Text vs another point's marker or another label's leader: lineGapIn of clear paper (pressed against one, it reads as
// touching even when it doesn't cross it). Linework (sample, limit lines) only must not cross the text: interior grid
// columns deliberately end their text at the sample line.
// Text vs text: two level (dragged) labels need levelGapIn of clear paper (stack rows have more); when either text is
// drawn at an angle (a label at its default spot, slanted font) they need slantGapIn, or they read as one jumble even
// when their boxes don't touch.
bool Angled(Point2d[] q) { var e = q[1] - q[0]; return e.Length > 1e-9 && Math.Abs(e.Y / e.Length) > 0.05; }
bool QuadQuad(Point2d[] a, Point2d[] b) {
  double need = Angled(a) || Angled(b) ? -slantGapIn : -levelGapIn;   // clear paper needed between the two texts
  foreach (var poly in new[] { a, b }) for (int i = 0; i < 4; i++) {
    var e = poly[(i + 1) % 4] - poly[i]; var n = new Vector2d(-e.Y, e.X); if (n.Length < 1e-9) continue; n = n.GetNormal();
    double a0 = a.Min(p => n.DotProduct(p.GetAsVector())), a1 = a.Max(p => n.DotProduct(p.GetAsVector())), b0 = b.Min(p => n.DotProduct(p.GetAsVector())), b1 = b.Max(p => n.DotProduct(p.GetAsVector()));
    if (a1 < b0 + need || b1 < a0 + need) return false; }
  return true; }
double Cr(Point2d o, Point2d p, Point2d q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
bool SegSeg(Point2d a, Point2d b, Point2d c, Point2d d) { double d1 = Cr(c, d, a), d2 = Cr(c, d, b), d3 = Cr(a, b, c), d4 = Cr(a, b, d); return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)); }
Point2d[] Shrink(Point2d[] q0) { var c = new Point2d(q0.Average(p => p.X), q0.Average(p => p.Y)); return q0.Select(p => c + (p - c) * 0.97).ToArray(); }
// q is [bottom-left, bottom-right, top-right, top-left] (possibly rotated); push each corner out along both edges
Point2d[] Grow(Point2d[] q, double m) { var u = q[1] - q[0]; var v = q[3] - q[0]; if (u.Length < 1e-9 || v.Length < 1e-9) return q; u = u.GetNormal() * m; v = v.GetNormal() * m;
  return new[] { q[0] - u - v, q[1] + u - v, q[2] + u + v, q[3] - u + v }; }
bool Inside(Point2d p, Point2d[] q) { bool pos = false, neg = false; for (int i = 0; i < 4; i++) { var c = Cr(q[i], q[(i + 1) % 4], p); if (c > 0) pos = true; if (c < 0) neg = true; } return !(pos && neg); }
// Segment vs text. grow < 0: the text box shrunk 3% (only a real crossing counts; used while stacking). grow >= 0: the
// box grown by that much paper on every side, so a line, marker or leader must keep that clear gap from the text.
bool SegQuad((Point2d a, Point2d b) s, Point2d[] q0, double grow = -1) { var q = grow < 0 ? Shrink(q0) : Grow(q0, grow); if (Inside(s.a, q) || Inside(s.b, q)) return true; for (int i = 0; i < 4; i++) if (SegSeg(s.a, s.b, q[i], q[(i + 1) % 4])) return true; return false; }
class Pt { public ObjectId Id; public uint Num; public string Type, Desc, Date, Role; public Point2d P; public double S, O; public Point3d W; }
class Col { public List<Pt> Line, Items; public int Sx; public double Px, Reach, X0, X1; }
class G { public Pt Pt; public Point2d P; public string Name; public ObjectId Ml; public List<Point2d[]> Quads = new(); public List<(Point2d a, Point2d b)> Segs = new(); public List<(Point2d a, Point2d b)> Marker = new(); public List<(Point2d a, Point2d b)> Lines = new();
  public double X0, X1, Y0, Y1;
  public void Bounds() { var all = Quads.SelectMany(q => q).Concat(Segs.SelectMany(s => new[] { s.a, s.b })).Concat(Marker.SelectMany(s => new[] { s.a, s.b })).ToList(); if (all.Count == 0) { X0 = X1 = P.X; Y0 = Y1 = P.Y; return; } X0 = all.Min(p => p.X); X1 = all.Max(p => p.X); Y0 = all.Min(p => p.Y); Y1 = all.Max(p => p.Y); } }
```
