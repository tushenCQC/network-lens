# 网络检测 · Network Lens

[中文](#中文) · [English](#english)

## 下载 / Download

**Windows x64 · 自带 .NET 运行库 / .NET runtime included**

[下载 v1.3.1 EXE / Download the v1.3.1 EXE](https://github.com/tushenCQC/network-lens/releases/download/v1.3.1/network-lens-v1.3.1-windows-x64.exe) · [发布说明 / Release notes](https://github.com/tushenCQC/network-lens/releases/tag/v1.3.1)

下载后双击 EXE 即可运行。 Download and double-click the EXE.

## 运行截图 / Screenshots

![网络检测完成后显示 DNS、TCP、TLS 和 HTTP 分段耗时 / Completed network test with timings for each connection stage](https://github.com/tushenCQC/network-lens/releases/download/v1.3.1/network-lens-03-results.png)

| 环境概览 / Network overview | 测试中 / Test in progress |
| --- | --- |
| ![代理、TUN 和 DNS 概览 / Proxy, TUN, and DNS overview](https://github.com/tushenCQC/network-lens/releases/download/v1.3.1/network-lens-01-environment.png) | ![正在测量网站连接 / Measuring website connectivity](https://github.com/tushenCQC/network-lens/releases/download/v1.3.1/network-lens-02-testing.png) |

截图中的地址和结果均为示例。 Screenshots use example addresses and results.

## 中文

Network Lens 是一个 Windows 网络诊断工具。它显示系统代理、活动 TUN 网卡、DNS 和出口 IP，并可以检查常用网站的连通性。连接详情会显示 DNS 查询、TCP 建连、代理 CONNECT、TLS 握手和 HTTP 响应等实际测到的阶段。

### 开始和停止测试

点击「网络测试」后，最多同时检测 3 个站点，每个站点采样 3 次。选择一个站点即可查看各阶段耗时。点击「停止测试」可提前结束，磁盘上会保留上一次完整测试的结果。出口 IP 查询独立运行，停止站点测试后仍可能继续刷新。

### 从源码运行

在 Windows 安装 .NET 10 SDK，在本仓库目录执行 `dotnet run --project NetworkLens.csproj`。

### 数据处理

出口 IP 和地区由运行时访问 `ipwho.is` 或 `ipapi.co` 获取。这些服务及测试网站会看到请求的出口 IP。代理和 DNS 配置从本机读取。最近一次测试结果保存在本机 `%LOCALAPPDATA%\NetworkLens\last-test.json`，可能包含代理地址和 DNS 解析结果。

源码采用 [MIT 许可证](LICENSE)。

## English

Network Lens is a Windows network diagnostics app. It shows the system proxy, active TUN adapters, DNS settings, and outbound IP. It also checks connectivity to a list of common websites. The connection details show timings for the stages that were measured, including DNS, TCP, proxy CONNECT, TLS, and HTTP.

### Start and stop a test

Click **网络测试** (Network test) to test up to three sites at once, with three samples per site. Select a site to inspect its timing breakdown. Use **停止测试** (Stop test) to end the run early. The last complete result stays on disk. The outbound IP lookup runs independently and may finish after the site test stops.

### Run from source

Install the .NET 10 SDK on Windows and run `dotnet run --project NetworkLens.csproj` from the repository folder.

### Data handling

The app looks up the outbound IP and region at runtime through `ipwho.is` or `ipapi.co`. Those providers and the tested websites can see the outbound IP associated with the request. The app reads proxy and DNS settings from Windows. It saves the most recent test to `%LOCALAPPDATA%\NetworkLens\last-test.json`, which may contain proxy addresses and DNS results.

The source code is available under the [MIT License](LICENSE).

## 源码导读 / Source guide

- WPF 主窗口和检测流程。 WPF window and test flow. [MainWindow.xaml](MainWindow.xaml) · [MainWindow.xaml.cs](MainWindow.xaml.cs)
- 网络环境读取、DNS 设置和预设站点。 Network settings, DNS configuration, and test sites. [NetworkChecks.cs](NetworkChecks.cs) · [DnsConfiguration.cs](DnsConfiguration.cs) · [SiteCatalog.cs](SiteCatalog.cs)
- 分阶段测试 DNS、TCP、代理 CONNECT、TLS 和 HTTP。 Measures DNS, TCP, proxy CONNECT, TLS, and HTTP. [ConnectionProbe.cs](ConnectionProbe.cs)

工具可直接读取纯文本索引，查找说明、安装包和源码入口。 Tools can read the plain-text index for documentation, downloads, and source files. [llms.txt](https://raw.githubusercontent.com/tushenCQC/network-lens/main/llms.txt)
