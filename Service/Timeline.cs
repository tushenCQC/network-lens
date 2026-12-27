using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using LensData;

namespace UdpPortWatch {
  internal sealed class NetTimeline {
    internal const int Normal=30,Fast=5,Slots=32;
    readonly string directory;
    readonly bool simulation;
    readonly TrafficJournal traffic;
    readonly Queue<RouteSample> prior=new Queue<RouteSample>();
    readonly List<RouteSample> head=new List<RouteSample>();
    readonly Queue<RouteSample> tail=new Queue<RouteSample>();
    readonly List<string> marks=new List<string>();
    int sequence,slow,runs,success,gaps,removed,skippedMarks,post,slowCount;
    bool ready;
    string current,initial;
    DateTime first,recovered,lastWrite,firstSlow,started;
    public bool Verified {get;private set;}
    public bool Open {get{return current!=null;}}
    public string State="等待首轮检测",Last="无",Error="无";
    public string Detail="尚无结果";
    public int Interval=Normal;
    public int Baseline=Normal;
    public int Count {get;private set;}
    public NetTimeline(string root,bool test,TrafficJournal traffic=null){
      directory=Path.Combine(root,"network");simulation=test;
      this.traffic=traffic;
      if(Watch.ServiceMode)Watch.CheckData(true);
      Directory.CreateDirectory(directory);
      if(Watch.ServiceMode)Watch.CheckData(true);
      DateTime recent=DateTime.MinValue;
      for(int i=1;i<=Slots;i++){
        string f=Slot(i);
        if(!File.Exists(f))continue;
        var ts=File.GetLastWriteTimeUtc(f);
        if(ts<=recent)continue;
        recent=ts;sequence=i;Last=Path.GetFileName(f);
      }
    }
    string Slot(int i){return Path.Combine(directory,"NET-"+i.ToString("00")+".txt");}
    void Event(DateTime at,string text){
      string line=Journal.Local(at)+"  "+text;
      if(marks.Count<64)marks.Add(line);
      else {marks[63]=line;skippedMarks++;}
    }
    void Keep(RouteSample s){
      if(head.Count<48)head.Add(s);
      else {
        if(tail.Count>=100){tail.Dequeue();removed++;}
        tail.Enqueue(s);
      }
    }
    void Begin(RouteSample s){
      current=Slot(sequence=sequence%Slots+1);
      first=s.At;initial=s.Cause;lastWrite=DateTime.MinValue;recovered=DateTime.MinValue;
      head.Clear();tail.Clear();marks.Clear();removed=skippedMarks=runs=success=gaps=0;post=0;
      foreach(var old in prior)Keep(old);
      Event(first,"首次异常 · "+initial);
    }
    static bool Impaired(RouteSample s){return s.Broken || s.Secondary;}
    public void Observe(RouteSample s){
      var at=s.At;
      if(prior.Count>0 && prior.Peek().At>at)prior.Clear();
      while(prior.Count>0 && (prior.Count>=32 || (at-prior.Peek().At).TotalSeconds>121))prior.Dequeue();
      if(Count++==0)started=at;
      if(s.Core>0)ready=true;
      // Before the user has signed in, a missing interactive proxy is expected.
      if(!ready && !Open && s.Core==0 && !s.InternalError && s.HasPath && s.Domestic.Ok && s.Quic.Ok &&
         at>=started && (at-started).TotalSeconds<90)s.Skipped=true;
      Verified=s.HasPath && s.Core>0 && s.Domestic.Ok && s.Quic.Ok && s.Proxy.Ok && !s.InternalError;
      Detail=s.Show();
      bool bad=Impaired(s);
      bool changed=false;
      if(bad){
        if(slow++==0)firstSlow=at;
        // With per-app history enabled a single slow round needs an event key too.
        if(!Open && (traffic!=null || s.Broken || slow>=2)){
          Begin(s);
          if(slow>=2){first=firstSlow;Event(at,"连续两轮检测异常");}
          traffic?.Begin(sequence,first,simulation);
          changed=true;
        }
        if(Open){
          if(success>0){Event(at,"再次异常 · "+s.Cause);changed=true;}
          success=0;recovered=DateTime.MinValue;post=0;
          if(++gaps==2){Event(at,"异常已复现");changed=true;}
          slowCount++;
          if(slow==2 && first==firstSlow && traffic!=null)Event(at,"连续两轮检测异常");
        }
        double age=(at-firstSlow).TotalSeconds;
        Interval=age<60?Fast:age<180?10:Normal;
        State=slow==1?"异常复查":(s.Broken?"连接异常":"部分探测异常");
      }else{
        slow=0;
        if(Open){
          if(success++==0){recovered=at;Event(at,"首轮恢复");changed=true;}
          if(success==2){Event(at,"连续两轮恢复");changed=true;}
          gaps=0;post++;
          Interval=Fast;State="恢复观察";
        }else{
          State=s.Skipped?"等待 Clash 启动":s.Router.Ok && s.Server.Ok?"正常":"业务正常，Ping 有缺样";
          Interval=Baseline;
        }
      }
      if(Open){
        Keep(s);runs++;
        bool done=success>=2 && post>=2 && (at-recovered).TotalSeconds>=30;
        if(done || changed || (at-lastWrite).TotalSeconds>=30 || at<lastWrite) Save(at,done,false);
        if(!Open){State="已恢复";Interval=Baseline;}
      }
      prior.Enqueue(s);
    }
    public void Udp(DateTime at){
      if(Open)Event(at,"同期出现本机 UDP 告警，另见 incidents 目录");
    }
    public void Close(DateTime at){
      if(Open)Save(at,false,true);
      traffic?.Break();
    }
    public void Break(DateTime at){
      Close(at);
      prior.Clear();
      slow=success=gaps=post=slowCount=0;
      current=null;
      Verified=false;
      Interval=Baseline;
      Detail="等待下一轮检测";
      State="等待首轮检测";
    }
    void Save(DateTime at,bool done,bool stop){
      try{
        var b=new StringBuilder(8192);
        b.AppendLine(simulation?"【模拟测试】不属于真实故障":"网络监控 · 故障时间线");
        b.AppendLine(stop?"服务停止时保存，恢复情况未确认":done?"已恢复，完成后续观察":State+"，等待后续样本");
        b.AppendLine("首次异常  "+Journal.Local(first)+"  最近记录  "+Journal.Local(at));
        if(recovered!=DateTime.MinValue)b.AppendLine("最近首次恢复  "+Journal.Local(recovered)+"  观测间隔 "+Math.Max(0,(int)(recovered-first).TotalSeconds)+" 秒，实际中断起止时间可能在两次检测之间。");
        b.AppendLine("初步线索  "+initial);
        b.AppendLine("本次跟踪 "+runs+" 轮，其中 "+slowCount+" 轮有异常。单次 Ping 不回应不能判定掉线。");
        b.AppendLine("网关、VPS 为 Ping。国内为 TCP 443。QUIC 为独立 IPv4 证书指纹握手。代理为经 Clash 的 HTTPS 出口校验。备用仅在主站检测失败时使用。");
        b.AppendLine("时间为本机时间，标记每轮开始。时长包含不同网络环节，不能互相替代。监测只说明当时可达性，无法单独证明哪一端故障。");
        b.AppendLine("\r\n变化记录");
        foreach(var line in marks)b.AppendLine(line);
        if(skippedMarks>0)b.AppendLine("同一长事件另合并 "+skippedMarks+" 次变化");
        b.AppendLine("\r\n采样明细（含故障前最近两分钟）");
        foreach(var s in head)b.AppendLine(s.Show());
        if(removed>0)b.AppendLine("中间省略 "+removed+" 轮。保留开头和最新状态。");
        foreach(var s in tail)b.AppendLine(s.Show());
        Journal.Atomic(current,b.ToString());
        Last=Path.GetFileName(current);lastWrite=at;Error="无";
        traffic?.Checkpoint(at,done || stop);
        if(done || stop){current=null;head.Clear();tail.Clear();marks.Clear();slowCount=0;}
      }catch(Exception e){Error="网络证据写入失败 "+e.GetType().Name;}
    }
  }
  internal sealed class NetMonitor:IDisposable {
    readonly Probes probes;
    readonly CancellationTokenSource stop=new CancellationTokenSource();
    readonly NetTimeline timeline;
    readonly ContinuousHistory history;
    readonly SamplingPolicy policy;
    readonly TrafficJournal traffic;
    Task<RouteSample> pending;
    long next,last,readPolicy;
    bool portAlarm,discardPending,resetRates,resuming;
    DateTime previous;
    public NetMonitor(string root,Target config,TrafficJournal traffic=null) {
      probes=new Probes(config);
      this.traffic=traffic;
      timeline=new NetTimeline(root,false,traffic);
      history=new ContinuousHistory(root);
      policy=new SamplingPolicy(root);
    }
    string State => policy.Paused ? "已暂停联网检测" : timeline.State;
    // Dual timeouts can run longer than the 5 s retry cadence. Carry the next
    // actual scheduled interval, so a slow completed round is not a data gap.
    internal static int PlannedInterval(int requested, long roundMs) =>
      Math.Max(requested, (int)Math.Clamp((roundMs + 1999L) / 1000L, 1, 12));
    public string Key => (State=="业务正常，Ping 有缺样"?"正常":State)+" "+timeline.Last+" "+timeline.Error+" "+
      (timeline.Count==0?"0":"1")+" "+timeline.Verified+" "+policy.Seconds+" "+policy.Error+" "+history.Error;
    public string Status => "\r\n网络检测  "+State+(timeline.Verified?"  [NET OK]":"")+"  共 "+timeline.Count+" 轮，当前间隔 "+timeline.Interval+
      " 秒。下一轮不会与前一轮重叠。\r\n"+timeline.Detail+"\r\n网络异常  network 目录保留最近 32 份，最近文件 "+timeline.Last+"  写入异常 "+timeline.Error+
      "\r\n连续历史  history-v2，常态 "+policy.Seconds+" 秒。"+policy.Error+" "+history.Error;

    void Break(DateTime at, Condition marker){
      timeline.Break(at);
      history.Marker(at,marker);
      discardPending=pending!=null;
      previous=default;
      resetRates=true;
      next=0;
    }
    public void Tick(long elapsed,Frame f,bool alarm){
      long suspended=Interlocked.Exchange(ref Watch.SuspendedAt,0);
      if(suspended!=0){
        Break(new DateTime(suspended,DateTimeKind.Utc),Condition.Sleep);
        traffic?.Pause(true,f.Utc);
        resuming=true;
      }
      if(Watch.Sleeping)return;
      if(resuming){
        traffic?.Pause(policy.Paused,f.Utc);
        resuming=false;
      }
      if(elapsed>=readPolicy){
        bool paused=policy.Paused;
        int interval=policy.Seconds;
        policy.Reload();
        readPolicy=elapsed+10000;
        timeline.Baseline=policy.Seconds;
        if(policy.Paused && !paused){
          Break(f.Utc,Condition.Paused);
          traffic?.Pause(true,f.Utc);
        }else if(paused && !policy.Paused){
          traffic?.Pause(false,f.Utc);
          next=0;
        }else if(!timeline.Open && interval!=policy.Seconds)next=0;
      }
      if(policy.Paused)return;
      if(alarm && !portAlarm){timeline.Udp(DateTime.UtcNow);next=0;}
      portAlarm=alarm;
      if(discardPending){
        if(!pending.IsCompleted)return;
        pending=null;
        discardPending=false;
      }
      if(pending!=null && pending.IsCompleted){
        var x=pending.IsCompletedSuccessfully?pending.Result:new RouteSample{InternalError=true};
        pending=null;
        x.Ports=f.Complete ? f.Total : -1;
        if(f.Top.Count>0){x.MaxPorts=f.Top[0].Total;x.Largest=f.Top[0].App.Image+" ["+f.Top[0].App.Pid+"]";}
        if(previous!=default && (x.At<previous || (x.At-previous).TotalSeconds>timeline.Interval+15)){
          timeline.Break(previous);
          x.Up=x.Down=-1;
        }
        previous=x.At;
        timeline.Observe(x);
        int planned=PlannedInterval(timeline.Interval,elapsed-last);
        history.Observe(ContinuousHistory.Convert(x,planned,timeline.Open,alarm));
        next=Math.Max(elapsed+1000,last+1000L*timeline.Interval);
      }
      if(pending==null && elapsed>=next){
        if(resetRates){probes.ResetRates();resetRates=false;}
        last=elapsed;
        pending=Task.Run(()=>probes.Once(stop.Token));
      }
    }
    public void Dispose(){
      stop.Cancel();
      timeline.Close(DateTime.UtcNow);
      history.Marker(DateTime.UtcNow,Watch.ShuttingDown?Condition.Shutdown:Condition.Stopped);
      if(pending!=null)try{pending.Wait(1100);}catch{}
      probes.Dispose();stop.Dispose();
    }
  }
}
