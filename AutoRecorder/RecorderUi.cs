// ============================================================================
// RecorderUi.cs  ——  操作录像插件的主题桥（唯一配色入口）
//
// 背景：AutoRecorder 早期自带一套蓝灰配色（0,113,130 / 35,81,116 / 244,247,250
// 等），与套件 FormUiKit.Theme 脱节，换主题时录像窗口仍是蓝色。
//
// 这里把录像插件用到的每个语义色映射到 FormUiKit / FormUiKit.Theme 的现有字段，
// 插件内不再出现硬编码色值：
//   · 视觉与 ExportGun / AutoPath / WeldSpotAllocator 等插件一致；
//   · ThemeTuner 切换预设（默认白 / 冷蓝 / 浅灰蓝 / 琥珀 / 草绿 / 马卡龙 / 扁平）
//     时，录像窗口随之变化；
//   · 全部用属性而非 readonly 字段 —— 运行时换主题后重绘能拿到新值。
// ============================================================================
using System.Drawing;
using TxTools.Common;

namespace TxTools.AutoRecorder
{
    internal static class RecorderUi
    {
        // ── 表面 ──────────────────────────────────────────────────────────
        public static Color Canvas { get { return FormUiKit.WinBg; } }          // 窗体 / 工作区底
        public static Color Surface { get { return FormUiKit.CardBack; } }      // 卡片 / 面板 / 列表底 / 普通按钮面
        /// <summary>工具条、状态栏、底栏：比卡片低一级的近白，只用极浅底色拉层次，不抢眼。</summary>
        public static Color SurfaceAlt { get { return FormUiKit.Theme.GridAlt; } }
        /// <summary>窄色带：步骤条与卡片缝隙，比 SurfaceAlt 再深一级，仅用于分隔。</summary>
        public static Color Band { get { return FormUiKit.Theme.GridHeader; } }
        public static Color InputBg { get { return FormUiKit.Theme.InputBg; } }
        public static Color ReadOnlyBg { get { return FormUiKit.Theme.ReadOnlyBg; } }

        // ── 线条 ──────────────────────────────────────────────────────────
        public static Color Border { get { return FormUiKit.CardBorder; } }     // 卡片外框
        public static Color BorderSoft { get { return FormUiKit.Theme.BtnBorder; } }  // 控件 / 按钮描边
        public static Color Divider { get { return FormUiKit.CardBorder; } }    // 分隔线 / 底边

        // ── 文字 ──────────────────────────────────────────────────────────
        public static Color Text { get { return FormUiKit.TitleFore; } }        // 正文
        public static Color TextDim { get { return FormUiKit.Theme.TextDim; } }       // 次级说明
        public static Color TextFaint { get { return FormUiKit.Theme.TextFaint; } }   // 最弱提示
        public static Color Heading { get { return FormUiKit.Theme.CardTitle; } }     // 标题 / 分区标题

        // ── 交互 ──────────────────────────────────────────────────────────
        /// <summary>选中 / 强调色（默认主题为黑，彩色主题取该主题主色）。</summary>
        public static Color Accent { get { return FormUiKit.Theme.CardTitle; } }
        /// <summary>选中行、时间轴底、工具条块等浅色填充。</summary>
        public static Color AccentSoft { get { return FormUiKit.Theme.GridHeader; } }
        /// <summary>统一悬停色（套件青色）。</summary>
        public static Color Hover { get { return FormUiKit.Theme.BtnHover; } }

        // ── 语义状态 ──────────────────────────────────────────────────────
        public static Color Ok { get { return FormUiKit.Theme.StatusOk; } }
        public static Color Warn { get { return FormUiKit.Theme.StatusWarn; } }
        public static Color Err { get { return FormUiKit.Theme.StatusErr; } }
        /// <summary>必填项缺失时的输入框底色（浅红系）。</summary>
        public static Color InvalidBg { get { return FormUiKit.Theme.RowFail; } }

        // ── 日志 ──────────────────────────────────────────────────────────
        public static Color LogBg { get { return FormUiKit.Theme.LogBg; } }
        public static Color LogText { get { return FormUiKit.Theme.LogText; } }
        public static Color LogOk { get { return FormUiKit.Theme.LogOk; } }
        public static Color LogErr { get { return FormUiKit.Theme.LogErr; } }
        public static Color LogWarn { get { return FormUiKit.Theme.LogWarn; } }
        public static Color LogInfo { get { return FormUiKit.Theme.LogInfo; } }
        public static Color LogDetail { get { return FormUiKit.Theme.LogDebug; } }

        // ── 表格 ──────────────────────────────────────────────────────────
        public static Color GridHeader { get { return FormUiKit.Theme.GridHeader; } }
        public static Color GridRow { get { return FormUiKit.Theme.GridRowEven; } }
        public static Color GridAlt { get { return FormUiKit.Theme.GridAlt; } }

        /// <summary>
        /// 按底色亮度选前景：浅底用主题正文色，深底用白字，
        /// 杜绝「深底黑字 / 浅底白字」不可读（与 FormUiKit 工厂的判断一致）。
        /// </summary>
        public static Color OnColor(Color back)
        {
            return back.GetBrightness() > 0.62f ? Text : Color.White;
        }

        /// <summary>
        /// 主按钮前景：浅色主色（如马卡龙的浅粉）用纯黑字保证对比，
        /// 深色主色（冷蓝 / 琥珀）用白字。
        /// </summary>
        public static Color OnPrimary(Color back)
        {
            return back.GetBrightness() > 0.62f ? FormUiKit.PrimaryFore : Color.White;
        }
    }
}
