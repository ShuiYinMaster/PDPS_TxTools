# WeldGunDefiner — X-Type Weld Gun Kinematics / X 枪运动学定义

Create X-type weld-gun links, joints, poses and drive relationships through a Process Simulate kinematics wizard.

通过向导在 Process Simulate 中快速创建 X 型焊枪的运动学定义和驱动关系。

## 命令

- `X 枪运动学`

## 向导流程

1. 选取焊枪设备根节点（Component 层级），检测并按需启用运动学建模状态。
2. 选取 O/A/C 铰点、静电极帽、动电极帽、TCP 及 Link 几何体。
3. 根据几何点计算机构参数，确认臂长、开口、活塞行程、磨量等数值。
4. 预览并确认 J1、J2、`input_j1` 等关节名称和公式。
5. 生成 Link、Joint、Pose、限位和驱动链，查看生成摘要后完成。

## 功能特点

- 使用三点投影建立机构参考平面并计算铰点几何关系。
- 新建机构使用 `base_link` 作为固定枪体，兼容载入旧版 `fixed_link`。固定枪体允许留空。创建前先确定静、动电极帽及各运动件的归属，目标设备中其余可绑定几何自动归入 `base_link`。整件选中时不重复收集子几何，部分选中时只收集未分配部分，独立子设备不参与自动归组。
- 生成曲柄滑块到动臂的 RPRR 驱动链。
- 支持 OPEN 状态适配：厂家模型处于最大开口状态时，可先驱动回闭合并重新定义零位/限位。
- 自动创建或使用焊枪 TCP Frame，并将焊钳模型几何体绑定到对应 Link。
- 提供 SDK 诊断和日志，便于定位 Joint/Link 创建失败。

## 注意事项

- 生成会修改焊枪设备的运动学模型；执行前建议复制设备或保存文档。
- O/A/C 点、静/动电极帽和 TCP 必须选取正确，错误几何会导致参数或开口量失真。
- 需要确认焊枪处于允许运动学建模的状态；向导会提示并可尝试启用。
- 生成后应检查关节方向、限位、TCP 位置以及 OPEN/CLOSE 运动是否符合实际焊枪。

## 主要文件

- `WeldGunDefinerCommand.cs`：命令入口。
- `UI/WeldGunWizardForm.cs`：四步创建向导。
- `Core/WeldGunService.cs`：模型收集、参数计算和生成编排。
- `Core/Rprrbuilder.cs`：RPRR 运动学结构和公式生成。
- `Core/PsSdkHelper.cs`：PS SDK 对象、Frame、Joint 和 Link 辅助。
- `Math/GunMechanism.cs`：几何和机构计算。

## 界面与构建

运动学向导接入 `PickAwareTxForm`，TCP 对象框接入 `PickFocus`。各步骤拾取中按 Esc 保留已有选择并退出；机构参数、关节和驱动公式生成逻辑沿用现有实现。

本模块随 `TxTools.csproj` 构建。环境与注册方式见 [项目 README](../README.md)。

公共拾取实现位于 `SRC/PickFocus.cs` 和 `SRC/PickAwareTxForm.cs`；焦点回归位于独立测试目录。测试使用 SDK 控件替身和真实 WinForms 焦点/键盘消息，仍需在 PS 内确认实际拾取效果。

## 撤销与恢复（2026-10-07）

TCPF、运动学、姿态和焊钳定义纳入场景撤销分组。仅清理带 TxTools.RprrOwner 标记的已有关节；未标记的同名关节/Link 不自动接管，需用原生命令确认旧机构。失败如有部分变更，使用 Ctrl+Z；不宣称自动恢复旧机构。

详见 [统一撤销与恢复说明](../docs/undo-safety.md)。
