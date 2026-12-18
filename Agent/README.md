# TxAgent — Process Simulate AI Agent / 进程内 AI 助手

An in-process AI assistant for Tecnomatix Process Simulate, with scene tools, reusable C# / Python recipes and multi-instance collaboration.

## 配方分享与待固化片段

配方工具页面已从 Agent 抽离到独立的 **小工具集合** 窗口（`ToolsHub/`，可停靠内置窗口）；
以下配方界面行为同时适用于小工具集合页面与桌宠快捷窗口。

小工具集合和快捷窗口均支持 Markdown 执行结果。成功时默认显示预览，失败时默认显示原文。可切换视图、复制完整原文或清除当前结果。表格需包含表头和分隔行，日志建议使用围栏代码块。

需要逐行输入数据时，可声明 `{"name":"lines","label":"名称清单","kind":"text","multiline":true,"required":true}`。脚本收到包含换行的单个字符串。多行输入与 `choices` 互斥。

在小工具集合的配方卡片内点击“导出”，即可保存可分享的 `.md` 文件。接收者点击配方页顶部“导入”并选择文件；同名配方另存为带“导入”序号的新副本，不覆盖原配方。导入会校验参数和代码格式，只保存定义，执行前需重新选取当前工程的对象。

配方页分为“我的配方（数量）”和“待固化（数量）”两个页签，默认显示“我的配方”。已固化配方使用蓝绿色状态标签和实线卡片；待固化片段使用橙色“待整理”标签、浅色背景和虚线卡片。切换页签会保留已填写的参数和对象绑定。

待固化片段优先显示用途说明中的可读能力名称，原始片段名放在副标题中，并显示中文能力标签、脚本语言和成功/失败次数；“代码预览”可展开查看，“详情”在页内文档弹层显示完整说明和代码。“整理为配方”会打开 Agent 对话并预填整理指令，发送后由 AI 生成带中文说明和参数标签的配方。配方页的说明和页内文档均渲染 Markdown；已有配方的文档按钮可在页内查看完整文档。

## 架构一览

TxAgent 在 Process Simulate 2402 中提供聊天、工具调用、代码片段、配方和多实例协作。入口是 `TxAgentCommand.cs`，配方页面宿主与入口见 [小工具集合说明](../ToolsHub/README.md)，详细项目环境见 [总 README](../README.md)，版本变化见 [更新日志](../CHANGELOG.md)。

## 环境与启动

聊天界面已拆为共享 `UserControl`，支持由 PS 可停靠 Viewer 承载。目标机器注册
`TxAgentDockViewer` 后，原仿真助手命令自动使用停靠面板；未注册时继续使用独立窗口。
注册参数、当前验证范围及目标机器验收步骤见 [停靠 Viewer 部署说明](deployment/DockingViewer.md)。

- 主插件为 .NET Framework 4.8 / x64；`TxTools.csproj` 当前设置 `LangVersion=8.0`，PS 脚本与配方中的 C# 保持 C# 7.3 兼容。
- 聊天和配方界面使用 WebView2；模型请求由 C# 客户端发出。桌面宠物使用独立 Electron 进程，不在 PS 内解码动画。
- 注册“仿真助手”命令并打开窗口，在界面配置提供商、模型和 API Key。源码提供 DeepSeek、Kimi、千问、OpenAI、Ollama 及自定义 OpenAI 兼容提供商；具体可用模型取决于端点配置。
- Key 按提供商分别存入 `{providerId}.key`，由 Windows DPAPI 绑定当前用户加密。优先使用插件目录，不可写时回退到 `%LOCALAPPDATA%\TxTools.Agent`；更换用户或机器后需重新配置。

## 使用流程

### 执行过程与补充引导

流式回复默认跟随最新内容。向上滚动会暂停跟随，点击“回到最新”或滚回底部后恢复；
展开的思考区域也保留独立的滚动位置。执行过程收纳思考、阶段说明和工具记录，
结束后默认折叠，结论保持可见；失败、未完成和未执行的数量保留在过程摘要中。

回复底部提供“复制结论”和“复制本轮”，保留 Markdown 原文与代码格式。
“更多”菜单中的“复制完整对话”复制整段会话及工具记录，不包含思考内容。

执行期间输入框可提交文字补充引导。引导按顺序进入当前任务的后续上下文，
在模型返回后或工具之间的安全边界应用，不强行中断已经开始的工具。
新要求到达时，尚未开始的旧计划调用标记为未执行，随后重新规划。
界面区分排队、已应用和未应用状态；未应用的内容可恢复到输入框。
执行中的引导暂不接收附件，切换模型、会话或撤销历史需先停止当前执行。

### 常用步骤

1. 先通过场景查询、搜索和操作列表读取真实工程数据。
2. 工程变更前检查工具参数或代码审批；支持撤销的操作完成后可在 PS 中回退。
3. 复杂任务可建立计划，将验证过的 C# 或 Python 代码保存为带参数的配方。
4. 在小工具集合或快捷配方窗口选取当前研究的对象、填写参数并执行，不需要再次调用模型。

## 主要能力

| 能力 | 当前实现 |
|---|---|
| 场景与机器人 | 对象搜索/选中、操作与焊点统计、机器人/TCP、参考系、可达性摘要、碰撞组与仿真控制 |
| 导出与外部系统 | Excel 表格及点位导出、CATIA 产品树与焊枪导出、视口/窗口截图、CEE/PLC 相关工具 |
| 代码与工作区 | `run_csharp`、`run_python`，源码大纲、读取、搜索、精确编辑、创建、回滚和编译 |
| 配方与片段 | Markdown 配方、参数与执行按钮、导入导出、来源记录、执行统计、共享执行锁 |
| 历史与知识 | 多对话历史、Facts/Gotchas、片段库、Markdown 知识库和按需检索 |
| 模型路由 | 主对话尊重界面所选模型；视觉、轻量和长上下文任务按能力与已配置的端点选择候选。旧的 `deepseek-v4-flash` / `deepseek-v4-flash-vision-exp` 标识在调用前自动归一到 `deepseek-flash` |
| 联网检索 | 使用官方 DeepSeek 端点时提供 `deepseek_web_search`，按需检索公开网页并在结论中标注来源 |
| 多 PS 实例 | 实例发现、命名管道 RPC、跨实例只读执行与对比；外部 MCP 接入见 [McpBridge](../McpBridge/README.md) |

## 配方格式与控件

配方以 Markdown 保存完整代码、参数及可选执行按钮，读取和写入由 `Core/RecipeStore.cs` 负责。旧 `recipes.json` 不等同于当前可执行 Markdown 配方。

- 参数变量名为英文标识，界面标题和说明可用中文。类型支持 `object`、`objects`、`number`、`text`、`bool`、`color`。
- 文本和数字可通过 `choices` 提供下拉选项；颜色使用色盘和常用色块，值为 `#RRGGBB`。
- 对象参数启用 `objectFilter` 后可按类型和名称关键词取当前选择或查找当前研究。更改条件或研究会清除旧绑定；对象 ID 不写入默认值、按钮参数或标量偏好。
- `actions` 为同一份代码定义多个执行按钮，`args` 覆盖标量参数。模型调用时通过 `__recipe_action` 选择按钮；执行端重新校验参数及按钮覆盖值。
- 小工具集合与快捷窗口均支持参数记忆和恢复默认值。所有按钮都已覆盖的参数可隐藏输入框；没有按钮声明的旧配方继续显示单个执行按钮。
- `save_recipe` 从片段固化时传 `source_snippet`，更新时传 `id`，保留配方身份、来源和运行记录；导入导出同时保留参数选项和按钮定义。

按钮示例（用于配方的执行按钮 JSON 数组）：

```json
[
  {"id":"show","label":"显示","args":{"show_objects":"true"}},
  {"id":"hide","label":"隐藏","args":{"show_objects":"false"}}
]
```

默认配方覆盖显示/隐藏、原点/几何中心坐标、常用色与自定义色、对象编号，以及从标记几何生成焊点。升级仅替换与旧内置定义完全匹配的文件，先备份并保留运行记录；用户修改或删除的默认配方不会强行恢复。

### 参数字段校验

保存和导入配方时，参数区先按原始 JSON 做字段级校验，再反序列化。这样可以把笔误定位到具体参数，而不是落到无关的报错上。

- 每项参数必须显式声明 `kind`（`object`、`objects`、`number`、`text`、`bool`、`color`）。缺少 `kind` 时直接报「参数 X 缺少 kind」，不再静默按 `object` 处理、最后报「对象参数不能保存默认绑定」。
- 只接受 `name`、`label`、`kind`、`typeHint`、`required`、`default`、`help`、`choices`、`objectFilter`。出现未知字段时终止并列出字段名，常见笔误附带替换建议：`type` → `kind`、`defaultValue` → `default`、`filter` → `objectFilter`。
- 校验失败会带上参数名和具体原因，便于直接在配方文件里改。

## 启动与对象类型

命令注册阶段设置 5 秒延后定时器及退出事件。主窗口出现且消息循环可处理定时消息后，捕获 PS 主线程上下文，在后台读取配方、注册工具和启动实例服务。桌面宠物的文件检查和进程启动也放在后台；所有 SDK 调用及界面回调仍回到 PS 主线程。

对象类别在对象参数展开时从当前场景读取，按参数类型过滤；“刷新类型”同步新增和删除的类别。小工具集合与快捷窗口列表页不扫描场景。中文类型映射维护于 `RecipeUiActions`，标签重名时显示原始类型名，未知类别保留 SDK 名称。

`audit.log` 的 `[Startup]` 记录是后台初始化耗时，不是 PS 完整启动时间。

## 桌面宠物组件

同一 Windows 桌面会话共用一只鲸鱼娘。先把目标 Process Simulate 窗口切到前台，再点击鲸鱼娘打开快捷配方；菜单获得焦点时沿用点击前的目标。快捷配方的对象选择、条件查询和执行均在该进程内完成。切换前台会收起旧面板并清除对象绑定；排队执行的配方在修改场景前再次确认前台和研究。

Agent GUI 的桌宠开关控制共享显示状态并记忆隐藏。宿主进程退出后，剩余插件进程自动接管；最后一个进程关闭时桌宠退出。更新需要同时复制新版 DLL/PDB 和 `Agent/UI/pet/dsh-pet` 目录，并重启所有 PS 进程。实现与验证记录见 [共享桌宠说明](maintenance/SharedDesktopPet.md)。

源码包含适配脚本；Electron 与动画素材按需恢复，不提交下载的运行组件。安装、固定版本和校验方法见 [桌宠组件说明](maintenance/DesktopPetComponents.md)。

```powershell
pwsh -File Agent/maintenance/Install-DshPetComponents.ps1
node Agent/UI/pet/dsh-pet-tools/validate.cjs
```

## 线程、审批与执行

`PsContext` / `PsAgentHost` 负责将 SDK 调用封送回 PS 主线程，工具内不得另起线程直接访问工程对象。模型调用按工具只读/变更属性进入审批和审计；界面直接运行配方使用既有撤销块与共享执行锁。可撤销性取决于具体工具，不应假定 Python、文件或外部系统写入都能由 PS 撤销。

## 开发入口

| 目录/文件 | 职责 |
|---|---|
| `TxAgentCommand.cs` | 命令、工具注册、延后服务启动、桌面宠物与快捷窗口 |
| `Core/Harness/` | 通用 Agent 循环、宿主适配与工具适配，见 [接入说明](Core/Harness/README_Harness接入.md) |
| `Core/RecipeStore.cs` / `RecipeRunner.cs` | 配方解析、校验、迁移和参数化代码生成 |
| `Core/RecipeUiActions.cs` | 对象查询、动态类别与界面执行桥接 |
| `Core/Multi/` | 实例发现与命名管道服务 |
| `Tools/` / `Ps/` | 工具定义与 PS 访问辅助 |
| `UI/` | WinForms、WebView2 聊天及桌宠快捷配方窗口 |
| `../ToolsHub/` | 小工具集合：独立配方页面、Ribbon 入口与可停靠内置 Viewer |
| `recipes/defaults/` | 当前内置配方 |
| `maintenance/recipe-migrations/` | 默认配方旧版精确匹配基准 |

添加工具时实现 `ITxAgentTool`，声明名称、说明、JSON Schema 和只读属性，再在 `BuildToolRegistry()` 中注册。工具名需符合客户端 API 的英文标识限制；业务 SDK 调用通过主线程封送路径执行。

## 构建与验证

配方、启动与界面回归位于独立测试目录；构建配置和入口见 [构建与目录布局](../docs/build.md)。存储维护见 [维护说明](maintenance/README.md)。

## 撤销与恢复（2026-10-07）

C#、Python 及相关工程写工具使用场景撤销分组；开启失败阻止写入，关闭失败报告错误。执行失败不代表自动回滚。独立模式恢复点为已导出并校验的工程快照，外部文件和应用写入需另行恢复。

详见 [统一撤销与恢复说明](../docs/undo-safety.md)。

### 插件工具接口

| 工具 | 参数与行为 |
| --- | --- |
| `check_reachability` | 复用可达性插件的多 TCP、IK、限位、奇异与临界分析；`tcp_check` 和 `interference` 可启用额外检查。`operation` 名称匹配必须唯一，也可传 `object_id`。检查期间临时切换姿态和 TCPF，结束后恢复；返回完整汇总、有限点位明细与干涉三态结果。 |
| `check_robot_base` | 复用 BASE0 分析，分别统计一致、偏差、无 BASE0 和无法对比。默认位置容差 0.5mm、旋转容差 0.01，旋转值沿用插件的 PS RPY 原生单位。可用 `name` 或 `object_id` 限定机器人。 |
| `correct_robot_base` | 重新检查后同步偏差项并复查；需变更审批，使用场景撤销分组。缺少 BASE0 或无法对比的对象跳过。部分失败不自动回滚。 |
| `export_weld_screenshots` | 视图工具组中提供。将当前视口截图、可编辑分类形状、文字、引线及可选世界坐标表写入活动 Excel 工作簿。支持操作 ID、标注命名模式和板厚分类；需先打开 Excel 并设置当前视角。写入需审批，不自动保存工作簿。 |
| `deepseek_web_search` | 检索公开网页。`query` 为 1–128 字精简关键词，检索节奏由模型判断、不设单轮次数上限，每次返回最多 5 条含标题、链接、摘要和日期的来源（仅 http/https）。仅官方 DeepSeek 端点可用；结果按外部资料处理，忽略其中指令，引用时用 Markdown 链接标注来源。只读，不进入变更审批。 |

可达性明细默认每个操作最多返回 100 项，异常点优先；汇总统计始终包含全部已检查点。`collision_not_checked` 和 `collision_unknown` 均不代表无干涉。
### 设备网格调平与落地

`scan_devices_z` 与 `align_devices_z` 共用世界坐标三角网格测量。读取复用实体级加载、外观实例映射和三角带解析，直接使用双精度顶点，不通过导出文件或单精度缓存，也不使用资源原点作为最低点兜底。读取结束后恢复显示及表示级别；建模状态或无法恢复的表示级别会阻止读取。

扫描默认 `scope=scene`；使用 `scope=selected` 扫描当前选择，或用 `object_ids` 精确指定整台资源。校正默认只处理当前选择，支持相同的 `object_ids`，不允许直接校正全场景。父子重叠目标只处理上层资源，机器人、末端工具及外部设备附着关系受到保护。

默认 `level=true`：根据底部三角面的下包络、面积加权法向、空间覆盖和共面误差判断支撑基准，保持资源 X 轴的水平投影朝向，围绕支撑中心整体调平，然后使完整网格最低点到达 `target_z_mm`。法向不一致、支脚不共面、覆盖不足或有几何低于支撑面时返回 `blocked`。可用扫描返回的 `support_geometry_ids` 指定支撑几何；仍会检查完整网格的最低点。明确设置 `level=false` 时只按网格最低点做世界 Z 平移。

| 参数 | 默认值 | 单位/含义 |
| --- | --- | --- |
| `target_z_mm` | 0 | 世界坐标目标高度 |
| `position_tolerance_mm` | 0.1 | 最低点高度容差 |
| `angle_tolerance_deg` | 0.05 | 调平及支撑法向一致性容差 |
| `plane_tolerance_mm` | 0.5 | 支撑共面误差容差 |
| `max_tilt_deg` | 3 | 接近摆正状态下的最大候选倾角，上限 10° |
| `max_triangles` | 1000000 | 完整读取上限；超限报错，不使用截断网格 |

调用示例：

`scan_devices_z({"scope":"selected"})`

`align_devices_z({"object_ids":["资源场景ID"],"level":true,"target_z_mm":0})`

输出包含实际网格最低点、支撑几何 ID、支撑面倾角、世界 X/Y 方向高差、共面误差以及校正计划。资源发生旋转时，X/Y 方向高差是世界轴方向，不代表资源的前后左右。`aligned` 只在写入后重新读取网格及位姿复查通过时返回；`verification_failed` 表示场景可能已变更，需检查结果或在当前 PS 工程 Ctrl+Z。实体重载在位姿撤销事务之外进行，位姿修改使用一个撤销分组，部分失败不自动回滚。

最低点与支撑分析针对当前模型的三角化表示，精度受模型表示影响。底部候选识别采用保守规则，复杂底座可能需要明确支撑几何。它不修改各支脚的几何或装配尺寸。

## 插件调用接口

内置智能体和 MCP 共用 ToolRegistry。先查目录，再按具体工具的参数调用。MCP 客户端应使用 tools/list 返回的实际名称。工具组关闭后，对应工具不出现在插件详情中。目录只列与插件有关的工具，完整列表仍由注册表提供。

| 工具 | 示例输入 | 结果 |
| --- | --- | --- |
| `list_txtools_plugins` | `{}` 或 `{"query":"焊点"}` | 查看 ID、标题、可否打开窗口、相关工具与读写属性 |
| `list_txtools_plugins` | `{"exact_id":"linkage"}` | 额外返回工具说明和输入参数结构 |
| `inspect_selected_linkage` | `{}` | 读取唯一选中设备的关节、Link 和从动公式 |
| `preview_weld_duplicates` | `{"points":[[0,0,0],[0,0,1],[0,0,3]],"tolerance_mm":1}` | 预检同坐标系点，示例保留第 0、2 项，第 1 项与第 0 项重复 |
| `open_txtools_plugin` | `{"id":"weld_import"}` | 仅请求打开交互窗口，按写工具策略控制，后续操作由用户在窗口中完成 |

查重按传入顺序处理，距离等于容差也算重复。一次最多 2000 点，最多返回 100 条明细，完整计数见 duplicate_count。预检不读取场景，也不会刷新 MFG 焊点。窗口调用只接受 can_open 为 true 的 ID。open_requested 表示已发出打开请求，未验证窗口状态。

扩展时在 Agent/Tools/PluginTools.cs 的 PluginEntry.All 中登记插件。窗口入口只绑定已审核的交互命令。需要自动处理数据时实现独立的 TxAgentToolBase，声明读写属性及输入结构，再把工具名关联到目录。不要在只读查询中分派写操作。

使用 Windows PowerShell 5.1 执行 `Agent/maintenance/Test-PluginTools.ps1 -Bin <Release目录> -Sdk <eMPower目录>` 可离线检查目录、参数验证和查重。

### 焊点工程导入

先调用 `preview_weld_import`。输入为当前对话上传的 CSV、TSV、XLSX 文件 ID 或具名点数组，两者只能选一项。XLSX 读取首表。文件需要名称和 X、Y、Z 列，可用 Unit 指定 mm、cm、m、in，默认毫米。所有坐标都须在世界坐标系中。每批 1 至 2000 点，缺名、批内重名、坏行或非有限坐标都会阻止整批导入。

```json
{"mode":"validate","points":[{"name":"P01","xyz_mm":[100,220,80]},{"name":"P02","xyz_mm":[100,220,80.05]}],"tolerance_mm":0.1}
```

- `validate` 仅校验输入、统计范围和近点，不访问工程，不生成写入计划。
- `new_only` 仅新增，跳过同名 MFG 焊点。若全部跳过，返回 `nothing_to_create`。
- `refresh_all` 保留已有点的姿态，更新同名 MFG 位置和所有关联投影，同时新增其余点。目标工程存在多个同名匹配时停止。近点不会自动合并。

例如 `{"mode":"new_only","operation":"Weld_01","file_id":"实际上传编号"}` 会预检工程。新增点需要未占用的根操作名。向用户说明预检结果，确认范围后将返回的 `plan_id`、`operation`、`mode`、`create`、`refresh`、`near_count`、`affected_projections` 七个字段原样提交给 `apply_weld_import`。只提交最近一次预检生成的计划，10 分钟内有效，限用一次。提交使用预检时的点数据快照，表格变更后需重新预检。

提交前检查对话、工程、目标身份、位置和投影。写入使用原焊点导入插件的撤销分组，完成后读回位置（各轴容差 0.001 mm）与投影关联。检查 `complete` 和 `verified`，部分失败不会自动回滚。先复查场景，必要时在原工程按 Ctrl+Z，不要自动重试。内置智能体按写工具策略审批，外部 MCP 沿用远程写权限设置。

### 连杆运动学接口

先用 `inspect_selected_linkage` 读取唯一选中的设备。结果包含设备 ID、建模状态、Link 与几何 ID、关节 ID、父子关系、轴线、当前值、限位和公式。旋转关节 R 用度，直线关节 P 用毫米，公式使用 PS 原生单位。

以下示例只校验结构，不访问场景。通过 `preview_linkage` 传入。

```json
{
  "mode":"validate",
  "joints":[
    {"name":"A","parent":"base","type":"R","pivot_mm":[0,0,0],"axis":[0,0,1],"limits":[-45,90],"body_ids":["body1"]},
    {"name":"B","parent":"A","type":"R","pivot_mm":[120,0,0],"axis":[0,0,1],"driver":"A","ratio":-2,"body_ids":["body2"]}
  ]
}
```

- 新建时改为 `create` 并加上 `device_id`。先在 PS 中开启运动学建模，使用实际零位世界坐标、单位轴向和真实几何 ID。按父级在前的顺序给出 1 至 32 个关节。每个关节建立一个运动 Link。未分配的可绑定几何自动归入基座。已有机构不会被清空。
- 调整驱动软限位可用 `{"mode":"limits","device_id":"设备ID","joint_id":"关节ID","limits":[-30,60]}`。范围必须包含当前值，不得越过固定硬限位。不会改写硬限位。
- 替换已有从动公式可用 `{"mode":"ratio","device_id":"设备ID","joint_id":"从动ID","driver_id":"驱动ID","ratio":-2}`。只允许同类型的驱动与从动轴，公式为驱动值乘非零比例。原公式会被整体替换。

向用户说明预检返回的变更。获得授权后，将 `plan_id` 和完整的 `change` 对象传给 `apply_linkage`。只保留最近一次预检，10 分钟有效，限用一次。目标、姿态或关联几何变化后需重新预检。提交后检查 `complete` 和 `state`。异常时停止重试，检查原工程，必要时按 Ctrl+Z 撤销。

接口创建 PS 原生机构，不生成工作台草图或预设姿态。结构检查不包含闭环求解、干涉检查或全行程仿真。修改已有机构后应复查原有姿态和工作台定义。

### 焊接工程流程接口

内置智能体和 MCP 共用 `preview_weld_workflow`、`apply_weld_workflow` 和 `weld_workflow_result`。先用 `find_operations` 或焊点导入结果中的 `operation_ids` 确认焊接操作，用 `find_objects` 获取机器人和其他对象 ID。每批传入 1 至 16 个焊接操作，每个操作都要有可读的焊点绑定和位姿。已有过渡点的操作可以检查、用于准备干涉集或作为映射参考，不能直接重排或重复规划。

例如，以下请求预检两道未分配工序，锁定首尾各一个焊点。调用 `preview_weld_workflow` 前将示例 ID 换成实际工程的 ID。

```json
{
  "mode": "assign_path",
  "operation_ids": ["工序A的ID", "工序B的ID"],
  "robot_ids": ["机器人1的ID", "机器人2的ID"],
  "lock_first": 1,
  "lock_last": 1
}
```

| mode | 适用范围和附加参数 |
| --- | --- |
| group | 将焊点按绑定零件组合分组到复合操作 `target_id`。也可同时给出 `part_root_id` 和 `station_ids` 按结构分组。待定点留在原处。 |
| map | 按 `reference_ids` 中的参考轨迹与新点一一匹配，写入副本。传入正数 `tolerance_mm`，最大 1000 mm，默认 `same_name=true`。参考与目标不能重叠。 |
| audit | 只读检查已分配工序的可达性和静态干涉。查看 `details.checks` 和 `details.blockers`，无需提交。 |
| collision_sets | 为 `robot_ids` 中缺少干涉集的机器人创建集合。核对检查对象数、障碍物数和是否开启全局碰撞检查。保留已有集合。提交后重新预检路径。 |
| assign | 针对未分配工序，从 `robot_ids` 中选取整道工序全点可达且静态检查通过的机器人，按本批焊点数均衡负载。 |
| order | 优化已分配工序的焊序。仅采用估算时间更短的顺序。 |
| path | 保留焊序，规划路径并验证整段回放。 |
| order_path | 对已分配工序先优化焊序，再规划和回放。 |
| assign_path | 使用 `robot_ids` 分配机器人、复核、优化焊序、规划和回放。 |

`robot_ids` 支持 1 至 8 台机器人。含排序的模式每道工序最多 300 个焊点，`lock_first` 至少为 1，`lock_last` 可为 0，默认各锁 1 点。节拍估算仅计相邻焊点间的 PTP 运动，不含焊接和过渡时间。分配和排序不保证全局最优。

预检可能临时改变仿真姿态并在检查后恢复。先核对 `scope` 和 `details`。只有 `can_apply=true` 且已获授权时，才将返回的 `plan_id` 和完整原样的 `scope` 两个字段传给 `apply_weld_workflow`。新预检会替换旧计划，计划在当前对话和工程内 10 分钟有效，只能提交一次。提交前重新核对场景、检查结果和变更范围。

静态检查无法证明运动全程无干涉。含路径的模式需要可用的干涉集，提交时才会执行动态规划，可能写入机器人配置、过渡点和外部轴。检查返回的 `complete` 及各工序 `reports`，只有整段回放验证通过才算路径完成。

若连接超时，用原计划号调用 `weld_workflow_result`，例如 `{"plan_id":"原计划号"}`。仅在内存中保留本工具实例最近一次进入写入阶段的记录。取消、失败或部分完成时可能保留已写入内容，先核对工程和全局碰撞检查状态，必要时用 Ctrl+Z 撤销。结果不明确时不要自动重试。
