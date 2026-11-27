using Mono.Cecil;
// usage: retarget (todesktop|tocf) in out
string mode=args[0];
var res=new DefaultAssemblyResolver();res.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1])));foreach(var d in args.Skip(3))res.AddSearchDirectory(d);
var asm=AssemblyDefinition.ReadAssembly(args[1],new ReaderParameters{AssemblyResolver=res});
byte[] cf=Convert.FromHexString("969DB8053D3322AC"), ms=Convert.FromHexString("B77A5C561934E089"), ecma=Convert.FromHexString("B03F5F7F11D50A3A");
byte[] DeskTok(string n)=> (n=="System.Drawing"||n=="Microsoft.VisualBasic")?ecma:ms;
foreach(var r in asm.MainModule.AssemblyReferences){
 bool isCf = r.PublicKeyToken!=null && r.PublicKeyToken.Length==8 && r.PublicKeyToken.SequenceEqual(cf);
 if(mode=="todesktop" && isCf && r.Name!="Microsoft.WindowsCE.Forms" && r.Name!="Microsoft.VisualBasic"){
   r.Version=new Version(r.Name=="System.Core"?3:2,r.Name=="System.Core"?5:0,0,0); r.PublicKeyToken=DeskTok(r.Name);}
 if(mode=="tocf" && r.PublicKeyToken!=null && r.PublicKeyToken.Length==8 && !r.PublicKeyToken.SequenceEqual(cf)){
   string[] sys={"mscorlib","System","System.Xml","System.Drawing","System.Windows.Forms","System.Core"};
   if(sys.Contains(r.Name)){r.Version=new Version(3,5,0,0);r.PublicKeyToken=cf;}}
 Console.WriteLine(mode+" "+r.Name+" "+r.Version);
}
asm.Write(args[2]);
