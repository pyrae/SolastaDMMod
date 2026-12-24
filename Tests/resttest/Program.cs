using System; using System.IO; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.Serialization; using HarmonyLib; using System.Collections.Generic; using System.Reflection.Emit;
static class P {
  static string[] dirs;
  static void Main(string[] a) {
    dirs = new[]{ a[4], a[0], a[1], Path.GetDirectoryName(a[2]) };
    AppDomain.CurrentDomain.AssemblyResolve += (s,e)=>{ var n=new AssemblyName(e.Name).Name+".dll"; foreach(var d in dirs){var f=Path.Combine(d,n); if(File.Exists(f)) return Assembly.LoadFrom(f);} return null; };
    T.Run(a);
  }
}
static class T {
  public static bool Multi, Voter; public static string Voted; public static bool FbAsked, FbPrefixRan, GameRan, GatherRan; static int fails;
  static void Check(string n, bool ok){ Console.WriteLine((ok?"PASS ":"FAIL ")+n); if(!ok) fails++; }
  static bool SMulti(ref bool __result){__result=Multi;return false;} static bool SVoter(ref bool __result){__result=Voter;return false;}
  static bool SVote(bool shortRest){Voted=shortRest?"Short":"Long";return false;} static bool SWait(){Voted="WaitLong";return false;}
  static bool SFb(ref bool __result){FbAsked=true;__result=true;return false;}
  static bool SFbPrefix(ref bool __result){FbPrefixRan=true;__result=true;return false;}
  static bool SGather(ref bool __result){GatherRan=true;__result=true;return false;}
  static bool SGame(){GameRan=true;return false;}
  public static void MFb(){FbAsked=true;} public static void MPre(){FbPrefixRan=true;} public static void MGather(){GatherRan=true;} public static void MGame(){GameRan=true;}
  static IEnumerable<CodeInstruction> Body(string m,int? r){ yield return new CodeInstruction(OpCodes.Call,typeof(T).GetMethod(m)); if(r!=null) yield return new CodeInstruction(r==1?OpCodes.Ldc_I4_1:OpCodes.Ldc_I4_0); yield return new CodeInstruction(OpCodes.Ret); }
  static IEnumerable<CodeInstruction> TFb(IEnumerable<CodeInstruction> i)=>Body("MFb",1); static IEnumerable<CodeInstruction> TPre(IEnumerable<CodeInstruction> i)=>Body("MPre",1);
  static IEnumerable<CodeInstruction> TGather(IEnumerable<CodeInstruction> i)=>Body("MGather",1); static IEnumerable<CodeInstruction> TGame(IEnumerable<CodeInstruction> i)=>Body("MGame",null);
  static bool SShow()=>false;
  static void Reset(){Voted=null;FbAsked=FbPrefixRan=GameRan=GatherRan=false;}
  static HarmonyMethod H(string n,int pr=-1)=>new HarmonyMethod(typeof(T).GetMethod(n,BindingFlags.NonPublic|BindingFlags.Static)){priority=pr};
  [MethodImpl(MethodImplOptions.NoInlining)]
  public static void Run(string[] a){
    Console.WriteLine("Harmony "+typeof(Harmony).Assembly.GetName().Version);
    var dm=Assembly.LoadFrom(a[2]);
    var h=new Harmony("stub"); var all=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    Type D(string n)=>dm.GetType("SolastaDMMod."+n,true);
    var dmh=new Harmony("SolastaDMMod");
    // without Finishing Business: the class must be skipped quietly
    dmh.CreateClassProcessor(D("DmRestApprovalPatch")).Patch();
    Check("without Finishing Business: nothing patched, no error", !(bool)D("DmRestApprovalPatch").GetProperty("Active",all).GetValue(null));
    var fb=Assembly.LoadFrom(a[3]);
    Type F(string n)=>fb.GetType("SolastaUnfinishedBusiness."+n,true);
    h.Patch(D("DmNetwork").GetProperty("IsMultiplayer",all).GetGetMethod(true),H("SMulti"));
    h.Patch(D("DmVote").GetProperty("IsVoter",all).GetGetMethod(true),H("SVoter"));
    h.Patch(D("DmVote").GetMethod("VoteRest",all),H("SVote"));
    h.Patch(D("DmVote").GetMethod("VoteWaitThenRest",all),H("SWait"));
    var ctx=F("Models.MultiplayerApprovalContext"); var inner=ctx.GetMethod("MustWaitForApprovalWithSubjectName",all); var outer=ctx.GetMethod("MustWaitForApproval",all);
    h.Patch(inner,transpiler:H("TFb"));
    h.Patch(F("Models.CampfireRestContext").GetMethod("TryGatherBeforeWait",all),transpiler:H("TGather"));
    var fbShort=F("Patches.RestModalPatcher+OnStartShortRestCb_Patch"); var fbLong=F("Patches.RestModalPatcher+OnStartLongRestCb_Patch"); var fbWait=F("Patches.FunctorStartLongRestPatcher+DoWaitLongRest_Patch");
    foreach(var t in new[]{fbShort,fbLong}) h.Patch(t.GetMethod("Prefix",all),transpiler:H("TPre"));
    var rm=AccessTools.TypeByName("RestModal"); var fl=AccessTools.TypeByName("FunctorStartLongRest");
    var ms=rm.GetMethod("OnStartShortRestCb",all); var ml=rm.GetMethod("OnStartLongRestCb",all); var mw=fl.GetMethod("DoWaitLongRest",all);
    foreach(var m in new[]{ms,ml,mw}) h.Patch(m,transpiler:H("TGame"));
    var fbh=new Harmony("SolastaUnfinishedBusiness");
    foreach(var t in new[]{fbShort,fbLong,fbWait}) fbh.CreateClassProcessor(t).Patch();   // Finishing Business first, as in the game
    foreach(var n in new[]{"DmRestApprovalPatch","DmVoteBlockPlayerRestPatch","DmVoteBlockPlayerActionsPatch","DmVoteWaitRestPatch"}) dmh.CreateClassProcessor(D(n)).Patch();
    Check("Finishing Business found", (bool)D("DmRestApprovalPatch").GetProperty("Active",all).GetValue(null));
    var rest=FormatterServices.GetUninitializedObject(rm); var fun=FormatterServices.GetUninitializedObject(fl);
    var en=ctx.GetNestedType("ApprovalAction",all); Action go=()=>{};
    foreach(var v in Enum.GetValues(en)) foreach(var who in new[]{"DM","player","single"}) {
      Reset(); Multi=who!="single"; Voter=who=="player"; bool isRest=v.ToString().EndsWith("Rest");
      var wait=(bool)outer.Invoke(null,new object[]{v,"x",null,3600,go});
      bool ok = who=="single"||!isRest ? FbAsked&&wait&&Voted==null
              : who=="DM" ? !FbAsked&&!wait&&Voted==null
              : !FbAsked&&wait&&Voted==(v.ToString()=="ShortRest"?"Short":"Long");
      Check($"{who,-6} {v}: asks FB={FbAsked} waits={wait} vote={Voted??"-"}",ok);
    }
    Multi=true;
    foreach(var voter in new[]{true,false}) { Voter=voter; var w=voter?"player":"DM";
      foreach(var m in new[]{ms,ml}) { Reset(); m.Invoke(rest,null); Check($"{w} {m.Name}: FB code={FbPrefixRan} game={GameRan}", voter? !FbPrefixRan&&!GameRan : FbPrefixRan&&GameRan); }
      Reset(); mw.Invoke(fun,null); Check($"{w} DoWaitLongRest: FB gather={GatherRan} vote={Voted??"-"} game={GameRan}", voter? !GatherRan&&!GameRan&&Voted=="WaitLong" : GatherRan&&Voted==null);
    }
    var nm=AccessTools.TypeByName("NetworkingManager"); var ex=nm.GetMethod("ExecuteAction",all); var fbx=F("Patches.MultiplayerPatcher+ExecuteAction_Patch");
    h.Patch(ex,transpiler:H("TGame")); h.Patch(fbx.GetMethod("Prefix",all),transpiler:H("TPre")); foreach(var sm in D("DmOverlay").GetMethods(all).Where(x=>x.Name=="Show")) h.Patch(sm,H("SShow"));
    fbh.CreateClassProcessor(fbx).Patch(); dmh.CreateClassProcessor(D("DmPauseBlockCommandsPatch")).Patch();
    var net=FormatterServices.GetUninitializedObject(nm); var paused=D("DmPause").GetProperty("IsPaused",all).GetSetMethod(true);
    foreach(var pz in new[]{true,false}) { Reset(); paused.Invoke(null,new object[]{pz}); ex.Invoke(net,new object[ex.GetParameters().Length].Select((o,i)=>ex.GetParameters()[i].ParameterType==typeof(bool)?(object)false:null).ToArray()); Check($"{(pz?"paused":"running")} ExecuteAction: FB code={FbPrefixRan} game={GameRan}", pz? !FbPrefixRan&&!GameRan : FbPrefixRan&&GameRan); }
    Console.WriteLine(fails==0?"ALL PASSED":fails+" FAILED");
  }
}
