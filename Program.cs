using System;using System.IO;using System.Linq;using System.Reflection;using System.Runtime.Loader;using System.Threading;using System.Threading.Tasks;
using ICSharpCode.CodeConverter;using ICSharpCode.CodeConverter.Common;using ICSharpCode.CodeConverter.CSharp;
using Microsoft.CodeAnalysis;using CS=Microsoft.CodeAnalysis.CSharp;using VB=Microsoft.CodeAnalysis.VisualBasic;
static class P{
 static PortableExecutableReference[] refs=((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")).Split(':').Where(p=>{var n=Path.GetFileName(p);return n.StartsWith("System")||n=="mscorlib.dll"||n=="netstandard.dll"||n.StartsWith("Microsoft.VisualBasic")||n=="Microsoft.CSharp.dll";}).Select(p=>MetadataReference.CreateFromFile(p)).ToArray();
 static string Run(Compilation c){
  var ms=new MemoryStream();var r=c.Emit(ms);
  if(!r.Success)return "COMPILE ERROR\n"+string.Join("\n",r.Diagnostics.Where(d=>d.Severity==DiagnosticSeverity.Error).OrderBy(d=>d.Location.SourceSpan).Take(8).Select(d=>d.Id+": "+d.GetMessage()+"  >> "+d.Location.SourceTree?.GetText().Lines[d.Location.GetLineSpan().StartLinePosition.Line].ToString().Trim()));
  var a=Assembly.Load(ms.ToArray());var old=Console.Out;var sw=new StringWriter();Console.SetOut(sw);string ex="";
  var t=new Thread(()=>{try{a.GetTypes().First(x=>x.Name=="Prog").GetMethod("Main",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic).Invoke(null,null);}catch(Exception e){ex="EX "+(e.InnerException??e).GetType().Name+" "+(e.InnerException??e).Message;}}){IsBackground=true};
  t.Start();bool done=t.Join(5000);Console.SetOut(old);
  return done?sw.ToString()+ex:"TIMEOUT (infinite loop?)";
 }
 static async Task Main(string[] a){
  foreach(var f in a){
   var src=File.ReadAllText(f);Console.WriteLine("=== "+Path.GetFileNameWithoutExtension(f));
   var res=await ProjectConversion.ConvertTextAsync<VBToCSConversion>(src,new TextConversionOptions(refs));
   var cs=res.ConvertedCode??"";File.WriteAllText(f+"."+Environment.GetEnvironmentVariable("TAG")+".cs",cs);
   if(res.Exceptions.Any())Console.WriteLine("CONVERSION WARN: "+string.Join("|",res.Exceptions.Select(e=>string.Join("~",e.Split((char)10).Take(4)))));
   var v=Run(VB.VisualBasicCompilation.Create("t"+Guid.NewGuid().ToString("N"),new[]{VB.VisualBasicSyntaxTree.ParseText(src)},refs,new VB.VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary,optionStrict:VB.OptionStrict.Off,globalImports:VB.GlobalImport.Parse("Microsoft.VisualBasic","System","System.Collections","System.Collections.Generic","System.Linq","System.Xml.Linq","System.Threading.Tasks","System.Diagnostics"))));
   var c=Run(CS.CSharpCompilation.Create("s"+Guid.NewGuid().ToString("N"),new[]{CS.CSharpSyntaxTree.ParseText(cs)},refs,new CS.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,allowUnsafe:true)));
   if(v.StartsWith("COMPILE")){Console.WriteLine("BADINPUT VB: "+v);continue;}
   if(c.StartsWith("COMPILE")){Console.WriteLine("LOUD C#: "+c);continue;}
   if(v.Contains("Sequence contains no matching element")){Console.WriteLine("NOT RUN: needs a class or module called Prog with a Main");continue;}
   if(v==c){Console.WriteLine("OK "+v.Split('\n').Length+" lines");continue;}
   Console.WriteLine("SILENT WRONG");var l=v.Split('\n');var r=c.Split('\n');
   for(int i=0;i<Math.Max(l.Length,r.Length);i++){var x=i<l.Length?l[i]:"-";var y=i<r.Length?r[i]:"-";if(x!=y)Console.WriteLine($"  DIFF vb[{x}] cs[{y}]");}
  }}}
