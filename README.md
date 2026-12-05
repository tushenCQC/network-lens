# 网络检测 · Network Lens

[中文](#中文) · [English](#english)

## 中文

Network Lens 是一个 Windows 网络诊断工具。它显示系统代理、活动 TUN 网卡、DNS 和出口 IP，并可以检查常用网站的连通性。连接详情会显示 DNS 查询、TCP 建连、代理 CONNECT、TLS 握手和 HTTP 响应等实际测到的阶段。

### 从源码运行

在 Windows 安装 .NET 10 SDK，在本仓库目录执行 `dotnet run --project NetworkLens.csproj`。打开后点「刷新环境」读取当前网络环境，点「网络测试」测试列表中的网站。

### 数据处理

出口 IP 和地区由运行时访问 `ipwho.is` 或 `ipapi.co` 获取。这些服务及测试网站会看到请求的出口 IP。代理和 DNS 配置从本机读取。最近一次测试结果保存在本机 `%LOCALAPPDATA%\NetworkLens\last-test.json`，可能包含代理地址和 DNS 解析结果。

源码采用 [MIT 许可证](LICENSE)。

## English

Network Lens is a Windows network diagnostics app. It shows the system proxy, active TUN adapters, DNS settings, and outbound IP. It also checks connectivity to a list of common websites. The connection details show timings for the stages that were measured, including DNS, TCP, proxy CONNECT, TLS, and HTTP.

### Run from source

Install the .NET 10 SDK on Windows and run `dotnet run --project NetworkLens.csproj` from the repository folder. Click **刷新环境** (Refresh network settings) to read the current settings and **网络测试** (Network test) to test the listed websites.

### Data handling

The app looks up the outbound IP and region at runtime through `ipwho.is` or `ipapi.co`. Those providers and the tested websites can see the outbound IP associated with the request. The app reads proxy and DNS settings from Windows. It saves the most recent test to `%LOCALAPPDATA%\NetworkLens\last-test.json`, which may contain proxy addresses and DNS results.

The source code is available under the [MIT License](LICENSE).
