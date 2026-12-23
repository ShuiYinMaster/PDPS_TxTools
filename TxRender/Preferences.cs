using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.TxRender
{
    // Keep file compatibility independent of the PS document and WebView lifetime.
    internal static class RenderPreferences
    {
        internal static JObject Load(string path)
        {
            var data = File.Exists(path) ? JsonSettingsFile.Read(path) : new JObject();
            Validate(data);
            return data;
        }

        private static void Validate(JObject data)
        {
            if (data["options"] != null && !(data["options"] is JObject))
                throw new JsonException("渲染选项格式无效。");
            if (data["model"] != null && !(data["model"] is JObject))
                throw new JsonException("模型设置格式无效。");
        }

        internal static JObject Save(string path, JObject changes)
        {
            Validate(changes);
            return JsonSettingsFile.Update(path, saved =>
            {
                Validate(saved);
                bool sameModel = changes["model"] != null && JToken.DeepEquals(saved["study"], changes["study"])
                    && JToken.DeepEquals(saved["keys"], changes["keys"]);
                saved["schemaVersion"] = 1;
                JsonSettingsFile.Patch(saved, changes, sameModel ? new[] { "options", "model" } : new[] { "options" });
            });
        }
    }

    internal sealed partial class RenderPanel
    {
        private static readonly string PreferencesFile=Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"TxTools","TxRender","preferences.json");
        private JObject preferences=new JObject();
        private bool warnedSettings, settingsReadOnly;

        private static string StudyKey()
        {
            var doc=TxApplication.ActiveDocument;
            return doc.FinalDestination+"|"+doc.PhysicalRoot.Id;
        }

        private void LoadPreferences()
        {
            try
            {
                preferences = RenderPreferences.Load(PreferencesFile);
                continuous = (bool?)preferences["options"]?["sweep"] ?? true;
                automaticWelds = (bool?)preferences["options"]?["autoWeld"] ?? true;
                settingsReadOnly = false;
            }
            catch (Exception e)
            {
                preferences = new JObject();
                continuous = automaticWelds = true;
                settingsReadOnly = true;
                Send(new { type = "notice", text = "设置读取失败。本次使用默认值，已暂停自动保存。" + e.Message });
            }
            Send(new { type = "settings", options = preferences["options"] });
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
            if (settingsReadOnly) return;
            try
            {
                var value = JObject.Parse(json);
                if (!(value["options"] is JObject options)) return;
                var changes = new JObject { ["options"] = options };
                if (scene != null && current != null && (int?)value["revision"] == revision &&
                    value["model"] is JObject model)
                {
                    scene.CheckDocument();
                    changes["study"] = StudyKey();
                    changes["roots"] = JArray.FromObject(scene.Tree.Where(n => n.parent < 0).Select(n => new { n.id, n.name }));
                    changes["keys"] = JArray.FromObject(scene.Metadata.Select(m => m.key));
                    changes["model"] = model;
                }
                preferences = RenderPreferences.Save(PreferencesFile, changes);
                warnedSettings = false;
            }
            catch (Exception e)
            {
                if (!warnedSettings) Send(new { type="notice", text="设置保存失败。"+e.Message });
                warnedSettings = true;
            }
        }
    }
}
