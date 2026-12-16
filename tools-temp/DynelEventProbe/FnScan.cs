using System; using System.Collections; using System.IO; using System.Linq; using System.Reflection;
static class FnScan {
  static object Get(object o, string n) { var t = o.GetType(); var p = t.GetProperty(n); if (p != null) return p.GetValue(o); return t.GetField(n)?.GetValue(o); }
  public static void Run(int fn, int tpl) {
    string dir = Path.GetFullPath("../../AORebirth/Built/Debug/ZoneEngine_New");
    var asm = Assembly.LoadFrom(Path.Combine(dir, "ZoneEngine_New.dll"));
    var store = asm.GetTypes().First(t => t.Name == "GameDataStore");
    var m = store.GetMethods(BindingFlags.NonPublic | BindingFlags.Static).First(q => q.Name.Contains("DeserializeRdbObject") && q.GetParameters().Length == 2 && q.GetParameters()[0].ParameterType == typeof(byte[]));
    var dt = AppDomain.CurrentDomain.GetAssemblies().SelectMany(x => { try { return x.GetTypes(); } catch { return new Type[0]; } }).First(t => t.Name == "PlayfieldDynels");
    foreach (var path in Directory.GetFiles(@"C:\Dev\AORebirth-Scripts\GameData\Playfields", "Dynels.dat", SearchOption.AllDirectories)) {
      object d; try { d = m.MakeGenericMethod(dt).Invoke(null, new object[] { File.ReadAllBytes(path), path }); } catch { continue; }
      string pf = Path.GetFileName(Path.GetDirectoryName(path));
      foreach (var x in (IEnumerable)Get(d, "Dynels")) {
        int t = Convert.ToInt32(Get(x, "TemplateId"));
        var mods = (IDictionary)Get(x, "Modifiers");
        bool hit = t == tpl; string what = "";
        if (mods != null) foreach (var ev in mods.Keys) { var fns = (IDictionary)Get(mods[ev], "Modifiers"); foreach (var f in fns.Keys) if (Convert.ToInt32(f) == fn) { hit = true; foreach (var set in (IEnumerable)fns[f]) what += $" {ev}:{f} args=[{string.Join(",", ((IEnumerable)Get(set,"Arg1") ?? new object[0]).Cast<object>())}]"; } }
        if (hit) Console.WriteLine($"pf={pf} tpl={t} inst={Convert.ToInt32(Get(x,"IdentityInstance")):X8}{what}");
      }
    }
  }
}
