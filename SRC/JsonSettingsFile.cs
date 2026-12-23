using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TxTools.Agent.Core;

namespace TxTools.Common
{
    // PS may preload a different Json.NET patch release with the same assembly version.
    // Use the common reader/writer APIs, independent of JsonConvert.DefaultSettings.
    internal static class JsonSettingsFile
    {
        internal static JObject Read(string path, string versionKey = "schemaVersion")
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var input = new StreamReader(stream, new UTF8Encoding(false, true)))
            using (var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None })
            {
                var data = JObject.Load(reader);
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment)
                        throw new JsonException("配置文件包含多余内容。");
                // Unversioned preferences use the original flat v1 layout.
                var version = data[versionKey];
                if (version != null && (version.Type != JTokenType.Integer || version.ToString() != "1"))
                    throw new JsonException("不支持的配置版本，保留原文件。" + path);
                return data;
            }
        }

        // Update named fields only. Arrays and user-editable dictionaries are replaced,
        // never unioned: removing a saved item must survive a round trip.
        internal static void Patch(JObject target, JObject changes, params string[] sections)
        {
            foreach (var field in changes.Properties())
            {
                if (Array.IndexOf(sections, field.Name) >= 0 &&
                    target[field.Name] is JObject current && field.Value is JObject incoming)
                    Patch(current, incoming);
                else
                    target[field.Name] = field.Value;
            }
        }

        internal static JObject Update(string path, Action<JObject> edit, Formatting format = Formatting.None,
            string versionKey = "schemaVersion", bool bom = false)
        {
            return ProcessSync.WithFileLock("settings_" + Path.GetFullPath(path).ToUpperInvariant(), () =>
            {
                var data = File.Exists(path) ? Read(path, versionKey) : new JObject();
                edit(data);
                Write(path, data, format, bom);
                return data;
            }, 500);
        }

        internal static void Write(string path, object value, Formatting format = Formatting.None, bool bom = false)
        {
            path = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            string staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new StreamWriter(staging, false, new UTF8Encoding(bom, true)))
                using (var writer = new JsonTextWriter(output) { Formatting = format })
                    JsonSerializer.Create().Serialize(writer, value);

                if (!File.Exists(path))
                {
                    try { File.Move(staging, path); return; }
                    catch (IOException) when (File.Exists(path)) { }
                }
                File.Replace(staging, path, null);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
    }
}
