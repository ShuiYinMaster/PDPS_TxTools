using System;
using System.ComponentModel;
using System.IO;
using System.Text;

namespace TxTools.ResourceImporter
{
    internal static class ResourceImportDiagnostics
    {
        private static readonly Encoding SystemEncoding = Encoding.GetEncoding(Encoding.Default.CodePage,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        internal static bool IsPathLengthError(Exception error) => PathLengthError(error) != null;

        private static Exception PathLengthError(Exception error)
        {
            for (var cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause is PathTooLongException || cause.HResult == unchecked((int)0x800700CE) ||
                    cause is Win32Exception native && native.NativeErrorCode == 206)
                    return cause;
            }
            return null;
        }

        internal static string Describe(string operation, Exception error, params (string Label, string Path)[] paths)
        {
            var lengthError = PathLengthError(error);
            var cause = lengthError ?? error.GetBaseException();
            string code = cause is Win32Exception native ? "Win32 " + native.NativeErrorCode : "HRESULT 0x" + cause.HResult.ToString("X8");
            var message = new StringBuilder(operation).Append("失败");
            if (lengthError != null) message.Append("，路径过长");
            message.Append("（").Append(code).Append("）").AppendLine().Append(error.Message);
            if (!string.IsNullOrEmpty(cause.Message) && !error.Message.Contains(cause.Message))
                message.AppendLine().Append(cause.Message);
            foreach (var path in paths)
            {
                if (string.IsNullOrEmpty(path.Path)) continue;
                message.AppendLine().Append(path.Label).Append("（").Append(path.Path.Length).Append(" 个字符，系统代码页 ")
                    .Append(SystemEncoding.CodePage);
                int bytes;
                try { bytes = SystemEncoding.GetByteCount(path.Path); }
                catch (EncoderFallbackException) { bytes = -1; }
                if (bytes >= 0) message.Append(" 下 ").Append(bytes).Append(" 字节");
                else message.Append(" 无法完整编码");
                message.Append("） ").Append(path.Path);
            }
            if (lengthError != null) message.AppendLine().Append("请选择更短的系统库子目录，或缩短源文件名后重试。");
            return message.ToString();
        }
    }
}
