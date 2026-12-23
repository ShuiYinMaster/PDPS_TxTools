using System;
using System.IO;
using Newtonsoft.Json;
using TxTools.Common;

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
                return JsonSettingsFile.Read(path).ToObject<ResourceImporterPreferences>()
                    ?? new ResourceImporterPreferences();
            }
            catch (IOException) { return new ResourceImporterPreferences(); }
            catch (UnauthorizedAccessException) { return new ResourceImporterPreferences(); }
            catch (JsonException) { return new ResourceImporterPreferences(); }
            catch (System.Text.DecoderFallbackException) { return new ResourceImporterPreferences(); }
        }

        internal void Save()
        {
            try
            {
                JsonSettingsFile.Update(SettingsPath, data => data[nameof(FlattenAssemblyRoot)] = FlattenAssemblyRoot);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
            catch (TimeoutException) { }
            catch (System.Text.DecoderFallbackException) { }
        }
    }
}
