using System;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;

namespace TxTools.MechArena
{
    /// <summary>
    /// PDPS Ribbon 入口命令：启动 MechArena 机器人竞技场。
    /// TxToolsInstaller 会通过 AssemblyInspector 反射扫描并注入 Ribbon。
    /// </summary>
    public class MechArenaStartCommand : TxButtonCommand
    {
        public override string Bitmap => "image.Small.MechArena.bmp";
        public override string LargeBitmap => "image.MechArena.png";
        // 必须实现抽象属性
        public override string Name => "机器人竞技场";
        public override string Category => "TxTools";

        public override void Execute(object cmdParams) => Open(tour: false);

        internal static void Open(bool tour)
        {
            try
            {
                MechArenaForm.Instance.OpenMode(tour);
            }
            catch (Exception ex)
            {
                string title = tour ? "产线游览" : "机器人大作战";
                MessageBox.Show(ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public class MechArenaTourCommand : TxButtonCommand
    {
        public override string Bitmap => "image.Small.MechArenaTour.bmp";
        public override string LargeBitmap => "image.MechArenaTour.png";
        public override string Name => "产线游览";
        public override string Category => "TxTools";

        public override void Execute(object cmdParams) => MechArenaStartCommand.Open(tour: true);
    }
}
