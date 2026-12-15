<p align="center">
  <img src="assets/icon.png" width="96" alt="遥控搭子">
</p>

<h1 align="center">遥控搭子</h1>

<p align="center">把一只谷歌电视遥控器，变成 Windows 上的听写键</p>

<p align="center">
  <a href="https://gitee.com/dimonwei/remote-buddy-windows/releases"><b>下载</b></a> ·
  <a href="#上手">上手</a> ·
  <a href="#和上游的区别">和上游的区别</a> ·
  <a href="#自己编译">自己编译</a> ·
  <a href="#许可">许可</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/%E8%AE%B8%E5%8F%AF-GPL--3.0--only-2f81f7">
  <img src="https://img.shields.io/badge/%E5%B9%B3%E5%8F%B0-Windows%2010%20%7C%2011-0078D6">
  <img src="https://img.shields.io/badge/%E8%AF%86%E5%88%AB-%E6%9C%AC%E5%9C%B0%E7%A6%BB%E7%BA%BF-22c55e">
  <img src="https://img.shields.io/badge/%E4%BD%93%E7%A7%AF-78MB-f59e0b">
  <img src="https://img.shields.io/badge/%E4%BB%A3%E7%A0%81-AI%20%E7%BC%96%E5%86%99-8b5cf6">
  <img src="https://img.shields.io/badge/%E6%94%B6%E8%B4%B9-%E5%85%8D%E8%B4%B9-ef4444">
</p>

---

按住遥控器上的语音键说话，松开，文字落在光标处。识别在本机完成，不联网、不上传、不装虚拟声卡、不装驱动。

<p align="center">
  <img src="assets/shot-01.png" width="860" alt="主界面">
</p>

## 这版在做什么

上游的 Windows 版思路是「把音频交给输入法转写」，所以要装虚拟声卡，再让输入法去采那个设备。我嫌这条链路太长：装驱动、配输入法、换机器重来一遍。

这版把识别模型直接加载进进程里，音频从蓝牙收进来就地转成文字。省掉了中间所有环节，代价是包体和内存，我认为划算。

除了识别，其他部分基本沿用上游：按键映射、按前台应用覆盖、手势动作这些都保留，遥控器支持收窄到一只。

## 能干什么

- **说完就上屏**：松手即出字，任何能打字的地方都能用。
- **停顿自动上屏**：一次会话里可以分句停顿，不用每句话重按语音键。
- **热词增强**：`hotwords.txt` 一行一个词，人名、产品名、专业术语准确率明显更高，界面里可直接改并重载。
- **按键映射**：单击、双击、长按三种手势，可发快捷键、媒体键或一段常用文本，支持按前台应用单独覆盖。
- **按键直通**：方向键、OK 键可配成按住连发，适合快进和调音量。
- **完全离线**：模型首次下好之后断网照常使用；不存录音、不存识别历史、不上报任何数据。
- **零外部依赖**：解压即用，不装驱动、不装虚拟声卡、不调任何在线接口。

## 下载

| 版本 | 大小 | 说明 |
| :--- | :--- | :--- |
| [安装版](https://gitee.com/dimonwei/remote-buddy-windows/releases/download/v26.12.15.64/RemoteBuddy-v26.12.15.64-win-x64-setup.exe) | 73 MB | 装到 `Program Files\RemoteBuddy`，带开始菜单与卸载项 |
| [绿色版](https://gitee.com/dimonwei/remote-buddy-windows/releases/download/v26.12.15.64/RemoteBuddy-v26.12.15.64-win-x64-portable.zip) | 72 MB | 解压即用，不写注册表 |

上面是文件本身的直链，点开就下，不用进发行版页面翻附件，也没有分卷。历史版本在[发行版页面](https://gitee.com/dimonwei/remote-buddy-windows/releases)。

**校验下载包。** 安装包目前没有代码签名，系统可能提示「未知发布者」，请以文件哈希为准。下载后在 PowerShell 运行 `Get-FileHash .\文件名 -Algorithm SHA256`，与下面逐字比对：

| 文件 | SHA-256 |
| :--- | :--- |
| `RemoteBuddy-v26.12.15.64-win-x64-setup.exe` | `01C4CC40C7C32E956E76A0665B87330085265858195D6AEB8DF721E754F6D5C4` |
| `RemoteBuddy-v26.12.15.64-win-x64-portable.zip` | `D81A240248C97CDE1A8DF7125AD78420CEE3AC4C0670D1805B6DFE22E2F9DDD6` |

同一份代码在 [GitHub](https://github.com/dimonwei/remote-buddy-windows) 与 [GitCode](https://gitcode.com/DIMONVIC/remote-buddy-windows) 也有镜像，那边同样能拿到安装包。

**模型不随包分发。** 首次运行时程序从魔搭直连下载（约 167 MB），有进度小窗，下完自动关。中断会保留已下部分，下次接着下；下不到只影响语音输入，按键映射照常可用。

安装版与绿色版的程序本体完全一样。卸载会连下载好的模型一起删掉，`%APPDATA%\RemoteBuddy` 里的配置保留。

## 上手

1. **装**。安装包一路下一步；绿色版解压到固定目录，别只拷 exe —— 它还要同目录的 `hotwords.txt` 与 `licenses\`。
2. **配对**。先在 Windows 蓝牙设置里配对遥控器，再到「遥控器连接」页点连接。
3. **跟向导走**。首次启动会进入设置向导，把按键实测、收音测试、真实转写验收走一遍，之后就能用了。

首次运行会依次弹两个系统提示：SmartScreen 选「更多信息 → 仍要运行」，UAC 选「是」——采集遥控器按键需要管理员权限。

第一次识别会慢一点，模型要加载进内存，之后稳定在几十毫秒。

## 界面

<p align="center">
  <img src="assets/shot-02.png" width="860" alt="通用设置">
</p>

<details>
<summary>更多截图</summary>

<p align="center">
  <img src="assets/shot-03.png" width="860" alt="按键映射">
  <img src="assets/shot-04.png" width="860" alt="遥控器连接">
  <img src="assets/shot-05.png" width="860" alt="关于">
</p>

</details>

## 支持哪些遥控器

只支持 **Chromecast with Google TV Voice Remote（G9N9N，VID `18D1` / PID `9450`）**。

<p align="center">
  <img src="assets/remote-g9n9n.png" width="180" alt="Chromecast G9N9N 遥控器">
</p>

不同固件和硬件批次的按键报文有差异（8 字节索引、2/3 字节索引、1 字节短包、`HID 0x011B` Consumer Usage），程序按报文特征自动识别，不用选型号。语音走 BLE GATT 的 ATVV 协议，普通按键靠 BthPort ETW 采集。

## 和上游的区别

| 方面 | 上游 | 这版 |
| :--- | :--- | :--- |
| 语音识别 | 音频交给输入法或在线工具转写 | 进程内加载 sherpa-onnx 离线模型 |
| 音频通路 | ATVV → WASAPI → 虚拟声卡 → 输入法 | ATVV → 内存缓冲 → 本地识别 → 上屏 |
| 外部依赖 | 需装 VB-CABLE，部分方案还要 USB/IP 虚拟键盘 | 零驱动、零外部软件 |
| 遥控器 | 小米 RC003 / RC001、G9N9N、GY3LE、T1 等 | 只保留 G9N9N |
| 界面 | WPF-UI（Fluent 风格） | 自绘控件，macOS 风格窗口 |

随之删掉的功能：虚拟声卡检测与安装、USB/IP 虚拟键盘、输入法联动与快捷键注入、小米与 T1 的协议分支。

## 自己编译

需要 Windows 10 / 11 和 `global.json` 指定的 .NET 10 SDK。

```bash
dotnet build RemoteBuddy.sln -c Release

dotnet publish src/RemoteBuddy.App/RemoteBuddy.App.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none -p:BundleSpeechModel=false -o dist
```

模型不入库，`-p:BundleSpeechModel=false` 让出包不带模型，运行时自己下。想在本地调试时开箱就有模型，把它放到仓库根目录的 `models/` 下即可（目录结构见[上游模型仓库](https://github.com/Gilgamesh-J/X-ASR)），不加这个参数编译会把本地模型打进包。

`hotwords.txt` 参与构建，缺了发布包会丢热词功能；`licenses/` 也必须在，发布目标依赖其中的第三方声明文件。

## 关于代码

代码由 AI 编写，我负责定义需求、判断取舍、在真机上逐项验收。写在明面上，是因为你下载之前有权知道它出自谁手。

功能是实测过的，代码是 AI 写的，两件事都不隐瞒。

## 许可

[GPL-3.0-only](LICENSE)，永久免费。改动后再分发，同样需要以 GPL-3.0 公开。第三方组件（CommunityToolkit.Mvvm、sherpa-onnx、X-ASR 模型、.NET 运行时）的完整声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

这不是上游的官方发布渠道，我也不代表原作者。原版功能与官方分发请走 [zfdang/remote-buddy-windows](https://github.com/zfdang/remote-buddy-windows)。

致谢：[remote-buddy](https://github.com/zfdang/remote-buddy) 定义了 ATVV 协议状态机与交互设计；[remote-buddy-windows](https://github.com/zfdang/remote-buddy-windows) 是本仓库直接派生的上游；[sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) 与 [X-ASR](https://github.com/Gilgamesh-J/X-ASR) 提供离线识别运行时与模型；[MoteDeck](https://github.com/HZDavy/MoteDeck) 与 [windows-remote-mic-app](https://github.com/BenjmSek/windows-remote-mic-app) 是蓝牙遥控器采集方向的早期探索。
