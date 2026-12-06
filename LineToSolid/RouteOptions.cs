using System;
using System.Drawing;
using System.IO;
using Newtonsoft.Json;
using Tecnomatix.Engineering;

namespace TxTools.LineToSolid
{
    public enum CrossSectionType { Rectangle, Circle }
    public enum MultiPipeLayout { SymmetricCentered, OffsetFromStart }

    public class GeometryParams
    {
        public CrossSectionType Section { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double Diameter { get; set; }
        public string PartNamePrefix { get; set; } = "LTS_Solid";
        public double OffsetX { get; set; }
        // Tray bottom or pipe center in world Z relative to the path.
        public double OffsetY { get; set; }
        public int PipeCount { get; set; } = 1;
        public double PipeSpacing { get; set; }
        public MultiPipeLayout PipeLayout { get; set; }
        public bool RoundCornerForCylinder { get; set; }
        public double BendRadius { get; set; }
        public bool PipeOnGround { get; set; }
        public int TrayColorArgb { get; set; } = Color.Orange.ToArgb();

        internal GeometryParams Copy() => (GeometryParams)MemberwiseClone();
    }

    internal enum RouteMode { Tray, Pipes, Both }
    internal enum RouteDirection { Free, WorldAxes, Diagonal }

    internal sealed class RouteOptions
    {
        public RouteMode Mode { get; set; }
        public GeometryParams Tray { get; set; } = new GeometryParams
        {
            Section = CrossSectionType.Rectangle, Width = 400, Height = 200, OffsetY = 200, PartNamePrefix = "LTS_Rect"
        };
        public GeometryParams Pipes { get; set; } = new GeometryParams
        {
            Section = CrossSectionType.Circle, Diameter = 30, OffsetY = 15, PipeOnGround = true,
            PipeCount = 3, PipeSpacing = 50, RoundCornerForCylinder = true, PartNamePrefix = "LTS_Cyl"
        };
        public double Sagitta { get; set; } = 0.5;
        public bool Snap { get; set; } = true;
        public bool Orthogonal { get; set; }
        public bool Snap45 { get; set; }
        public double? LockedZ { get; set; }

        internal string Prefix => Mode == RouteMode.Both ? "LTS_Route"
            : Mode == RouteMode.Tray ? Tray.PartNamePrefix : Pipes.PartNamePrefix;

        internal RouteOptions Copy()
        {
            var copy = (RouteOptions)MemberwiseClone();
            copy.Tray = Tray.Copy();
            copy.Pipes = Pipes.Copy();
            return copy;
        }

        internal void Validate()
        {
            if (!Enum.IsDefined(typeof(RouteMode), Mode) || Tray == null || Pipes == null ||
                !Positive(Tray.Width) || !Positive(Tray.Height) || !Positive(Pipes.Diameter) ||
                !RoutePoint.Finite(Tray.OffsetX) || !RoutePoint.Finite(Tray.OffsetY) ||
                !RoutePoint.Finite(Pipes.OffsetX) || !RoutePoint.Finite(Pipes.OffsetY) ||
                !NonNegative(Pipes.PipeSpacing) || !NonNegative(Pipes.BendRadius) ||
                !Enum.IsDefined(typeof(MultiPipeLayout), Pipes.PipeLayout) ||
                Pipes.PipeCount < 1 || Pipes.PipeCount > 1000 || !Positive(Sagitta) ||
                (LockedZ.HasValue && !RoutePoint.Finite(LockedZ.Value)))
                throw new InvalidOperationException("截面或路径参数无效。");
        }

        private static bool Positive(double value) => RoutePoint.Finite(value) && value > 0;
        private static bool NonNegative(double value) => RoutePoint.Finite(value) && value >= 0;
    }

    internal static class RoutePreferences
    {
        private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TxTools", "LineToSolid", "settings.json");

        internal static RouteOptions Load()
        {
            if (!File.Exists(PathName)) return new RouteOptions();
            var options = JsonConvert.DeserializeObject<RouteOptions>(File.ReadAllText(PathName))
                ?? throw new InvalidDataException("线槽、水管设置文件为空。");
            options.Validate();
            return options;
        }

        internal static void Save(RouteOptions options)
        {
            string path = PathName;
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(options, Formatting.Indented));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else
                {
                    try { File.Move(temporary, path); }
                    catch (IOException) when (File.Exists(path)) { File.Replace(temporary, path, null); }
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    internal static class RouteAppearance
    {
        private static readonly Color[] PipeColors = { Color.Red, Color.Lime, Color.Blue };
        internal static TxColor Pipe(int index) => ToTxColor(PipeColors[index % PipeColors.Length]);
        internal static TxColor Tray(GeometryParams settings) => ToTxColor(Color.FromArgb(settings.TrayColorArgb));
        private static TxColor ToTxColor(Color color) => new TxColor(color.R, color.G, color.B);
    }
}
