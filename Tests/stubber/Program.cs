using System.IO; using System.Linq; using Mono.Cecil; using Mono.Cecil.Cil;
static class P { static void Main(string[] a){ var res=new DefaultAssemblyResolver(); res.AddSearchDirectory(a[0]); int n=0;
 foreach(var f in Directory.GetFiles(a[0],"UnityEngine*.dll")){ var asm=AssemblyDefinition.ReadAssembly(f,new ReaderParameters{AssemblyResolver=res}); bool ch=false;
  foreach(var t in asm.MainModule.GetTypes()) foreach(var m in t.Methods.Where(m=>m.IsInternalCall||m.IsPInvokeImpl)){ ch=true;n++; m.ImplAttributes=MethodImplAttributes.IL; if(m.IsPInvokeImpl){m.PInvokeInfo=null;m.IsPInvokeImpl=false;}
   m.Body=new MethodBody(m); var il=m.Body.GetILProcessor(); m.Body.InitLocals=true;
   foreach(var p in m.Parameters.Where(p=>p.IsOut&&p.ParameterType.IsByReference)){ il.Emit(OpCodes.Ldarg,p); il.Emit(OpCodes.Initobj,((ByReferenceType)p.ParameterType).ElementType);} 
   if(m.ReturnType.MetadataType!=MetadataType.Void){ var v=new VariableDefinition(m.ReturnType); m.Body.Variables.Add(v); il.Emit(OpCodes.Ldloc,v);} il.Emit(OpCodes.Ret); }
  if(ch) asm.Write(Path.Combine(a[1],Path.GetFileName(f))); }
 System.Console.WriteLine(n+" engine calls emptied"); } }
