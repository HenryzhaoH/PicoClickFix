# PicoClickFix

修复 **PICO 互联串流在开启“全反控”后，Steam 手柄（Steam Input）的单击变成双击** 的小工具。

> 非官方工具，与 PICO / 字节跳动 / Valve 无任何关联。它不修改 PICO 软件的任何文件，只是在系统里额外装一个低级鼠标钩子。

![icon](PicoClickFix.ico)

## 问题现象

- PC 通过 PICO 互联串流桌面，并开启**全反控**（鼠标可以移进头显里的系统窗口）。
- 用 Steam 手柄（例如 Steam Controller）通过 Steam Input 模拟鼠标点击时，**一次单击会被系统收到两次**，表现为双击。
- 关闭全反控后问题消失。

在 PICO 互联 20.7.3 和头显系统 sv6.4.0 上观察到。

## 原因

用低级鼠标钩子观察 `MSLLHOOKSTRUCT` 后发现：

| 事件 | `flags` | `dwExtraInfo` |
| --- | --- | --- |
| Steam Input 注入的点击 | `LLMHF_INJECTED` | `0x0` |
| 约 10～40 ms 后又出现的同一按键 | `LLMHF_INJECTED` | `0x91C0` |

PICO 的反控钩子把第三方注入的点击**放行给了系统**，同时**又转发给了头显**；头显再把这次点击回放回 PC（带 `dwExtraInfo=0x91C0` 标记），于是系统总共收到两次。左、右、中、X1、X2 键都会这样，滚轮不会被回放。

## 工作原理

PicoClickFix 安装自己的 `WH_MOUSE_LL` 钩子，对每个按键分别判断：

1. 看到**第三方注入**的按下（`LLMHF_INJECTED` 且 `dwExtraInfo` 不是 PICO 标记）后，记下时间。
2. 在**时间窗**（默认 300 ms）内出现的、同一按键、带 PICO 标记 `0x91C0` 的按下，视为重复回放，**丢弃**；与它配对的回放释放也丢弃。
3. 其余一律放行：实体鼠标、移动、滚轮、头显自己发起的点击（没有对应的第三方按下）都不受影响。

这个判断只依赖事件本身，**与本钩子排在 PICO 钩子之前还是之后无关**。程序每 10 分钟会重新安装一次钩子，让自己保持在钩子链最前面，界面上也会根据观察到的事件推断当前的先后顺序。

### 已知限制

- 鼠标移进头显窗口时，Steam 的原始点击仍会漏到 PC 上。这是 PICO 本身的问题，本工具既不造成也不修复。在头显区域，PICO 基本不会回放点击，所以不会出现双击。
- 普通权限运行时，**管理员权限的窗口在前台时收不到事件**（Windows 的 UIPI 限制）。如果需要在管理员窗口里也生效，用“以管理员身份重启”，或者开启“开机自动启动”（计划任务会以最高权限运行）。
- 如果 PICO 将来更换回放标记，在界面里修改“PICO 回放标记 dwExtraInfo”即可。

## 下载与使用

1. 从 [Releases](../../releases) 下载 `PicoClickFix.exe`，也可以在 [Actions](../../actions) 里下载最近一次构建的产物，或者[自己编译](#编译)。
2. 直接运行即可，不需要安装。需要 Windows 10/11 自带的 .NET Framework 4.x。
3. 程序没有数字签名，首次运行时 SmartScreen 可能会提示，点“更多信息 → 仍要运行”。

### 界面

- **状态**：钩子是否已安装、运行权限、钩子顺序推断、各来源的按下次数、已去除的重复次数。
- **启用去重**：总开关。
- **PICO 回放标记 / 时间窗**：一般不需要改。
- **开机自动启动**：创建名为 `PicoClickFix` 的计划任务，登录时以最高权限运行（会弹出一次 UAC）。取消勾选即删除该任务。
- **启动后最小化到托盘图标**：启动时不显示窗口。
- **记录详细日志**：默认关闭。开启后，每一次鼠标钩子回调（移动、按键、滚轮）都会连同判定结果和全部原始字段，记录到“最近的事件”列表和日志文件里，适合复现问题时临时打开。例如：
  ```
  17:25:21.642  移动  第三方注入(extra=0x5E1F7E57) → 放行  | msg=0x0200 pt=(1279,1583) data=0x00000000 flags=0x1(注入) time=608001343 extra=0x5E1F7E57
  ```
  关闭时只记录启动、设置变更、钩子重装和退出时的累计汇总。

关闭窗口会缩小到右下角托盘图标，右键托盘图标选择“退出”才会真正退出。

### 文件位置

| 内容 | 位置 |
| --- | --- |
| 设置 | `%APPDATA%\PicoClickFix\settings.ini` |
| 日志 | `%APPDATA%\PicoClickFix\PicoClickFix.log`，超过 10 MB 时轮换为 `PicoClickFix.old.log` |

### 卸载

取消勾选“开机自动启动”，从托盘退出，然后删除 exe 和 `%APPDATA%\PicoClickFix` 目录。

## 编译

不需要安装 Visual Studio 或 .NET SDK，使用 Windows 自带的 C# 编译器：

```powershell
.\build.ps1             # 编译 PicoClickFix.exe（嵌入 PicoClickFix.ico）
.\build.ps1 -RegenIcon  # 重新生成图标后编译
.\build.ps1 -Version 1.0.5  # 把版本号写入 exe
```

### 自测

```powershell
.\PicoClickFix.exe --selftest | Out-Host            # 逻辑测试 + 真实钩子测试
.\PicoClickFix.exe --selftest --no-hook | Out-Host  # 只运行逻辑测试
```

### 命令行参数

| 参数 | 作用 |
| --- | --- |
| `--autostart` | 计划任务启动时使用，按设置决定是否只显示托盘图标 |
| `--quit` | 通知正在运行的实例退出 |
| `--selftest [--no-hook]` | 运行内置测试并退出 |
| `--make-icon <ico>` | 生成图标文件 |
| `--snapshot <png>` | 截取主窗口并导出控件位置（界面调试用） |

## CI 与自动发布

`.github/workflows/build.yml`：

- **push 到 `main`**：在 `windows-latest` 上编译，运行 `--selftest --no-hook`，然后**自动发布一个 GitHub Release**，附上 `PicoClickFix.exe` 和 SHA-256 校验文件，并自动生成更新说明。只改了 `*.md`、`LICENSE`、`.gitignore`、`.gitattributes` 的提交不会触发构建和发布。
- **Pull Request**：只编译和自测，不发布。
- **手动运行**：在 Actions 页面点 *Run workflow*，对 `main` 运行时同样会发布。

版本号为 `VERSION` 文件里的“主.次”加上构建序号，例如 `VERSION` 为 `1.0`、第 12 次运行时，版本就是 `v1.0.12`。版本号会写入 exe 的文件属性和窗口标题；本地用 `.\build.ps1` 编译时显示为 `dev`，也可以用 `.\build.ps1 -Version 1.0.99` 手动指定。要升级主/次版本，直接修改 `VERSION` 即可。

> 构建序号对整个 workflow 计数，PR 的运行也会占用序号，所以发布版本号可能不连续。

## 许可证

[MIT](LICENSE)
