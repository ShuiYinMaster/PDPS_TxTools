# PostHub 机器人库

在 Process Simulate 内用 WebView2 打开 [Siemens PostHub 机器人库](https://posthub.sws.siemens.com/#/robots?env=TX)，登录后选择机器人下载；下载完成的压缩包会自动解压为 COJT 并插入当前工程。

## 使用

1. 打开工程，在 TxTools 功能区点击「机器人库」。
2. 首次使用在页面中登录 Siemens 账号，登录状态保存在 `%LOCALAPPDATA%\TxTools\WebView2\PostHub`。
3. 在机器人页面点击下载。页面顶部状态栏会显示下载、解压和插入结果，无需另存为。
4. 插入的机器人出现在场景根节点下；可正常 `Ctrl+Z` 撤销。

## 页面校验与下载处理

PostHub 下载时会检查当前页面是否运行在 PDPS 宿主内。插件按 PDPS `Robot Library` 的相同方式处理：

- 默认地址包含 `env=TX`，使用与 PDPS 相同的 WebView2 内核访问。
- 每次页面导航完成后，用当前 UTC 时间生成 `date` 与 `clientToken`，写入页面 `sessionStorage`；窗口重新激活且令牌超过 15 秒时刷新。
- 页面登录前脚本通过 `chrome.webview.postMessage` 请求 `handoffId` 时回复空对象，让页面直接进入正常登录，不必等待 5 秒超时。
- 拦截 `DownloadStarting`，隐藏默认下载界面并保存到临时目录；下载完成后自动解压到 `SystemRootDirectory\Robots\<名称>.cojt`。
- 兼容包内自带 `.cojt` 目录和平铺文件两种压缩包结构；随后写入机器人原型数据，并调用现有组件插入流程 `ComponentIO.InsertCojt` 插入当前工程。

## 文件

| 文件 | 职责 |
| --- | --- |
| `PostHubCommand.cs` | 「机器人库」Ribbon 命令 |
| `PostHubForm.cs` | WebView2 窗口、令牌注入、下载拦截与状态提示 |
| `PostHubProtocol.cs` | `date` / `clientToken` 生成脚本 |
| `PostHubPackage.cs` | 下载包解压与 COJT 目录定位 |
| `PostHubInserter.cs` | 机器人原型数据写入与组件插入 |
