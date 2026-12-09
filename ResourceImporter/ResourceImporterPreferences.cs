using System;
using System.IO;
using Newtonsoft.Json;

namespace TxTools.ResourceImporter
{
    // 资源导入窗口的本机默认值，随窗口勾选状态记忆。
    internal sealed class ResourceImporterPreferences
    {
        internal static string SettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TxTools", "ResourceImporter", "settings.json");

        // 勾选后不再给装配补合成根节点，导入的资源在实例下少一层同名节点。
        public bool FlattenAssemblyRoot;

        internal static ResourceImporterPreferences Load()
        {
            try
            {
                string path = SettingsPath;
                if (!File.Exists(path)) return new ResourceImporterPreferences();
                return JsonConvert.DeserializeObject<ResourceImporterPreferences>(File.ReadAllText(path))
                    ?? new ResourceImporterPreferences();
            }
            catch (IOException) { return new ResourceImporterPreferences(); }
            catch (UnauthorizedAccessException) { return new ResourceImporterPreferences(); }
            catch (JsonException) { return new ResourceImporterPreferences(); }
        }

        internal void Save()
        {
            try
            {
                string path = SettingsPath;
                string directory = Path.GetDirectoryName(path);
                Directory.CreateDirectory(directory);
                string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllText(temporary, JsonConvert.SerializeObject(this));
                    if (File.Exists(path)) File.Replace(temporary, path, null);
                    else
                    {
                        try { File.Move(temporary, path); }
                        catch (IOException) when (File.Exists(path)) { File.Replace(temporary, path, null); }
                    }
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
