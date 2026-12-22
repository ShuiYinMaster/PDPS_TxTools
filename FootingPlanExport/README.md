# 截面导出

TxTools 主程序集中的 PS 2402 按钮：`TxTools.FootingPlanExport.FootingPlanExportCommand`。

界面只包含 Z 距离输入、导出按钮、一条细进度条和进度条下方的阶段文字。距离单位 mm，以全局 Z=0 为基准，正值向上、负值向下，默认值 +3；截平面平行于全局 XY。无需选择设备，也不读取当前选择集。窗口只保留关闭按钮、不显示图标，避免窄窗口在 PS 皮肤和高 DPI 下把右上角按钮挤出客户区。

Z 距离落在场景可见包围盒之外时直接报错并给出实际范围，不进入场景写入。

截面轮廓从图形视图里取，不再执行原生命令、不弹窗：

1. 创建并激活临时截平面（`PhysicalRoot.CreateSection`），关闭原有激活截平面，打开 `ShowContours`，按 Clip 开、Clip 关两种状态各刷新一次（`UpdateContours` + `RefreshDisplay`）。
2. 轮询 `TxGraphicSectioningUtilsEx.GetPrimaryComponent(图形视图, 截平面)`，取到的就是 `DnSectionCommands.CUiSecSaveContourAsComponentCmd` 内部使用的那一个截面组件（`TxGraphicViewer` 本身是 `TxViewerControl` 并实现 `ITxGraphicSectioning`，走的是 `TxGraphicSectioningUtilsImpl.GetPrimaryComponent(viewerId, sectionImpl)`）。轮询条件换成组件本身，不再依赖原生命令的 enabler。
3. 用 `EngineeringInternalExtension.TxDocumentEx.SaveCollectionToJtAssembly` 把该组件写成 JT：`TxRose.saveCollectionToJtAssembly` → `appApproxCollectionExportToJT`，与 PS 自身“导出到 Vis”以及截面保存对话框背后用的是同一个近似几何导出，只是目标路径由插件给出，JT 10.6 单文件、不含精确 B-rep。
4. 内部导出不可用时（缺少 `EngineeringInternalExtension.dll`）回退到公共 SDK：`ITxStorable.StorageObject` → `TxLocalStorage.SaveComponent()`，由 `appLocalComponentSave` 返回 JT 全路径；组件在库中时改读 `TxLibraryStorage.FullPath`。

不执行 `DnSectionCommands.CUiSecSaveContourAsComponentCmd`：它最后一步是 `ComponentOperations.CopyComponentToLibrary`（原生交互命令），必然弹出 “Save Component As”，只能用后台线程监视窗口并代填路径。这里直接取组件，整条链路无窗口、无人工确认。

`TxPhysicalRoot.CreateSectionCut`（`apiSectionComponentCreateSectionCutAsLocalComponent`）在 2402 实测直接抛 `SEHException`，PS 自身命令也不使用它，已弃用。

写出的 JT 先校验文件头，再复制到 `FootingPlan_<GUID>.cojt/FootingPlan.jt` 交给转换器。临时截平面在 `SceneUndoScope` 内创建并在结束时删除，原有截平面与图形视图选项恢复；截面组件属于图形视图，不由插件删除。删除失败会把缓存标记为不可信并阻止下一次导出。运行日志位于缓存目录的 `export-progress.log`，逐个记录分支结果与失败原因。

场景对象与缓存文件的名称使用纯 ASCII（`FootingPlane_<GUID>`、`FootingPlan_<GUID>.cojt`、`FootingPlan.dxf`），避免 JT 存储在中文名称下走 Unicode→ANSI 转换后退化为问号。交给用户的 DXF 使用默认名 `<文档名>_<yyyyMMdd>_<序号>.dxf`：文档名取当前研究名，取不到时用工程文件名，再退回 `FootingPlan`；非法文件名字符替换为下划线；序号按目标目录中已有的同名前缀文件递增（两位起），不会覆盖上一次导出。

转换时显示进度；完成后自动弹出标准 DXF 保存对话框。成功保存、校验并确认临时场景引用已移除后，清理本次 COJT 缓存，并显示最终 DXF 路径。取消保存时保留转换结果，再点同一导出按钮可重新选择保存位置。错误详情写入缓存中的 error.log；保存阶段错误优先显示，清理错误追加显示。

SDK 调用只在 PS UI 线程执行，使用主项目 SceneUndoScope 管理临时场景变更；独立转换器异步执行。关闭正在工作的窗体会请求取消，当前 SDK 调用结束后响应。

主项目通过 tools/Build.ps1 编译。转换器源码在 Converter，运行依赖在同级 TxTools.Local/dependencies/footing-plan-export/converter。重建转换器使用本模块 BuildConverter.ps1。主项目构建目标将完整运行目录复制到输出的 FootingPlanExport/converter，部署时须与 TxTools.dll 一同更新。运行需要 PS 已连接；近似 JT 导出依赖 PS 自带的 `EngineeringInternalExtension.dll`（引用指向 `ProcessSimulateDllDir`，不复制到输出目录，运行时使用 PS 已加载的那一份），缺失时自动回退到 `TxLocalStorage.SaveComponent()`。

JT 转换支持小端 JT 10.6、非量化 XYZ Polyline、毫米单位及单 LOD，其他表示明确报错。输出 DXF 为毫米制 1:1，回读核对顶点、数量、单位与开闭状态。

平面性校验在 `--plane-tolerance` 之上叠加两个 float32 ULP：JT 顶点按 float32 存储，20 m 尺度的工程即使几何严格共面，高度也会有约 0.002 mm 的抖动，固定 0.001 mm 会把有效文件判成“非共面”。容差只随坐标量级增长，混合平面仍然会被拒绝；判定为共面且平行于 XY 时保留绝对 XY 坐标，不做旋转。

插件按本次场景可见包围盒算出 `0.01 mm` 与 `2.5×float32 相对精度` 中的较大值，显式传给转换器，因此即使目标机器上的 `JtToDxf.exe` 没有同步更新也不会误判。`export-progress.log` 会记录转换器的修改时间、大小与本次平面容差，便于核对部署版本。

闭合多段线如果整体构成一个完整圆，转换器输出 CIRCLE 实体。判定同时满足四个条件：顶点数不少于 `--circle-min-points`（默认 16）；所有顶点到拟合圆的径向偏差不超过 `--circle-tolerance`（默认 0.1 mm）；顶点确实绕圆心一周（无 ≥180° 的角度缺口）；弦长不超过 `2r·sin(π/点数)·1.25` —— 最后一条用来否决六边形、八边形、方形这类「顶点同样落在圆上」的真实多边形。拟合用 Kåsa 代数最小二乘加径向距离 Gauss-Newton 精修。`--no-circles` 关闭该行为。回读阶段对每个 CIRCLE 重新计算原始顶点到圆心距，偏差超过该圆自己的容差即判失败。

拟合以完整轮廓为单位，优先派发顶点较多的轮廓，短轮廓合批处理。默认最多使用 12 个工作进程，并为宿主保留一个逻辑处理器。待拟合顶点少于 1500 时自动串行，命令行可用 `--workers 1` 进行串行对照。拟合进度只统计需要处理的非整圆轮廓。主进程按原始顺序写入 DXF。

圆弧搜索根据原有弦长限制与径向容差计算转角范围，排除超出范围或包含明确反向转折的候选。其余候选仍通过最小二乘拟合及原始点复验。圆的回读校验使用截平面内的径向误差，平面法向残差在投影阶段单独校验。

拟合出的直径落在整数附近时取整，判定窗口为 `max(--snap-tolerance, --snap-relative × 直径)`，默认 0.2 mm 与 0.02%。超出窗口时保持原值。取整后按新半径重新计算顶点偏差，并用于回读校验；`--no-snap` 可关闭取整。

圆的径向判定在绝对容差之上再给一个相对窗口：`min(max(--circle-tolerance, 0.01 × 直径), 5 × --circle-tolerance)`。细分后的孔不是理想圆，14 mm 的孔常有 0.12 mm 形状误差，固定 0.1 mm 会漏判；上限保证椭圆仍然通不过。`--circle-relative` 调整该比例。

非圆的闭合多段线保持为**一条**闭合 LWPOLYLINE，并优先把直线段与圆弧段表达成 bulge：圆角变成「顶点 + 凸度」，一块 40×40、R5 圆角的地脚板从 27 个顶点降到 8 个，仍然是一个可编辑的实体。拆分不出直线/圆弧时退回纯顶点简化（Douglas-Peucker 去掉直线边上的冗余过渡点，密排矩形 80 点收敛到 4 个角点）。两条路径都用原始顶点回验：每个原始点到折线（含 bulge 圆弧）的最短距离必须不超过 `--shape-tolerance`。开口多段线才按 `LINE / ARC` 拆分：预简化用一半容差，种子生长到覆盖 `--arc-min-angle` 后再扩张，DXF 的 ARC 恒为逆时针（顺时针链自动交换起止角）。拆分只在「实体数 ≤ 原始段数的一半」时采用，否则保留原多段线。

正式测试位于同级 TxTools.Local/tests/footing-plan-export；本地输出和回归结果位于 TxTools.Local/build。

## 转换校验与失败诊断

拟合圆弧的扫角必须严格小于 360 度；跨整圈点列按可验证的短弧与直线重新分段，无法拟合时保留折线。角度范围校验对起点和终点均使用数值容差，避免浮点归一化将起点误判为 360 度之外。`--no-shapes` 与 `--no-circles` 可用于保留原始二维折线。

转换失败时保留缓存和 error.log，错误窗口提供“打开 JT 所在文件夹”，在资源管理器中定位并选中本次使用的缓存 JT；尚未生成 JT 时提供“打开缓存文件夹”。主窗口仍只包含距离输入、导出按钮和进度条。
