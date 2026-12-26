# ChikaiSharp

ChikaiSharp 是一款面向 **Windows x64** 的非官方 PlayStation 远程游玩客户端。游戏在 PS5 或 PS4 上运行，电脑负责显示画面、播放声音，并将手柄输入传回主机。

支持局域网发现、配对、待机唤醒和 PSN 连接。局域网与远程串流可以分别设置分辨率、帧率和码率。建议先在同一局域网内完成配对和首次播放，再尝试远程连接。

## 开始使用

运行发布版需要 [.NET 10 Desktop Runtime（Windows x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 和支持 Direct3D 11 视频解码的显卡。安装运行时后，双击 `ChikaiSharp.exe` 即可启动。发布版是单文件应用，**不需要复制旧版本的 DLL**。

### 首次连接 PS5

1. **准备主机。** 将电脑和 PS5 接入同一局域网，在 PS5 的「设置 → 系统 → 远程游玩」中启用远程游玩。用 USB 数据线将 DualSense 连接到电脑。
2. **找到主机。** 在主界面勾选「自动发现」，选中 PS5，点击「注册主机」。如果列表为空，直接打开「注册主机」，填写主机的局域网 IP 地址。
3. **选择注册方式。** 如果出现「通过 PSN 自动注册」，可以使用主机上的同一账号完成注册。选择「使用主机上的配对码」时，点击「登录 PSN 并填入 Account ID」，再到 PS5 的「远程游玩 → 关联设备」获取配对码。
4. **开始串流。** 注册成功后，双击主界面中的主机。以后连接同一台主机通常不需要重新配对。

> **8 位配对码**用于关联设备。**4 位主机登录 PIN** 用于登录主机用户，只有设置过登录密码才需要填写。两者不能互换。

使用 PS4 时，请按系统版本选择对应机型。旧版 PS4 可能需要填写 Online ID，而非 Base64 格式的 Account ID。

### 从待机模式唤醒

在 PS5 的「设置 → 系统 → 省电 → 待机模式中可使用的功能」中开启「与互联网保持连接」和「允许通过网络启动 PS5」。主机进入待机后，在客户端选中它并点击「唤醒」。

局域网连接时，客户端最多等待 **60 秒**让待机主机上线。主机就绪后会立即继续连接，无需等满 60 秒。完全关机的主机无法通过此方式唤醒。

### 通过 PSN 连接

打开「配置 → 登录 PSN」，在浏览器中完成登录，将地址栏里的完整跳转地址粘回客户端。点击「PSN 远程连接」，选择目标主机。若设备列表未更新，可使用「配置 → 刷新 PSN 主机」。

**PSN 协商成功不等于公网穿透成功。** 目前已在 PS5 上验证 PSN 注册、播放和重连，实测控制与媒体通道均使用 `LOCAL` 候选。真正跨网的 NAT 穿透尚未完成验收。客户端支持 1–4 个实测 IPv4 UDP 映射，不修改路由器的 UPnP 配置，也不猜测远端端口。

## 串流操作

| 快捷键 | 功能 |
| --- | --- |
| `F10` | 打开或收起串流菜单，调节音量或切换麦克风 |
| `F11` | 切换全屏和窗口模式 |
| `Esc` | 打开退出确认；再次按下可取消退出 |

在「串流设置」中先选择机型和连接方式，再调整画质。**PS5 局域网默认 1080p，其他配置默认 720p**，默认帧率为 60 FPS。可选分辨率为 360p、540p、720p、1080p，帧率为 30 或 60 FPS。码率单位是 kbit/s，填 `0` 表示自动。

| 编码 | 适用情况 | 系统要求 |
| --- | --- | --- |
| `h264` | PS4 默认编码；也适合排查 PS5 解码问题 | H.264 解码器和 NV12 |
| `h265` | PS5 默认编码，输出 SDR | HEVC 解码器和 NV12 |
| `h265_hdr` | PS5 HDR 输入 | HEVC Main10、P010 和显卡色彩转换支持 |

Windows 已开启 HDR 时，客户端会向兼容显示器请求 HDR10 输出；在 SDR 显示器上由显卡转换到 BT.709。客户端不会修改系统 HDR 开关。已验证 HDR 输入转 SDR，原生 HDR 显示效果和色准仍需实测。

### 声音和手柄

- 在「串流设置」中选择扬声器、耳机和麦克风。指定麦克风不可用时，客户端不会自动改用其他设备录音。
- 音频缓冲设置是基础值。播放数据不足时，客户端可临时增加缓冲，最多为基础值的两倍且不超过 100 毫秒，稳定后逐步缩回。
- DualSense 和 DualSense Edge 通过 Windows HID 接入，其他手柄支持 XInput。可在「配置 → DualSense 手柄设置」中调整触觉和震动强度。
- USB 高清触觉需要运行客户端的电脑能够访问手柄的四声道 48 kHz 播放设备。第 3、4 声道分别输出左、右触觉。若左右方向感不明显，请先确认手柄通过 USB 连接，且 Windows 未禁用该播放设备。
- 蓝牙连接或手柄音频设备不可用时，客户端会将左右触觉合并为模拟振动，无法保留原有方向感。此时请调整「无触觉音频设备时的模拟振动」，而不是「USB 触觉强度」。

## 常见问题

| 现象 | 建议 |
| --- | --- |
| 自动发现找不到主机 | 确认电脑与主机处于同一局域网。访客网络或无线客户端隔离可能阻止广播，可尝试直接填写主机 IP。 |
| HEVC 无法解码 | 确认 Windows 已安装 HEVC 视频扩展，并检查显卡驱动。先用 `h264` 验证连接是否正常。 |
| 画面卡顿或断线 | 在「配置 → 串流窗口与统计」中开启详细统计。先降低码率或分辨率，再比较丢包率和帧率。丢包率上限只影响向主机上报的值，不改变窗口显示的实际丢包率。 |
| 有画面但没有声音 | 检查「串流内容」是否包含音频、`F10` 菜单中的音量以及所选输出设备。更换设备后重新连接。 |

可从「配置 → 会话选项 → 打开会话日志目录」查看日志。提交问题时请附上主机型号、连接方式、编码和复现步骤。**不要公开登录跳转地址、令牌、配对码、PIN 或完整配置文件。**

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，然后在包含 `ChikaiSharp.slnx` 的项目根目录打开终端。

**正式应用和协议回归均不需要 C 工具链。** 首次构建需能还原 NuGet 包。协议生成器由 `Grpc.Tools` 提供，只在构建时使用。在仓库根目录执行以下命令即可运行：

```powershell
dotnet run --project .\ChikaiSharp\ChikaiSharp.csproj
```

**编译并发布。** 使用 SDK 默认的 `bin` 和 `obj` 目录。发布生成框架依赖的 Windows x64 单文件应用，运行时需安装 .NET 10 Desktop Runtime。

```powershell
dotnet build .\ChikaiSharp.slnx -c Debug
dotnet publish .\ChikaiSharp\ChikaiSharp.csproj -c Release
```

发布完成后，打开 `ChikaiSharp\bin\Release\net10.0-windows\win-x64\publish`，运行其中的 `ChikaiSharp.exe`。

### 回归测试

在 Visual Studio 测试资源管理器中运行 `ChikaiSharp.Test`，或在仓库根目录执行以下命令。默认测试使用回环网络和固定向量，不访问真实主机或录音设备。配对测试需要本机 TCP/UDP 9295 空闲。

```powershell
dotnet test .\ChikaiSharp.slnx --filter "TestCategory!=Hardware"
```

设备测试默认跳过。每次只选择一个场景，例如以下命令验证默认 WASAPI 端点的静音播放：

```powershell
dotnet test .\ChikaiSharp.Test\ChikaiSharp.Test.csproj -c Release --filter TestCategory=Hardware --environment CHIKAI_TEST_SCENARIO=wasapi
```

- `h264`、`hevc`、`main10`、`hdr10`：使用 PATH 中的 FFmpeg 生成 120 帧测试视频，需要交互桌面和相应的系统解码器。
- `video`、`recovery`、`frame-gap`：连接已配对的 PS5，分别测试视频、分片丢失和整帧丢失恢复。
- `lan`、`lan-hevc`、`lan-hdr10`、`audio`、`interrupt`：局域网窗口播放与重连，`audio` 为 HEVC 静音音视频，`interrupt` 会中断本次测试的控制连接。
- `psn`、`psn-retry`：使用当前 PSN 登录状态，要求唯一匹配的已配对 PS5。后者会先取消连接再重试。真实设备场景不要并发运行。判断公网穿透是否成功时，需确认电脑和主机处于不同网络。

## 项目结构与技术栈

ChikaiSharp 使用 C#、.NET 10 和 WPF。局域网与 PSN 共用托管串流管线，不加载 `chikai.dll`。视频通过 Media Foundation 硬件解码并使用 Direct3D 11 显示；音频由 Concentus 编解码 Opus，通过 NAudio.Wasapi 接入 Windows 共享模式。

| 路径 | 内容 |
| --- | --- |
| [ChikaiSharp](ChikaiSharp/) | C# / WPF 桌面应用，包括主界面、设置、账号管理和串流窗口 |
| [协议定义](ChikaiSharp/Protocol/takion.proto) | 生成 C# 消息类型，来源为 [chiaki-ng 1.10.1](https://github.com/chiaki-ng/chiaki-ng) |
| [服务层](ChikaiSharp/Services/) | 局域网、PSN、视频、音频与手柄 |
| [ChikaiSharp.Test](ChikaiSharp.Test/) | MSTest 回归测试、固定向量和显式启用的设备测试，不进入正式发布版 |

协议移植基于 [chiaki-ng](https://github.com/chiaki-ng/chiaki-ng)，相关源文件保留了原有的 SPDX 许可标识。ChikaiSharp 与 Sony Interactive Entertainment 无隶属关系。
