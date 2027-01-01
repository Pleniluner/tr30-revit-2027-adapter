# TR30 Revit 2027 Adapter

把天正建筑 TR30（原面向 Revit 2025 构建）的 .NET 程序集转换为可在 Autodesk Revit 2027 中加载的互操作性适配工具。

English summary: community tooling to retarget Tangent TR30Arch assemblies built against the Revit 2025 API so they can load in Revit 2027. This repository contains source code only and does not distribute any Tangent, Autodesk or other proprietary binaries.

## 范围与声明

- 本仓库只包含适配工具、兼容层、验证插件与说明文档，不包含天正建筑、Autodesk Revit 或任何第三方的程序集、安装包、模型、样板、字体或授权文件。
- 使用前需自行拥有合法授权的天正建筑 TR30（2025 版本）与 Autodesk Revit 2027。使用或分发改写后的程序集前请核对当地法律与软件许可协议；本项目与天正、Autodesk 没有关联或官方认可关系。
- 请勿把改写后的天正程序集或模型文件上传到公开仓库或提供给未获授权的人。

## 项目组成

| 目录 | 作用 |
| --- | --- |
| `src/Tr30RetargetDn` | 基于 dnlib 的命令行程序，重写引用了旧 Revit 接口的程序集 |
| `src/TR30Revit2027.Shim` | 编译到 `TR30Revit2027.Shim.dll` 的兼容层，供重写后的旧调用使用 |
| `src/TR30Verify2027` | 可选的 Revit 诊断插件：检查兼容层、批量编译检查、样板新建工程测试 |
| `docs/VERIFICATION.md` | 适配规则、实测结果与已知局限 |

## 适配原理

TR30 2025 的程序集引用 `RevitAPI`、`RevitAPIUI`、`RevitAddInUtility` 25.0.0.0 和 `AdWindows` 5.0.3.1。工具只处理引用了这些旧版本的程序集，主要完成：

- 把引用的接口版本更新为 Revit 2027 的 27.4.0.0 与 `AdWindows` 5.4.6.3；
- 改写 Revit 2027 已删除或改名的调用（`ElementId` 构造与 `IntegerValue`、`SlabShapeEditor`、`Curve.Intersect`、`CreateEqualsRule` 等）；
- 修正混淆器留下的空操作数垃圾指令，并把空作用域的类型引用归回本模块，使改写后的程序集能重新写出；
- 保持元数据行顺序不变，避免程序内部硬编码的元数据令牌错位；
- 把改写后触发 `.NET Reactor` 完整性自检的参数为空、返回空的方法改为直接返回；
- 加固写回选项（保留类型、方法等元数据行编号与旧的最大栈信息）。

兼容层 `TR30Revit2027.Shim.dll` 为旧 `Curve.Intersect` 调用还原 Revit 2027 新接口的交点结果语义，并提供两参数的 `CreateEqualsRule` 包装。

## 构建

需要 Windows x64、.NET 10 SDK 和已安装的 Autodesk Revit 2027。

Revit 安装目录默认是 `C:\Program Files\Autodesk\Revit 2027`，可用 `-p:RevitInstallDir="..."` 覆盖。需要引用其中的 `RevitAPI.dll`、`RevitAPIUI.dll`。

在仓库根目录执行：

```powershell
$RevitDir = "C:\Program Files\Autodesk\Revit 2027"
dotnet build src/TR30Revit2027.Shim -c Release -p:RevitInstallDir="$RevitDir"
dotnet build src/Tr30RetargetDn -c Release
dotnet build src/TR30Verify2027 -c Release -p:RevitInstallDir="$RevitDir"
```

三个项目都可以单独构建。若本机默认平台不是 x64，请给两个 Revit 插件项目（`TR30Revit2027.Shim`、`TR30Verify2027`）加上 `-p:Platform=x64`。

## 使用流程

以下命令以 PowerShell 为例，先在仓库根目录设置路径。请先关闭 Revit，并保留一份天正 2025 原始目录不要改动。

```powershell
$RevitDir = "C:\Program Files\Autodesk\Revit 2027"
$TR30 = "D:\Tangent\TR30Arch"

# 1. 构建工具
dotnet build src/TR30Revit2027.Shim -c Release -p:RevitInstallDir="$RevitDir"
dotnet build src/Tr30RetargetDn -c Release
$shim = (Resolve-Path "src\TR30Revit2027.Shim\bin\Release\net10.0-windows\TR30Revit2027.Shim.dll").Path

# 2. 复制 2025 版本为新目录（不要改 2025 目录）
Copy-Item "$TR30\2025" "$TR30\2027" -Recurse

# 3. 重写目标目录中引用了旧接口的程序集
dotnet run --project src/Tr30RetargetDn -c Release -- `
  "$TR30\2025" "$TR30\2027" "$RevitDir\RevitAPI.dll" $shim 27.4.0.0 5.4.6.3

# 4. 部署兼容层
Copy-Item $shim "$TR30\2027\TR30Revit2027.Shim.dll" -Force
```

参数顺序：`<源2025目录> <目标2027目录> <RevitAPI.dll路径> <兼容层DLL路径> [Revit接口版本] [AdWindows版本] [是否只试运行(1/0)]`。试运行时传入 `1`，不会写出文件。

接着配置加载清单：

1. 把 `%APPDATA%\Autodesk\Revit\Addins\2025\!!!TgUIApp.addin` 复制为 `%APPDATA%\Autodesk\Revit\Addins\2027\!!!TgUIApp.addin`；
2. 用文本编辑器把清单里的 `\2025\` 全部替换为 `\2027\`；
3. 启动 Revit 2027。首次加载改写后的模块会出现“未签名的附加模块”提示，逐个选择“总是载入”；
4. 工程样板：可在 `Revit.ini` 的 `[DirectoriesCHS]` 段 `DefaultTemplate=` 开头加入
   `天正建筑样板=<TR30>\2027\样板\天正建筑样板.rte,`（`<TR30>` 替换为实际安装目录），或新建工程后手动浏览到该样板。

`TRConfig.ini` 与 `TGstart.exe` 不需要改动；TGstart 启动器仍按原始 2025 设置工作。

## 可选：验证插件

`src/TR30Verify2027` 用于在 Revit 2027 内部检查适配结果。它读取以下环境变量，未设置时使用括号内默认值：

- `TR30_DIR`：改写后的 2027 目录（`C:\Program Files\Tangent\TR30Arch\2027`）
- `TR30_VERIFY_LOG`：日志文件（插件 DLL 同目录下的 `revit-verify.log`）
- `TR30_TEMPLATE`：样板路径（`%TR30_DIR%\样板\天正建筑样板.rte`）
- `TR30_TEST_RVT`：测试工程另存位置（系统临时目录下的 `tr30-2027-test.rvt`）

把构建出的 `TR30Verify2027.dll` 路径写入 `%APPDATA%\Autodesk\Revit\Addins\2027\TR30Verify2027.addin`（可参考任意现有清单的 XML 结构，修改程序集路径与唯一 AddInId）。它会检查兼容层求交结果、加载 `Tg*` / `TangentExport*` / `THvac*` 程序集并对方法做批量运行时编译检查，然后等待一次空闲回调，用天正样板新建、保存并重新打开工程。验证完成后请移除该清单和 DLL，不要长期启用。

## 已知局限

详细记录见 [docs/VERIFICATION.md](docs/VERIFICATION.md)。

- 依赖 `TD_Mgd` 3.9.0.0 的 DWG 导出链路、依赖 Office Excel 互操作组件的导出链路，在原版 2025 环境同样缺少对应组件；
- Revit 2027 已删除电线材质类型 `WireMaterialType`，`TgTelSystem.dll` 中仍有少量引用未改写，若使用到电线材质设置可能报错；
- 个别内置文档组件对旧 `System.Web` 的引用与 Revit 2027 的 .NET 运行时不兼容，属附属组件，不影响启动与常规建筑建模命令。

## 许可

本项目代码采用 MIT 许可，见 [LICENSE](LICENSE)。第三方软件（天正建筑、Autodesk Revit、dnlib 等）各自遵循其原有许可。
