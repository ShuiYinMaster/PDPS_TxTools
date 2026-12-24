using System;
using System.Threading;
using TxTools.ExportByColor;

namespace TxTools.TxRender
{
    internal sealed partial class PsScene
    {
        private sealed class JtJob
        {
            internal string Source;
            internal JtThreeDXmlExport.DecodedAssembly Assembly;
            internal Exception Error;
            internal bool Canceled;
            internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }
    }
}
