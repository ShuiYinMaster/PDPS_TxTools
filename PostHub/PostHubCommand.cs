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
        public override string Name => "PostHub 浏览器";
        public override string Category => "TxTools";
        public override string Tooltip => "内置通用浏览器，默认打开 PostHub 机床包；书签栏可进入机器人库并自动插入下载的机器人";
        public override string Description => "通用 WebView2 浏览器，默认打开 PostHub 机床包，书签页包含机器人库";

        public override void Execute(object cmdParams)
        {
            try
            {
                PostHubForm.Open();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "PostHub 浏览器", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
