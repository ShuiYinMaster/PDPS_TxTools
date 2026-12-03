using System;
using System.Threading;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    public class ExportByColorCmd : TxButtonCommand
    {
        public override string Bitmap => "image.Small.ExportByColor.bmp";
        public override string LargeBitmap => "image.ExportByColor.png";

        public override string Name { get { return ".直出3DXML / CGR / 网格"; } }
        public override string Category { get { return "TxTools"; } }
        public override string Tooltip { get { return "从所选 PS 资源导出 3DXML、CGR 或通用网格"; } }
        public override string Description { get { return "按 PS 场景或资源 JT 的层级导出 3DXML，支持面域和边线选择记录"; } }

        public override void Execute(object cmdParams)
        {
            try
            {
                // Created here on PS's command/UI thread. A plain context would
                // dispatch Post to the pool and violate the PS SDK boundary.
                SynchronizationContext psCtx = SynchronizationContext.Current;
                if (psCtx == null || psCtx.GetType().GetMethod("Post", new[] { typeof(SendOrPostCallback), typeof(object) }).DeclaringType == typeof(SynchronizationContext))
                    psCtx = new System.Windows.Forms.WindowsFormsSynchronizationContext();
                if (ExportByColorForm.Instance == null || ExportByColorForm.Instance.IsDisposed)
                {
                    ExportByColorForm.Instance = new ExportByColorForm(psCtx);
                    ExportByColorForm.Instance.FormClosed += (s, e) => ExportByColorForm.Instance = null;
                }
                ExportByColorForm.Instance.Show();
                ExportByColorForm.Instance.Activate();
            }
            catch (Exception ex)
            {
                System.Windows.Forms.MessageBox.Show(ex.ToString(), "启动失败");
            }
        }
    }
}
