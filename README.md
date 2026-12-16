# ChikaiSharp

ChikaiSharp 是一款 Windows x64 上的 PlayStation 远程游玩客户端。游戏在主机上运行，画面和声音传到电脑，你可以用连接到电脑的 DualSense 手柄游玩。下面以 PS5 为例，先从同一局域网内的首次连接开始。

## 运行发布版

1. 在电脑上安装 **.NET 10 Desktop Runtime（Windows x64）**。[微软官方下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)
2. 将整个发布包解压到同一文件夹，双击 `ChikaiSharp.exe`。移动或分享程序时，请一起复制同目录的 DLL，其中包括串流所需的 `chikai.dll`。
3. 用 USB 数据线将 DualSense 手柄接到电脑。

## 第一次连接 PS5

1. **开启远程游玩。** 将电脑和 PS5 连接到同一局域网。在 PS5 上打开「设置 → 系统 → 远程游玩」，启用远程游玩。
2. **找到主机。** 在 ChikaiSharp 主界面勾选「自动发现」。选中列表中的 PS5，点击「注册主机」。如果列表为空，也可以直接点击「注册主机」，在「主机地址」中填写 PS5 的局域网 IP 地址。
3. **填写账号。** 在注册窗口选择 PS5，点击「登录 PSN 并填入 Account ID」，使用这台 PS5 上的 PlayStation Network（PSN）账号登录，按提示返回客户端。
4. **输入配对码。** 在 PS5 的「远程游玩 → 关联设备」中取得 **8 位配对码**，填入注册窗口并确认。「主机登录 PIN」是另一个选填项，仅在该主机用户设置过 **4 位登录密码** 时填写。
5. **开始游玩。** 注册成功后，回到主界面双击这台 PS5。以后连接同一台已配对主机时，直接双击即可。

**从待机唤醒**需要先在 PS5 的「设置 → 系统 → 省电 → 待机模式中可使用的功能」中开启待机联网和允许通过网络开机。之后让 PS5 进入待机模式，在 ChikaiSharp 中选中主机，点击「唤醒」。

## 通过 PSN 远程连接

在其他网络使用时，若当前配置尚未登录，先打开「配置 → 登录 PSN」。在浏览器完成登录，将地址栏里的完整跳转地址粘回客户端。然后点击主界面的「PSN 远程连接」，从设备列表中选择自己的 PS5。项目已在同一局域网内通过 PSN 建立串流，异地网络连接仍待真机验证。

## 串流操作与排查

| 想做什么 | 操作 |
| --- | --- |
| 打开或收起串流菜单 | 在串流窗口按 `F10`，可在菜单中调音量或切换麦克风 |
| 切换全屏 | 按 `F11` |
| 退出串流 | 按 `Esc` 打开退出确认，再按一次可取消并继续游玩 |
| 调节清晰度或帧率 | 在主界面打开「串流设置」，选中对应的局域网或远程配置后调整 |
| 切换扬声器或耳机 | 在「串流设置 → 音频输出设备」中选择设备，下次连接时生效 |
| 排查卡顿或断线 | 在「配置 → 串流窗口与统计」中开启详细统计，查看帧率和丢包情况。断线后可到「配置 → 会话选项 → 打开会话日志目录」查看当次记录 |

## 从源码构建

在 Windows x64 上安装 PowerShell 7 和 .NET 10 SDK，然后在包含 `ChikaiSharp.slnx` 的项目根目录打开终端。

**首次构建或重建工具链。** 联网运行下面两条命令。第一条预览操作，第二条下载编译工具和原生依赖、编译 FFmpeg，并准备好项目内的 `toolchain/` 目录。

```powershell
pwsh -File ./build-toolchain.ps1 -WhatIf
pwsh -File ./build-toolchain.ps1
```

**编译并发布。** 工具链就绪后运行以下命令。以后修改源码，从这一步开始即可。

```powershell
pwsh -File ./build.ps1 -WhatIf
pwsh -File ./build.ps1
```

发布完成后，打开 `artifacts/publish/ChikaiSharp/release_win-x64/`，运行其中的 `ChikaiSharp.exe`。

### 源码入口

| 路径 | 内容 |
| --- | --- |
| [src/ChikaiSharp](src/ChikaiSharp/) | C# / WPF 桌面应用，包括主界面、设置、账号管理和串流窗口 |
| [native/core](native/core/) | 远程游玩协议、主机配对及网络会话的 C 代码，基于 [chiaki-ng 1.10.1](https://github.com/chiaki-ng/chiaki-ng) |
| [native/bridge](native/bridge/) | 供 C# 调用的原生接口，随核心代码一起编译为 `chikai.dll` |
| [build-toolchain.ps1](build-toolchain.ps1) | 准备或重建本地工具链 |
| [build.ps1](build.ps1) | 编译原生库和 WPF 应用，生成发布目录 |
