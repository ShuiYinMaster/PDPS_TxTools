using System;
using System.IO;
using Newtonsoft.Json;

namespace TxTools.FenceBuilder
{
    internal sealed class FencePreferences
    {
        internal static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TxTools", "FenceBuilder", "settings.json");

        public FenceParameters Parameters = new FenceParameters();
        public double DrawingGroundZ;
        public string DxfLayers = string.Empty;
        public double DxfIsolatedThreshold = 1100;
        public bool DxfToOrigin;

        internal FencePreferences Copy()
        {
            var copy = (FencePreferences)MemberwiseClone();
            copy.Parameters = Parameters.Copy();
            return copy;
        }

        internal static FencePreferences Load(string path)
        {
            if (!File.Exists(path)) return new FencePreferences();
            var settings = JsonConvert.DeserializeObject<FencePreferences>(File.ReadAllText(path));
            if (settings?.Parameters == null) throw new InvalidDataException("围栏参数文件缺少有效的参数。");
            if (!FenceDesign.IsFinite(settings.DrawingGroundZ)) settings.DrawingGroundZ = 0;
            return settings;
        }

        internal void Save(string path)
        {
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(this, Formatting.Indented));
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
    }
}
