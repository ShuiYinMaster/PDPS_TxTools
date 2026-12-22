# PS 三角网格 → STP

`ExportByColorService.RunMeshToStepAsync` 在 PS 主线程逐资源采集三角面，写出毫米制 `cgr.mesh.v1` JSON。后台由独立 Python 进程读取清单、按同源共边分件、调用 `stl2step`、运行 OCCT 独立回读，并在所有资源全部分件通过后写出扁平装配 STP。

## 链路

1. `MeshStepSnapshotWriter` 复用 CGR 导出器的零面积过滤、顶点焊接和闭合壳绕序校正，将每个资源写成独立网格快照；不跨资源焊接。
2. `ps_mesh_to_stp.py` 调用 `meshstep.partition.components` 分件，并拒绝同源包围盒相交或嵌套的分件。
3. 每个分件先调用 `meshstep.pipeline.convert` 的 TrueForm；可选在引擎或独立回读失败时用 Verbatim 重试。输入审计失败不重试。
4. 独立 OCCT 进程检查实体、自由边、非流形边、体积及双向采样偏差，默认门槛 `0.02 mm`、每方向 `4096` 采样、每个外部进程 `180` 秒。
5. 全部通过后调用 `meshstep.assembly.combine` 写出 AP214 STP，并复查实体数、体积、质心和包围盒。成功后同时写出 `<输出>.report.json`。

## 部署

源码随插件保存：`ps_mesh_to_stp.py`、`meshstep/`、`tools/` 和 `backend.lock.json`。外部二进制运行时放在 `TxTools.Local/dependencies/mesh_to_step`：

```text
python/                 精简 Python 3.13 + OCP 8.0.1.1.0、VTK、NumPy
.runtime/v1.8.0/        stl2step v1.8.0 引擎及其运行 DLL
```

`MeshToStep.Build.targets` 将源码和二进制运行时复制到插件输出目录的 `MeshToStep/`。`meshstep.pipeline.backend` 运行前校验引擎和全部 DLL 的 SHA-256，摘要见 `backend.lock.json`。开发时可用 `TXTOOLS_MESHSTEP_ROOT` 指向另一份完整运行时。

二进制运行时只保留实际加载的 OCP、NumPy、VTK DLL/模块及 Python 标准库（不含测试集和类型存根）。启动加 `-B`，脚本同时设置 `PYTHONDONTWRITEBYTECODE` 供校验/装配子进程继承，因此部署目录不会生成 `__pycache__`。

## 边界

输出是源三角网格重建的实体，不是原 CAD 精确曲面或特征历史的恢复。当前输出不包含颜色、材质和原 CATIA 产品树；装配按资源/分件命名并保留已变换到导出坐标系的存储位置，不做布尔融合。同源多壳空腔分类和全局自交证明仍未实现，此类输入可能被拒绝。真实 PS / CATIA 端到端导入仍需在宿主环境验收。

## 离线回归

`stl2step` 上游为 MIT，随附 `LICENSE.stl2step.txt`；OCP/VTK/NumPy 的发行元数据随本地 Python 运行时复制。回归脚本位于同级 `TxTools.Local/tests/Tests/MeshToStep/StpExportRegression.ps1`，覆盖 C# 快照、进度回调、TrueForm 盒体、STP 替换发布、开放壳拒绝；另已验证 TrueForm 偏差失败后 Verbatim 回退以及关闭回退后的拒绝。
