# PostHub 浏览器

在 Process Simulate 的 TxTools 功能区打开「PostHub 浏览器」。默认主页为 [PostHub 机床包](https://posthub.sws.siemens.com/#/kits)，工具栏右侧的「机器人库」进入 [PostHub 机器人库](https://posthub.sws.siemens.com/#/robots?env=TX)。

## 使用

1. 打开工程，进入机器人库，按西门子页面提示登录。
2. 选择模型并下载。顶部显示下载进度，服务器未提供总大小时只显示已接收的数据量。
3. 插件检查 ZIP，自动解压到 `SystemRootDirectory\Robots\<名称>.cojt` 并插入当前工程。可用 Ctrl+Z 撤销插入。若有效压缩包解压或插入失败，提示栏会显示保留位置。
4. 如收到网页或错误信息，点击提示栏的「刷新页面」，按站点提示确认登录状态和下载权限后重试。

工具栏支持后退、前进、刷新、主页和地址栏搜索。其他站点和普通文件使用浏览器默认下载流程。关闭按钮隐藏窗口，再次打开会恢复页面。登录数据保存在 `%LOCALAPPDATA%\TxTools\WebView2\PostHub`。

## 实现

- `Browser.html` 直接编写导航、书签、进度和提示界面，作为资源嵌入插件。远程站点在独立的顶层 WebView2 中打开，只有本地工具栏能向宿主发送导航命令。
- `PostHubForm.cs` 保留网页原始请求、站点登录和重定向流程。仅在机器人库页面收到来自 PostHub 的 Blob 或 `/file` ZIP 下载时，通过 `DownloadStarting` 指定临时保存位置。插件不复制 Cookie、不重发下载请求。
- `DownloadObserver.js` 只为机器人库同源 `GET /file` 请求中带有 `Type-Name: robotInfo` 和 ZIP 文件名的请求显示网络进度。列表翻页和缩略图请求不触发提示。未提供文件名的下载仍由 WebView2 在保存阶段识别。
- `PostHubProtocol.cs` 管理站点地址、路由、宿主握手与下载来源判断。登录回跳到不带参数和路由的空入口时恢复上次路由。
- `PostHubPackage.cs` 在解压前检查文件内容和 ZIP 目录，兼容自带 `.cojt` 目录和平铺文件的模型包。`PostHubInserter.cs` 写入原型并通过 `ComponentIO.InsertCojt` 插入工程。
