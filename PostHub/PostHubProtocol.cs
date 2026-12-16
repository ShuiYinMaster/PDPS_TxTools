using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TxTools.PostHub
{
    /// <summary>
    /// PostHub 网页与 Process Simulate 宿主之间的握手信令。
    /// 页面下载时会读取 sessionStorage 里的 date / clientToken 判断是否运行在 PDPS 内，
    /// 这里按 PDPS Robot Library 的同一算法生成，使内置 WebView2 被视为合法宿主。
    /// </summary>
    internal static class PostHubProtocol
    {
        internal const string RobotsUrl = "https://posthub.sws.siemens.com/#/robots?env=TX";

        /// <summary>
        /// 登录回跳后浏览器会停在站点根路径并丢掉 #/robots 片段，导致单页应用没有路由可渲染。
        /// 这里显式回到 index.html 的机器人路由。
        /// </summary>
        internal const string RobotsEntryUrl = "https://posthub.sws.siemens.com/index.html#/robots?env=TX";

        private const string TokenKey = "sckkjdgiwei";

        internal static string BuildTokenScript(DateTime utcNow)
        {
            string date = utcNow.ToString("o", CultureInfo.InvariantCulture);
            double totalMilliseconds = Math.Floor(
                (utcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
            string ms = totalMilliseconds.ToString(CultureInfo.InvariantCulture);
            if (ms.Length < 13) ms = ms.PadLeft(13, '0');

            string message = string.Format(CultureInfo.InvariantCulture,
                "process_simulation{0}robot_download{1}", ms.Substring(0, 6), ms.Substring(6, 7));

            string token;
            using (var hmac = new HMACMD5(Encoding.UTF8.GetBytes(TokenKey)))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
                token = BitConverter.ToString(hash).Replace("-", string.Empty);
            }

            return "window.sessionStorage.setItem(\"date\", \"" + date + "\");"
                 + "window.sessionStorage.setItem(\"clientToken\", \"" + token + "\");";
        }
    }
}
