# LineToSolid — Curve-to-Solid Geometry / 曲线转实体

Draw paths or pick line, polyline and arc features to create rectangular or circular solids in Process Simulate.

在三维视口绘制路径，或拾取场景中已有的曲线特征。选择线槽的矩形截面或水管的圆形截面后，可在同一视口预览并生成。每个直段沿路径方向对齐。

## 功能特性

- **多特征并列独立处理**：可一次添加多个曲线特征（包括独立的圈圈、线段、折线、圆弧），每个特征按自己的内部顺序产生段，**不做跨特征拼接**
- **交互绘制**支持多条折线路径、闭环、撤销末点、断开另起、三维吸附及沿世界轴正交。每条绘制路径单独处理拐角，闭合路径包含首尾连接段。
- 自动识别 3 种特征类型：
  - **Polyline**：按节点拆为多段
  - **Line**：1 段
  - **Arc**：按"最大弦高"自适应细分为多段直线段（弦高越小，越接近真圆弧）
- 截面：**矩形（宽×高）** 或 **圆形（直径）**
- **长度方向 = 段方向**（无需用户选择，几何体局部 Z 轴对齐段方向）
- 每批生成在当前 PS 工程创建一个资源，包含直段实体及所选水管拐角过渡。
- 可在 PS 中 Ctrl+Z 撤销整批生成，也可在插件中清理上次生成物。

## 文件结构

```
LineToSolid/
├── LineToSolidCommand.cs   入口命令（TxButtonCommand）
├── LineToSolidForm.cs      主窗体（TxForm + TxToolStrip + 卡片 + 日志）
├── LineToSolidForm.Drawing.cs  视口绘制、工程切换与预览生命周期
├── PolylineReader.cs       多特征识别 + 段提取 + 圆弧离散
├── GeometryPreview.cs      路径和截面预览
├── GeometryBuilder.cs      几何体创建与姿态对齐
└── README.md
```

## 使用流程

1. 在当前 PS 工程打开 **TxTools → 创建线槽、水管**。
2. 在 **交互绘制** 中，可用原生坐标框拾取参考标高，再点击 **开始绘制**。在三维视口左键落点。空白处使用参考坐标系的世界 Z，默认是 0。开启吸附时，模型顶点和边提供三维坐标，正交选项沿世界 X、Y 或 Z 约束新段。
3. 绘制时可用 **撤销末点** 修正落点，按 **Esc** 或点 **断开另起** 开始下一条路径，点 **闭合路径** 连接首尾。双击或点 **完成绘制** 后可生成已确认的路径。
4. 使用已有曲线时，切换到 **拾取曲线**，在原生多选框中添加曲线或包含曲线的资源、零件。曲线弦高控制采样精度，默认 0.5 mm。
5. 选择 **矩形截面** 或 **圆柱截面**，调整参数并检查视口预览，再点 **生成线槽** 或 **生成水管**。水管预览显示直段，拐角过渡在生成时创建。大量直段使用中心线预览。

## 圆弧细分原理

设圆弧半径为 r，最大允许弦高为 s（用户输入），则每段所张的圆心角为：

```
θ = 2 · arccos(1 - s/r)
```

总扫掠角 / θ 向上取整得到段数 n，然后在圆弧平面内等分插值生成 n+1 个点、n 个直线段。

平面基底构造：
- 法线 normal 优先用特征自带的 Normal/Axis；缺失时用 `cross(start-center, end-center)` 推断
- 平面内基底：`e1 = normalize(start - center)`，`e2 = normalize(cross(normal, e1))`
- 圆弧上点：`p(t) = center + r·cos(sweep·t)·e1 + r·sin(sweep·t)·e2`，t ∈ [0, 1]

## 姿态对齐原理

对每个段 `seg`：
- 段方向 `dir = normalize(End - Start)` → 作为局部 Z 轴
- 取辅助轴 `aux`：当 `|dir · worldZ| > 0.99` 时用 `worldX`，否则用 `worldZ`
- 局部 X = `normalize(aux × dir)`，局部 Y = `normalize(dir × localX)`
- 平移 = 段中点
- 组装 4×4 齐次矩阵 → 构造 `TxTransformation` → 赋给几何体 `AbsoluteLocation`

矩形/圆形截面对绕长度轴的旋转不敏感（圆完全对称，矩形 180° 周期），所以 X/Y 的具体朝向不需要参数化。

## 编译配置

- 目标框架：与 PS 2402 SDK 匹配（通常 .NET Framework 4.7.2 / 4.8）
- 引用程序集：
  - `Tecnomatix.Engineering.dll`
  - `Tecnomatix.Engineering.Ui.dll`
  - `System.Windows.Forms`
- 输出：DLL，放入 PS 插件目录后由 PS 加载

## 编译时必看的几个 TODO

代码遵循"未验证就不写死"的既有约定，所有不确定 API 都用反射 + try/catch 多路径回退：

### 1. 多段线顶点属性名（PolylineReader）

按 `Vertices → Points → ControlPoints → GetVertices() → GetPoints()` 顺序探测。首次运行时看日志判断哪条路径生效，再固化。

### 2. 圆弧特征属性名（PolylineReader）

按以下候选名探测：
- 圆心：`Center`
- 半径：`Radius`
- 起止：`StartPoint`/`Start`、`EndPoint`/`End`
- 法线：`Normal`/`Axis`
- 扫掠角：`TotalAngle`/`Angle`/`SweepAngle`

PS 2402 的 `TxArcFeature` 实际属性需要在 IntelliSense 中确认；首次运行看日志即可锁定。

### 3. 几何体创建 API（GeometryBuilder）

两条主路径回退：
- `TxApplication.ActiveDocument.PolyhedronOperations.CreateBox / CreateCylinder`
- `TxApplication.ActiveDocument.PhysicalOperations.CreateBox / CreateCylinder`

配合数据类：
- `TxBoxCreationData`（属性 Name / SizeX / SizeY / SizeZ）
- `TxCylinderCreationData`（属性 Name / Radius / Height）

**强烈建议**：编译第一次失败时根据 IntelliSense 锁定 PS 2402 的实际类型名与方法签名，把 `GeometryBuilder` 中 dynamic 路径替换成强类型调用，以提升性能与可读性。

### 4. UndoManager 接口

`SceneUndoScope` 使用 PS 2402 的 `StartTransaction()` / `EndTransaction()`，并绑定原文档和管理器。无法开启事务则停止写入；不清空历史。

### 5. LineToSolidCommand 的 GUID

`LineToSolidCommand.cs` 顶部 `[Guid("...")]` 是占位字符串（且包含非法字符），**必须用 VS Tools → Create GUID 重新生成**替换。

## 与既有 TxTools 的一致性

- 卡片化 GroupBox + FlowLayout/TableLayout
- `SystemFonts.DefaultFont` 统一字号
- `FlatStyle.Flat` 按钮（`TxToolStrip` 默认就是 Flat）
- 顶部 `TxToolStrip` 工具条
- 底部可折叠日志面板
- UndoScope 包裹整批操作，Ctrl+Z 撤销场景批次；不提供自动回滚

## 已知限制 / 后续可扩展

- 不支持跨特征拼接（按确认范围"独立处理"）
- 圆弧法线在父变换下未做严格旋转重映射；若特征本身已经在世界坐标系下表达则无影响
- 截面恒定，不支持沿段变截面
- 圆弧只支持平面圆弧；如果是螺旋线一类的特征，需要扩展 PolylineReader
- 后续可加"颜色选择"下拉给生成的零件着色
- 后续可加"段过短跳过阈值"暴露到 UI（当前固定 1e-6）

## 界面与构建

窗口接入 `PickAwareTxForm`。曲线列表拾取中按 Esc 保留已选特征并退出拾取。退出绘制、切换路径来源、切换工程和关闭窗体时会解除视口事件绑定，工程切换时同时清除原工程的草稿与曲线列表。

本模块随 `TxTools.csproj` 构建。环境与注册方式见 [项目 README](../README.md)。

公共拾取实现位于 `SRC/PickFocus.cs` 和 `SRC/PickAwareTxForm.cs`；焦点回归位于独立测试目录。测试使用 SDK 控件替身和真实 WinForms 焦点/键盘消息，仍需在 PS 内确认实际拾取效果。

## 撤销与恢复（2026-10-07）

整批几何生成使用 `SceneUndoScope`。**清理上次生成**仅处理当前工程中本窗口记录的最近一批对象。创建或设置失败的空容器会尝试清理。部分生成时可保留草稿，清理已有生成物后调整参数并重试。

详见 [统一撤销与恢复说明](../docs/undo-safety.md)。
