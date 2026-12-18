# 资源导入

在 Process Simulate 离线工程中打开 **TxTools → 资源导入**。通过“添加文件”批量选择来源，也可把文件拖入左侧列表。拖放在松手后读取 Windows 文件路径，因此支持在落放时才提供本地路径的文件来源。

1. 用 Ctrl 选取不连续的文件，用 Shift 选取连续的文件，或从列表空白处拖动框选。点击原型列的下拉框可修改单行；多选时在任意一行的下拉框中选一次原型，整批选中文件都会应用同一个原型，且点开下拉不会丢掉多选。下拉最多显示 8 项，更多时用滚动条或鼠标滚轮浏览（也可用方向键、回车、Esc）。点击“批量设原型”效果相同。下拉选项和文件名前都显示原型图标。选择原型后，目录树会自动定位并展开名称匹配的目录；Gun、Robot、Fixture、Gripper 等类别支持中英文及常见别名模糊匹配。
2. 把已选中的文件拖到右侧系统库目录，或使用“分配到所选目录”。可以为不同文件指定不同目录。已放置到目录下的条目可直接在右侧树中拖动，改放到另一个目录，不必先从列表里重新拖一次。右击目录可新建或重命名待用文件夹，待用文件夹在写入首个有效 COJT 时创建。“分配到所选目录”旁的检索框可输入目录名快速定位；方向键、回车选择结果，Esc 关闭。
3. 可在 PS 树中选择一个复合资源，再点击“导入资源”。每个文件生成一个 COJT 和一个实例。批量插入结束后，通过 `AddObject` 把实例移动到选中的复合资源下。未选中复合资源时，实例留在根树。3DXML、STEP 和 CATProduct 的装配位姿保留在模型几何中。同名 COJT 自动编号。悬停文件行可查看存放路径和失败原因。

## 从主窗口拖入

不必先打开导入窗口：把模型文件从资源管理器直接拖到 Process Simulate 主窗口（3D 视图、导航树、工具条区域都可以），松手后自动进入导入流程。已打开的导入窗口没有批次在跑时，文件追加到现有列表、沿用当前原型与目录选择；否则新建导入窗口并预填文件。导入进行中拖入的文件会被忽略并提示。

只接管导入器认识的模型扩展名（JT、COJT、CATPart、CGR、STEP/STP、3DXML、CATProduct）。其它文件——例如 `.psz` 工程包——不拦截，仍按 PS 原有方式处理。拖入中文目录下的文件时路径本身不经过 ASCII 转换，但插入实例仍走 `InsertComponent`，遇到中文路径问题按既有排查方式处理。

主窗口的拖放由 Win32 消息层接管（`DragAcceptFiles` + `WM_DROPFILES`），SDK 没有拖放事件可用。实现见 `SRC/WindowFileDropBridge.cs`（捕获）与 `ResourceImporter/ResourceImporterDrop.cs`（接入）。

“跳过隐藏几何体”默认勾选。3DXML 按默认视图中的实例可见性和 XML 网格的显示属性过滤。STEP / STP 按文件中的隐藏样式和图层过滤。隐藏装配下的几何一并跳过。清除勾选可保留这些几何，源文件未写入可见性信息的几何照常导入。

“使用模型实例名”默认勾选，`InsertComponent` 接收 `Name = 空字符串`，场景实例采用 SDK 返回的模型名称。取消勾选后使用源文件名（去掉扩展名）。

“去掉装配根节点”默认不勾选，勾选状态在 `%LOCALAPPDATA%\TxTools\ResourceImporter\settings.json` 中记忆，只影响后续导入。装配类源文件（STEP / STP / 3DXML）默认会在模型根外再补一个同名根节点，导入后表现为实例下多一层同名节点；勾选后直接以源根作为模型根，少掉这一层，更深层的装配层级与位姿保持不变。CATPart 单件和 CGR 不涉及该结构。已导入的资源不会因切换勾选而改变。

## 原型客制化

原型 Family 固定为 `ToolPrototype`。插件优先读取当前工程已加载的 Planning 类型，并用 SDK 校验原型 Family。加载基于客户 `.pszt` 模板的工程后，导入窗口会显示该工程生效的类型。

当 SDK 无法提供类型时，插件尝试读取当前工程包中的 `metadata.xml`。没有可读取的工程元数据时，才使用当前 PS 版本的 `InitData\DefaultCust\defaultCust.ppc`。默认文件优先通过当前宿主安装目录定位；需要查询注册表时，使用 32 位和 64 位视图并核对 SDK 文件版本。切换工程后重新打开导入窗口。

## 文件转换

批量转换的后台任务数由 CPU 逻辑处理器数和待转换文件数中的较小值决定，各文件使用独立工作区。转换阶段可取消。转换结束后先写入 COJT 原型并将完整包移到目标目录，再按列表顺序连续插入根树。整个批次插入结束后统一核验实例、系统库引用和原型。单个文件失败的原因记录在文件列表中。

| 格式 | 转换方式 |
| --- | --- |
| JT | 原样封装独立 JT 文件 |
| STEP / STP | 使用随插件部署的 OCCT STEP 读取器生成单个 JT。部分面细分或写入失败时按面跳过并保留其余面，文件行提示缺面数量。零件网格缺失、损坏或没有可转换三角面时只跳过该零件；单行提示其余零件继续导入。装配坐标或 JT 精度下退化的三角面按实例清理。整个装配没有可用面时导入失败 |
| 3DXML | 将包内可用的 CGR 或 XML 细分面合成为一个 JT。包内同名重复条目按第一个使用并在文件行提示，不中断导入。装配位姿或 JT float32 精度下退化的三角面按实例清理并提示；缺失、无法解析或没有可转换三角面的几何表示按实例跳过，文件行提示列出跳过项。整个装配没有可用面时导入失败 |
| CGR / CATPart | 使用 CatiaPartTree 转换器读取 CGR 或 CATPart 内嵌几何缓存 |
| CATProduct | 直接读取 V5 CFV2 文件中的实例层级、文档引用和位姿，将引用零件转换为一个装配 JT。无需安装 CATIA 或预生成索引 |

CATProduct 引用的 CATProduct、CATPart 和 CGR 须在所选装配目录树内。移动整套装配时请保留相对目录。相同来源几何只保留一份定义，各实例分别应用累计变换。若同目录存在旧版 `<文件名>.CATProduct.jtcoords.json`，仍优先读取并校验 `cad-drop.offline-assembly.v1` 索引及文件摘要，校验失败会停止转换。

## 命令与文件

命令：`资源导入`（`TxTools` 类别）。

| 文件 | 职责 |
| --- | --- |
| `ResourceImporterCommand.cs` | 命令注册与窗体启动 |
| `ResourceImporterForm.cs` | 文件列表、原型列、拖放分配与导入操作 |
| `ResourceImportSession.cs` | 单文件导入状态、批次编排与结果核验 |
| `ResourceConversion.cs` | 各格式到 JT 的转换调度与并行控制 |
| `../CatiaPartTree/Core/NativeProductReader.cs` | V5 原生装配对象、引用表及位姿解析 |
| `CatProductConversion.cs` | 旧版装配索引兼容与校验 |
| `ResourcePrototype.cs`、`ResourcePrototypeImages.cs` | 原型 Family 解析与类型图标 |
| `ResourceCustomizationInstallation.cs` | Planning 类型读取、`metadata.xml` 与 `defaultCust.ppc` 兜底 |
| `CojtFolderTree.cs`、`CojtFolderEdits.cs` | 库目录树读取、待用文件夹预建与重命名 |
