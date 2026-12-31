// Civil3DUpdateStandIn.cs - what the plugin uses from the Civil 3D 2027.1 update that Autodesk's public NuGet package
// (plain 2027, Civil3D.NET 13.9.628) doesn't have, so the compile check in CI passes (see AcSmStandIn.cs beside it). At
// run time on a 2027 without the update these members are missing, so every call to one sits in a method of its own
// behind a MissingMethodException catch (CatchmentCommands.cs). An error here about a new member means the same is needed
// for it. A real member wins over an extension of the same name, so a newer package makes these do nothing. Names only.
namespace Autodesk.Civil.DatabaseServices;

public sealed class CurveNumberStandIn { public int CompositeCurveNumber { get; set; } }

public sealed class SwmmStandIn { public CurveNumberStandIn? CurveNumberData => null; }

public sealed class FlowSegmentStandIn
{
  public int Index => 0;
  public double Length => 0;
  public double Slope => 0;
  public double TravelTime => 0;
  public bool IsTravelTimeCalculated => false;
}

public static class Civil3DUpdateStandIn
{
  extension(Catchment catchment)
  {
    public CurveNumberStandIn? SCSRunoffData => null;
    public CurveNumberStandIn? SBUHRunoffData => null;
    public SwmmStandIn? SWMMRunoffData => null;
  }

  public static IList<FlowSegmentStandIn> GetFlowSegments(this FlowPath flowPath) => [];
}