# Process Designer on eMServer 导入插件

适用宿主为 Tecnomatix 2402 Process Designer，Ribbon 配置为 `newviewer / eMServer`。

| 命令 | 来源与处理 | Process Designer 目标 |
|---|---|---|
| 零件导入 | 读取 CATIA 当前装配，或选择、拖入一个 CATProduct、3DXML 或 STEP 文件。编辑名称、勾选和调整层级。可按需转换 JT。 | 原型进入 `PartLibrary`，实例进入工程根节点下新建的复合零件 |
| 资源导入 | 批量选择或拖入 JT、STEP、3DXML、CGR、CATPart 或 CATProduct 文件。CATProduct 优先直接解析装配。原生解析不支持或数据无效时，才尝试校验并使用已有的 .jtcoords.json 索引。 | 原型进入 `ResourceLibrary`，实例进入工程根节点下新建的复合资源 |
| 焊点导入 | 从 CATIA、3DXML、BiW 文件或点表读取点位，预览、改名和筛除重复点。按项目世界坐标（mm）生成 `PmWeldPoint` 制造特征。 | 当前工程的 `MfgLibrary` |

## 工程导入

1. 在左侧核对来源，资源可在原型列逐件选择，也可批量设置原型。将零件、装配分支或多选的资源拖到右侧系统库目录。目录预览会列出计划存放的 COJT，底部的 **清除分配** 可让所选模型恢复使用默认目录。右击目录可新建待用文件夹，待用文件夹可重命名，准备 COJT 时才创建有几何写入的文件夹。同一来源几何的多个零件实例共享一个 COJT 及其保存目录。未分配的模型使用 **默认 COJT 保存至** 输入框中的目录，可直接修改或通过 **浏览…** 选择。零件默认使用系统库中匹配 `product` 的目录，并可在该默认目录下按文档名建子文件夹。资源默认使用 `TxToolsImports`。eBOP XML 通过 `#\` 路径引用对应 COJT。
2. 在 Process Designer 打开 eMServer 工程。零件和资源使用 **导入当前工程**，插件先提交库原型，确认后再提交项目结构。焊点使用 **导入到 MfgLibrary**。无法生成 JT 的实例保留在结构中，可在 **转换提示** 查看原因。
3. 提交后自动核对目标库、复合对象位置和实例的原型关联。使用 **核对入库结果** 可重新查询。签出、导入权限和签入按项目流程处理。

零件和资源均默认勾选 **跳过隐藏几何体（3DXML / STEP）**，与 Process Simulate 使用相同的源文件可见性规则。取消勾选可保留隐藏几何，未记录可见性的几何照常导入。资源按 CPU 逻辑处理器数量并行转换，再按来源列表顺序准备 COJT 和 eBOP 导入数据。

## AI 直接导入

使用 `preview_pd_import` 预检当前 eMServer 工程和目标库。只传 `id` 可查询目标，提供下表中的来源后会返回有效期 10 分钟的一次性 `plan_id`。预检不会转换模型或写库。

| id | 来源 | 默认处理 |
|---|---|---|
| pd_part | files 数组中的一个 CATProduct、3DXML 或 STEP 绝对路径 | 生成 JT，跳过来源根层，保存到 product 匹配目录下的文档子目录 |
| pd_resource | files 数组中的一个或多个模型绝对路径 | 使用默认资源原型，保存到 TxToolsImports |
| pd_weld | points 数组，每项包含 name 和 xyz_mm 三个世界坐标分量，或本对话点表 file_id | 新增 1–2000 个焊点，批内点名唯一，不刷新已有点 |

授权后将 `plan_id` 传给 `apply_pd_import`，工具直接提交并核对，无需打开窗口。模型可传复合对象名称 `name` 和 `skip_hidden`（默认 true）。AI 导入遇到几何转换失败会在提交前停止。核对按外部 ID 检查库直属对象、工程根下的复合对象、结构节点及实例原型关联。焊点按 MfgLibrary 下的外部 ID 核对。

仅当 `complete=true` 时视为已核实。结果不明时在原会话用 `pd_import_result` 和同一 `plan_id` 重新查询。记录保存在当前工具实例内存中，重启后不可用。部分提交不会自动回滚，不要重新发起同批导入。

## SDK 接入

插件使用 `IEmpProjectManager.GetCurrentProject` 取得当前工程，在其规划树中解析目标库。原型和结构各自生成 EmpXML，通过 `IEmpImportCollection` 分别提交到目标库和工程根节点。零件和资源分别使用 `PmCompoundPart` / `PmPartInstance`、`PmCompoundResource` / `PmToolInstance`。实例按外部 ID 引用库原型，已生成 JT 的原型关联几何表示。零件的刚性位姿沿用来源装配坐标。焊点用 `PmWeldPoint` 表达名称和坐标，零件关联和焊接操作可在 Process Designer 的工艺流程中配置。

## 命令与文件

三条命令均注册在功能区类别 `TxTools`：

| 命令 | 实现类 | 目标 |
| --- | --- | --- |
| 零件导入 | `DesignerPartTreeCommand` | 原型入 `PartLibrary`，实例入工程根下新建的复合零件 |
| 资源导入 | `DesignerResourceImporterCommand` | 原型入 `ResourceLibrary`，实例入工程根下新建的复合资源 |
| 焊点导入 | `DesignerWeldMfgImporterCommand` | `MfgLibrary` 中的 `PmWeldPoint` 制造特征 |

| 文件 | 职责 |
| --- | --- |
| `DesignerCommands.cs` | 三个命令的注册与窗体启动 |
| `DesignerModelForm.cs`、`DesignerModelForm.Preview.cs` | 模型导入窗体、来源列表与目标树预览 |
| `DesignerImportDialog.cs` | 库目录、保存位置与转换选项对话框 |
| `DesignerImportPackage.cs` | 导入包模型、EmpXML 生成、临时 CAD 包释放 |
| `DesignerLibraryImport.cs` | 工程与目标库解析、`IEmpImportCollection` 提交、错误映射 |
| `TxTools.ProcessDesigner.xml` | Process Designer 外部应用描述（程序集与命令映射） |

## 注册

1. 找到 Release 构建输出。将 `TxTools.dll` 及运行依赖按原相对目录部署到 `eMPower/DotNetCommands/TxTools/`。
2. 将构建输出中的 `ProcessDesigner/TxTools.ProcessDesigner.xml` 放入 `eMPower/DotNetExternalApplications/`。对应程序集路径为 `DotNetCommands/TxTools/TxTools.dll`。
3. 重启 Process Designer，在功能区 **Customize** 的 **TxTools** 类别中添加三个命令。使用旧版安装器为 Process Simulate 注册时，保留该产品对应的命令即可。
