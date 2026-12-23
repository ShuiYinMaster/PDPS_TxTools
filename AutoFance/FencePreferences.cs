using System;
using System.IO;
using Newtonsoft.Json;
using TxTools.Common;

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
            var settings = JsonSettingsFile.Read(path).ToObject<FencePreferences>();
            if (settings?.Parameters == null) throw new InvalidDataException("围栏参数文件缺少有效的参数。");
            if (!FenceDesign.IsFinite(settings.DrawingGroundZ)) settings.DrawingGroundZ = 0;
            return settings;
        }

        internal void Save(string path)
        {
            var changes = Newtonsoft.Json.Linq.JObject.FromObject(this);
            JsonSettingsFile.Update(path, data => JsonSettingsFile.Patch(data, changes, "Parameters"), Formatting.Indented);
        }
    }
}
