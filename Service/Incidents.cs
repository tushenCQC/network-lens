using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Globalization;

namespace UdpPortWatch {
  internal sealed class Notice {
    internal DateTime Utc;
    internal long Record;
    internal string Text;
    internal bool Critical;
    internal static Notice FromSystem(DateTime time, long id) {
      return new Notice {Utc=time,Record=id,Text="系统 Tcpip 4266，事件记录号 "+id,Critical=true};
    }
  }
  internal sealed class Journal {
    public const int Slots=32,Pre=120,Post=30;
    public readonly string Dir;
    public readonly bool Test;
    readonly Queue<Frame> window=new Queue<Frame>();
    readonly List<Frame> evidence=new List<Frame>();
    readonly List<Notice> reasons=new List<Notice>();
    DateTime due,opened,lastHigh,nextWrite;
    bool high,dirty;
    int sequence,excess;
    string file,savedCursor;
    public long Cursor; public DateTime CursorUtc;
    public string Last="无";
    public string Error="无";
    public bool Active {get{return file!=null;}}
    public int Buffered {get{return window.Count;}}
    public string CursorText {get{return CursorUtc.Ticks.ToString(CultureInfo.InvariantCulture)+" "+Cursor;}}
    public Journal(string dir,bool test) {
      Dir=dir;Test=test;
      if(Watch.ServiceMode)Watch.CheckData();else Directory.CreateDirectory(Dir);
      Directory.CreateDirectory(Path.Combine(Dir,"incidents"));
      if(Watch.ServiceMode)Watch.CheckData();
      DateTime recent=DateTime.MinValue;
      for(int i=1;i<=Slots;i++){
        string f=Slot(i);DateTime t=File.Exists(f)?File.GetLastWriteTimeUtc(f):DateTime.MinValue;
        if(t>recent) {recent=t;sequence=i;Last=Path.GetFileName(f);}
      }
      string path=Path.Combine(Dir,"cursor.dat");
      if(File.Exists(path)){
        string[] s=File.ReadAllText(path).Trim().Split(' ');
        long ticks,id;
        if(s.Length==2 && long.TryParse(s[0],out ticks) && ticks>0 && ticks<=DateTime.MaxValue.Ticks && long.TryParse(s[1],out id)){
          CursorUtc=new DateTime(ticks,DateTimeKind.Utc);Cursor=id;savedCursor=CursorText;
        }
      }
      if(CursorUtc==DateTime.MinValue){CursorUtc=DateTime.UtcNow;SaveCursor();}
    }
    string Slot(int n){return Path.Combine(Dir,"incidents","UDP-"+n.ToString("00")+".txt");}
    public static void Atomic(string dest,string contents) {
      if(Watch.ServiceMode)Watch.CheckData(String.Equals(Path.GetFileName(Path.GetDirectoryName(dest)),"network",StringComparison.OrdinalIgnoreCase));
      string tmp=dest+".new";
      File.WriteAllText(tmp,contents,new UTF8Encoding(true));
      if(File.Exists(dest)) File.Replace(tmp,dest,null);else File.Move(tmp,dest);
    }
    void SaveCursor(){string current=CursorText;if(current!=savedCursor){Atomic(Path.Combine(Dir,"cursor.dat"),current);savedCursor=current;}}
    public bool After(Notice n){
      return n.Record==0 || n.Utc>CursorUtc || (n.Utc==CursorUtc && n.Record>Cursor);
    }
    public void Observe(Frame f) {
      while(window.Count>0 && (window.Count>=Pre+1 || (f.Utc-window.Peek().Utc).TotalSeconds>Pre+0.5 || f.Utc<window.Peek().Utc))window.Dequeue();
      window.Enqueue(f);
      if(Active && evidence.Count<210) evidence.Add(f);
      int top=f.Top.Count==0?0:f.Top[0].Total;
      bool hot=f.Total>=1024 || top>=512;
      if(hot && (!high || (f.Utc-lastHigh).TotalMinutes>=15)){
        lastHigh=f.Utc;
        Add(new Notice{Utc=f.Utc,Text="占用预警（单进程 ≥ 512 或 IPv4 与 IPv6 合计 ≥ 1024），"+f.Summary},f.Utc);
      }
      if(hot)high=true;
      else if(f.Complete && f.Total<768 && top<384) high=false;
    }
    public void Add(Notice n, DateTime now){
      if(!After(n))return;
      if(!Active){
        file=Slot(sequence=sequence%Slots+1);
        opened=now;due=now.AddSeconds(Post);nextWrite=now;
        evidence.Clear();reasons.Clear();excess=0;
        foreach(var f in window)evidence.Add(f);
      }
      if(reasons.Count<64)reasons.Add(n);
      else {excess++; if(n.Record>0)reasons[63]=n;}
      if(n.Critical) due=now.AddSeconds(Post)<opened.AddSeconds(75)?now.AddSeconds(Post):opened.AddSeconds(75);
      if(n.Record>0) {Cursor=n.Record;CursorUtc=n.Utc;}
      dirty=true;
    }
    public void Flush(DateTime now,bool stop) {
      if(!Active)return;
      bool done=now>=due || stop || now<opened;
      if(!done && (!dirty || now<nextWrite))return;
      nextWrite=now.AddSeconds(5);
      try{
        Atomic(file,Render(done?(stop?"进程退出时保存":"已完成"):"已保存现场，正在补充后续采样"));
        Last=Path.GetFileName(file);SaveCursor();dirty=false;Error="无";
        if(done){file=null;evidence.Clear();reasons.Clear();}
      } catch(Exception ex){Error="异常文件写入失败 "+ex.GetType().Name+" "+ex.HResult;dirty=true;}
    }
    internal static string Local(DateTime utc){return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz",CultureInfo.InvariantCulture);}
    string Render(string state) {
      var b=new StringBuilder(24576);
      b.AppendLine(Test?"【隔离测试，非真实新告警】":"UDP 端口监控  ·  本机异常现场");
      b.AppendLine(state+"  |  开始记录 "+Local(opened));
      foreach(Notice n in reasons){b.Append(Local(n.Utc)).Append("  ").AppendLine(n.Text);}
      if(excess>0)b.AppendLine("本窗口另合并 "+excess+" 条提示");
      b.AppendLine("IPv4、IPv6 分开按端口号去重。同一端口可能由多个进程共享。统计区间 49152—65535。");
      b.AppendLine("占用最多的程序和申请失败的程序可能不同。4266 本身不含责任进程，排名只提供线索。");
      b.AppendLine("进程标识为 文件名 [PID] @启动时间，权限受限时省略启动时间。每秒抽样可能漏掉短暂的绑定或已退出进程。");
      b.AppendLine("ETW 1519 是自动分配请求，1394 是绑定失败时的执行上下文。程序名按 PID 查询，未核实的仅作线索。");
      b.AppendLine("ETW 按送达批次统计，不能当作精确每秒速率。单个采样周期同一进程同类失败只展示一次。");
      DateTime first=reasons[0].Utc;
      int before=0,after=0,fail=0; Frame peak=null;
      var max=new Dictionary<string,int>();var when=new Dictionary<string,DateTime>();
      foreach(Frame f in evidence){
        if(!f.Complete)fail++;
        if(Math.Abs((f.Utc-first).TotalSeconds)<=5){if(f.Utc<=first)before++;else after++;}
        if(peak==null || f.Total>peak.Total) peak=f;
        foreach(Count c in f.Top){
          string k=c.App.Tag;int old;
          if(!max.TryGetValue(k,out old)||old<c.Total){max[k]=c.Total;when[k]=f.Utc;}
        }
      }
      b.AppendLine("采样 "+evidence.Count+" 次，读取不完整 "+fail+" 次。首条提示前后各 5 秒内分别有 "+before+" / "+after+" 次采样。");
      if(before==0 && after==0)b.AppendLine("缺少事发附近样本，可能是开机或恢复后补记。请勿用下面的占用排名推断当时的原因。");
      if(peak!=null)b.AppendLine("采样合计峰值 "+peak.Total+"  "+Local(peak.Utc)+"  "+peak.Summary);
      b.AppendLine("\r\n采样期间各进程的峰值（每帧保留前 32 个，以下最多列 64 个）");
      var ids=new List<string>(max.Keys); ids.Sort(delegate(string x,string y){return max[y].CompareTo(max[x]);});
      for(int i=0;i<Math.Min(64,ids.Count);i++){
        string k=ids[i]; b.Append(max[k].ToString().PadLeft(6)).Append("   ").Append(Local(when[k])).Append("   ").AppendLine(k);
      }
      b.AppendLine("\r\n本地时间  |  IPv4  IPv6  |  前 8 个进程，每项为名称 [PID] IPv4数/IPv6数");
      foreach(Frame f in evidence){
        b.Append(Local(f.Utc)).Append("   ").Append(f.V4).Append("   ").Append(f.V6);
        if(!f.Complete)b.Append("  读取错误 ").Append(f.Err4).Append("/").Append(f.Err6);
        for(int j=0;j<Math.Min(8,f.Top.Count);j++){
          var c=f.Top[j];string im=c.App.Image;
          b.Append("  |  ").Append(im.Length>52?im.Substring(0,52):im).Append(" [").Append(c.App.Pid).Append("] ").Append(c.V4).Append("/").Append(c.V6);
        }
        if(f.Requests>0)b.Append("  |  自动申请 ").Append(f.Requests).Append(f.RequestLeaders);
        b.AppendLine();
      }
      return b.ToString();
    }
  }
}
