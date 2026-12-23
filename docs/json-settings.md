# 插件 JSON 配置兼容性

## 运行时

PS 2402 自带 Json.NET 13.0.3，项目按 13.0.4 编译。两者的程序集标识相同，PS 可能优先加载宿主副本。插件不要替换宿主的 DLL，也不要调用单参数的 `JToken.ToString(Formatting)`。消息使用 `JsonConvert.SerializeObject(value, formatting)`，配置使用 `SRC/JsonSettingsFile.cs`。新增依赖时检查编译产物的成员引用。

## 文件约定

| 配置 | 读写规则 |
| --- | --- |
| TxRender preferences.json | 无版本号按第一版读取，写入整数 schemaVersion 1。保留 options 下的未知字段。只有工程和几何键一致时才合并 model，切换工程时整组替换。 |
| 围栏、线槽和水管、资源导入、Agent 偏好 | 继续使用原路径及字段。保留未知顶层属性，围栏 Parameters、线槽 Tray 和管道 Pipes 也保留下一层未知属性。 |
| 焊点标注样式 | 继续使用原 Version 字段和缩进。 |
| 资源库 | libraries.json 保持字典结构，按目录键更新。suppliers.json 保持数组结构，供应商和模型版本对象通过 JsonExtensionData 保留附加字段。工位模板各自独立写入。 |

- 新增可选字段时为旧文件提供默认值。数组和可编辑字典整体替换，避免已删除的项目重新出现。不要在所有层级无条件递归合并。遇到字段含义变化或类型变化时，先写明确的转换和回归用例。已发行且不检查版本号的插件仍可能覆盖新格式，破坏性变更应使用新文件名并只读导入旧文件。
- 对象配置通过 `Update` 加锁、重读、校验版本，再将完整内容写入同目录独立临时文件并替换。参与该机制的实例顺序写入，同一项以最后写入为准。未知版本或 JSON 解析失败时保留原件。TxRender 在载入失败后暂停本窗口自动保存。修复文件后重新打开面板。
- 传输计划、运行状态、导出报告和网格快照有自己的格式与生命周期，不套用偏好配置的合并规则。

## 验证

在 Windows PowerShell 或 PowerShell 7 中传入编译好的插件、PS 的 eMPower 目录、Visual Studio 自带的 Mono.Cecil 和待测 Json.NET 路径。以下变量分别指向 Release 目录、eMPower 目录和 Visual Studio 安装根目录。

```powershell
$hostJson = Join-Path $psDir 'Newtonsoft.Json.dll'
$buildJson = Join-Path $release 'Newtonsoft.Json.dll'
$cecil = Join-Path $vs 'Common7\IDE\Extensions\TestPlatform\Extensions\Mono.Cecil.dll'
.\tools\Test-JsonCompatibility.ps1 -Plugin (Join-Path $release 'TxTools.dll') -PsDir $psDir -JsonDll $hostJson,$buildJson,$hostJson -CecilDll $cecil
```

脚本逐项核对插件的 Json.NET 成员引用，在独立 .NET Framework 进程中轮流读写同一组临时配置。宿主验收还需在对应 PS 版本中打开 TxRender、改变光照和隐藏状态、关闭再打开面板，并在另一个工程中确认模型状态不会串用。
