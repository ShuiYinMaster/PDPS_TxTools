using System;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;

namespace TxTools.PostHub
{
    public sealed class PostHubCommand : TxButtonCommand
    {
        public override string Bitmap => "image.Small.PostHub.bmp";
        public override string LargeBitmap => "image.PostHub.png";
        public override string Name => "机器人库";
        public override string Category => "TxTools";
        public override string Tooltip => "打开 Siemens PostHub 机器人库，下载的机器人 COJT 自动插入当前工程";
        public override string Description => "浏览 PostHub 机器人库并插入下载的机器人模型";

        public override void Execute(object cmdParams)
        {
            try
            {
                PostHubForm.Open();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "PostHub 机器人库", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
