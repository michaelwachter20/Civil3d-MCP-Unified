---
name: list_cogo_points
category: points
description: List COGO points in the drawing, optionally filtered by point group
requires_write: false
parameters:
  - name: groupName
    type: string
    required: false
    description: Filter by point group name
  - name: limit
    type: int
    required: false
    description: Max points to return (default 500)
---

## Code Template

```csharp
var points = new List<object>();
var limit = Args.GetInt("limit", 500);
var count = 0;
HashSet<uint> inGroup = null;
if (Args.Has("groupName")) {
    var groupId = CivilDoc.PointGroups.Cast<ObjectId>().FirstOrDefault(id => Get<PointGroup>(id).Name.Equals(Args.GetString("groupName"), StringComparison.OrdinalIgnoreCase));
    if (groupId.IsNull) return new { error = $"No point group named '{Args.GetString("groupName")}'" };
    inGroup = new HashSet<uint>(Get<PointGroup>(groupId).GetPointNumbers());
}

foreach (ObjectId id in CivilDoc.CogoPoints)
{
    if (count >= limit) break;
    var pt = Transaction.GetObject(id, OpenMode.ForRead) as CogoPoint;
    if (pt == null || (inGroup != null && !inGroup.Contains(pt.PointNumber))) continue;

    points.Add(new {
        pointNumber = pt.PointNumber,
        easting = pt.Easting,
        northing = pt.Northing,
        elevation = pt.Elevation,
        rawDescription = pt.RawDescription,
        fullDescription = pt.FullDescription
    });
    count++;
}

return new { count = points.Count, total = CivilDoc.CogoPoints.Count, points };
```
