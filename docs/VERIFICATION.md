# 适配记录与验证

记录日期：2027-01-01

## 环境

- Windows x64
- Autodesk Revit 2027.4.0.31（RevitAPI / RevitAPIUI / RevitAddInUtility 27.4.0.0，`AdWindows` 5.4.6.3）
- 天正建筑 TR30Arch 原 2025 目录保持不变；另建 2027 目录（由 2025 完整复制，1376 个文件，约 725 MB）
- 共 30 个引用了旧接口的程序集被重写，其余 34 个文件跳过，错误 0

## 重写规则

| 旧接口 / 问题 | 处理方式 |
| --- | --- |
| 程序集引用版本 25.0.0.0 / 5.0.3.1 | 更新为 27.4.0.0 / 5.4.6.3 |
| `new ElementId(int)` | 在构造前插入 `conv.i8`，改为调用 `ElementId(long)` |
| `ElementId.get_IntegerValue()` | 改为 `get_Value()`，并在调用后插入 `conv.i4` |
| `Floor.get_SlabShapeEditor()` | 改为 `GetSlabShapeEditor()` |
| `SlabShapeEditor.DrawPoint`、`DrawSplitLine` | 改为 `AddPoint`、`AddSplitLine`（仅处理返回值紧接 `pop` 的调用） |
| `Curve.Intersect(Curve)`、`Curve.Intersect(Curve, out IntersectionResultArray)` | 改为调用兼容层 `TR30Revit2027.RevitCompat.Intersect` 的两个重载 |
| `ParameterFilterRuleFactory.CreateEqualsRule(ElementId, string, bool)` | 弹出 bool 参数，改为调用两参数重载 |
| `.NET Reactor` 完整性自检 | 将含 `tampered` 字面量的无参空返回方法改为直接返回 |
| 混淆器遗留的空操作数指令 | 改为 `nop` |
| 空 `ResolutionScope` 的类型引用 | 归到当前模块，避免保留元数据行号写出时失败 |
| 元数据与栈布局 | 写出时使用 `PreserveRids | PreserveAll | KeepOldMaxStack` |

## 实测结果

- **启动**：移除验证插件后的干净启动没有任何未签名提示。最新日志（`journal.0016.txt`）中 `tangentUIApp`、`天正菜单`、`a`（TgPipe）、`TgUtility`、`c`（THvacCalTools）、`TgCommon` 六个外部应用全部 `API_SUCCESS`，按钮与清单指向 `TR30Arch\2027` 目录。日志中另有各天正程序集的 `Assembly version conflict in some references` 警告，与 D5、Horizun 的同类警告一致，已测功能不受影响。
- **兼容层**：在 Revit 2027 内用两条线段实测：
  - 单结果求交返回 `Overlap`；
  - 详细求交返回 `Overlap`，结果数量 1，交点 `(5, 0, 0)`，参数 5，无错误。
- **全量模块与方法检查**：加载 36 个模块，146684 个方法在 Revit 2027 运行时编译通过；失败 23 个、依赖加载失败 279 个，均非 Revit 接口问题。
- **工程实测**：用 `天正建筑样板.rte` 在 Revit 2027 中新建工程成功（59 个视图、2 个标高），另存为 `tr30-2027-test.rvt`（13,398,016 字节）并重新打开成功，窗口标题为 `tr30-2027-test.rvt - 楼层平面: 建模-楼层1`。
- **命令实测**：通过界面自动化调用天正“绘制轴网”按钮，成功打开“轴网”设置对话框（含间距、个数列表以及确定、取消按钮）；点击“确定”后对话框正常关闭，Revit 响应正常，日志中没有异常或缺失方法错误。本轮未完成实际轴网的放置（未输入轴距数据）。
- **优化器写回比对**：使用 NuGet `dnlib` 5.0.0 构建后的工具做只读试运行，30 个程序集的改动计数（引用、接口调用、清理指令等）与最初验证运行逐行一致。
- **dnlib 5.0.0 写出检查**：在隔离目录生成 30 个程序集，全部通过独立 .NET 10 进程的模块初始化测试；`TgUtility.dll` 的类型引用数量（742）与关键引用编号（58 号 `UIControlledApplication`）与已验证版本一致。最初在 Revit 2027 内完成的启动、样板与命令实测使用的是同一份源码配合 dnlib 1.6.0 构建的工具。

## 已知局限

以下均不属于 Revit 接口缺失，和启动、样板、轴网等已测功能无关：

- **运行库编译失败 23 个**：其中 20 个来自 `TgPub` 内置 Aspose 文档组件对旧 `System.Web` 类型的引用；1 个旧版调试监听接口 `Debug.get_Listeners`；1 个 Revit 2027 已删除的电线材质类型 `WireMaterialType`（位于 `TgTelSystem.GetAllWireMaterialType`）；1 个 `Tangent.Serialize.Bim.Client` 的嵌套类型解析问题。
- **依赖缺失 279 个**：273 个来自 `TD_Mgd` 3.9.0.0（`TgCommon` 的 DWG 导出链路，2025 版本同样没有该文件）；6 个来自 `Microsoft.Office.Interop.Excel`（房间面积统计导出相关）。
- `TgTelSystem.dll` 仍有 2 处对已删除电线材质接口的引用未改写，若使用到电线材质设置可能报错。

涉及 DWG 导出、Excel 导出、电线材质的功能未做实测验证。

## 回退

- 天正 2025 目录与 2025 快捷方式不做任何改动；删除 2027 目录、删除 `%APPDATA%\Autodesk\Revit\Addins\2027\!!!TgUIApp.addin` 即可停用。
- 修改 `Revit.ini` 加入样板项前应保留备份。
- 若同时存在 T30 AutoCAD 版等独立产品，与本项目无关，不受影响。
