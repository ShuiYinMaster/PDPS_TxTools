using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        private static readonly string PreferencesFile=Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TxTools","TxRender","preferences.json");
        private JObject preferences=new JObject();
        private bool warnedSettings;

        private static string StudyKey()
        {
            var doc=TxApplication.ActiveDocument;
            return doc.FinalDestination+"|"+doc.PhysicalRoot.Id;
        }

        private void LoadPreferences()
        {
            try
            {
                if (File.Exists(PreferencesFile)) preferences=JObject.Parse(File.ReadAllText(PreferencesFile));
                continuous=(bool?)preferences["options"]?["sweep"] ?? true;
                automaticWelds=(bool?)preferences["options"]?["autoWeld"] ?? true;
                Send(new { type="settings", options=preferences["options"] });
            }
            catch (Exception) { preferences=new JObject(); }
        }

        private TxObjectList LastSelection()
        {
            try
            {
                if ((string)preferences["study"]!=StudyKey() || !(preferences["roots"] is JArray roots)) return null;
                var list=new TxObjectList();
                foreach (var row in roots)
                {
                    var item=TxApplication.ActiveDocument.GetObjectById((string)row["id"]);
                    if (item==null || !item.IsValid() || item.Name!=(string)row["name"]) return null;
                    list.Add(item);
                }
                return list;
            }
            catch (Exception) { return null; }
        }

        private JToken ModelSettings()
        {
            try
            {
                if ((string)preferences["study"]==StudyKey() && preferences["keys"] is JArray keys &&
                    keys.Values<string>().SequenceEqual(scene.Metadata.Select(m=>m.key)) &&
                    preferences["model"] is JObject model && model["hidden"] is JArray hidden &&
                    hidden.Values<int>().All(i=>i>=0 && i<scene.Metadata.Count)) return model;
            }
            catch (Exception) { }
            return null;
        }

        private void SavePreferences(string json)
        {
            try
            {
                var value=JObject.Parse(json);
                preferences["options"]=value["options"];
                if (scene!=null && current!=null && (int?)value["revision"]==revision && value["model"]!=null)
                {
                    scene.CheckDocument();
                    preferences["study"]=StudyKey();
                    preferences["roots"]=JArray.FromObject(scene.Tree.Where(n=>n.parent<0).Select(n=>new { n.id,n.name }));
                    preferences["keys"]=JArray.FromObject(scene.Metadata.Select(m=>m.key));
                    preferences["model"]=value["model"];
                }
                Directory.CreateDirectory(Path.GetDirectoryName(PreferencesFile));
                string tmp=PreferencesFile+".tmp";
                File.WriteAllText(tmp,preferences.ToString(Formatting.None));
                if (File.Exists(PreferencesFile)) File.Replace(tmp,PreferencesFile,null);
                else File.Move(tmp,PreferencesFile);
            }
            catch (Exception e)
            {
                if (!warnedSettings) Send(new { type="notice", text="设置保存失败。"+e.Message });
                warnedSettings=true;
            }
        }
    }
}
