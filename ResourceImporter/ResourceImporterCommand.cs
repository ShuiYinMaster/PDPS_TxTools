using System;
using System.Windows.Forms;
using Tecnomatix.Engineering;

namespace TxTools.ResourceImporter
{
    public sealed class ResourceImporterCommand : TxButtonCommand
    {
        public ResourceImporterCommand()
        {
            // PS 构建 ribbon 时会创建命令实例，此时主窗口往往还没建好：
            // Ensure 拿不到 HWND 会自动排一个后台重试，跟到窗口就绪为止，
            // 用户不必先点一次按钮才能往窗口里拖文件。
            ResourceImporterDrop.NoteCommandCreated();
            ResourceImporterDrop.Ensure();
        }

        public override string Bitmap => "image.Small.ResourceImporter.bmp";
        public override string LargeBitmap => "image.ResourceImporter.png";
        public override string Name => "资源导入";
        public override string Category => "TxTools";
        public override string Tooltip => "批量转换模型并按指定原型插入工程根树";
        public override string Description => "批量导入文件，为每个模型指定设备原型及 COJT 存放目录";

        public override void Execute(object cmdParams)
        {
            try
            {
                ResourceImporterDrop.Ensure();
                ResourceImporterDrop.ShowOffline(new ResourceImporterForm(new ResourceImportSession()));
            }
            catch (Exception error)
            {
                MessageBox.Show(error.GetBaseException().Message, "资源导入", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
