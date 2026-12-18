# 小工具集合

独立于 TxAgent 聊天页的离线工具窗口，标题为 **小工具集合**。当前承载配方页面：
选择场景对象、填写参数后直接执行已固化的 C# / Python 配方，不需要模型或对话上下文。

## 入口与窗口

- Ribbon 命令：`TxTools.ToolsHub.ToolsHubCommand`（命令显示名“小工具集合”）。
- 宿主：注册 `ToolsHubDockViewer` 后使用 PS 内置可停靠 Viewer（拖拽停靠、自动隐藏），
  未注册时回退为独立窗口 `ToolsHubForm`。注册信息与验收步骤见
  [停靠 Viewer 部署说明](deployment/DockingViewer.md)。
- 桌宠快捷配方窗口的“配方管理”按钮与桌宠菜单的“配方管理”均打开本窗口。

## 功能

配方页面由 `UI/tools-hub.html` 挂载 `recipe-sidebar.js` 的 standalone 模式，支持：

- 已固化配方列表、置顶与最近使用排序、搜索、参数记忆与恢复默认值；
- 对象参数从当前 PS 选择或按场景类型/名称筛选，支持 `objectFilter`；
- 多个执行按钮（`actions`）与执行结果预览/原文切换、复制；
- 配方导入、导出（Markdown）、删除确认；
- 页内文档弹层查看配方原文与待固化片段说明，不再把文档写入聊天区；
- 待固化片段“整理为配方”会打开 Agent 对话并预填整理指令（参数语义需要模型判断）。

## 源码

| 文件 | 用途 |
|---|---|
| `ToolsHubCommand.cs` | Ribbon 命令、Viewer 注册检测、独立窗口回退、`Open()` 入口 |
| `UI/ToolsHubForm.cs` | `ToolsHubControl`（WebView2 与 `recipe.*` 消息桥）、`ToolsHubForm`、`ToolsHubDockViewer` |
| `UI/tools-hub.html` | 独立页面骨架、Markdown 渲染与文档弹层 |
| `UI/recipe-sidebar.js` / `recipe-sidebar.css` | 配方工具界面逻辑与样式（从 Agent 侧栏抽离） |

配方数据与执行核心仍在 `Agent/Core/RecipeStore.cs`、`RecipeRunner.cs`、`RecipeUiActions.cs`，
桌宠快捷配方窗口 `Agent/UI/RecipeQuickForm.cs` 共用同一执行锁与校验逻辑。
