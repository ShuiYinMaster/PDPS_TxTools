using System;
using System.IO;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Utilities;
using TxTools.CrossEnvIO;

namespace TxTools.PostHub
{
    /// <summary>
    /// 把解压好的机器人 COJT 接入 TxTools 现有的组件插入流程。
    /// 先写入机器人原型数据，再调用 ComponentIO.InsertCojt：内部包含中文路径兼容、
    /// 无原型插入失败后的库原型重试以及库引用核验。
    /// </summary>
    internal static class PostHubInserter
    {
        internal static ITxObject Insert(PostHubPackage package, out string warning)
        {
            warning = null;
            if (package == null) throw new ArgumentNullException("package");
            if (string.IsNullOrWhiteSpace(package.CojtPath) || !Directory.Exists(package.CojtPath))
                throw new DirectoryNotFoundException("机器人 COJT 目录不存在：" + package.CojtPath);

            TxDocument document = TxApplication.ActiveDocument;
            if (document == null)
                throw new InvalidOperationException("当前没有打开的工程，无法插入机器人。请先打开或新建工程。");
            if (document.PhysicalRoot == null)
                throw new InvalidOperationException("当前工程没有 PhysicalRoot，无法插入机器人。");

            string prototypeWarning = null;
            try
            {
                WriteRobotPrototype(package.CojtPath);
            }
            catch (Exception ex)
            {
                prototypeWarning = ex.Message;
            }

            string libraryDir = Path.Combine(TxApplication.SystemRootDirectory, "Robots");
            string resultSummary;
            ITxObject inserted = null;
            bool ok;
            try
            {
                ok = ComponentIO.InsertCojt(
                    package.CojtPath, package.JtName, null, libraryDir,
                    0, 0, 0, null, out resultSummary, out inserted);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "插入组件失败：" + ex.Message + FormatWarning(prototypeWarning), ex);
            }

            if (!ok && inserted == null)
            {
                string detail = string.IsNullOrWhiteSpace(resultSummary)
                    ? "InsertComponent 未返回组件。"
                    : resultSummary.Trim();
                throw new InvalidOperationException(
                    "插入组件失败：" + detail + FormatWarning(prototypeWarning));
            }

            if (!ok)
                warning = "组件已插入，但库引用核验提示：" + (resultSummary ?? string.Empty).Trim();
            else if (!string.IsNullOrWhiteSpace(prototypeWarning))
                warning = "原型数据提示：" + prototypeWarning;
            return inserted;
        }

        private static string FormatWarning(string warning)
        {
            return string.IsNullOrWhiteSpace(warning) ? string.Empty : "\n原型数据提示：" + warning;
        }

        private static void WriteRobotPrototype(string cojtPath)
        {
            var manager = new TxTunePmDocumentManager();
            var prototype = manager.CreatePrototypeData("Robot", 0.0);
            if (prototype != null)
                manager.SavePrototypeDataToDocument(cojtPath, prototype);
        }
    }
}
