using System;
using System.Windows.Forms;
using Tecnomatix.Engineering;

namespace TxTools.ResourceLibrary
{
    public sealed class ResourceLibraryCommand : TxButtonCommand
    {
        private static ResourceLibraryForm _window;
        public override string Bitmap => "image.Small.ResourceLibrary.bmp";
        public override string LargeBitmap => "image.ResourceLibrary.png";
        public override string Name => "资源库";
        public override string Category => "TxTools";
        public override string Tooltip => "浏览资源、筛选焊钳并导入当前项目库";
        public override string Description => "浏览项目、个人、共享与供应商模型，预览三维模型并选择项目库目录。";

        public override void Execute(object cmdParams)
        {
            try
            {
                if (_window == null || _window.IsDisposed)
                {
                    _window = new ResourceLibraryForm();
                    _window.FormClosed += (s, e) => _window = null;
                }
                if (!_window.Visible) _window.Show();
                if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
                _window.Activate();
            }
            catch (Exception ex) { MessageBox.Show(ex.GetBaseException().Message, Name); }
        }
    }
}
