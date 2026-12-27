# UdpPortWatch · 可选后台采集端 / Optional collector

[返回桌面版 / Desktop app](https://github.com/tushenCQC/network-lens)

## 中文

网站测试与线路对照只需要桌面 EXE。需要关掉窗口后继续记录时，再部署此 Windows 服务。服务包面向有自管 QUIC 目标和本机 Mihomo HTTP 代理的用户。需要 Windows x64（建议 Windows 11）、.NET 10 x64 运行库、管理员安装权限，以及可用的 Windows QUIC 和 ETW 支持。

### 首次部署

1. 从同一版本的 GitHub Release 下载采集端 ZIP 和 `SHA256SUMS.txt`，用 `Get-FileHash` 核对 ZIP。把压缩包内的程序和依赖解压到受管理员保护的 `%ProgramFiles%\UdpPortWatch`。已有同名服务或数据时先停止部署，保留原程序与数据。
2. 在本地准备 `watch-target.ini`，按下方格式填写自己的目标。文件包含四行纯文本，不写字段名、密码、订阅地址或注释。用 `Get-NetAdapter -Physical | Select-Object Name,InterfaceGuid` 查物理网卡标识。
3. 下面的首次注册命令须在管理员 Windows PowerShell 5.1 中分段执行。它会创建自动启动的 LocalService 服务及独立数据目录，授权当前管理员账号读取监控记录。若桌面应用由另一账号使用，请在部署前将读取身份改成该账号的 SID。注册命令只适用于全新安装。
4. 在复制的配置中校验目标地址和证书指纹，启动后查看 `运行状态.txt`。缺少有效配置时，服务仅提供 UDP 监控。显示跟踪权限不足或不可用时，软件排行可能缺失。

### 采集与保留

- 常态每 30 秒检测网关、国内 TCP 443 对照、目标 Ping 和绑定网卡的 QUIC 证书指纹握手。识别到本机 Mihomo 监听后，通过代理访问 Cloudflare 的 trace 接口并核对预期出口，必要时用 Google 的 204 接口复查。目标应支持 UDP 443、HTTP/3 协商以及预期的出口地址。
- 物理网卡速率来自相邻轮次的读数。ETW 依据 TCP/UDP 收发元数据统计软件字节数，排除监控自身和无关回环。应用侧计量可能与物理网卡字节量不同。程序不保存数据包内容。只有异常窗口会将软件排行写入本地。
- 数据根目录为 `%ProgramData%\UdpPortWatch`。连续历史最多 32 个 UTC 日槽、约 44 MiB。网络、UDP 和应用流量分别轮转 32 份。迟到事件最多等待 8 秒，超窗计数保存在状态心跳中。缺测和启动前时段会分开处理。
- 管理员可以在数据目录创建 `sampling.txt`，写入 `15`、`30` 或 `60` 调整正常采样秒数，写入 `pause` 暂停联网检测并保留 UDP 监控。恢复时写回数字。
- 维护时用 `Stop-Service UdpPortWatch`，备份原程序及数据目录，再更新完整程序包。用 `Start-Service UdpPortWatch` 启动并检查心跳。若需回退，停止服务并还原成套旧程序，保留当下的采样和事件文件。

## English

Manual diagnostics work with the desktop EXE alone. The optional service runs independently after the window closes. This collector targets a self-managed QUIC endpoint and a local Mihomo HTTP proxy. It requires Windows x64 (Windows 11 recommended), the x64 .NET 10 runtime, Windows QUIC and ETW support, and administrator rights for setup.

For a **fresh installation**, verify the collector archive with `Get-FileHash` and the release checksums. Extract the binaries and dependencies to the administrator-protected `%ProgramFiles%\UdpPortWatch` folder. Prepare your own four-line configuration as shown below. Run the registration steps in elevated Windows PowerShell 5.1. The service runs as LocalService and starts at boot. The example grants read access to the installing account. If another account runs the UI, set the reader SID accordingly before provisioning. Check `运行状态.txt` after startup and confirm new samples. Invalid or absent target settings leave only UDP monitoring available.

The service probes the gateway, domestic TCP controls, target Ping and a pinned UDP 443 QUIC handshake. It uses a recognized local Mihomo listener to check the expected public exit against Cloudflare trace, with a Google 204 fallback. ETW send/receive metadata provides per-app estimates. Application-side traffic can differ from adapter totals. Windowed incident files may include process names, PIDs and start times. Packet payloads are not stored.

Continuous history uses 32 rotating UTC day slots (about 44 MiB maximum). Network, UDP and app-traffic incident files each rotate through 32 slots. Events can arrive up to eight seconds late. Older arrivals are counted in the heartbeat. Administrators may set `sampling.txt` to `15`, `30`, `60` seconds or `pause`. Pausing network probes keeps UDP monitoring active. For upgrades, stop the service and back up the program and data folders before replacing the full binary set. Restart and verify new samples. To roll back, restore the previous binary set while retaining current data.

## 配置格式 / Configuration format

`watch-target.ini` · UTF-8 · 4 lines

| 行 / Line | 内容 / Value |
| --- | --- |
| 1 | 目标公网 IPv4，同时作为代理预期出口 / Public IPv4 of the target and expected proxy exit |
| 2 | 本地 HTTP 代理端口 / Local HTTP proxy port, 1024–65535 |
| 3 | 从可信来源获取的服务器叶证书 SHA-256 指纹，64 位十六进制 / Trusted SHA-256 leaf-certificate fingerprint, 64 hex characters |
| 4 | 物理网卡 GUID / Physical interface GUID from `Get-NetAdapter -Physical` |

## 全新注册 / First registration

在包含本机配置文件的目录中运行，安装前核对路径和账号。Run from the folder containing your prepared local configuration. Check the paths and account first.

```powershell
$ErrorActionPreference = 'Stop'
$name = 'UdpPortWatch'
$exe = Join-Path $env:ProgramFiles 'UdpPortWatch\UdpPortWatch.exe'
$folder = Join-Path $env:ProgramData $name
$config = (Resolve-Path -LiteralPath '.\watch-target.ini').Path
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Extract the verified collector package first.' }
if ((Get-Service -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $folder)) {
    throw 'Existing service or data directory. Use the maintenance procedure.'
}
$reader = [Security.Principal.WindowsIdentity]::GetCurrent().User
New-Service -Name $name -BinaryPathName ('"' + $exe + '" --service') -StartupType Manual
function Set-WatchServiceOption {
    & "$env:SystemRoot\System32\sc.exe" @args
    if ($LASTEXITCODE -ne 0) { throw 'Service configuration failed.' }
}
Set-WatchServiceOption config $name 'obj=' 'NT AUTHORITY\LocalService'
Set-WatchServiceOption sidtype $name unrestricted
$serviceSid = [Security.Principal.NTAccount]::new('NT SERVICE', $name).Translate([Security.Principal.SecurityIdentifier])
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$acl.SetOwner($admins)
foreach ($entry in @(@($admins, 'FullControl'), @($system, 'FullControl'), @($serviceSid, 'Modify'), @($reader, 'ReadAndExecute'))) {
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($entry[0], $entry[1], 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
}
$dir = [IO.Directory]::CreateDirectory($folder, $acl)
$actual = Get-Acl -LiteralPath $folder
if (($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $actual.GetSecurityDescriptorSddlForm('Owner,Access') -ne $acl.GetSecurityDescriptorSddlForm('Owner,Access')) {
    throw 'Unexpected data directory permissions.'
}
Copy-Item -LiteralPath $config -Destination (Join-Path $folder 'watch-target.ini')
Set-WatchServiceOption failure $name 'reset=' 86400 'actions=' 'restart/15000/restart/60000/restart/300000'
Set-Service -Name $name -StartupType Automatic
Start-Service -Name $name
```

## 从源码构建 / Build the collector

```powershell
dotnet publish Service/UdpPortWatch.csproj -c Release -o Service/bin/Publish
```
