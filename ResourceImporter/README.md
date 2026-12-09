# 资源导入

在 Process Simulate 离线工程中打开 **TxTools → 资源导入**。通过“添加文件”批量选择来源，也可把文件拖入左侧列表。拖放在松手后读取 Windows 文件路径，因此支持在落放时才提供本地路径的文件来源。

1. 用 Ctrl 选取不连续的文件，用 Shift 选取连续的文件，或从列表空白处拖动框选。点击原型列的下拉框可修改单行，点击“批量设原型”可修改已选文件。下拉选项和文件名前都显示原型图标。选择原型后，目录树会自动定位并展开名称匹配的目录；Gun、Robot、Fixture、Gripper 等类别支持中英文及常见别名模糊匹配。
2. 把已选中的文件拖到右侧系统库目录，或使用“分配到所选目录”。可以为不同文件指定不同目录。右击目录可新建或重命名待用文件夹，待用文件夹在写入首个有效 COJT 时创建。“分配到所选目录”旁的检索框可输入目录名快速定位；方向键、回车选择结果，Esc 关闭。
3. 可在 PS 树中选择一个复合资源，再点击“导入资源”。每个文件生成一个 COJT 和一个实例。批量插入结束后，通过 `AddObject` 把实例移动到选中的复合资源下。未选中复合资源时，实例留在根树。3DXML、STEP 和 CATProduct 的装配位姿保留在模型几何中。同名 COJT 自动编号。悬停文件行可查看存放路径和失败原因。

“跳过隐藏几何体”默认勾选。3DXML 按默认视图中的实例可见性和 XML 网格的显示属性过滤。STEP / STP 按文件中的隐藏样式和图层过滤。隐藏装配下的几何一并跳过。清除勾选可保留这些几何，源文件未写入可见性信息的几何照常导入。

“使用模型默认实例名称”默认勾选，`InsertComponent` 接收 `Name = null`，场景实例采用 SDK 返回的模型名称。取消勾选后使用源文件名（去掉扩展名）。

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
| CATProduct | 读取同目录的 `<文件名>.CATProduct.jtcoords.json`，校验源装配、引用文件及变换后合成为一个 JT |

CATProduct 使用 `cad-drop.offline-assembly.v1` 索引。所引用的 CATProduct 和 CATPart 文件须与索引摘要一致，并位于源装配目录内。直接从原生 CATProduct 解码装配引用和实例变换尚未支持。转换在本机离线运行。装配 JT 中相同来源几何只保留一份定义，各实例通过几何变换复用；非刚性变换回退为逐实例几何。

## 命令与文件

命令：`资源导入`（`TxTools` 类别）。

| 文件 | 职责 |
| --- | --- |
| `ResourceImporterCommand.cs` | 命令注册与窗体启动 |
| `ResourceImporterForm.cs` | 文件列表、原型列、拖放分配与导入操作 |
| `ResourceImportSession.cs` | 单文件导入状态、批次编排与结果核验 |
| `ResourceConversion.cs` | 各格式到 JT 的转换调度与并行控制 |
| `CatProductConversion.cs` | CATProduct 离线装配索引读取与单 JT 合成 |
| `ResourcePrototype.cs`、`ResourcePrototypeImages.cs` | 原型 Family 解析与类型图标 |
| `ResourceCustomizationInstallation.cs` | Planning 类型读取、`metadata.xml` 与 `defaultCust.ppc` 兜底 |
| `CojtFolderTree.cs`、`CojtFolderEdits.cs` | 库目录树读取、待用文件夹预建与重命名 |
