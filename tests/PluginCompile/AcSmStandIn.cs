// AcSmStandIn.cs - the few sheet set (AcSmComponents) members Civil3D-MCP-Plugin/SheetSetCom.cs calls, so the plugin can
// be compiled on a machine without Civil 3D (/p:Civil3DFromNuGet=true, the plugin-compile job in
// .github/workflows/ci.yml). Autodesk's public NuGet packages have every .NET library the plugin uses, but not this COM
// one. For checking that the source compiles, never for a plugin anyone runs: a build with it says so and can't open a
// sheet set. When SheetSetCom.cs calls a new member, add it here with the signature it has in
// AcSmComponents.Interop.dll. Names and signatures only; nothing here does anything.
#nullable disable
namespace Autodesk.AutoCAD.Interop
{
  public interface IAcSmPersist { void InitNew(IAcSmPersist owner); }

  public interface IAcSmComponent : IAcSmPersist
  {
    string GetName();
    void SetName(string name);
    string GetDesc();
    void SetDesc(string desc);
  }

  public interface IAcSmEnumComponent { IAcSmComponent Next(); }

  public interface AcSmAcDbLayoutReference { }

  public interface IAcSmAcDbLayoutReference : IAcSmPersist, AcSmAcDbLayoutReference
  {
    void SetFileName(string value);
    string GetFileName();
    string ResolveFileName();
    void SetName(string name);
    string GetName();
  }

  public interface IAcSmSheet : IAcSmComponent
  {
    string GetNumber();
    void SetNumber(string number);
    string GetTitle();
    void SetTitle(string title);
    AcSmAcDbLayoutReference GetLayout();
    bool GetDoNotPlot();
  }

  public interface IAcSmSubset : IAcSmComponent
  {
    IAcSmEnumComponent GetSheetEnumerator();
    void InsertComponent(IAcSmComponent newSheet, IAcSmComponent beforeComponent);
    void InsertComponentAfter(IAcSmComponent newSheet, IAcSmComponent afterComponent);
    IAcSmSheet ImportSheet(AcSmAcDbLayoutReference layout);
  }

  public interface AcSmSheetSet : IAcSmSubset { }

  public interface AcSmDatabase : IAcSmComponent
  {
    AcSmSheetSet GetSheetSet();
    void LockDb(object owner);
    void UnlockDb(object owner, bool commit);
  }

  public interface IAcSmSheetSetMgr
  {
    AcSmDatabase CreateDatabase(string fileName, string templateFileName, bool alwaysCreate);
    AcSmDatabase OpenDatabase(string fileName, bool failIfAlreadyOpen);
    AcSmDatabase FindOpenDatabase(string fileName);
    void Close(AcSmDatabase database);
  }
}