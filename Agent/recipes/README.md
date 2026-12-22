# 默认小配方

下面 5 个配方随 `TxTools.dll` 内嵌提供。首次读取配方时写入现有 `memory/recipes` 目录，刷新鲸鱼娘的快捷配方面板即可查看。

| 配方 | 使用方式 |
| --- | --- |
| [一键修改对象颜色](defaults/default_set_color.md) | 绑定对象，填写 `#RRGGBB`；可包含下属对象。 |
| [从标记几何中心生成焊点](defaults/default_geometry_weld_points.md) | 支持实体、曲面、通用几何及 Block；组件自动遍历子级，执行后直接创建，默认仅跳过同位置的点。 |
| [对象批量编号](defaults/default_number_objects.md) | 按绑定顺序改为前缀 + 序号，可设置起始序号和位数。 |
| [一键显示或隐藏对象](defaults/default_visibility.md) | 勾选表示显示，取消表示隐藏；可包含下属对象。 |
| [查看对象世界坐标](defaults/default_object_coordinates.md) | 表格显示对象原点或几何中心的 X/Y/Z，单位 mm。 |

## 使用与修改

- 配方卡片提供删除按钮；同名文件导入时可选择增加副本或更新已有配方。更新保留已有配方的运行记录。

- 不经过模型，运行时沿用参数校验、研究校验、共享执行锁、Undo 和执行日志。
- 普通参数会记忆，对象 ID 不持久保存，换研究后重新取对象。
- 同 ID 的已有配方保持原样；已安装的默认配方被修改或删除后，重启不会覆盖或重新添加。标记记录在 `.default-recipes-installed`。
- 焊点配方旧版若名称、说明、参数和代码均未修改，首次读取时自动升级到当前版；保留运行记录，原文件备份为 `.md.before-keyword-*`。用户修改过的版本与删除状态均保留。
- 想恢复某个已删除的默认配方，可在“配方管理”中导入对应 Markdown 文件，得到新副本。
- 几何提取使用 `ITxGeometry` 覆盖实体、曲面和通用几何，使用 `ITxGroup` 识别 Block。匹配的几何或 Block 作为单个标记，组件始终展开查找子级。空组、坐标系和注释跳过，父子重叠绑定去重。执行后直接创建焊点。
- 创建前统一校验候选中心与姿态，直接通过 `OperationRoot.CreateWeldLocationOperation` 创建；制造焊点用中心平移向量、位置操作用完整 `GeometricCenter`。圆柱取中心，不取端面；法向、零件绑定及焊枪工艺参数由使用者设置。
- 筛选按名称包含输入的关键字，不区分大小写，留空匹配全部；不固定排除 CO2，也不要求 DPUB 格式。名称符合 DPUB 时仍整理为工位／零件号／编号，例如 `DPUB-501021339-XWS_00.001_T1EJ-0000116179-RSW` → `T1EJ_501021339_116179`；其他格式沿用几何体原名，无名称时使用 `WP_001` 等编号。名称仅用于关键字匹配及命名，不用于去重。同名且位置不同的焊点分别创建；位置去重容差默认 0，可按需调整。
- [批量调整机器人与资源姿态](批量调整机器人与资源姿态.md) 可手动导入。默认仅处理绑定范围，内部几何或链接定位到最近的所属设备。可先预览每台设备的可用姿态和匹配结果，也可直接执行。姿态名留空使用 `HOME`，多行按顺序匹配，每台设备只取首个命中项。默认精确匹配，可勾选忽略大小写和首尾空格。缺少姿态或匹配不唯一时跳过。执行前核对面板记忆的范围，全研究模式会遍历全部下级设备。全部快照读取成功后才写入，单台写入失败尝试恢复，恢复失败时停止。
- [高级重命名工具](高级重命名工具.md) 可手动导入。按“前缀 + 组号 + 分隔符 + 组内序号”分组重命名，默认每组 3 个，生成 `Robot1-1`、`Robot1-2`、`Robot1-3`、`Robot2-1` 等序列；可配置起始序号、补零位数、分隔符，以及原名称自然升序/降序或绑定顺序。先预览新旧名称对照表，再应用写入；只处理绑定对象并按对象 Id 去重，写入前拦截未绑定对象重名和不可重命名对象，两阶段改名避免批内名称互换冲突，写入失败时尝试恢复原名。
- [操作节点创建入口探测](操作节点创建入口探测.md) 可手动导入。反射 `OperationRoot` 与已有操作容器上的 `Create*Operation` 入口，用 `CanCreateChildOperationOfType` 判定可建类型；只读探测不改变场景，创建测试默认建完即删，按名称前缀清理。设备类创建数据缺引用时用物理根下第一个同类型对象兜底填充。
- [复合资源与复合操作创建探测](复合资源与复合操作创建探测.md) 可手动导入。对照三类节点的创建数据：`TxCompoundResourceCreationData` 与 `TxCompoundPartCreationData` 有可写 `TypeName`（创建时可指定类型，但为自由字符串，SDK 不提供候选清单），`TxCompoundOperationCreationData` 只有 `Name`/`Duration`/`Description`，没有类型字段。实测建节点并读 `eMSType` 与类型相关属性，可逐个试候选类型名；建完默认删除。
- [强制结束建模](强制结束建模.md) 可手动导入。无参数、单按钮：对当前选择集调用 `ITxComponent.EndModeling`，**只强制目标文件名为 ASCII**（`<名>_<hash8>.cojt`），目录不限制。实测中文目录不影响，中文文件名必报 `TxComponentSaveAsFailedException`；原因在 `ComponentOperations.CopyComponentToLibrary` 内部把文件名转窄字符（ANSI），而 `path` 本身走宽字符 BSTR。目标目录优先库内 `_TxToolsEM`，不可写时退 `ProgramData`；`AppFuncCompatibility` 补丁可用时调用在补丁内执行。
- [导出操作坐标](导出操作坐标.md) 可手动导入。导出所选操作的 X/Y/Z（mm）与 RX/RY/RZ，位置取 `ITxLocatableObject.AbsoluteLocation.Translation`，姿态取 `TxTransformation.RotationRPY_ZYX`（弧度，按参数换算度或保持弧度）。复合操作可递归收集子操作，只收 `ITxOperation`，焊点与几何不混入。保存为 `.xlsx`（复用 `XlsxWriter.Write`），保存路径由 `SaveFileDialog` 选出（反射调用，配方不引用 WinForms）；同时输出 Markdown 表格。
- [还原焊点位置](还原焊点位置.md) 可手动导入。对选中操作（含复合操作子操作）的焊点位置施加 `逆(参考系) × 当前`，使参考系落到世界原点、姿态与世界系对齐；参考系取 `TxFrame` / 设备 / 资源的 `AbsoluteLocation`（未绑定时提示），参考系对象本身不动。先预览表格，`apply=true` 才写回 `ITxLocatableObject.AbsoluteLocation`。
- [创建复合操作](创建复合操作.md) 可手动导入。操作根或操作父节点上 `CreateCompoundOperation(TxCompoundOperationCreationData)` 只能建 `PmCompoundOperation`（该创建数据及其内部实现都没有 `TypeName`，不再反射写入）。`PrStationProcess` / `PrLineProcess` 是 `PmProcess`（Process Designer twin）子类，仅在绑定已有 `TxTcProcess` 父节点、该父节点提供 `CreateTcProcess` 时才走 TC 路线：`TxTcProcessCreationData.TypeName` 默认 `Mfg0MEProcStatnRevision` / `Mfg0MEProcLineRevision`，可用 `tc_type` 覆盖；否则明确提示单机/该父节点不支持，不降级建 `PmCompoundOperation`。创建后回读 `PlanningRepresentation.PlanningType` 核对类型，`count` 支持批量与序号。

## 验证范围

测试位于同级 `TxTools.Local/tests/Agent/maintenance`，输出位于 `TxTools.Local/build/tests`。

- `RecipeGeometryPoseSdk.ps1` 使用真实 Markdown 解析、参数生成器和 PS 2402 SDK / C# 5 编译两份配方的全部下拉组合，并验证旧默认配方升级、备份、自定义保护、删除及运行记录保留。
- `Run-RecipeGeometryPose.ps1` 将实际配方代码运行在内存场景中，验证实体／曲面／Block 识别、组件遍历、父子选择去重、位置去重、同名异位创建、直接执行、中心预校验、创建失败清理，以及设备类别、内部对象所属设备、明确全研究范围、缺少姿态、失败恢复与恢复失败停止。

内存场景测试不替代 Process Simulate 中的实际工程验证。
