# 网络检测 · Network Lens

[中文](#中文) · [English](#english) · [v2.1.1 大更新 / Major update](https://github.com/tushenCQC/network-lens/releases/tag/v2.1.1)

**[下载 Windows x64 桌面版 / Download desktop EXE](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-v2.1.1-windows-x64.exe)** · [可选采集服务 / Optional collector](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-collector-v2.1.1-windows-x64.zip) · [SHA-256](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/SHA256SUMS.txt)

![网络概览，显示延迟、上下行速率和 UDP 占用 / Latency, traffic and UDP overview](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-01-overview.png)

| 事件回放 / Incident replay | 软件带宽排行 / Application traffic |
| --- | --- |
| ![异常时间线 / Event timeline](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-02-timeline.png) | ![应用排行与进程明细 / Application and process details](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-03-traffic.png) |

截图使用模拟数据。屏幕上的程序名、地址和采样值仅供演示。 All screenshots use synthetic data.

## 中文

Network Lens 帮你查看网络何时变慢、哪一段探测出现异常，以及当时哪些应用正在传输数据。

### 快速使用

1. 下载桌面 EXE，双击即可运行。程序自带 .NET 运行库，界面为简体中文。
2. 打开「网站测试」，点击「网络测试」。程序先刷新 TUN、代理、DNS 和出口地区，再依次检查 OpenAI、Gemini、Claude、DeepSeek、Google、Gmail、X、YouTube。每站采样三次，停止后保留上次完整结果。
3. 「线路对照」支持直连和本机 HTTP 系统代理、冷连接和复用、单路和四路。默认使用小请求。1 MB 和 8 MB 下载需再次确认，可随时停止。直连仍可能经过 TUN。
4. 持续记录和应用排行需要单独配置 [UdpPortWatch 采集服务](Service/README.md)。首次安装前也可在下载目录用 PowerShell 运行 `.\network-lens-v2.1.1-windows-x64.exe --demo` 预览模拟曲线和事件。

### 查看一次异常

- **网络概览**可查看 15 分钟至 30 天的趋势，支持自选时间、滚轮缩放、拖选、悬停读数和导出 CSV。没有实际观测的时段留空。可用率按有效观测时长加权。
- **事件时间线**支持按日期和类型筛选。展开「软件排行」可查看上传、下载、平均速率、一秒峰值及时间、进程 ID 和启动时间。采集服务在内存中保留事前约两分钟数据，恢复后继续观察约 30 秒。
- **占比**以同一窗口、同一方向的已识别应用流量为分母。已识别的代理转发、系统及未归属流量单列。排名仅说明同时段的活动，无法单凭排名确定故障原因。
- **建连延迟**计时至 TLS 握手完成。首字节耗时已包含在 HTTP 耗时内。网站触发人机验证时保留 HTTP 状态码。代理在远端解析域名时显示「代理解析」。

### 数据与隐私

网站测试会请求预设网站，出口查询会使用 `ipwho.is` 或 `ipapi.co`。线路对照使用 `speed.cloudflare.com`。这些服务可看到请求的出口地址。手动测试和最近 60 次对照记录保存在 `%LOCALAPPDATA%\NetworkLens`，可能包含地址、代理信息及自填标签。

可选服务独立运行，在 `%ProgramData%\UdpPortWatch` 保存网络采样和事件记录，包括可能敏感的程序名、PID 和启动时间。配置、流量排行和日志仅保存在本机。公开分享前请核对导出内容。[采集范围和存储策略](Service/README.md)

## English

Network Lens is a Windows x64 diagnostics app with a Simplified Chinese interface. The standalone EXE includes the .NET runtime. Double-click it for manual checks, or run it with `--demo` to explore a simulated incident.

- **网站测试 / Website tests** refreshes the environment and checks eight sites sequentially with three samples each. Connection time ends at the TLS handshake. The HTTP duration already includes time to first byte. Stopping a test preserves the previous complete result.
- **线路对照 / Route comparison** compares direct and local HTTP proxy paths, cold and reused connections, and one or four lanes. The optional 1 MB and 8 MB downloads ask for confirmation. A TUN interface may still route direct connections.
- **网络概览 / Overview** plots latency, transfer rates and UDP port usage on separate scales. Zoom, select a time range or export CSV. Availability uses covered time only.
- **事件时间线 / Timeline** shows recovery and per-application send and receive rankings, peaks and process details. Shares use identified application bytes in the same direction and time window. Relay, system and unassigned traffic are separate. A traffic spike alone cannot establish causality.

Continuous history and application rankings require the [optional collector](Service/README.md). Manual tests contact the listed sites and use `ipwho.is` or `ipapi.co` for location. Route comparisons contact `speed.cloudflare.com`. These endpoints can see your egress IP. Desktop results under `%LOCALAPPDATA%\NetworkLens` may include addresses, proxy details and custom labels. Collector data stays under `%ProgramData%\UdpPortWatch` and can include process names, IDs and start times. Review exports before sharing.

## 从源码运行 / Build from source

Windows x64 · .NET 10 SDK · PowerShell

```powershell
dotnet run --project NetworkLens.csproj -- --demo
dotnet build Service/UdpPortWatch.csproj -c Release
```

### 离线回归测试 / Offline regression tests

```powershell
dotnet run --project Tests/Manual/Manual.csproj -c Release
dotnet run --project Tests/Collector/Collector.csproj -c Release
dotnet run --project Tests/Evidence/Evidence.Tests.csproj -c Release
dotnet run --project Tests/Meter/Meter.csproj -c Release
dotnet run --project Tests/TrafficJournal/TrafficJournal.csproj -c Release
dotnet run --project Tests/LateEvents/LateEvents.csproj -c Release
dotnet build NetworkLens.csproj -c Release -r win-x64
dotnet run --project Tests/Window/Window.csproj -c Release -- --demo --background-check
```

[MIT License](LICENSE) · [Source index](llms.txt) · [.NET notices](https://github.com/tushenCQC/network-lens/releases/download/v2.1.1/network-lens-runtime-notices.txt)
