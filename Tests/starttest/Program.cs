using System; using System.IO; using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.Serialization; using HarmonyLib; using UnityModManagerNet;
static class P { static string[] dirs;
  static void Main(string[] a){ dirs=new[]{a[3],a[0],a[1]}; AppDomain.CurrentDomain.AssemblyResolve+=(s,e)=>{var n=new AssemblyName(e.Name).Name+".dll"; foreach(var d in dirs){var f=Path.Combine(d,n); if(File.Exists(f)) return Assembly.LoadFrom(f);} return null;}; T.Run(a[2]); } }
static class T {
  static object Mod; static int fails;
  static bool SFind(ref object __result){ __result=Mod; return false; }
  static UnityModManager.ModEntry Make(string repo,string ver,bool active,bool started,bool error){
    var m=(UnityModManager.ModEntry)FormatterServices.GetUninitializedObject(typeof(UnityModManager.ModEntry));
    var info=new UnityModManager.ModInfo{Id="SolastaUnfinishedBusiness",Repository=repo,Version=ver};
    var t=typeof(UnityModManager.ModEntry); var all=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    t.GetField("Info",all).SetValue(m,info); t.GetField("mActive",all).SetValue(m,active); t.GetField("mStarted",all).SetValue(m,started); t.GetField("mErrorOnLoading",all).SetValue(m,error); return m; }
  [MethodImpl(MethodImplOptions.NoInlining)] public static void Run(string dll){
    Console.WriteLine("Harmony "+typeof(Harmony).Assembly.GetName().Version);
    var dm=Assembly.LoadFrom(dll); var c=dm.GetType("SolastaDMMod.DmStartupCheck",true); var all=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
    var prob=c.GetMethod("Problem",all); 
    new Harmony("t").Patch(typeof(UnityModManager).GetMethod("FindMod"),new HarmonyMethod(typeof(T).GetMethod("SFind",BindingFlags.Static|BindingFlags.NonPublic)));
    const string FB="https://github.com/SolastaFinishingBusiness/SolastaFinishingBusiness", UB="https://github.com/EnderWiggin/SolastaUnfinishedBusiness";
    var cases=new (string name,object mod,string expect)[]{
      ("missing",null,"isn't installed or didn't load"),
      ("Unfinished Business 1.5.97.127",Make(UB,"1.5.97.127",true,true,false),"needs the latest Finishing Business. You have Unfinished Business."),
      ("FB failed to load",Make(FB,"1.21.0",true,false,true),"isn't installed or didn't load"),
      ("FB switched off",Make(FB,"1.21.0",false,false,false),"isn't installed or didn't load"),
      ("FB 1.20.2",Make(FB,"1.20.2",true,true,false),"Mod needs the latest Finishing Business. Install"),("FB 1.20.9",Make(FB,"1.20.9",true,true,false),"Mod needs the latest Finishing Business. Install"),
      ("FB 1.21.0-dev (our test build)",Make(FB,"1.21.0-dev.0ef1f684",true,true,false),null),
      ("FB 1.21.0",Make(FB,"1.21.0",true,true,false),null),
      ("FB 1.22.3",Make(FB,"1.22.3",true,true,false),null),
      ("FB 2.0",Make(FB,"2.0",true,true,false),null)};
    foreach(var k in cases){ Mod=k.mod; var r=(string)prob.Invoke(null,null);
      var ok=k.expect==null? r==null : r!=null && r.Contains(k.expect) && r.EndsWith("Install the latest Finishing Business and the latest Unity Mod Manager. See the DM Mod's wiki for links.");
      Console.WriteLine((ok?"PASS ":"FAIL ")+k.name+" -> "+(r??"(starts normally)")); if(!ok) fails++; }
    var parse=c.GetMethod("ParseVersion",all); foreach(var v in new[]{"1.21.0-dev.0ef1f684","1.20.2","","x","10","1.21"}) Console.WriteLine($"  version '{v}' -> {parse.Invoke(null,new object[]{v})}");
    var ui=typeof(UnityModManager).GetNestedType("UI"); Console.WriteLine($"  UMM {typeof(UnityModManager).Assembly.GetName().Version}: UI type {(ui!=null)}, Instance {(ui?.GetProperty("Instance")!=null)}, Opened {(ui?.GetProperty("Opened")!=null)}, window open now: {c.GetMethod("ModManagerWindowOpen",all).Invoke(null,null)}");
    Console.WriteLine(fails==0?"ALL PASSED":fails+" FAILED"); } }
