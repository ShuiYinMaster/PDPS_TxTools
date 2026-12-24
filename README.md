# TxTools — Tecnomatix Process Simulate / PDPS 工程插件集

[English](README.en.md) · [下载离线安装包](https://github.com/ShuiYinMaster/PDPS_TxTools/releases/latest) · [安装与注册](#三快速安装与注册) · [插件目录](#插件目录) · [使用流程](#五典型使用流程示例) · [更新日志](#十三更新日志)

![TxTools：机器人焊接仿真与离线编程工具集，机器人图形为示意](docs/assets/tx-tools-banner.svg)

面向 **Siemens Tecnomatix Process Simulate（PDPS）** 的 C# 插件集合，把焊接路径规划、机器人检查、焊点编辑、几何建模和 CATIA / Excel 交付串成日常工程流程；也可通过 **TxAgent、可复用配方与 MCP** 查询和操作场景。

**C# plugins for Siemens Tecnomatix Process Simulate (PDPS)** — robotic welding, offline programming, weld path planning, reachability checks, CATIA / Excel export, AI recipes and MCP integration.

**Process Simulate 2402** · **.NET Framework 4.8 / x64** · **[MIT](LICENSE)**

## 常用任务 / Common workflows

| 我想完成什么 | 从这里开始 |
|---|---|
| 为焊接操作生成进出枪点和过渡路径 | [AutoPath](AutoPath/README.md)：准备干涉集，按操作生成 Via，查看失败段与警告 |
| 检查机器人焊点可达性和轴余量 | [RobotReachabilityChecker](RobotReachabilityChecker/README.md)：可达性、限位、静态干涉检查 |
| 更新、分配、镜像或分组焊点 | [WeldSpotAllocator](WeldSpotAllocator/README.md) · [WeldSpotGrouper](WeldSpotGrouper/README.md) · [WeldPointMatrix](WeldPointMatrix/README.md) |
| 从 CATIA 或文件取点并创建焊点 | [WeldPointImporter](WeldPointImporter/README.md) |
| 浏览项目资源、筛选焊钳、预览模型及跨库导入 | [ResourceLibrary](ResourceLibrary/README.md) |
| 在 PS 离线工程中批量导入 CAD 资源 | [ResourceImporter](ResourceImporter/README.md) |
| 向 Process Designer on eMServer 导入零件、资源或 MFG 焊点 | [Process Designer 导入插件](ProcessDesigner/README.md) |
| 在视口绘制线槽、水管或围栏 | [LineToSolid](LineToSolid/README.md) · [AutoFance](AutoFance/README.md) |
| 导出焊枪、3DXML 装配、CGR 几何或评审资料 | [ExportGun](ExportGun/README.md) · [ExportByColor](ExportByColor/README.md) · [WeldAnnotator](WeldAnnotator/README.md) |
| 按指定标高导出 DXF 地脚图 | [FootingPlanExport](FootingPlanExport/README.md) |
| 迁移工程结构、组件和焊点 | [CrossEnvIO](CrossEnvIO/README.md) · [CatiaPartTree](CatiaPartTree/README.md) |
| 批量录制仿真并编排镜头 | [AutoRecorder](AutoRecorder/README.md) |
| 用 AI 查询场景，把重复操作保存为配方 | [TxAgent](Agent/README.md)：只读查询 → 核对变更 → 保存配方 → 界面复用 |
| 离线执行已保存的小工具与配方 | [小工具集合](ToolsHub/README.md)：独立窗口 / PS 可停靠面板，选对象、填参数直接运行 |
| 让外部 MCP 客户端调用 PS 工具 | [McpBridge](McpBridge/README.md)：stdio 桥接到指定 PDPS 实例 |

## 一、项目概述

![TxTools 功能地图：机器人与路径、焊点与工艺、几何与布局、跨环境与交付、AI 与工程配方、运行与界面](docs/assets/feature-map.svg)

TxTools 基于 `Tecnomatix.Engineering` SDK。单项工具可以直接使用；TxAgent 和配方适合组合查询、批量操作与交付步骤。所有功能的前置条件、参数和限制都在对应模块 README 中。

| 能力 | 对工程使用的意义 |
|---|---|
| 工具与日志 | 围绕当前对象、操作和机器人执行，保留可核对的结果与失败明细 |
| 统一拾取 | 已接入的窗口支持 Esc 退出拾取并保留选择，便于继续填写参数 |
| 配方复用 | 将验证过的 C# / Python 步骤保存成带参数、执行按钮的 Markdown 配方 |
| 场景撤销 | 支持撤销的写入按批次分组；失败不等于自动恢复，详见 [撤销与恢复](docs/undo-safety.md) |
| 主线程封送 | TxAgent 的 PS SDK 调用经 `PsContext` / `PsAgentHost` 回到宿主 UI 主线程 |

## 二、环境与依赖

| 项目 | 要求或说明 |
|---|---|
| 宿主 | Windows 上的 Process Simulate **2402**；eMServer 导入命令适用于 Process Designer **2402** |
| 主插件 | .NET Framework **4.8**，实际输出为 **x64** DLL |
| 开发工具 | 支持 .NET Framework 4.8 的 Visual Studio / MSBuild；可打开 `TxTools.csproj`，支持 `.slnx` 的版本也可打开 `TxTools.slnx` |
| C# | 主项目 `LangVersion=8.0`；PS 脚本和运行时代码片段保持 **C# 7.3** 兼容 |
| SDK 与包 | 本机 PS SDK、`packages.config` 的 NuGet 依赖；SDK DLL 不随仓库分发 |
| CATIA 功能 | 本机 CATIA V5 与对应 COM 类型库；不使用相关功能时不需要启动 CATIA |
| WebView2 Runtime | 资源库、TxAgent、连杆运动学、机器人竞技场、TxRender 和 PostHub 浏览器的 HTML 界面需要此运行时 |
| TxAgent | 在线模型需配置端点和 Key，本机模型可使用 Ollama，`run_python` 需可用 Python 环境 |
| JT 解码器 | 第三方 DLL 需另行准备，见 [ExportByColor 构建依赖](ExportByColor/README.md#jt-解码器构建依赖) |

## 三、快速安装与注册

### 离线安装包

1. 从 [GitHub Releases](https://github.com/ShuiYinMaster/PDPS_TxTools/releases/latest) 下载 `TxToolsInstaller.zip`。发行页同时提供 SHA-256 校验文件。
2. 完整解压并保留 `TxToolsInstaller.exe` 同目录下的 `offline` 文件夹。
3. 关闭目标 Tecnomatix 应用，运行 `TxToolsInstaller.exe`，选择安装目录并执行部署。

各发行版包含的命令与修复见对应发行说明。Process Designer 的 eMServer 环境和手动注册步骤见 [导入插件说明](ProcessDesigner/README.md#注册)。

### 源码构建与手动注册

```mermaid
flowchart LR
    A[取得源码] --> B[配置 SDK 与依赖]
    B --> C[Release 构建]
    C --> D[部署并注册命令]
    D --> E[在 PS 添加工具栏]
```

1. 克隆仓库，打开解决方案或主项目，并还原 `packages.config` 中的 NuGet 依赖。

   ```powershell
   git clone https://github.com/ShuiYinMaster/PDPS_TxTools.git
   cd PDPS_TxTools
   ```

2. 将 `ProcessSimulateDllDir` 配置为本机 PS 的 `eMPower` SDK 目录，检查 CATIA COM 引用及 JT 解码器依赖。
3. 使用 `Release / AnyCPU` 构建。**AnyCPU 是配置名称，主插件实际目标为 x64。** 默认输出到仓库外的 `TxTools.Local/build/bin/TxTools/<Configuration>/`。

   在 VS Developer PowerShell 中运行下面的命令。构建脚本需要 `rtk`，请将 `$psSdk` 改为本机 SDK 路径。

   ```powershell
   $psSdk = 'G:\Program Files\Tecnomatix_2402\eMPower'
   rtk proxy powershell -NoProfile -ExecutionPolicy Bypass -File tools/Build.ps1 -Configuration Release -SdkDirectory $psSdk
   ```

4. 将主 DLL、依赖及资源部署到 `<Tecnomatix 安装目录>\eMPower\DotNetCommands\TxTools\`。保留构建生成的相对目录结构。
5. 运行 `eMPower\CommandReg.exe`，Assembly 选择 `TxTools.dll`，勾选需要的 `TxButtonCommand` 类和 **Process Simulate** 产品，选择或创建注册 XML，然后点击 **Register**。
6. 启动或重启 PS，通过 **Customize** 把已注册命令加入工具栏。

卸载命令时，在 CommandReg 中选择同一注册 XML，点击 **Unregister**。构建参数和独立测试入口见 [构建与目录布局](docs/build.md)。

## 四、主要插件与功能简介

### 小工具集合：把重复工程操作变成可复用配方

- **独立窗口**：Ribbon 命令“小工具集合”（`ToolsHubCommand`）；注册 `ToolsHubDockViewer` 后作为 PS 内置可停靠窗口使用，支持停靠、浮动与自动隐藏。
- **配方页面**：选择对象、按场景类型与名称筛选，填写参数，然后使用对应执行按钮；支持导入导出、页内查看配方文档与待固化片段整理。
- **快捷配方**：桌宠入口提供搜索、收藏与最近使用；“配方管理”打开小工具集合窗口。

### TxAgent：场景查询、代码执行与工具协作

- **AI 与代码**：支持 DeepSeek、Kimi、千问、OpenAI、Ollama 和自定义兼容端点；提供场景查询、代码片段、知识库、工作区和多实例工具。
- **配方来源**：通过对话和 `save_recipe` 生成或整理配方，配方执行与存储由小工具集合和快捷窗口共用。

详见 [小工具集合说明](ToolsHub/README.md) 与 [TxAgent 使用与开发说明](Agent/README.md)。

### 插件目录

| 类别 | 模块 | 工程用途 |
|---|---|---|
| 仿真与检查 | [TxRender](TxRender/README.md) | 多资源三维检视与渲染：实时干涉与间隙检查、连续检查与接触报告、三角面拾取、布光照片与动画输出 |
| 机器人与路径 | [AutoPath](AutoPath/README.md) | 进出枪点、Via、碰撞校验与可选焊点顺序优化 |
| 机器人与路径 | [RobotReachabilityChecker](RobotReachabilityChecker/README.md) | 可达性、关节限位余量、TCP 余量与静态干涉检查 |
| 机器人与路径 | [RobotBaseChecker](RobotBaseChecker/README.md) | BASE0 检查与批量同步 |
| 机器人与路径 | [WeldGunDefiner](WeldGunDefiner/README.md) | X 枪运动学、TCPF、姿态与焊钳定义 |
| 机器人与路径 | [LinkageKinematics](LinkageKinematics/README.md) | 自由搭建平面连杆、绑定 PS 零位坐标与几何、生成关节和从动公式 |
| 机器人与路径 | [离线连杆工作台](Linkage%20kinematics/README.md) | 单文件 HTML，搭建机构、检查关节关系并生成公式 |
| 机器人与路径 | [PostHub](PostHub/README.md) | 内置通用 WebView2 浏览器，默认打开 PostHub 机床包，书签页包含机器人库并自动插入下载的 COJT |
| 焊点与工艺 | [WeldSpotAllocator](WeldSpotAllocator/README.md) | 焊点更新、分配、参数复制与镜像 |
| 焊点与工艺 | [WeldSpotGrouper](WeldSpotGrouper/README.md) | 焊点分序：按零件层级或实例组合预览工序并分配焊点 |
| 焊点与工艺 | [WeldPointMatrix](WeldPointMatrix/README.md) | 多操作点位矩阵、新增与移动点位 |
| 焊点与工艺 | [WeldPointImporter](WeldPointImporter/README.md) | CATIA 与文件取点、坐标预览、重复点筛查、按世界坐标批量创建 |
| 焊点与工艺 | [WeldAnnotator](WeldAnnotator/README.md) | PS 视口截图、焊点标注与 Excel 评审资料 |
| 几何与布局 | [LineToSolid](LineToSolid/README.md) | 在视口绘制路径或拾取曲线，预览并生成线槽和水管 |
| 几何与布局 | [AutoFance](AutoFance/README.md) | 从视口绘制、场景基线或 DXF 生成围栏，支持编辑已有网片、立柱和安全门 |
| 几何与布局 | [DeviceZAligner](DeviceZAligner/README.md) | 设备 Z 向落地对齐；最低点算法需实机核验 |
| 跨环境与交付 | [ExportGun](ExportGun/README.md) | 焊枪、焊点坐标与 CATIA / Excel 导出 |
| 跨环境与交付 | [ExportByColor](ExportByColor/README.md) | 直出 CATIA 3DXML 装配，或按颜色导出 CGR 和网格 |
| 跨环境与交付 | [FootingPlanExport](FootingPlanExport/README.md) | 按世界 Z 标高提取场景截面并导出 DXF |
| 跨环境与交付 | [CrossEnvIO](CrossEnvIO/README.md) | 结构、组件、焊点与数学数据的导出和重建 |
| 跨环境与交付 | [CatiaPartTree](CatiaPartTree/README.md) | 零件导入：从 CATIA 或 PS 结构双树预览、建树并归类 |
| 跨环境与交付 | [ResourceLibrary](ResourceLibrary/README.md) | 项目库、个人库、共享库、菲斯特焊钳选型、多格式三维预览及资源入库 |
| 跨环境与交付 | [ResourceImporter](ResourceImporter/README.md) | 在 PS 离线工程中批量导入 JT、STEP、3DXML 等资源，生成 COJT 并插入实例 |
| 跨环境与交付 | [ProcessDesigner](ProcessDesigner/README.md) | 向 eMServer 工程导入零件、资源和 MFG 焊点 |
| AI 与配方 | [TxAgent](Agent/README.md) | 进程内 AI、场景工具、C# / Python 配方与多实例协作 |
| AI 与配方 | [小工具集合](ToolsHub/README.md) | 独立配方页面与离线小工具：可停靠内置窗口、对象选取、参数执行 |
| AI 与配方 | [McpBridge](McpBridge/README.md) | 外部 MCP 客户端与目标 PDPS 实例之间的 stdio 桥 |
| 运行与界面 | [AutoRecorder](AutoRecorder/README.md) | 批量仿真录像、镜头时间轴、整段预演和镜头预设 |
| 运行与界面 | [LibPathSync](LibPathSync/README.md) | PS 库目录配置同步 |
| 运行与界面 | [SelectButton](SelectButton/README.md) | 快捷选点与资源目录导航 |
| 运行与界面 | [ThemeTuner](ThemeTuner/README.md) | 统一主题配色 |
| 演示 | [SnakeGame](SnakeGame/README.md) | 场景贪吃蛇演示 |
| 演示 | [MechArena](MechArena/README.md) | 在 PS 主视口进行第一人称机器人对战或产线漫游 |

## 五、典型使用流程（示例）

```mermaid
flowchart LR
    A[准备工程与对象] --> B[拾取并填写参数]
    B --> C[执行工具或配方]
    C --> D[查看日志与异常项]
    D --> E[复核场景或导出交付]
```

| 场景 | 操作顺序 | 复核重点 |
|---|---|---|
| 焊接路径 | 准备干涉集 → 加入已绑定机器人的焊接操作 → 规划 → 检查日志与 Via | 失败段、碰撞、工艺顺序与机器人姿态；中止会保留已完成 Via |
| 线槽与水管 | 绘制路径或拾取曲线 → 设置截面和尺寸 → 预览并生成 | 截面、拐角过渡与圆弧离散 |
| 围栏布局 | 绘制路径、拾取基线或导入 DXF → 设置网片和立柱 → 生成新围栏或更新已有围栏 | 转角、门洞净宽与共用立柱 |
| 仿真录像 | 拾取操作 → 选择快速录像或编排镜头 → 预演 → 批量录制 | 操作顺序、镜头切换和输出路径 |
| 导出交付 | 选取焊枪、点位或几何 → 设置参考系和导出目标 → 导出 | 坐标系、单位、文件和 CATIA / Excel 结果 |
| AI 配方 | 查询实际场景 → 核对变更参数或代码 → 执行 → 保存已验证配方 | 目标工程、工具结果、参数绑定与外部副作用 |

**撤销与恢复**：执行失败不等于自动回滚。如已有部分场景变更，在目标 PS 工程图形窗口按 Ctrl+Z；输入框和远程实例的撤销作用域不同。文件、CATIA、Excel、配置与保存重载使用各自恢复方式，见 [事务与宿主验收说明](docs/undo-safety.md)。

## 六、TxAgent 重要约定

外部客户端通过 MCP 桥接到目标 PS 实例；SDK 调用仍在进程内执行：

```mermaid
flowchart LR
    A[外部 MCP 客户端] -->|stdio| B[TxToolsMcpBridge.exe]
    B -->|命名管道 RPC| C[目标 PS 的 TxAgent]
    C -->|主线程封送| D[Tecnomatix SDK]
```

- **先查询再变更**：先确认真实对象、操作、机器人和 API，再审阅工具参数或生成代码。
- **目标实例明确**：远程执行的场景历史属于目标 PDPS 工程，发起端的 Ctrl+Z 不能撤销另一实例。
- **模型配置明确**：主对话模型以界面选择为准；其他任务按已配置能力选择候选，不能假定任意端点都支持视觉或工具调用。
- **SDK 调用留在主线程**：工具内不得另起后台线程直接访问 PS 工程对象。

入口：[Agent/README.md](Agent/README.md) · [Harness 接入](Agent/Core/Harness/README_Harness接入.md) · [MCP 配置](McpBridge/README.md)。

## 七、实现细节与重要约定

<details>
<summary>展开几何与 SDK 实现说明</summary>

- 曲线圆弧按半径和最大弦高离散：θ = 2 × arccos(1 − s / r)，再按总扫掠角确定分段数。
- 线段方向用作实体局部 Z 轴，配合不共线辅助轴建立姿态矩阵。
- 围栏按水平投影、柱距、角点合并和网片间隙规则生成，网片采用纯色半透明薄板。
- SDK 成员存在版本差异。不确定的类型和成员先查文档或探测，再实现受控回退；撤销层使用已核验的真实 Start/End 接口。

具体算法和参数见 [LineToSolid](LineToSolid/README.md)、[AutoFance](AutoFance/README.md)、[AutoPath](AutoPath/README.md)。

</details>

## 八、常见问题与排查建议

| 现象 | 优先检查 |
|---|---|
| 插件没有出现在 PS | 部署目录、CommandReg 中的 DLL / 类 / 产品 / XML，以及是否已重启 PS |
| 构建找不到 SDK 或 COM 引用 | `ProcessSimulateDllDir`、本机 PS 版本、CATIA 类型库和 JT 解码器依赖 |
| 几何方向或颜色异常 | 小场景下检查参考系、资源部署和模块日志，再扩大范围 |
| AI 或配方没有执行 | 模型端点与 Key、对象绑定、必填参数、审批或共享执行状态 |
| 路径规划跳过操作 | 操作的机器人绑定、干涉集、HOME / 工具数据及日志警告 |
| Ctrl+Z 没有恢复预期结果 | 图形窗口焦点、实际目标实例、是否发生保存重载，以及操作是否属于外部文件或应用 |

提交问题时请附 PS 版本、模块名称、最小复现步骤与相关日志；在工程副本中复现更便于核对。

## 九、打包与发布建议

- 保留主 DLL、依赖及资源的相对目录结构；CATIA 相关功能还依赖目标机器的 COM 环境。
- 发布前在目标 PS 版本验收实际工程操作，包括拾取、几何、Undo/Redo、导出和长任务停止。
- 本仓库的回归与构建结果代表已记录的测试范围，不能替代 PS / CATIA / Excel 实机验证。

## 十、开发与贡献要点

遵守 [贡献指南](CONTRIBUTING.md)：主项目当前为 C# 8.0 配置，运行时代码片段与 PS 脚本保持 C# 7.3 兼容；不猜测 SDK 成员，不将 SDK DLL、API Key、下载的运行组件或构建产物提交到仓库。

构建配置和独立测试入口见 [构建与目录布局](docs/build.md)。

## 十一、许可与联系方式

源码采用 [MIT License](LICENSE)。欢迎通过 [Issues](https://github.com/ShuiYinMaster/PDPS_TxTools/issues) 提交问题或通过 [Pull Requests](https://github.com/ShuiYinMaster/PDPS_TxTools/pulls) 贡献改进。

## 十二、附录：仓库中应关注的模块与文件（供开发者快速定位）

<details>
<summary>展开源码目录导览</summary>

| 目录 / 文件 | 职责 |
|---|---|
| `Agent/` | AI、工具、配方、知识库、模型路由、UI 与进程内 RPC |
| `McpBridge/` | 独立 stdio 桥接程序 |
| `AutoPath/` | 路径规划、碰撞校验、RRT 与顺序优化 |
| `ExportGun/` / `ExportByColor/` | 导出、CATIA 桥与几何后处理 |
| `CrossEnvIO/` / `CatiaPartTree/` | 跨环境结构数据与产品树 |
| `SRC/` / `Common/` | 共享 UI、拾取、场景事务、生成批次和工程快照 |
| `build/` / `Agent/maintenance/` | 构建配置、资源校验和维护工具 |
| `docs/` / `Image/` | 恢复与验收说明、首页图片、命令图标 |
| `TxTools.csproj` | 主插件的 MSBuild 项目 |

</details>

## 十三、更新日志

功能、兼容性和接口变更见 [CHANGELOG.md](CHANGELOG.md)。
