using Mono.Cecil;
// usage: cfcheck <module.dll> <refdir>...   Resolves every TypeReference and MemberReference of the module
// against the CF assemblies from the ROM (and nt.dll, VarioLib.dll ... from APPS_UPGRADE) in the refdirs.
var dirs = args.Skip(1).ToArray();
var cache = new Dictionary<string, AssemblyDefinition?>(StringComparer.OrdinalIgnoreCase);
AssemblyDefinition? Load(string n){
  if (cache.TryGetValue(n, out var a)) return a;
  a = null;
  foreach (var d in dirs){ var p = Path.Combine(d, n + ".dll"); if (File.Exists(p)) { a = AssemblyDefinition.ReadAssembly(p); break; } }
  cache[n] = a; return a;
}
TypeDefinition? FindType(TypeReference tr){
  tr = tr is TypeSpecification ts ? ts.ElementType : tr;
  if (tr.DeclaringType != null){ var o = FindType(tr.DeclaringType); return o?.NestedTypes.FirstOrDefault(x => x.Name == tr.Name); }
  string an = tr.Scope is AssemblyNameReference r ? r.Name : Path.GetFileNameWithoutExtension(tr.Scope.Name);
  var asm = Load(an); if (asm == null) return null;
  return asm.MainModule.GetType(tr.Namespace.Length > 0 ? tr.Namespace + "." + tr.Name : tr.Name);
}
bool PEq(TypeReference a, TypeReference b){
  if (a.IsGenericParameter || b.IsGenericParameter) return true;
  return a.FullName == b.FullName || (a.Name == b.Name && a.Namespace == b.Namespace);
}
bool HasMember(TypeDefinition td, MemberReference m, HashSet<string> seen){
  if (!seen.Add(td.FullName)) return false;
  if (m is FieldReference f && td.Fields.Any(x => x.Name == f.Name)) return true;
  if (m is MethodReference mr){
    foreach (var x in td.Methods) if (x.Name == mr.Name && x.Parameters.Count == mr.Parameters.Count){
      bool ok = true; for (int i = 0; i < x.Parameters.Count; i++) if (!PEq(x.Parameters[i].ParameterType, mr.Parameters[i].ParameterType)) { ok = false; break; }
      if (ok) return true; }
  }
  if (td.BaseType != null){ var b = FindType(td.BaseType); if (b != null && HasMember(b, m, seen)) return true; }
  foreach (var i in td.Interfaces){ var b = FindType(i.InterfaceType); if (b != null && HasMember(b, m, seen)) return true; }
  return false;
}
int bad = 0, total = 0;
foreach (var path in new[]{ args[0] }){
  var mod = ModuleDefinition.ReadModule(path);
  Console.WriteLine("Module " + Path.GetFileName(path));
  foreach (var an in mod.AssemblyReferences) Console.WriteLine("  ref " + an.Name + " " + an.Version + (Load(an.Name) == null ? "  NOT FOUND" : ""));
  foreach (var tr in mod.GetTypeReferences()){
    total++; if (FindType(tr) == null){ bad++; Console.WriteLine("  MISSING TYPE " + tr.FullName); } }
  foreach (var m in mod.GetMemberReferences()){
    var dt = m.DeclaringType; if (dt == null) continue; total++;
    if (dt.IsArray) continue;
    var td = FindType(dt);
    if (td == null){ bad++; Console.WriteLine("  MISSING TYPE (for member) " + m); continue; }
    if (!HasMember(td, m, new HashSet<string>())){ bad++; Console.WriteLine("  MISSING MEMBER " + m); } }
}
Console.WriteLine($"checked {total} references, {bad} unresolved");
return bad == 0 ? 0 : 1;
