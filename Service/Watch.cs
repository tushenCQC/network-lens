using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Reflection;
using System.ServiceProcess;
[assembly:AssemblyVersion("2.1.1.0")]
[assembly:AssemblyFileVersion("2.1.1.0")]
[assembly:System.Runtime.Versioning.SupportedOSPlatform("windows10.0.20348")]
[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("UdpPortWatch.Tests")]
[assembly:AssemblyProduct("UDP Port Watch")]
[assembly:AssemblyDescription("Local UDP port occupancy and Tcpip 4266 monitor")]
namespace UdpPortWatch {
  internal sealed class SystemFeed:IDisposable {
    const string Filter="*[System[(EventID=4266) and Provider[@Name='Tcpip']]]";
    EventLogWatcher watcher;
    readonly object gate=new object();
    readonly Queue<Notice> events=new Queue<Notice>();
    readonly AutoResetEvent signal;
    volatile bool lost;
    volatile bool closed;
    internal string Health="等待启动";
    internal DateTime Since;
    DateTime retry=DateTime.MinValue;
    public SystemFeed(AutoResetEvent wake,DateTime start){signal=wake;Since=start;}
    internal static Notice Read(EventRecord ev) {
      if(ev.Id!=4266 || !String.Equals(ev.ProviderName,"Tcpip",StringComparison.OrdinalIgnoreCase) || !ev.TimeCreated.HasValue || !ev.RecordId.HasValue) return null;
      return Notice.FromSystem(ev.TimeCreated.Value.ToUniversalTime(),ev.RecordId.Value);
    }
    internal static Notice Last(){
      var q=new EventLogQuery("System",PathType.LogName,Filter){ReverseDirection=true};
      using(var r=new EventLogReader(q))using(var e=r.ReadEvent())return e==null?null:Read(e);
    }
    void OnEvent(object sender,EventRecordWrittenEventArgs a){
      try{
        using(var ev=a.EventRecord){
          if(closed)return;
          if(a.EventException!=null || ev==null){lost=true;signal.Set();return;}
          Notice n=Read(ev);
          if(n==null || n.Utc<Since) return;
          lock(gate){if(events.Count>=128) events.Dequeue();events.Enqueue(n);}
          signal.Set();
        }
      }catch{lost=true;}
    }
    void Disconnect(){if(watcher!=null){watcher.EventRecordWritten-=OnEvent;watcher.Dispose();watcher=null;}}
    public void Maintain(DateTime now){
      if(watcher!=null && !lost || now<retry)return;
      try{
        Disconnect();lost=false;
        watcher=new EventLogWatcher(new EventLogQuery("System",PathType.LogName,Filter),null,true);
        watcher.EventRecordWritten+=OnEvent;watcher.Enabled=true;
        Health="已订阅系统 Tcpip 4266";
      }catch(Exception ex){
        Disconnect();Health="订阅异常，15 秒轮询 "+ex.GetType().Name;
        try{
          var n=Last();
          if(n!=null && n.Utc>=Since){lock(gate){events.Enqueue(n);}}
        }catch(Exception e){Health="系统日志读取失败 "+e.GetType().Name;}
        retry=now.AddSeconds(15);
      }
    }
    public void Drain(Journal j,DateTime now){
      lock(gate){while(events.Count>0)j.Add(events.Dequeue(),now);}
    }
    public void Dispose(){closed=true;Disconnect();}
  }

  internal sealed class Watch {
    internal const string Name="UdpPortWatch";
    internal static bool ServiceMode;
    internal static volatile bool ShuttingDown;
    internal static long SuspendedAt;
    internal static volatile bool Sleeping;
    internal static string Data {get{return Path.Combine(Environment.GetFolderPath(ServiceMode?Environment.SpecialFolder.CommonApplicationData:Environment.SpecialFolder.LocalApplicationData),Name);}}
    internal static void CheckData(bool checkNetwork=false){
      var d=new DirectoryInfo(Data);var sub=new DirectoryInfo(Path.Combine(Data,"incidents"));
      var network=new DirectoryInfo(Path.Combine(Data,"network"));
      if(!d.Exists || (d.Attributes&FileAttributes.ReparsePoint)!=0 || (sub.Exists && (sub.Attributes&FileAttributes.ReparsePoint)!=0) ||
         (checkNetwork && network.Exists && (network.Attributes&FileAttributes.ReparsePoint)!=0) ||
         d.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier)).Value!="S-1-5-32-544")
        throw new InvalidOperationException("Data ACL");
    }
    internal static string Stamp(string path) {return Path.Combine(path,"运行状态.txt");}
    internal static readonly DateTime Started=DateTime.UtcNow;
    internal static NetMonitor Attach(string dir,bool enable,TrafficMeter meter,TrafficJournal traffic,out string error) {
      error="";
      if(!enable)return null;
      try{
        if(ServiceMode)Watch.CheckData(true);
        string file=Path.Combine(dir,"watch-target.ini");
        if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)throw new IOException();
        var target=new Target(file);
        meter.Configure(target.Proxy);
        return new NetMonitor(dir,target,traffic);
      }catch(Exception e){
        error="网络监控未就绪，UDP 监控仍运行 "+e.GetType().Name;
        return null;
      }
    }
    internal static int Run(string dir,WaitHandle stop) {
      var j=new Journal(dir,false);
      var traffic=new TrafficJournal(dir,Started);
      string trafficError="";
      string attachError;
      using(var wake=new AutoResetEvent(false))
      using(var feed=new SystemFeed(wake,j.CursorUtc))
      using(var trace=new Trace(wake))
      using(var net=Attach(dir,ServiceMode,trace.Traffic,traffic,out attachError))
      using(var sampler=new Sampler()){
        var waits=new WaitHandle[]{stop,wake};var timer=Stopwatch.StartNew();
        long next=0,refresh=0,checks=0;Frame f=null;string lastStatus="";
        long lastReport=0;int failures=0;string lastError="";int ownPid=Environment.ProcessId;
        while(true){
          try {
            DateTime now=DateTime.UtcNow;
            feed.Maintain(now);
            if(ServiceMode)trace.Maintain(now);
            bool sampled=false;
            if(timer.ElapsedMilliseconds>=next){
              f=sampler.Take();checks++;sampled=true;
              next+=1000;
              if(next<=timer.ElapsedMilliseconds) next=timer.ElapsedMilliseconds+1000;
            }
            now=DateTime.UtcNow;
            if(sampled)j.Observe(f);
            if(ServiceMode)trace.Drain(sampled?f:null,j,now);
            feed.Drain(j,now);
            j.Flush(now,false);
            if(net!=null && sampled){
              try {
                traffic.Push(trace.Traffic.Drain(now));
                trafficError="";
              } catch(Exception e) {trafficError="流量统计异常 "+e.GetType().Name;}
              try{net.Tick(timer.ElapsedMilliseconds,f,j.Active);attachError="";}
              catch(Exception e){attachError="网络检测异常 "+e.GetType().Name;}
            }
            string status=feed.Health+" "+trace.Health+" "+j.Error+" "+(j.Active?"正在记录":"待命")+" "+j.Last+" "+f.Err4+"/"+f.Err6+" "+net?.Key;
            status += " " + trace.Traffic.Health + " " + traffic.Health + " " + trafficError;
            if((timer.ElapsedMilliseconds>=refresh || lastStatus!=status || (sampled && (checks==3 || checks==16 || checks==61))) && timer.ElapsedMilliseconds>=lastReport){
              string msg="UDP 端口与网络监控  v2.1  ·  "+(ServiceMode?"开机服务":"当前用户")+"  ·  服务版本 2.1.1\r\n启动  "+Journal.Local(Started)+"  PID "+ownPid+
              "\r\n最近心跳  "+Journal.Local(now)+"  已采样 "+checks+" 次（常态每 5 分钟更新状态）"+
              "\r\n"+feed.Health+"。每秒检查一次进程占用，内存保留最近 120 秒，事发后继续采样 30 秒。"+
              "\r\n监控临时端口范围 49152—65535。"+trace.Health+"。"+(ServiceMode?trace.Stats:"")+
              "\r\n当次快照  "+f.Summary+"\r\n异常记录  "+(j.Active?"正在补充":"待命")+"  最近文件 "+j.Last+
              "\r\nincidents 文件夹循环保留 32 份。日志只在本机保存，不记录访问网址、IP、账号或数据包内容。"+
              (attachError.Length>0?"\r\n"+attachError:net==null?"":net.Status)+
              "\r\n应用流量  "+trace.Traffic.Health+" "+traffic.Health+" "+trafficError+
              "\r\n"+trace.Traffic.Diagnostics+
              "\r\n写入状态  "+j.Error+(lastError.Length==0?"":"\r\n上次异常 "+lastError)+"\r\n";
              try{Journal.Atomic(Stamp(dir),msg);lastStatus=status;refresh=timer.ElapsedMilliseconds+300000;}
              catch{lastReport=timer.ElapsedMilliseconds+15000;}
            }
            failures=0;
          }catch(Exception e){
            lastError=e.GetType().Name+" "+e.HResult;refresh=0;failures++;
            if(failures>30)return 12;
            if(stop.WaitOne(2000))break;
          }
          if(WaitHandle.WaitAny(waits,(int)Math.Max(0,Math.Min(1000,next-timer.ElapsedMilliseconds)))==0)break;
        }
        if(ServiceMode)trace.Drain(null,j,DateTime.UtcNow);
        feed.Drain(j,DateTime.UtcNow);j.Flush(DateTime.UtcNow,true);
        try{Journal.Atomic(Stamp(dir),"已正常停止  "+Journal.Local(DateTime.UtcNow)+"\r\n最近文件  "+j.Last);}catch{}
        return 0;
      }
    }
    [STAThread] static int Main(string[] args){
      const string single=@"Local\UdpPortWatch.52fe772a.v1",stop=single+".Stop";
      try{
        if(args.Length==1 && args[0]=="--service"){
          ServiceMode=true;ServiceBase.Run(new BootWatch());return 0;
        }
        if(args.Length==1 && args[0]=="--stop"){
          EventWaitHandle h;if(!EventWaitHandle.TryOpenExisting(stop,out h))return 0;
          using(h)h.Set();return 0;
        }
        // The collector is service-only. Double-clicks must not create a second sampler.
        return 2;
      }catch(Exception e){
        try{if(!ServiceMode)Directory.CreateDirectory(Data);Journal.Atomic(Stamp(Data),"启动或运行失败  "+Journal.Local(DateTime.UtcNow)+" "+e.GetType().Name+" "+e.HResult);}catch{}
        return 10;
      }
    }
  }
  internal sealed class BootWatch:ServiceBase {
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    Thread worker;
    public BootWatch(){ServiceName=Watch.Name;AutoLog=false;CanShutdown=true;CanStop=true;CanHandlePowerEvent=true;}
    protected override void OnStart(string[] args){
      worker=new Thread(delegate(){
        try{
          int code=Watch.Run(Watch.Data,stop);
          if(code!=0)Environment.Exit(code);
        }catch(Exception e){
          try{Journal.Atomic(Watch.Stamp(Watch.Data),"后台服务异常  "+e.GetType().Name+" "+e.HResult);}catch{}
          Environment.Exit(11);
        }
      }){IsBackground=true,Name="UDP sampler"};
      worker.Start();
    }
    protected override void OnStop(){stop.Set();if(worker!=null)worker.Join(9000);}
    protected override bool OnPowerEvent(PowerBroadcastStatus status){
      if(status==PowerBroadcastStatus.Suspend){
        Watch.Sleeping=true;
        Interlocked.Exchange(ref Watch.SuspendedAt,DateTime.UtcNow.Ticks);
      }else if(status==PowerBroadcastStatus.ResumeAutomatic || status==PowerBroadcastStatus.ResumeSuspend ||
               status==PowerBroadcastStatus.ResumeCritical)Watch.Sleeping=false;
      return true;
    }
    protected override void OnShutdown(){Watch.ShuttingDown=true;OnStop();}
  }
}
