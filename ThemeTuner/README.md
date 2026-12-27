# ThemeTuner — 主题调整与插件信息

命令：`主题调整` 和「关于与更新」均位于 TxTools 类别。主题设置支持预设、自定义颜色、扁平样式及日志显示开关，选择按 Windows 用户保存，重启宿主后保持。

## 关于与更新

- [帮助文档](https://shuiyinmaster.github.io/) 在默认浏览器打开。
- 右上角赞助区显示微信收款码，左侧为“微信扫码赞助 / 感谢支持 TxTools”文案；底部不再保留“赞助（待开放）”按钮。
- 收款码取自原始收款图，截取白色二维码卡片及少量绿色边框后等比缩放并量化为 128 色调色板 PNG，Base64 直接写在 `AboutForm.cs` 的 `SponsorQrPngBase64` 常量里，不新增外部文件或嵌入资源项。解码失败时静默隐藏图片，不影响关于页其余内容。
- 清理缓存不按时间或固定白名单预过滤：点击后先扫描并打开选择框，列出全部项目（类别、项目、大小、修改时间、状态），由用户勾选后点「清理所选」再确认；正在使用的 PID 目录标注「使用中」但仍可选择。项目来源：
  - `%TEMP%\TxTools-STEP-|CGR-|COJT-|JT_CGR_|Jt3dxml-<Guid>` 转换暂存目录；
  - `%TEMP%\TxToolsCache` 下的缓存目录（`FootingPlanExport` 按运行逐项列出）；
  - `%TEMP%\TxTools`（`TxToolsTemp.RootPath`，可由 `TXTOOLS_TEMP_ROOT` 覆盖）下各插件目录的每个子项；按 PID 分目录的容器（如 `Agent\WebView\<PID>`、`Agent\DshPet\<PID>`、`ToolsHub\WebView\<PID>`）逐进程列出；
  - `%TEMP%\TxAgentDesktopPet\<会话>` 桌宠会话目录；
  - `%LOCALAPPDATA%\TxTools\WebView2\<插件>` 与 `ResourceLibrary\WebView2` 整个 WebView2 配置（含登录、收藏与站点数据，名称中注明）；`RestorePoints`、`Logs`、`CodeBackups`、`Cgr` 以及 `%TEMP%\TxCgr`、`~\.txcgr` 也作为独立项目列出，`Cgr` 类注明可能被 CATIA 引用。
- 不列为项目：各插件设置文件（`settings.json`、`preferences.json`、`libraries.json`、`drop.log` 等）、Roaming 目录下的 API 笔记与索引，以及仓库/开发临时文件。
- 删除前递归校验重解析点（含链接或无法访问则跳过并计入失败），删除失败（被占用、无权限）不会中断其余项目；结果对话框显示清理项数、释放大小与跳过原因。

- 项目：<https://github.com/ShuiYinMaster/PDPS_TxTools>
- 发行版：<https://github.com/ShuiYinMaster/PDPS_TxTools/releases>
- 问题反馈：<https://github.com/ShuiYinMaster/PDPS_TxTools/issues>
- 更新检查仅由按钮触发，访问 GitHub 公开 `releases/latest` 接口；不在启动时联网、弹窗、下载或安装。
- 查询超时为 12 秒，窗口关闭取消请求，响应体上限 2 MiB。网络异常、无稳定版及限流在页面内显示。
- 本机版本使用 `AssemblyInformationalVersion`。没有正式版本元数据时显示本地构建及程序集版本，仅显示最新稳定版，不宣称当前构建需要升级。
- 比较支持 `v3.0.1`、`TxTools_3.0.0` 等稳定版本标签；未识别的标签及开发版本不参与自动比较。
- 复制诊断信息只包含插件版本、CLR 版本、系统版本、进程位数及项目地址，不包含日志、场景、路径、用户名或凭据。

## 第三方组件

界面提供项目来源、用途和许可类型，并内嵌项目许可、宿主声明、EarCut、JTReader、dsh-pet、Lobe Icons、NuGet 包及 Electron 可用的原文。许可证可以离线查看。Chromium 等运行时的完整第三方声明随运行时目录分发。

开源引用包括 Newtonsoft.Json、Open XML SDK、ONNX Runtime、JTReader、EarCut、dsh-pet、Lobe Icons、SharpCompress、Electron 及配套 .NET 库。JTReader 和 dsh-pet 含本地修改。品牌图标的商标权归相应权利人。

STEP 导入使用 Open CASCADE 7.9.2（LGPL 2.1 加 OCCT 附加例外）。地脚图转换器使用 ezdxf、NumPy、CPython，并通过 PyInstaller 打包。随附 Python 支持库，以及 OCCT 的 oneTBB、FreeType、FreeImage、FFmpeg、jemalloc、OpenVR 也列入鸣谢。随附组件不一定在每条转换路径中使用。对应版权、许可及例外原文保存在 `Licenses/Runtime`，构建时嵌入 DLL 供离线阅读。

WebView2、Process Simulate SDK、CATIA COM 和 C1 控件使用各自专有许可，不适用本项目 MIT 许可。来源和用途清单位于 `AboutForm.cs`；更新请求和版本处理位于 `ReleaseChecker.cs`。

## 许可证文件

`Licenses/` 存放可离线查看的许可原文，构建时嵌入 DLL：

| 位置 | 覆盖内容 |
| --- | --- |
| `Licenses/OpenXml.txt` | Open XML SDK |
| `Licenses/Runtime/` | 随转换器分发的运行时：CPython、PyInstaller、NumPy、lxml、pywin32、pyparsing、packaging、psutil、PyYAML、ezdxf、fonttools、MarkupSafe、typing_extensions、Open CASCADE 7.9.2、oneTBB、FreeType、FreeImage、FFmpeg、jemalloc、OpenVR |

新增或升级随附组件时同步更新对应文本，否则「关于」页展示的离线许可会与发行包不一致。

## 文件

| 文件 | 职责 |
| --- | --- |
| `ThemeTunerCmd.cs` | 命令注册与窗体启动 |
| `ThemeTunerForm.cs` | 主题设置（预设、自定义色、扁平样式、日志开关） |
| `AboutForm.cs` | 关于页、第三方组件清单、诊断信息复制 |
| `ConversionCache.cs` | 扫描各插件临时/缓存项目并按用户选择清理（含重解析点校验与计量） |
| `CacheCleanupDialog.cs` | 清理缓存选择框：勾选列表、排序、已选统计与确认 |
| `ReleaseChecker.cs` | GitHub `releases/latest` 查询与版本比较 |
