# 小工具集合停靠 Viewer 部署说明

“小工具集合”与 TxAgent 采用同一套 PS 内置窗口机制：内容控件为
`TxTools.ToolsHub.UI.ToolsHubControl`，停靠宿主是
`TxTools.ToolsHub.UI.ToolsHubDockViewer`，独立窗口仍由
`TxTools.ToolsHub.UI.ToolsHubForm` 承载。三者编译在原来的 `TxTools.dll` 中，不增加运行时依赖。

## 目标机器上的注册

仅替换 DLL 不会注册新的 Viewer。需要按照目标机器 PS 2402 的自定义 Viewer 配置格式，
参照已有 `TxAgentDockViewer` 的配置结构新增以下信息：

| 配置含义 | 值 |
|---|---|
| Viewer 内部名称 | `ToolsHubDockViewer` |
| 程序集 | 已部署的 `TxTools.dll`，路径按目标配置中的程序集解析规则填写 |
| 命名空间 | `TxTools.ToolsHub.UI` |
| 控件类名 | `ToolsHubDockViewer` |
| 完整类型名 | `TxTools.ToolsHub.UI.ToolsHubDockViewer` |
| 实例模式 | 单实例，非 Open With |

`ToolsHubDockViewer.registration.json` 是上述注册信息的交付清单，**不是 PS 可直接导入的配置文件**。
应以目标 PS 自带示例、现有 `TxAgentDockViewer` 配置或 SDK 自定义 Viewer 文档为模板，
保留其配置结构，填写本表的值；如模板含 Viewer/ControlBar ID，分配未占用的唯一 ID，
不要复制内置面板或 TxAgent 已占用的 ID。默认停靠位置等配置也应遵循目标版本的模板。

部署 DLL 和注册配置后重启 PS。可在目标 PS 的进程内 C# 环境中检查：

```csharp
var manager = Tecnomatix.Engineering.TxApplication.ViewersManager;
bool registered = manager.IsViewer("ToolsHubDockViewer");
bool singleInstance = registered && manager.IsNonOpenWithViewer("ToolsHubDockViewer");
return "registered=" + registered + ", singleInstance=" + singleInstance;
```

两项都为 `true` 时，点击 **小工具集合** 命令会打开或显示 PS Viewer。
没有注册时，命令继续打开独立窗口；注册了错误的类或多实例类型会明确报错。
Ribbon 命令本身需照常通过 `eMPower\CommandReg.exe` 注册 `TxTools.ToolsHub.ToolsHubCommand`。

## 行为与验收

- PS 原生容器负责拖拽、停靠及浮动；自动隐藏由 `CanAutoHide` 声明支持，与 TxAgent 停靠面板一致。
- 收起自动隐藏面板不会结束页面或重建 WebView2；真正的 `Uninitialize`/Dispose 会取消事件订阅、
  停止 study 轮询并清理本进程 WebView2 缓存目录。
- 页面为整页配方工具（`tools-hub.html`），不再占用 Agent 聊天侧栏，也不创建 AI 会话。
- 原桌宠“配方管理”、快捷配方窗口“配方管理”按钮均改为打开本窗口。
- 目标机器需要验证：首次打开、拖拽到左右边缘、浮动、自动隐藏/展开、独立窗口回退，
  以及双 PS 实例下配方列表刷新和对象选取。

注册解析、拖拽停靠和 WebView2 宿主行为应在目标 PS 环境验收。

## 源码与回归

- `ToolsHub/UI/ToolsHubForm.cs`：共享内容控件、独立窗口和停靠 Viewer。
- `ToolsHub/UI/tools-hub.html`：独立页面；配方页面复用 `recipe-sidebar.css` / `recipe-sidebar.js`
  的 standalone 挂载模式，并提供页内文档弹层查看配方原文。
- `ToolsHub/ToolsHubCommand.cs`：独立 Ribbon 命令入口、已注册 Viewer 优先与独立窗口回退。
- `Agent/UI/RecipeQuickForm.cs`：桌宠快捷配方窗口；“整理为配方”会打开 Agent 并预填整理指令。

停靠回归位于独立测试目录，测试生成的代码及产物写入外部 build 目录。
