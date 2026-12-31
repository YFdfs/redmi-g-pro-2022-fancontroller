# Redmi G PRO 2022 FanController
让ai写了个比官方控制台好用的东西，应该不会有什么太大的问题，建议把CPU温度墙设为87度最佳

适用于 Redmi G PRO 2022 的风扇调速、自定义曲线、功耗上限 / 温度墙（以上功能仅限锐龙版）、性能模式、显卡模式、
CPU 睿频控制工具（WinUI 3 / .NET 8）。

| 机器 | 支持程度 |
| --- | --- |
| Redmi G PRO 2022 锐龙版 | 完整功能 |
| Redmi G PRO 2022 酷睿版 | 仅支持基础功能，无控制风扇功能 |

![首页（主界面）](docs/screenshot.png)

## v1.3 更新要点

- **一条曲线 / 两条曲线**：曲线页可在「一条曲线管两个风扇」和「每个风扇一条曲线」之间切换，
  统一控制时两路取 CPU/GPU 中较高的温度，目标转速也一致；两条曲线时按各自传感器的温度分别算。
- **风扇控制校准**：整块 EC 地址扫描 + 打分 + WMI 复核 + 写回显校验；运行中每 5 秒自检，
  EC 复位导致地址漂移时能自动修复，并在设置页「诊断」卡片常驻一行「EC 映射：…」。
- **配置收敛**：界面设置统一进 `ui.ini`（含两条曲线），EC 映射 `ec-map.cfg`，日志统一进 `log\`
  （`app.log`、`crash.log`、`ec-repair.log`、`events\`）。
- **温度与功耗**：CPU/GPU 温度优先读 BIOS WMI（读不到再回退 EC）；CPU 封装功耗加了量程过滤，开机不再显示乱码数字。
- 版本号 1.3；修复了旧版 ≥95 °C 提示写「固定 5000 RPM」的错误文案（实际是 6000 RPM）。

## EC 读数异常时：「风扇控制校准」

EC 里「温度 / 风扇转速 / 目标转速 / 设定档位」的地址不再写死在程序里。
首次启动（程序目录没有 `ec-map.cfg` 时）会自动校准：**只读**扫一遍 EC 的 `0x0000–0xFFFF`（约 10 秒），
按「温度点邻域一起跟着变、和风扇转速对得上」打分，选出 4 个相邻的风扇地址 + 1 个温度地址，
再用 BIOS WMI（功能 9）的读数复核一遍（温度 ±3 °C、转速 ±250 RPM），写回显再验一次，
通过的地址写进 `ec-map.cfg`，立刻生效，以后启动继续用。
运行期间每 5 秒自检：温度读数突然为 0/离谱、转速和设定档位对不上时，会用 WMI 做裁判重新找地址，
自动修复后写回 `ec-map.cfg`，并在 `log\ec-repair.log` 留痕（只读全扫 + 少量写回显，平时零额外流量）。
如果「运行诊断」显示「EC 通了但读不到温度」，或温度 0°C、风扇转速为 0 或过于离谱，
可在设置页「其他」里点「风扇控制校准」重新扫描；或者删掉 `ec-map.cfg` 后重启程序，它会重新自动校准。

## 下载

到 [Releases](https://github.com/YFdfs/redmi-g-pro-2022-fancontroller/releases/latest) 下载。
两个版本功能相同，**按需选一个，不要同时运行**：

| 文件 | 说明 |
| --- | --- |
| `REDMI-G-PRO-2022-FanController-v1.3-Service.zip` | **Service 版（推荐日常使用）**：普通权限界面 + `FanService` 后台服务 + `FanHotkey` 热键助手；首次使用先去程序的设置安装服务。 |
| `REDMI-G-PRO-2022-FanController-v1.3-Direct.zip` | **Direct 版**：单个程序，启动时弹 UAC，以管理员身份直接读写 EC / SMU；不需要安装服务。 |

两个包都是**框架依赖发布**：解压后各约 35 MB。目标电脑需要先装好 [.NET 8 桌面运行时（x64）](https://dotnet.microsoft.com/download/dotnet/8.0) 和 [Windows App Runtime 1.8 安装包](https://aka.ms/windowsappsdk/1.8/1.8.250907003/windowsappruntimeinstall-x64.exe)（72 MB），外加 [PawnIO](https://pawnio.eu) 驱动。缺运行时不用猜：程序启动时会弹中文提示，写清缺什么、点「是」直接下载安装包。压缩包里已带 PawnIOLib.dll、LpcIO.bin、RyzenSMU.bin，详见压缩包内的「使用说明.txt」。

## 目录

| 目录 | 作用 |
| --- | --- |
| `FanWinUI` | 界面（WinUI 3 / .NET 8）。**同一套界面源码编译出两个变体**： |
|   | · 默认（Service）：`AssemblyName=FanUi`，通过命名管道把操作交给 `FanService` 服务； |
|   | · `-p:Variant=Direct`（Direct）：`AssemblyName=FanUiDirect`，内嵌编译 `FanService\Kernel\*.cs` 与 `FanService\Shared\*.cs`，进程自身以管理员身份直接读写 EC/SMU；exe 清单为 `app.direct.manifest`（requireAdministrator）。 |
| `FanService` | Windows 服务（LocalSystem）。`Kernel\` = 重写后的风扇内核（EC 端口、温度、曲线、保护、内存清理、GPU 温度），`Shared\` = Ryzen SMU / Bitland WMI / 睿频开关，`Dispatcher.cs` = 管道命令分发。 |
| `FanHotkey` | Service的提权热键监听助手（键盘钩子挂在管理员进程里，管理员窗口在前台时也能收到快捷键）。 |

## 构建（需要 .NET 8 SDK，Windows 10 19041+，x64）

Service（默认）：

```powershell
cd FanWinUI
dotnet build FanWinUI.csproj -c Release -p:Platform=x64
# 输出：bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\FanUi.exe 等
dotnet build ..\FanService\FanService.csproj -c Release -p:Platform=x64
dotnet build ..\FanHotkey\FanHotkey.csproj -c Release -p:Platform=x64
```

Direct（Direct 变体）：必须单独指定 obj / bin，避免和Service共用中间文件（XAML 生成代码重名）：

```powershell
cd FanWinUI
dotnet build FanWinUI.csproj -c Release -p:Platform=x64 -p:Variant=Direct `
  -p:BaseIntermediateOutputPath=obj\direct\ -p:BaseOutputPath=bin\direct\
# 输出：bin\direct\x64\Release\net8.0-windows10.0.19041.0\win-x64\FanUiDirect.exe 等
```

### 发布（框架依赖）

发布产物约 35 MB，目标机需预装 .NET 8 桌面运行时（x64）与 Windows App Runtime 1.8：

```powershell
cd FanWinUI
dotnet publish FanWinUI.csproj -c Release -r win-x64 --self-contained false -p:PublishDir=..\out\Service\
dotnet publish FanWinUI.csproj -c Release -r win-x64 --self-contained false -p:Variant=Direct `
    -p:BaseIntermediateOutputPath=obj\direct\ -p:PublishDir=..\out\Direct\
cd ..
dotnet publish FanService\FanService.csproj -c Release -r win-x64 --self-contained false -p:PublishDir=..\out\Service\
dotnet publish FanHotkey\FanHotkey.csproj -c Release -r win-x64 --self-contained false -p:PublishDir=..\out\Service\
```

`dotnet publish` 不会复制 `App.xbf` / `MainWindow.xbf`（它们在 `obj\<配置>\…\win-x64\` 下由 XAML 编译器生成），
打包时要手动从那里拷到程序目录，否则启动会 `XamlParseException`。

## 运行时文件

发布目录需要以下运行时文件（`dotnet publish` 会给一部分，其余从 `dist` 或 PawnIO 安装目录取）：

- 界面运行时：`App.xbf`、`MainWindow.xbf`、`Microsoft.WinUI.dll`、`Microsoft.Windows.SDK.NET.dll`、
  `Microsoft.WindowsAppRuntime.Bootstrap.dll`、`Microsoft.WindowsAppRuntime.Bootstrap.Net.dll`、
  `Microsoft.InteractiveExperiences.Projection.dll`、`WinRT.Runtime.dll`、`System.Management.dll`、`app.ico`
- PawnIO：`PawnIOLib.dll`（来自 PawnIO 安装目录 `C:\Program Files\PawnIO\PawnIOLib.dll`）、
  `LpcIO.bin`（PawnIO 的 LpcIO 模块）、`RyzenSMU.bin`（PawnIO 官方 RyzenSMU 模块）
- Service另有：`FanService.*`、`FanHotkey.*`、`安装服务.bat` / `install-service.ps1`、`安装热键.bat` / `install-hotkey.ps1`

前置：[.NET 8 桌面运行时（x64）](https://dotnet.microsoft.com/download/dotnet/8.0)、
[Windows App Runtime 1.8 安装包](https://aka.ms/windowsappsdk/1.8/1.8.250907003/windowsappruntimeinstall-x64.exe)、[PawnIO](https://pawnio.eu) 驱动。
缺前两个时程序启动会弹中文提示并给出下载地址（Windows App Runtime 那一步点「是」直接打开下载页）。
内核通过 `PawnIOLib` 的 `ioctl_pio_inb/outb` 访问 EC 端口 0x4E/0x4F（0x2E/0x2F 索引）以及 RyzenSMU 模块。

## 两个版本的差异

- Service：GUI 普通权限运行，所有 EC/SMU/WMI 操作经命名管道 `RedmiGFanService` 交给 LocalSystem 服务；热键由 `FanHotkey`（计划任务、最高权限）监听，GUI 侧钩子仅作后备。开机自启写 HKCU Run。
- Direct：单 exe，启动需 UAC（管理员）。开机自启可选「不弹 UAC」（计划任务 ONLOGON + Highest）或「弹 UAC」（HKCU Run）。
- 两版设置页都有「运行诊断」（`FanWinUI\Services\Diagnostics.cs`），逐项检查并给出解决步骤；诊断报告会带上机型 / 主板、BIOS 版本、EC 固件版本、Windows 版本、显卡驱动、PawnIO 版本和当前 EC 映射，旁边有「清空诊断」按钮。
- 业务内核完全同一份代码（`FanService\Kernel` / `FanService\Shared`），行为一致。

## 注意

- 两版不要同时运行（都会去抢 EC 端口）。
- 需要管理员权限的原因：访问 EC 端口 / SMU 的 PawnIO 内核驱动、Bitland WMI 接口（性能模式 / 显卡模式 / 按键锁）、系统服务安装。
