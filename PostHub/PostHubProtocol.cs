using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TxTools.PostHub
{
    /// <summary>
    /// PostHub 网页与 Process Simulate 宿主之间的握手信令与常用入口。
    /// 页面下载时会读取 sessionStorage 里的 date / clientToken 判断是否运行在 PDPS 内，
    /// 这里按 PDPS Robot Library 的同一算法生成，使内置 WebView2 被视为合法宿主。
    /// </summary>
    internal static class PostHubProtocol
    {
        internal const string PostHubOrigin = "https://posthub.sws.siemens.com";

        /// <summary>通用浏览器主页：PostHub 机床包列表。</summary>
        internal const string HomeUrl = "https://posthub.sws.siemens.com/#/kits";

        /// <summary>书签“机器人库”：带 env=TX 的机器人列表，下载的 COJT 自动插入当前工程。</summary>
        internal const string RobotsUrl = "https://posthub.sws.siemens.com/#/robots?env=TX";

        internal const string DefaultRoute = "#/kits";

        private const string EntryBaseUrl = "https://posthub.sws.siemens.com/index.html";
        private const string TokenKey = "sckkjdgiwei";

        internal static bool IsPostHubHost(Uri uri)
        {
            return uri != null
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && uri.IsDefaultPort
                && string.Equals(uri.Host, "posthub.sws.siemens.com", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsRobotLibrary(Uri uri)
        {
            return IsPostHubHost(uri) && (uri.Fragment.Equals("#/robots", StringComparison.OrdinalIgnoreCase)
                || uri.Fragment.StartsWith("#/robots?", StringComparison.OrdinalIgnoreCase)
                || uri.Fragment.StartsWith("#/robots/", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsModelDownload(Uri page, string source, string name)
        {
            if (!IsRobotLibrary(page) || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(name)
                || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;

            if (source.StartsWith("blob:" + PostHubOrigin + "/", StringComparison.OrdinalIgnoreCase))
                return true;
            return Uri.TryCreate(source, UriKind.Absolute, out Uri file)
                && IsPostHubHost(file) && file.AbsolutePath == "/file";
        }

        internal static bool HasRoute(Uri uri)
        {
            return uri != null
                && uri.Fragment != null
                && uri.Fragment.StartsWith("#/", StringComparison.Ordinal)
                && uri.Fragment.Length > 2;
        }

        /// <summary>
        /// 登录回跳后浏览器会停在站点根路径并丢掉 #/... 片段，单页应用没有路由可渲染。
        /// 统一回到 index.html 并补上之前停留的路由。
        /// </summary>
        internal static string EntryUrl(string route)
        {
            if (string.IsNullOrWhiteSpace(route)
                || !route.StartsWith("#/", StringComparison.Ordinal)
                || route.Length <= 2)
                route = DefaultRoute;
            if (route.StartsWith("#/robots", StringComparison.OrdinalIgnoreCase)
                && route.IndexOf("env=", StringComparison.OrdinalIgnoreCase) < 0)
            {
                route += (route.IndexOf('?') >= 0 ? "&" : "?") + "env=TX";
            }
            return EntryBaseUrl + route;
        }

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
