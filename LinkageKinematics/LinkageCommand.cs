using Tecnomatix.Engineering;

namespace TxTools.LinkageKinematics
{
    public sealed class LinkageCommand : TxButtonCommand
    {
        public override string Bitmap => "image.Small.LinkageKinematics.bmp";
        public override string LargeBitmap => "image.LinkageKinematics.png";
        public override string Name => ".快速创建 / 连杆运动学";
        public override string Category => "TxTools";
        public override string Description => "根据 PS 场景中的零位节点和杆件几何创建平面连杆机构";

        public override void Execute(object param) => LinkageForm.Open();
    }
}
