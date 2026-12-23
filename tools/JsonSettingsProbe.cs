// Runs outside PS against the actual plugin, with one Json.NET DLL per process.
using System;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

class JsonSettingsProbe
{
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static int Main(string[] args)
    {
        try { Test(args); return 0; }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetBaseException().Message);
            return 1;
        }
    }

    static void Test(string[] args)
    {
        // The fence defaults refer to PS types. Only resolve the SDK supplied by the caller.
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
        {
            string name = new AssemblyName(e.Name).Name;
            if (name != "Tecnomatix.Engineering" && name != "Tecnomatix.Engineering.Ui") return null;
            return Assembly.LoadFrom(Path.Combine(args[3], name + ".dll"));
        };
        var plugin = Assembly.Load(File.ReadAllBytes(args[0]));
        var type = plugin.GetType("TxTools.TxRender.RenderPreferences", true);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var load = (Func<string,JObject>)Delegate.CreateDelegate(typeof(Func<string,JObject>), type.GetMethod("Load", flags));
        var save = (Func<string,JObject,JObject>)Delegate.CreateDelegate(typeof(Func<string,JObject,JObject>), type.GetMethod("Save", flags));
        string path = Path.Combine(args[1], "preferences.json");
        int pass = int.Parse(args[2]);
        if (pass == 0)
        {
            Check(load(path).Count == 0, "first run");
            File.WriteAllText(path, @"{""options"":{""extra"":""中文""},""study"":""A"",""keys"":[1],
                ""model"":{""hidden"":[3],""future"":true},""date"":""2026-12-20T01:02:03+08:00""}");
        }
        var before = load(path);
        if (pass > 0) Check((int)before["options"]["pass"] == pass-1, "cross-version read");
        save(path, JObject.FromObject(new { options = new { pass } }));
        var after = load(path);
        Check((int)after["schemaVersion"] == 1 && (string)after["options"]["extra"] == "中文", "legacy fields");
        Check((string)after["date"] == "2026-12-20T01:02:03+08:00", "date-like string");
        Check((bool)after["model"]["future"], "options-only update");
        save(path, JObject.Parse("{'study':'A','keys':[1],'model':{'hidden':[]}}"));
        var model = load(path)["model"];
        Check((bool)model["future"] && ((JArray)model["hidden"]).Count == 0, "replace array, preserve fields");

        string other = Path.Combine(args[1], "other.json");
        File.Copy(path, other, true);
        save(other, JObject.Parse("{'study':'B','keys':[1],'model':{'hidden':[1]}}"));
        Check(load(other)["model"]["future"] == null, "different study");
        foreach (string bad in new[] { "{", "{} {}", "{'schemaVersion':2}", "{'schemaVersion':'1'}", "{'options':[]}" })
        {
            File.WriteAllText(other, bad);
            try { save(other, new JObject()); throw new Exception("accepted incompatible file"); }
            catch (JsonException) { }
            Check(File.ReadAllText(other) == bad, "invalid file changed");
        }
        string original = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { save(path, JObject.Parse("{'study':'locked'}")); throw new Exception("replaced locked file"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        Check(File.ReadAllText(path) == original && Directory.GetFiles(args[1], "*.tmp").Length == 0, "failure recovery");
        CheckOtherSettings(plugin, args[1]);
        Console.WriteLine("PASS settings: " + typeof(JObject).Assembly.Location);
    }

    static void CheckOtherSettings(Assembly plugin, string folder)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var fence = plugin.GetType("TxTools.FenceBuilder.FencePreferences", true);
        string config = Path.Combine(folder, "fence.json");
        if (!File.Exists(config)) File.WriteAllText(config, "{'Parameters':{'MeshHeight':900,'unknown':23},'future':true}");
        var draft = fence.GetMethod("Load", flags).Invoke(null, new object[] { config });
        fence.GetMethod("Save", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(draft, new object[] { config });
        var result = JObject.Parse(File.ReadAllText(config));
        Check((int)result["Parameters"]["MeshHeight"] == 900 && (int)result["Parameters"]["unknown"] == 23
              && (bool)result["future"], "fence compatibility");

        var supplier = plugin.GetType("TxTools.ResourceLibrary.SupplierLibrary", true);
        var entry = JsonConvert.DeserializeObject("{'extra':42,'Versions':[{'other':true}]}", supplier);
        var copy = JObject.FromObject(entry);
        Check((int)copy["extra"] == 42 && (bool)copy["Versions"][0]["other"], "supplier extension fields");

        var style = plugin.GetType("TxTools.WeldAnnotator.AnnotationStyleConfig", true);
        string stylePath = Path.Combine(folder, "style.json");
        var styleValue = style.GetMethod("Load", flags).Invoke(null, new object[] { null, stylePath });
        style.GetMethod("Save", flags).Invoke(null, new object[] { styleValue, stylePath });
        var styleJson = JObject.Parse(File.ReadAllText(stylePath));
        Check((int)styleJson["Version"] == 1, "style version");
        File.WriteAllText(stylePath, "{'Version':2}");
        try { style.GetMethod("Save", flags).Invoke(null, new object[] { styleValue, stylePath }); throw new Exception("style version accepted"); }
        catch (TargetInvocationException ex) { if (!(ex.InnerException is JsonException)) throw; }
        Check(File.ReadAllText(stylePath) == "{'Version':2}", "unsupported style overwritten");
        File.WriteAllText(stylePath, styleJson.ToString());
    }
}
