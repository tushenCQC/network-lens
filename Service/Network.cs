using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.Quic;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

namespace UdpPortWatch {
  internal sealed class Target {
    internal readonly IPAddress Host;
    internal readonly byte[] Pin;
    internal readonly int Proxy;
    internal readonly Guid Nic;
    internal Target(string path) {
      string[] a=File.ReadAllLines(path);
      if(a.Length!=4 || !IPAddress.TryParse(a[0],out Host) || Host.AddressFamily!=AddressFamily.InterNetwork ||
          !int.TryParse(a[1],out Proxy) || Proxy<1024 || Proxy>65535 || a[2].Length!=64 || !Guid.TryParse(a[3],out Nic))
        throw new FormatException("Invalid destination");
      byte[] ip=Host.GetAddressBytes();
      if(ip[0]==0 || ip[0]==10 || ip[0]==127 || ip[0]>=224 || ip[0]==169 && ip[1]==254 ||
         ip[0]==192 && ip[1]==168 || ip[0]==172 && ip[1]>=16 && ip[1]<=31 || ip[0]==100 && ip[1]>=64 && ip[1]<=127)
        throw new FormatException("Not a public address");
      Pin=Convert.FromHexString(a[2]);
    }
  }
  internal sealed class Path4 {
    internal IPAddress Local,Gateway;
    internal int Index;
    internal NetworkInterface Adapter;
    internal static Path4 Find(Guid nic) {
      foreach(var n in NetworkInterface.GetAllNetworkInterfaces()){
        Guid g;
        if(!Guid.TryParse(n.Id,out g) || g!=nic || n.OperationalStatus!=OperationalStatus.Up)continue;
        var p=n.GetIPProperties();
        var obj=new Path4{Index=p.GetIPv4Properties().Index,Adapter=n};
        foreach(var x in p.UnicastAddresses){
          var ip=x.Address;
          if(ip.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip) &&
             x.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred && !ip.ToString().StartsWith("169.254.")){
             obj.Local=ip;break;
          }
        }
        foreach(var gw in p.GatewayAddresses)if(gw.Address.AddressFamily==AddressFamily.InterNetwork){obj.Gateway=gw.Address;break;}
        if(obj.Local!=null && obj.Gateway!=null)return obj;
      }
      return null;
    }
  }
  internal static class Listener {
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr data,ref int size,bool sort,int family,int cls,int reserved);
    // TCP_TABLE_OWNER_PID_LISTENER, IPv4. Only look at the selected local listener.
    internal static int Who(int port) {
      int n=0;uint rc=GetExtendedTcpTable(IntPtr.Zero,ref n,false,2,3,0);
      if(rc!=122 || n<4 || n>4*1024*1024)return -1;
      int room=n+2048;n=room;
      IntPtr b=Marshal.AllocHGlobal(room);
      try{
        rc=GetExtendedTcpTable(b,ref n,false,2,3,0);if(rc!=0)return -1;
        int count=Marshal.ReadInt32(b);
        if(count<0 || count>(room-4)/24)return -1;
        for(int i=0;i<count;i++){
          int j=4+24*i,addr=Marshal.ReadInt32(b,j+4);
          if(addr!=0 && addr!=0x0100007f)continue;
          if((Marshal.ReadByte(b,j+8)*256+Marshal.ReadByte(b,j+9))!=port)continue;
          int pid=Marshal.ReadInt32(b,j+20);
          string exe=Owner.Resolve((uint)pid).Image.ToLowerInvariant();
          if(exe is "未知" or "受限或已退出")return -1;
          if(exe=="verge-mihomo.exe" || exe=="verge-mihomo-alpha.exe" || exe=="mihomo.exe")return pid;
          return -2;
        }
        return 0;
      } finally {Marshal.FreeHGlobal(b);}
    }
  }
  internal readonly struct Reading {
    public readonly int Ms;
    public readonly string Reason;
    public bool Ok {get{return Reason==null && Ms>0;}}
    public Reading(int ms){Ms=Math.Max(1,ms);Reason=null;}
    public Reading(string reason){Reason=reason;Ms=0;}
    public override string ToString(){return Ok?Ms+"ms":Reason??"未测";}
    public static Reading Fail(Exception e){
      if(e is OperationCanceledException || e is TimeoutException)return new Reading("超时");
      if(e is AuthenticationException)return new Reading("证书或TLS失败");
      if(e is QuicException q)return new Reading("QUIC-"+q.QuicError);
      if(e is HttpRequestException h)return new Reading("HTTPS-"+h.HttpRequestError);
      if(e is SocketException s)return new Reading("socket-"+s.SocketErrorCode);
      return new Reading(e.GetType().Name);
    }
  }
  internal sealed class RouteSample {
    internal DateTime At=DateTime.UtcNow;
    internal Reading Router,Domestic,Server,Quic,Proxy,Alternate;
    internal int FirstByteMs,BackupFirstByteMs;
    internal long Up=-1,Down=-1;
    internal int Core=-1;
    internal bool HasPath,InternalError,Skipped;
    internal int Ports,MaxPorts; internal string Largest="无";
    internal bool ProxyWorks {get{return Proxy.Ok || Alternate.Ok;}}
    internal bool Broken {get{return !Skipped && (InternalError || !HasPath || Core<=0 || !ProxyWorks || !Domestic.Ok && !Router.Ok && !Quic.Ok);}}
    internal bool Secondary {get{return !Skipped && !Broken && (!Quic.Ok || !Domestic.Ok || !Proxy.Ok || Quic.Ms>=1000 || Proxy.Ms>=2500);}}
    internal string Cause {
      get {
        if(Skipped)return "开机等待 Clash";
        if(InternalError)return "本轮采样异常";
        if(!HasPath)return "监控网卡未就绪，或没有 IPv4 地址或网关";
        if(Core==-1)return "无法读取 Clash 监听状态";
        if(Core==-2)return "本地端口不属于已识别的 Clash 内核，未发送请求";
        if(Core==0)return "Clash 本地代理端口未监听";
        if(!Domestic.Ok && !Router.Ok && !Quic.Ok && !ProxyWorks)return "本地网络或上游均需核查";
        if(!Domestic.Ok && !Quic.Ok && !ProxyWorks)return "国内与目标节点探测同时异常，检查宽带或上游";
        if(Proxy.Reason=="出口不同")return "代理出口与监控节点不一致，需核对选线";
        if(!ProxyWorks && !Quic.Ok)return "UDP 443 握手和代理请求均失败，核查线路和服务器";
        if(!ProxyWorks)return "QUIC 正常，代理业务请求失败，检查 Clash、HY2 会话或出口";
        if(!Proxy.Ok)return "主要检测站异常，备用代理请求成功";
        if(!Quic.Ok)return "代理仍通，独立 QUIC 新建握手异常";
        if(!Domestic.Ok)return "仅国内检测异常，其他路径可用";
        if(Quic.Ms>=1000 || Proxy.Ms>=2500)return "网络仍通，握手或代理响应偏慢";
        if(!Router.Ok || !Server.Ok)return "业务可用，部分 Ping 未响应";
        return "各项正常";
      }
    }
    internal string Show(){
      return Journal.Local(At)+"  网关 "+Router+"  国内 "+Domestic+"  VPS Ping "+Server+"  UDP443/QUIC "+Quic+
        "  Clash "+(Core>0?"PID "+Core:Core==0?"未监听":Core==-2?"进程不符":"未知")+
        "  代理 "+Proxy+(Alternate.Ok||Alternate.Reason!=null?"  备用 "+Alternate:"")+
        "  UDP 临时端口 "+Ports+"（占用最多 "+Largest+"，"+MaxPorts+"）  "+Cause;
    }
  }

  internal sealed class Probes:IDisposable {
    readonly Target target;
    readonly HttpClient web;
    readonly LinkRates rates=new LinkRates();
    static readonly IPAddress Ali=IPAddress.Parse("223.5.5.5"),Ali2=IPAddress.Parse("223.6.6.6");
    internal Probes(Target t){
      target=t;
      var h=new SocketsHttpHandler {
        UseProxy=true, Proxy=new WebProxy(new Uri("http://127.0.0.1:"+target.Proxy)),
        UseCookies=false,AllowAutoRedirect=false,ConnectTimeout=TimeSpan.FromSeconds(4),
        PooledConnectionLifetime=TimeSpan.FromMinutes(2),PooledConnectionIdleTimeout=TimeSpan.FromSeconds(40),
        MaxConnectionsPerServer=1,MaxResponseHeadersLength=16,AutomaticDecompression=DecompressionMethods.None,
        PlaintextStreamFilter=FirstByte.Filter
      };
      web=new HttpClient(h){Timeout=TimeSpan.FromSeconds(5),MaxResponseContentBufferSize=4096};
    }
    internal static async Task<Reading> Echo(IPAddress host,CancellationToken stop){
      try{
        using(var p=new Ping()){
          var r=await p.SendPingAsync(host,TimeSpan.FromMilliseconds(950),new byte[16],null,stop);
          return r.Status==IPStatus.Success?new Reading((int)r.RoundtripTime):new Reading("未回包");
        }
      }catch(Exception e){return Reading.Fail(e);}
    }
    static async Task<Reading> Domestic(Path4 net,CancellationToken stop){
      Reading result=default;
      foreach(var addr in new[]{Ali,Ali2}){
        if(stop.IsCancellationRequested)break;
        try{
          using var s=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
          s.SetSocketOption(SocketOptionLevel.IP,(SocketOptionName)31,IPAddress.HostToNetworkOrder(net.Index)); // Windows IP_UNICAST_IF
          s.Bind(new IPEndPoint(net.Local,0));
          using var cts=CancellationTokenSource.CreateLinkedTokenSource(stop);cts.CancelAfter(1600);
          long t=Stopwatch.GetTimestamp();
          await s.ConnectAsync(new IPEndPoint(addr,443),cts.Token);
          return new Reading((int)Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }catch(Exception e){result=Reading.Fail(e);}
      }
      return result;
    }
    async Task<Reading> Handshake(Path4 net,CancellationToken stop){
      if(!QuicConnection.IsSupported)return new Reading("系统不支持");
      bool mismatch=false;
      try{
        var tls=new SslClientAuthenticationOptions{TargetHost=target.Host.ToString(),
          ApplicationProtocols=new List<SslApplicationProtocol>{SslApplicationProtocol.Http3},
          RemoteCertificateValidationCallback=(sender,cert,chain,errors)=>{
            mismatch=cert==null || !CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256),target.Pin);
            return !mismatch;
          }};
        using var cts=CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(3000);
        var opt=new QuicClientConnectionOptions{RemoteEndPoint=new IPEndPoint(target.Host,443),
          LocalEndPoint=new IPEndPoint(net.Local,0),DefaultStreamErrorCode=0,DefaultCloseErrorCode=0,
          ClientAuthenticationOptions=tls,IdleTimeout=TimeSpan.FromSeconds(4)};
        long t=Stopwatch.GetTimestamp();
        await using var q=await QuicConnection.ConnectAsync(opt,cts.Token);
        return new Reading((int)Stopwatch.GetElapsedTime(t).TotalMilliseconds);
      }catch(Exception e){return mismatch?new Reading("证书指纹不符"):Reading.Fail(e);}
    }
    async Task<Reading> Web(RouteSample sample,bool second,CancellationToken stop){
      FirstByte timing=null;
      try{
        using var req=new HttpRequestMessage(HttpMethod.Get,second?"https://www.gstatic.com/generate_204":"https://www.cloudflare.com/cdn-cgi/trace");
        // Always validate the current path, including when switching nodes.
        req.Headers.ConnectionClose=true;
        long t=Stopwatch.GetTimestamp();
        timing=new FirstByte(req);
        using var resp=await web.SendAsync(req,HttpCompletionOption.ResponseContentRead,stop);
        if(second && (int)resp.StatusCode!=204 || !second && (int)resp.StatusCode!=200)return new Reading("HTTP-"+(int)resp.StatusCode);
        if(!second){
          var data=await resp.Content.ReadAsStringAsync(stop);
          if(!("\n"+data.Replace("\r","")+"\n").Contains("\nip="+target.Host+"\n",StringComparison.Ordinal))
             return new Reading(data.Contains("ip=")?"出口不同":"回包异常");
        }
        return new Reading((int)Stopwatch.GetElapsedTime(t).TotalMilliseconds);
      }catch(Exception e){return Reading.Fail(e);}
      finally {
        if(second)sample.BackupFirstByteMs=timing?.Milliseconds??0;
        else sample.FirstByteMs=timing?.Milliseconds??0;
      }
    }
    async Task Business(RouteSample x,CancellationToken stop){
      if(x.Core<=0)return;
      x.Proxy=await Web(x,false,stop);
      if(!x.Proxy.Ok && x.Proxy.Reason!="出口不同" && !stop.IsCancellationRequested)x.Alternate=await Web(x,true,stop);
    }
    internal async Task<RouteSample> Once(CancellationToken token) {
      var x=new RouteSample();
      try{
        x.Core=Listener.Who(target.Proxy);
        var net=Path4.Find(target.Nic);
        if(net==null){rates.Reset();return x;}
        x.HasPath=true;
        rates.Measure(net.Adapter,x);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(8000);
        var ct=budget.Token;
        var a=Echo(net.Gateway,ct);var b=Domestic(net,ct);var c=Echo(target.Host,ct);
        var d=Handshake(net,ct);var e=Business(x,ct);
        await Task.WhenAll(a,b,c,d,e);
        x.Router=a.Result;x.Domestic=b.Result;x.Server=c.Result;x.Quic=d.Result;
      }catch(Exception){x.InternalError=true;}
      return x;
    }
    public void ResetRates(){rates.Reset();}
    public void Dispose(){web.Dispose();}
  }
}
