using System;
using System.IO;
using System.IO.Pipes;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Text;
using System.Runtime.InteropServices;
using System.Linq;
using Microsoft.Win32.SafeHandles;
namespace HidProbe {
 static class Check {
  static int n,failed;
  static BindingFlags priv=BindingFlags.NonPublic|BindingFlags.Instance;
  static void Expect(bool ok,string what) {n++;if(!ok) {failed++;Console.WriteLine("FAIL "+what);}}
  static HidTarget Target(string group="g0",string mi="MI_01",string col="COL01",ushort vendor=0x1EAB,ushort product=0x3303,ushort page=0xff00,ushort usage=1,ushort size=64,string problem=null) {
   string vid=String.Format("VID_{0:X4}&PID_{1:X4}",vendor,product);
   string id=vid+(mi!=""?"&"+mi:"")+(col!=""?"&"+col:"");
   return new HidTarget {
     Vendor=vendor, Product=product, InterfaceId=mi, CollectionId=col, ProductName="Demo device",
     Path=@"\\?\hid#"+id+"#raw-secret-device-path-"+group,SerialNumber="mock-secret-serial-"+group,
     InstanceId=@"HID\"+id+@"\abcSECRETserial-"+group,
     Problem=problem,Usage=usage,Page=page,InputSize=size,OutputSize=64,FeatureSize=4,
     GroupId=@"USB\"+vid+@"\secretGroup-"+group
   };
  }
  static List<HidDevice> Group(params HidTarget[] devices){return HidDevice.Group(devices.ToList());}
  static HidPort Port(params HidTarget[] devices){return Group(devices).Single().DefaultPort;}
  static ProbeRun Scan(params HidTarget[] devices){return new ProbeRun(Port(devices),false);}
  static HidPort Pick(params HidTarget[] devices){return HidDevice.Select(Group(devices),null);}
  static void Privacy(string text,string marker) {
   foreach(var secret in new[]{"raw-secret-device-path","mock-secret-serial","abcSECRETserial","secretGroup"}) Expect(!text.Contains(secret),marker+" privacy "+secret);
  }
  static void CheckSummaryReport(ProbeRun run,string payload){
   string summary=run.Report(false);
   Privacy(summary,"summary");
   Expect(summary.Contains(run.Port.Device.HardwareId) && summary.Contains(run.Port.Name),"summary keeps selected interface");
   Expect(summary.Contains(run.Count+" 条"),"summary keeps packet count");
   Expect(!summary.Contains("HEX=") && !summary.Contains("ASCII=") && !summary.Contains(payload),"summary excludes packet bytes and text");
   Expect(!summary.Contains("[检测过程]") && !summary.Contains(" ms  HID-"),"summary excludes event and packet logs");
   Expect(!String.IsNullOrWhiteSpace(run.NextStep()),"diagnostic next step");
   if(run.Count>0)Expect(run.Report().Contains(payload),"full report still includes original packet text");
  }
  static void TestSelection(){
   Expect(Group().Count==0 && Pick()==null,"empty list");
   var empty = new ProbeRun(null,false);
   Expect(!empty.Report(false).Contains("HEX="),"empty report contains no packet data");
   Expect(empty.Blocked!=null && empty.Eligible==0 && empty.Report().Length>0,"no device report");
   var unrelated = Target("sony","MI_01","",0x1eab,0x3401);
   var unrelated2 = Target("hp","MI_01","",0x1f00,0x3303);
   var generic = Target("generic","","",0x10de,0xf000,0x8c,2);
   Expect(Pick(generic,unrelated,unrelated2)==null,"do not choose generic device automatically, matching vendor or product alone insufficient");
   var single = Port(generic);
   Expect(single!=null && single.Targets.SequenceEqual(new[]{generic}),"manual device with no MI");
   Expect(single.IsScanner,"scanner collection without MI");
   var vendorChannel=Target("composite","MI_00","",0x1234,0x5678,0xff00,2);
   var otherUsage=Target("composite","MI_01","",0x1234,0x5678,0x8c,1);
   var scanner=Target("composite","MI_02","",0x1234,0x5678,0x8c,2);
   var preferred=Port(vendorChannel,otherUsage,scanner);
   Expect(preferred.IsScanner && preferred.Targets.Single()==scanner,"prefer readable scanner after manual device selection");
   Expect(Pick(vendorChannel,otherUsage,scanner)==null,"scanner usage alone does not auto-select a device");
   Expect(!Port(vendorChannel).IsScanner && !Port(otherUsage).IsScanner,"scanner requires matching usage and page");
   scanner.Problem="access denied";
   Expect(Port(scanner,vendorChannel).Targets.Single()==vendorChannel,"unreadable scanner does not displace a readable interface");
   var genericRun=Scan(generic);
   Expect(genericRun.Blocked==null && genericRun.Eligible==1,"generic eligible");
   string report=genericRun.Report();
   Expect(report.ToUpperInvariant().Contains("10DE") && report.ToUpperInvariant().Contains("F000"),"generic vendor/product report");
   Expect(!report.Contains("MI_01") && !report.Contains("3303") && !report.Contains("OY26"),"generic report not hard-coded");
   Privacy(report,"generic report"); Privacy(single.Device.ToString(),"device label"); Privacy(single.ToString(),"port label");
   var customerKeyboard=Target("customer","MI_00","",page:1,usage:6);
   var customerTarget=Target("customer","MI_01","");
   var sideChannel=Target("customer","MI_02","");
   var deviceList=Group(generic,customerKeyboard,unrelated,customerTarget,unrelated2,sideChannel);
   Expect(deviceList.Count==4,"four physical devices");
   var choice=HidDevice.Select(deviceList,null);
   Expect(choice!=null && choice.Device.Channels.Count==3 && choice.Targets.SequenceEqual(new[]{customerTarget}),"customer MI01 preferred precisely");
   Expect(choice.Device.Ports.Any(p=>p.Targets.Contains(customerKeyboard)) && choice.Device.Ports.Any(p=>p.Targets.Contains(sideChannel)),"other MIs visible");
   Expect(new ProbeRun(choice,false).Eligible==1,"default receiver reads one target");
   var manual=choice.Device.Ports.Single(p=>p.Targets.SequenceEqual(new[]{sideChannel}));
   var test=new ProbeRun(manual,false);
   Expect(test.Blocked==null && test.Eligible==1,"manual MI_02 eligible");
   Expect(test.Report().Contains("MI_02") && !test.Report().Contains("10DE"),"selected physical device only in report");
   var preserved=HidDevice.Select(deviceList,single);
   Expect(preserved!=null && preserved.Targets.Single()==generic,"added receiver does not override manual selection");
   var swappedSide=Target("customer","MI_02","");
   var refreshed=Group(swappedSide,Target("customer","MI_01",""),Target("customer","MI_00","",page:1,usage:6));
   preserved=HidDevice.Select(refreshed,manual);
   Expect(preserved!=null && preserved.Targets.SequenceEqual(new[]{swappedSide}),"refresh retains MI and new object reference");
   var lost=HidDevice.Select(Group(generic),manual);
   Expect(lost==null,"missing manual interface not replaced with unrelated device");
   var a=Target("first","MI_01","COL01");var b=Target("second","MI_01","COL01");
   var twinGroups=Group(b,a,Target("second","MI_00","",page:1,usage:6),Target("first","MI_00","",page:1,usage:6));
   Expect(twinGroups.Count==2 && twinGroups.Select(g=>g.ToString()).Distinct().Count()==2,"same VID PID separate and distinguishable");
   foreach (var td in twinGroups){
    Expect(td.Channels.Count==2 && td.Channels.Select(t=>t.GroupId).Distinct().Count()==1,"twins not mixed");
    Expect(td.DefaultPort.Targets.Count==1 && td.DefaultPort.Targets[0].InterfaceId=="MI_01","twins manual default MI_01");
    Expect(new ProbeRun(td.DefaultPort,false).Eligible==1,"one receiver at once");
    var reload=HidDevice.Select(Group(Target("first"),Target("second")),td.DefaultPort);
    Expect(reload!=null && reload.Targets.Single().GroupId==td.DefaultPort.Targets[0].GroupId,"preserve precise selected twin");
   }
   var colA=Target("same","MI_01","COL01");
   var colB=Target("same","MI_01","COL02");
   var colC=Target("same","MI_02","COL01");
   var all=Group(colA,colB,colC);
   var first=HidDevice.Select(all,null);
   Expect(all.Count==1 && first.Targets.Contains(colA) && first.Targets.Contains(colB) && !first.Targets.Contains(colC),"multiple collections on same MI");
   Expect(new ProbeRun(first,false).Eligible==2,"default opens only two selected MI_01 collections");
   var colChoice=first.Device.Ports.FirstOrDefault(p=>p.Targets.SequenceEqual(new[]{colB}));
   Expect(colChoice!=null && new ProbeRun(colChoice,false).Eligible==1,"single collection selectable");
   if(colChoice!=null){
    var manualRefresh=HidDevice.Select(Group(colC,colB,colA),colChoice);
    Expect(manualRefresh!=null && manualRefresh.Targets.SequenceEqual(new[]{colB}),"selected collection preserved");
   }
   var mixed=Target("same","MI_01","COL03",page:1,usage:6);
   var sw=Pick(colA,colB,mixed);
   Expect(new ProbeRun(sw,false).Eligible==2,"exclude protected subset of selected MI");
   var failed=Target("same","MI_01","COL03",problem:"access denied");
   Expect(Scan(colA,colB,failed).Eligible==2,"exclude failed subset of selected MI");
   foreach(var perm in new[] {new[]{a,b},new[]{b,a}}){
    var selected=Pick(perm);
    if(selected!=null) Expect(selected.Targets.Count==1 && selected.Targets[0].InterfaceId=="MI_01","multiple receiver default never crosses groups");
   }
   Console.WriteLine("Selection cases complete");
  }
  static void TestFiltering(){
   foreach(ushort usage in new ushort[]{1,2,6,7,0x80,0xffff})Expect(HidTarget.IsKeyboardOrMouse(1,usage),"reject input device");
   foreach(ushort pg in new ushort[]{7,9,12})Expect(HidTarget.IsKeyboardOrMouse(pg,1),"reject keyboard pages");
   Expect(!HidTarget.IsKeyboardOrMouse(0x8c,2) && !HidTarget.IsKeyboardOrMouse(0xff00,6),"accept scanner pages");
   foreach(var bad in new[]{Target(page:1,usage:6),Target(page:1,usage:2),Target(page:1,usage:7),Target(page:7),Target(page:9),Target(page:12),Target(page:0),Target(usage:0),Target(size:0),Target(problem:"boom")}) {
    Expect(!bad.CanRead,"unreadable type or state");
    foreach(bool raw in new[]{true,false}){
     var run=new ProbeRun(Port(bad),raw);
     Expect(run.Eligible==0 && run.Blocked!=null,"blocked keyboard, mouse, or unavailable in both modes");
     run.Start();Expect(!run.Busy,"blocked cannot start");
    }
    using(var stop=new ManualResetEvent(false)){
     try {bad.Read(stop,()=>{},p=>{});Expect(false,"direct read gate");}
     catch(IOException e){Expect(e.Message.Length>0,"direct read gate error");}
    }
   }
   var target=Target();
   target.Path="";Expect(!target.CanRead,"path guard");
   target=Target();target.InstanceId="";Expect(!target.CanRead,"instance guard");
   target=Target();target.GroupId="";Expect(!target.CanRead,"group guard");
   Expect(Target().CanRead,"valid scanner");
   var verify=typeof(HidTarget).GetMethod("Verify",priv);
   verify.Invoke(Target(),new[]{Target()});
   foreach(var mismatch in new[]{Target(vendor:1), Target(product:2), Target(page:0x8001), Target(usage:3), Target(size:63), Target(problem:"no access")}) {
    try {verify.Invoke(Target(),new[]{mismatch}); Expect(false,"verify should reject changed device");}
    catch(TargetInvocationException e){Expect(e.InnerException is IOException,"runtime changed-device gate");}
   }
   Console.WriteLine("Filtering: "+n);
  }
  static Type native(string name){return typeof(HidTarget).GetNestedType(name,BindingFlags.NonPublic);}
  static void TestAbi(){
    int size=IntPtr.Size==8?32:28;
    foreach(string name in new string[]{"InterfaceData","DeviceInfo"}){Expect(Marshal.SizeOf(native(name))==size,"sizeof "+name);Expect(Marshal.OffsetOf(native(name),"Reserved").ToInt32()==24,"Reserved offset "+name);}
    Expect(Marshal.SizeOf(native("Request"))==(IntPtr.Size==8?32:20),"OVERLAPPED");
    Expect(Marshal.OffsetOf(native("Request"),"Event").ToInt32()==IntPtr.Size*2+8,"hEvent offset");
    Expect(Marshal.SizeOf(native("Caps"))==64,"HIDP_CAPS");
    Expect(Marshal.SizeOf(native("Attributes"))==12,"HIDD_ATTRIBUTES");
    Expect(Marshal.OffsetOf(native("Caps"),"Input").ToInt32()==4 && Marshal.OffsetOf(native("Caps"),"Feature").ToInt32()==8,"cap offsets");
    Console.WriteLine("ABI sizes: "+(8*IntPtr.Size)+" bit");
  }
  static void Set(ProbeRun p,string key,object value){
    var f=typeof(ProbeRun).GetField(key,priv);
    if(f!=null){f.SetValue(p,value);return;}
    var prop=typeof(ProbeRun).GetProperty(key,priv);
    if(prop!=null)prop.SetValue(p,value,null);
  }
  static void Begin(ProbeRun run,int phase){
    typeof(ProbeRun).GetMethod("BeginPhase",priv).Invoke(run,new object[]{phase});
  }
  static void SetElapsed(ProbeRun run,int ms){
   // Advance a stopped .NET Framework stopwatch without waiting two minutes.
   var clock=(Stopwatch)typeof(ProbeRun).GetField("clock",priv).GetValue(run);
   typeof(Stopwatch).GetField("elapsed",priv).SetValue(clock,Stopwatch.Frequency*(2L*ms+1)/2000);
   Expect(run.Elapsed==ms,"simulated elapsed time");
  }
  static byte[] Data(string sample,Encoding coding=null){
    return new byte[]{5}.Concat((coding??Encoding.ASCII).GetBytes(sample)).Concat(new byte[]{0,0}).ToArray();
  }
  static ProbeRun Fake(string[] messages, string baseline = "", int max=3, int fail=0){
   var run = Scan(Target("secretGroup"));
   Set(run,"Ready",1);Set(run,"openedOrFailed",1);Set(run,"stop",new ManualResetEvent(false));
   Begin(run,0);
   if(baseline!="")run.Segments[0].Record(0,1,3,Data(baseline));
   run.Tick();Expect(run.Phase==0,"baseline guard");
   run.Segments[0].Started=-ProbeRun.BaselineMs;
   run.Tick();Expect(run.Phase==1,"baseline moves forward");
   for(int i=1;i<=max;i++){
    Expect(run.Phase==i,"phase "+i);
    if(messages[i-1]!=null)run.Segments[i].Record(i,1,100,Data(messages[i-1]));
    run.Confirm();Expect(!run.Segments[i].Confirmed,"minimum time");
    run.Segments[i].Started=-ProbeRun.MinimumSampleMs;
    run.Confirm();Expect(run.Segments[i].Confirmed,"confirmed "+i);
   }
   if(max<3)run.RequestStop("测试中止");
   Set(run,"failures",fail);
   Set(run,"ended",1);
   run.Tick();Expect(run.Finished && !run.Busy,"finish");
   return run;
  }
  static void TestPreferences(){
   string file=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".txt");
   try {
    Expect(Language.ReadPreference(file)==LanguageMode.Simplified,"first launch uses Simplified Chinese");
    foreach(LanguageMode mode in Enum.GetValues(typeof(LanguageMode))){
     Expect(Language.SavePreference(file,mode) && Language.ReadPreference(file)==mode,"remember "+mode);
    }
    File.WriteAllText(file,"other");
    Expect(Language.ReadPreference(file)==LanguageMode.Simplified,"unknown preference falls back to Chinese");
    Expect(!Language.SavePreference(null,LanguageMode.English),"missing settings folder handled");
   } finally {File.Delete(file);}
  }
  static void TestLanguage(){
   Expect(Language.Mode==LanguageMode.Simplified,"Chinese by default");
   var denied=Target(mi:"");
   denied.ProblemText=Language.Pair("Access denied.","拒绝访问。","拒絕存取。");
   var blocked=Scan(denied);
   var device=Target(problem:"设备忙 {0}");
   device.ProductName="扫描器 A";
   var external=Scan(device);
   var run=Fake(new[]{"000",@"\000026abcdef","MI01-7K39"});
   string original=run.Report();
   Expect(blocked.Blocked=="拒绝访问。" && blocked.Port.Name=="无 MI 编号","Chinese interface details");
   Expect(original.Contains("完整报告") && original.Contains("已匹配"),"captured in Chinese");
   try {
    Language.Mode=LanguageMode.English;
    string report=run.Report(),summary=run.Report(false);
    Expect(!report.Any(c=>c>='\u4e00' && c<='\u9fff'),"English report includes localized log and sample markers");
    Expect(report.Contains("Full report") && run.SampleStatus(1)=="Matched" && run.Summary().Contains("3"),"English result");
    Expect(report.Contains(@"\000026abcdef") && report.Contains("05 30 30 30 00 00") && run.MatchedCount==3,"scan evidence unchanged");
    Expect(summary.Contains("MI_01") && summary.Contains(run.Summary()) && summary.Contains(run.NextStep()),"English summary includes results");
    Expect(!summary.Contains("HEX=") && !summary.Contains(@"\000026abcdef"),"English summary excludes raw data");
    Privacy(report,"English report");
    Expect(blocked.Blocked=="Access denied." && blocked.Port.Name=="No MI number" && blocked.Report().Contains(blocked.Blocked),"existing blocked interface in English");
    Language.Mode=LanguageMode.Traditional;
    string traditional=run.Report();
    Expect(traditional.Contains("完整報告") && traditional.Contains("[檢測過程]") && run.SampleStatus(1)=="已符合","Traditional Chinese results");
    Expect(traditional.Contains(@"\000026abcdef") && !run.Report(false).Contains(@"\000026abcdef"),"Traditional report preserves raw data only in full report");
    Expect(blocked.Blocked=="拒絕存取。" && blocked.Port.Name=="無 MI 編號","Traditional interface details");
    Expect(external.Port.Device.ToString().Contains("扫描器 A") && external.Summary()=="设备忙 {0}","preserve device names and external errors");
   } finally {Language.Mode=LanguageMode.Simplified;}
   Expect(run.Report()==original && blocked.Blocked=="拒绝访问。","restoring Chinese preserves the complete report");
  }
  static void TestInterfacePreview(){
   var run=Fake(TestCodes.Text);
   var target=run.Port.Targets.Single();
   target.Manufacturer="Example Ltd";
   try {
    foreach(LanguageMode mode in Enum.GetValues(typeof(LanguageMode))){
     Language.Mode=mode;
     string serial=Language.T("Serial number","序列号","序號"),path=Language.T("Device path","设备路径","裝置路徑");
     string summary=run.Report(false);
     Expect(summary.Contains("HID-1") && summary.IndexOf(target.Manufacturer)>summary.IndexOf("HID-1"),"manufacturer in interface list "+mode);
     Expect(!summary.Contains(serial) && !summary.Contains(path),"private fields hidden by default "+mode);
     foreach(bool full in new[]{false,true}){
      string shown=run.Report(full,true);
      Expect(shown.Contains(serial) && shown.Contains(target.SerialNumber) && shown.Contains(path) && shown.Contains(target.Path),"local identifiers "+mode);
      Expect(!shown.Contains(target.InstanceId) && !shown.Contains(target.GroupId),"exclude unrelated IDs "+mode);
      Expect(shown.Contains("HEX=")==full,"revealing identifiers keeps preview mode "+mode);
     }
     Privacy(run.Report(),"full report after reveal "+mode);
     Privacy(run.Report(false),"summary after reveal "+mode);
     Expect(run.Report(false)==summary,"hide private fields again "+mode);
    }
   } finally {Language.Mode=LanguageMode.Simplified;}
  }
  static void TestPhases(){
   var success=Fake(TestCodes.Text);
   Expect(success.Count==3 && success.Summary().Contains("3 组"),"positive response");
   string report=success.Report();
   Expect(report.Contains("MI_01")&&report.Contains("UsagePage=0xFF00")&&report.Contains("Input=64"),"metadata");
   Expect(!report.Contains("abcSECRETserial")&&!report.Contains("raw-secret-device-path")&&!report.Contains("secretGroup"),"device privacy");
   Expect(report.Contains("05 30 30 30 00 00")&&report.Contains("ID=05"),"hex and report ID");
   Expect(Enumerable.Range(1,3).All(i=>success.SampleStatus(i)=="已匹配"),"all three samples matched");
   var baseline=Fake(TestCodes.Text,"000 private-test-data");
   Expect(baseline.SampleStatus(1)=="静置重复" && baseline.Summary().Contains("2 组"),"baseline hit excluded from conclusion");
   CheckSummaryReport(baseline,"private-test-data");
   var silent=Fake(new string[3]);
   Expect(silent.Count==0 && silent.Summary().Contains("未观察"),"no reports");
   Expect(silent.SampleStatus(1)=="无报告" && !String.IsNullOrWhiteSpace(silent.NextStep()),"no data guidance");
   var periodic=Fake(new string[]{"000","000","000"},"000");
   Expect(!periodic.Summary().Contains("1 组")&&!periodic.Summary().Contains("一组")&&periodic.Count==4,"repetitive control");
   Expect(Fake(new string[]{"000",null,null}).Summary().Contains("一组"),"one match");
   var wrong=Fake(new string[]{"abcdef","MI01-7K39","000"});
   Expect(wrong.Summary().Contains("未确认"),"wrong order");
   Expect(wrong.SampleStatus(1)=="未匹配","nonmatching input distinguished from silence");
   Expect(Fake(new string[3],"",1).Summary().Contains("未完成"),"abort");
   Expect(Fake(new string[3],"",2,1).Summary().Contains("中断"),"disconnect");
   var problem=Fake(TestCodes.Text,"",2,1);
   Expect(problem.Summary().Contains("不完整") && problem.Summary().Contains("2 组"),"partial matches and interruption");
   Expect(Fake(TestCodes.Text,"",2).Summary().Contains("不完整"),"partial manual stop");
   Expect(Fake(TestCodes.Text,"",3,1).Summary().Contains("不完整"),"partial interface failure");
   Console.WriteLine("Interrupted after two positives: "+problem.Summary());
   var fakeFailure = Scan(Target());
   Set(fakeFailure,"stop",new ManualResetEvent(false));Set(fakeFailure,"ended",1);Set(fakeFailure,"failures",1);
   fakeFailure.Tick();Expect(fakeFailure.Finished && fakeFailure.Summary().Contains("未能"),"open failed");
   Expect(!String.IsNullOrWhiteSpace(fakeFailure.NextStep()),"failed open guidance");
   Console.WriteLine("Phase and report checks completed");
  }
  static void TestMore(){
   var absent=Scan(Target("NoSuchGroup"));
   lock(absent){absent.Start();absent.Start();}
   Pump(absent);
   Expect(absent.Summary().Contains("未能") && absent.Ready==0 && absent.Count==0,"missing interface post-start");
   Expect(!absent.Report().Contains("abcSECRETserial")&&!absent.Report().Contains("raw-secret-device-path")&&!absent.Report().Contains("NoSuchGroup"),"privacy on errors");
   var blocked=new ProbeRun(Port(Target()),false,"模拟错误");
   blocked.Start();Expect(!blocked.Busy && blocked.Summary()=="模拟错误","blocked start");
   var stopped=Scan(Target());
   lock(stopped){stopped.Start();stopped.RequestStop("模拟手动中断",byUser:true);stopped.RequestStop("重复");}
   Pump(stopped);Expect(stopped.Report().Contains("模拟手动中断")&&!stopped.Report().Contains("重复"),"stop idempotent");
   lock(stopped){stopped.Start();Expect(!stopped.Busy,"cannot restart while finished");}
   foreach(bool raw in new[]{false,true}){
    var cancelled=new ProbeRun(Port(Target()),raw);
    Set(cancelled,"stop",new ManualResetEvent(false));
    cancelled.RequestStop("手动停止",byUser:true);
    cancelled.RequestStop("重复");
    OpenChannel(cancelled,1)(Data("late"));
    Set(cancelled,"ended",1);cancelled.Tick();
    Expect(cancelled.StoppedWhileOpening && !cancelled.ReadFailed && cancelled.Ready==0 && cancelled.Count==0,"cancel before first ready");
    Expect(cancelled.Summary().Contains("手动停止") && !cancelled.NextStep().Contains("检查设备连接"),"cancel guidance");
    try {
     Language.Mode=LanguageMode.English;
     Expect(cancelled.Summary().Contains("Stopped by the user"),"English cancellation");
     Language.Mode=LanguageMode.Traditional;
     Expect(cancelled.Summary().Contains("手動停止"),"Traditional cancellation");
    } finally {Language.Mode=LanguageMode.Simplified;}
   }
   foreach(bool error in new[]{false,true}){
    var partial=new ProbeRun(Port(Target(),Target(col:"COL02")),true);
    Set(partial,"stop",new ManualResetEvent(false));
    OpenChannel(partial,1)(Data("kept"));
    partial.RequestStop("手动停止",byUser:true);
    if(error)Set(partial,"failures",1);
    Set(partial,"ended",2);partial.Tick();
    Expect(partial.ReadFailed==error && partial.StoppedWhileOpening!=error && partial.Report().Contains("kept"),"manual stop preserves early input and real errors");
   }
   var timeout=Scan(Target());
   Set(timeout,"stop",new ManualResetEvent(false));timeout.RequestStop("打开接口超时");
   Set(timeout,"ended",1);timeout.Tick();
   Expect(timeout.ReadFailed && !timeout.StoppedWhileOpening && timeout.Summary().Contains("超时"),"open timeout remains a failure");
   var duplicate=Fake(Enumerable.Repeat(String.Join(" ",TestCodes.Text),3).ToArray());
   Expect(duplicate.Summary().Contains("未确认"),"repeated packets rejected");
   var overlap=Fake(new string[]{"000","abcdef 000","MI01-7K39"});
   Expect(overlap.Summary().Contains("2 组"), "only unique samples");
   Expect(overlap.SampleStatus(1)=="跨段重复" && overlap.SampleStatus(2)=="已匹配","cross-phase hit excludes only repeated sample");
   var prefixed=Fake(TestCodes.Text.Select(x=>@"\000026"+x).ToArray());
   Expect(prefixed.Summary().Contains("3 组") && prefixed.Report().Contains(@"\000026abcdef"), "ECI complete with preserved report");
   Console.WriteLine("All samples in every phase: "+duplicate.Summary());
   var during=Fake(new string[3],"123",3,1);
   Expect(during.Summary().Contains("失败")&&!during.Summary().Contains("未观察"),"failure distinct from zero");
   var sw=new Segment();
   var under=new Segment();
   under.Record(2,1,100,Data("abc"));
   under.Record(2,1,200,Data("def"));
   Expect(under.Count==2 && under.Matches==0,"no merging reports");
   var current=Scan(Target());
   Set(current,"stop",new ManualResetEvent(false));Set(current,"Ready",1);
   Begin(current,0);current.Confirm();Expect(!current.Segments[0].Confirmed && current.Phase==0,"cannot confirm while idle");
   current.Segments[0].Started=-ProbeRun.BaselineMs;current.Tick();
   current.Segments[1].Record(1,1,100,Data(TestCodes.Text[0]));
   current.RequestStop("结束");Set(current,"ended",1);current.Tick();current.Confirm();
   Expect(!current.Segments[1].Confirmed && current.Summary().Contains("未完成"),"partial stage ignored");
   Expect(current.SampleStatus(1)=="未确认" && current.SampleStatus(2)=="待检测","unconfirmed sample differs from unvisited phase");
   Expect(Segment.FindSamples(Data("abcdeF"))==0,"case matters");
   var noSource=Scan(Target("g","MI_00"),Target("g","MI_01","COL02",problem:"按键集合"),Target("g"));
   Expect(noSource.Eligible==1,"only readable");
   var lagged=Scan(Target(),Target(col:"COL02"));
   Set(lagged,"stop",new ManualResetEvent(false));Set(lagged,"Ready",1);Set(lagged,"openedOrFailed",1);Set(lagged,"ended",1);
   lagged.Tick();Expect(lagged.Phase<0,"overlap started and ended");
   lagged.RequestStop("退出");Set(lagged,"ended",2);lagged.Tick();
   Expect(lagged.Finished&&!lagged.Busy,"shutdown two channels");
   sw.Record(0,1,1,new byte[640]);
   var text=new StringBuilder();sw.AppendTo(text,0);
   Expect(text.ToString().Contains("len=640")&&text.ToString().Contains(" ..."),"packet truncation shown");
   foreach(var enc in new Encoding[]{Encoding.ASCII,Encoding.Unicode,Encoding.BigEndianUnicode}){
     int header=Segment.FindSamples(Data(@"\000026abcdef",enc));
     Console.WriteLine("ECI mask for "+enc.WebName+"="+header);
     Expect(Segment.FindSamples(new byte[]{7,1,67,8}.Concat(Data("abcdef",enc)).Concat(new byte[]{4,0,0}).ToArray())==2,"packet header");
     Expect(Segment.FindSamples(Data("]Q2"+TestCodes.Text[0]+"\r",enc))==1,"symbology prefix");
     Expect(Segment.FindSamples(Data(@"\000026"+TestCodes.Text[2],enc))==4,"ECI mixed");
     Expect(Segment.FindSamples(Data(@"\000026",enc))==0,"empty ECI");
     Expect(Segment.FindSamples(Data("10001",enc))==0,"inside larger ID "+enc.WebName);
     Expect(Segment.FindSamples(Data("21000",enc))==0,"end larger ID "+enc.WebName);
     Expect(Segment.FindSamples(Data("00088",enc))==0,"start larger ID "+enc.WebName);
     Expect(Segment.FindSamples(new byte[]{7,8}.Concat(enc.GetBytes(@"\000026abcdef")).ToArray())==2,"odd body ECI "+enc.WebName);
     Expect(Segment.FindSamples(Data("1000",enc))==0, "leading digit "+enc.WebName);
     Expect(Segment.FindSamples(new byte[]{7}.Concat(enc.GetBytes("0001")).ToArray())==0,"trailing digit "+enc.WebName);
     Expect(Segment.FindSamples(Data(@"]Q2\000026" + TestCodes.Text[0],enc))==1,"ECI with AIM "+enc.WebName);
     Expect(Segment.FindSamples(Data(@"]Q2\000026abcdef",enc))==2,"ECI with AIM letters "+enc.WebName);
     Expect(header==2,"ECI: "+enc.WebName);
     Expect(Segment.FindSamples(Data(@"\000026"+TestCodes.Text[0],enc))==1,"ECI plus sample");
     Expect(Segment.FindSamples(Data(@"\000026random",enc))==0,"ECI unrelated sample");
   }
   for(int i=0;i<TestCodes.Text.Length;i++){
    var be=Encoding.BigEndianUnicode.GetBytes(TestCodes.Text[i]);
    var le=Encoding.Unicode.GetBytes(TestCodes.Text[i]);
    Expect(Segment.FindSamples(new byte[]{5,0x41}.Concat(be).ToArray())==(1<<i),"UTF-16BE after printable header");
    Expect(Segment.FindSamples(new byte[]{5}.Concat(le).Concat(new byte[]{0x41,1}).ToArray())==(1<<i),"UTF-16LE before printable trailer");
    Expect(Segment.FindSamples(new byte[]{5}.Concat(be.Skip(1)).ToArray())==0,"reject incomplete UTF-16 sample");
   }
   Expect(Segment.FindSamples(new byte[]{5,0x41}.Concat(Encoding.BigEndianUnicode.GetBytes("0001")).ToArray())==0,"keep trailing digit with BE header");
   Expect(Segment.FindSamples(new byte[]{5}.Concat(Encoding.Unicode.GetBytes("1000")).Concat(new byte[]{0x41}).ToArray())==0,"keep leading digit with LE trailer");
   foreach(var prefix in new[]{"]Q2",@"\000026"}){
    var partial=Encoding.Unicode.GetBytes(prefix+"00");
    Expect(Segment.FindSamples(new byte[]{5}.Concat(partial).Concat(new byte[]{0x30}).ToArray())==0,"do not mix byte orders after "+prefix);
    Expect(Segment.FindSamples(new byte[]{5,0x41}.Concat(Encoding.BigEndianUnicode.GetBytes(prefix+"000")).ToArray())==1,"BE prefix after header "+prefix);
   }
  }
  static Action<byte[]> OpenChannel(ProbeRun run,int channel){
   var flags=priv|BindingFlags.Public;
   var closure=typeof(ProbeRun).GetNestedTypes(BindingFlags.NonPublic).First(t=>t.GetMethods(flags).Any(m=>m.Name.Contains("<Listen>") && m.GetParameters().Any(p=>p.ParameterType==typeof(byte[]))));
   object capture=Activator.CreateInstance(closure,true);
   foreach(var f in closure.GetFields(flags)){
    if(f.FieldType==typeof(ProbeRun))f.SetValue(capture,run);
    if(f.FieldType==typeof(int))f.SetValue(capture,channel);
   }
   var callbacks=closure.GetMethods(flags).Where(m=>m.Name.Contains("<Listen>"));
   callbacks.Single(m=>m.GetParameters().Length==0).Invoke(capture,null);
   var packet=callbacks.Single(m=>m.GetParameters().Any(p=>p.ParameterType==typeof(byte[])));
   return data=>packet.Invoke(capture,new object[]{data});
  }
  static void TestTimeLimit(){
   foreach(bool raw in new[]{true,false}){
    var run=new ProbeRun(Port(Target()),raw);
    Set(run,"stop",new ManualResetEvent(false));
    var packet=OpenChannel(run,1);
    if(!raw)Begin(run,1);
    SetElapsed(run,ProbeRun.MaxMs-1);packet(Data("before"));
    Expect(!run.Stopping && run.Count==1,"accept report just before cutoff");
    SetElapsed(run,ProbeRun.MaxMs);packet(Data("000"));
    Expect(run.Stopping && run.Count==1 && run.Segments[1].Matches==0,"exclude report at cutoff without UI tick");
    Set(run,"ended",1);run.Tick();
    Expect(run.Finished && !run.ReadFailed && run.Report().Contains(raw?"采集时限":"检测超时"),"timeout reason");
   }
   var scan=Scan(Target());
   Set(scan,"stop",new ManualResetEvent(false));OpenChannel(scan,1);Begin(scan,3);
   SetElapsed(scan,ProbeRun.MaxMs+1000);scan.Confirm();
   Expect(scan.Stopping && !scan.Segments[3].Confirmed,"late confirmation cannot complete the test");
   Set(scan,"ended",1);scan.Tick();
   var idle=new ProbeRun(Port(Target()),true);
   var stop=new ManualResetEvent(false);
   Set(idle,"stop",stop);OpenChannel(idle,1);SetElapsed(idle,ProbeRun.MaxMs);
   typeof(ProbeRun).GetMethod("OnCaptureLimit",priv).Invoke(idle,new object[]{null});
   Expect(idle.Stopping && stop.WaitOne(0),"wake idle reader without UI tick");
   Set(idle,"ended",1);idle.Tick();
   var lateStop=new ProbeRun(Port(Target()),true);
   Set(lateStop,"stop",new ManualResetEvent(false));OpenChannel(lateStop,1);
   SetElapsed(lateStop,ProbeRun.MaxMs);lateStop.RequestStop("manual",byUser:true);
   Set(lateStop,"ended",1);lateStop.Tick();
   Expect(lateStop.Report().Contains("采集时限") && !lateStop.Report().Contains("manual"),"late manual stop keeps timeout reason");
   var interrupted=Scan(Target());
   Set(interrupted,"stop",new ManualResetEvent(false));OpenChannel(interrupted,1);
   Set(interrupted,"ended",1);Set(interrupted,"failures",1);SetElapsed(interrupted,ProbeRun.MaxMs);
   interrupted.Tick();
   Expect(interrupted.ReadFailed && interrupted.Report().Contains("读取中断"),"preserve failure before delayed tick");
  }
  static void TestRawPacket(){
   var packet=new RawPacket(2,123,new byte[]{0x5A,0x41,0xC3,0xA9,0,13,10});
   string header="+   123 ms  HID-2  len=7  ID=5A  ";
   Expect(packet.Channel==2 && packet.Time==123 && packet.Id==0x5A && packet.Length==7,"raw metadata");
   Expect(packet.ToString()==header+"HEX=5A 41 C3 A9 00 0D 0A  ASCII=A.....","original HEX and ASCII view");
   byte[] pattern;
   foreach(bool hex in new[]{false,true})
    Expect(RawPacket.TryFilter("",hex,out pattern) && pattern.Length==0 && packet.Matches(-1,pattern,hex),"empty filter");
   foreach(string filter in new[]{"5a41c3a9","0x5A 0X41, c3-A9"," 5A-41 C3,0xA9 "})
    Expect(RawPacket.TryFilter(filter,true,out pattern) && pattern.SequenceEqual(new byte[]{0x5A,0x41,0xC3,0xA9}) && packet.Matches(0x5A,pattern,true),"HEX filter including ID "+filter);
   foreach(string bad in new[]{"0x","0xF","A A","123","GG","AA!BB","AA--BB","AA,","-AB","12 0xZZ 34"})
    Expect(!RawPacket.TryFilter(bad,true,out pattern),"reject malformed HEX "+bad);
   Expect(RawPacket.TryFilter("Aé",false,out pattern) && packet.Matches(0x5A,pattern,false) && !packet.Matches(0,pattern,false),"UTF-8 and report ID filter");
   Expect(!packet.Matches(-1,Encoding.UTF8.GetBytes("ZA"),false),"text skips ID");
   Expect(!packet.Matches(-1,new byte[]{0x41,0xA9},true),"filter bytes must be contiguous");
   var bytes=new byte[513];bytes[511]=65;bytes[512]=66;
   var run=new ProbeRun(Port(Target(size:513)),true);
   Set(run,"stop",new ManualResetEvent(false));
   OpenChannel(run,1)(bytes);
   run.RequestStop("stop");Set(run,"ended",1);run.Tick();
   var large=run.Recent.Single();
   Expect(large.Length==513 && run.ReceivedBytes==513,"raw byte count includes hidden tail");
   foreach(bool hex in new[]{false,true})
    Expect(large.Matches(0,new byte[]{65},hex) && !large.Matches(0,new byte[]{65,66},hex) && !large.Matches(0,new byte[]{66},hex),"filter only visible bytes");
   Expect(large.ToString().Contains(" 41 ...  ASCII=") && large.ToString().EndsWith("A"),"combined view capped at 512");
  }
  static void TestRaw(){
   var timed=new ProbeRun(Port(Target(),Target(col:"COL02")),true);
   Set(timed,"stop",new ManualResetEvent(false));
   SetElapsed(timed,5000);
   Expect(timed.InPhase==0,"raw rate excludes opening time");
   var receive=OpenChannel(timed,1);
   SetElapsed(timed,5500);OpenChannel(timed,2);
   Expect(timed.InPhase==500,"second collection does not reset rate timing");
   SetElapsed(timed,6000);
   for(int i=0;i<20;i++)receive(new byte[50]);
   timed.RequestStop("stop",byUser:true);
   SetElapsed(timed,6100);receive(new byte[50]);
   Expect(timed.InPhase==1000 && timed.ReceivedBytes==1000,"freeze raw rate at stop");
   SetElapsed(timed,10000);Set(timed,"ended",2);timed.Tick();
   Expect(timed.Finished && timed.InPhase==1000 && timed.Elapsed==10000,"late UI tick leaves capture duration unchanged");
   var gap=new ProbeRun(Port(Target(),Target(col:"COL02")),true);
   Set(gap,"stop",new ManualResetEvent(false));OpenChannel(gap,1);
   Set(gap,"ended",1);gap.Segments[0].Ended=1000;
   SetElapsed(gap,4000);
   Expect(gap.InPhase==1000,"pending collection cannot extend raw receive time");
   OpenChannel(gap,2);SetElapsed(gap,5000);
   gap.RequestStop("stop");Set(gap,"ended",2);gap.Tick();
   Expect(gap.InPhase==2000,"only count intervals with an active reader");
   foreach(bool raw in new[]{true,false}){
    var multi=new ProbeRun(Port(Target(),Target(col:"COL02")),raw);
    Set(multi,"stop",new ManualResetEvent(false));
    var first=OpenChannel(multi,1);
    first(Data("early"));
    Expect(multi.Phase==(raw?0:-1) && multi.Count==(raw?1:0),"only raw capture starts with the first reader");
    var second=OpenChannel(multi,2);
    second(Data("later"));
    Expect(multi.Phase==0 && multi.Count==(raw?2:1),"second reader preserves raw data and starts scan baseline");
    multi.RequestStop("stop");Set(multi,"ended",2);multi.Tick();
    if(raw)Expect(multi.Recent.First().ToString().Contains("early") && multi.Recent.Last().ToString().Contains("later") &&
     multi.Recent.Select(p=>p.Channel).SequenceEqual(new[]{1,2}) && multi.ReceivedBytes==Data("early").Length+Data("later").Length,"retain reports from both readers");
    else Expect(!multi.Report().Contains("early") && multi.Report().Contains("later"),"scan ignores reports before baseline");
   }
   foreach(int qty in new[]{0,3,300}){
    var run=new ProbeRun(Port(Target("generic","MI_04","",0x1234,0xABCD)),true);
    Set(run,"stop",new ManualResetEvent(false));
    var callback=OpenChannel(run,1);
    run.Segments[0].Started=-ProbeRun.BaselineMs;
    run.Tick();Expect(run.Phase==0,"raw mode should not advance baseline");
    run.Confirm();Expect(run.Phase==0 && !run.Segments[0].Confirmed,"raw mode ignores QR confirmation");
    long received=0;
    for (int i=0;i<qty;i++){
     var payload=Data("digit_"+i);
     callback(payload);received+=payload.Length;
    }
    Expect(run.Recent.Count==Math.Min(qty,120),"raw ring length");
    Expect(run.ReceivedBytes==received,"raw byte count includes evicted reports");
    if(qty>120) Expect(run.Recent.Select((p,i)=>p.ToString().EndsWith("ASCII=digit_"+(qty-120+i)+"..")).All(ok=>ok),"all 120 newest reports retained in order");
    run.RequestStop("manual raw stop",byUser:true);Set(run,"ended",1);run.Tick();
    Expect(!run.StoppedWhileOpening && !run.ReadFailed,"manual stop after ready is a normal raw capture");
    Expect(run.Finished && !run.Busy && run.Count==qty,"raw finish and counts");
    string report=run.Report();
    Privacy(report,"raw report");
    CheckSummaryReport(run,"digit_");
    string total="接收总量  "+received+" B";
    Expect(report.Contains(total) && run.Report(false).Contains(total),"total bytes in both reports");
    if(qty>120) Expect(!report.Contains("digit_179") && run.Recent.All(p=>report.Contains(p.ToString())),"full report uses retained packets");
    Expect(report.Contains("MI_04") && !report.Contains("MI_01") && report.Contains("1234") && report.Contains("ABCD"),"raw report target");
    Expect(!report.Contains("人工确认扫码") && !report.Contains("静置对照"),"raw not QR diagnostics");
    if(qty>0) Expect(report.Contains("05 64 69 67 69 74") && report.Contains(qty>120?"digit_299":"digit_0"),"raw HEX/ASCII");
    if(qty==3){
     string[] packets=run.Recent.Select(p=>p.ToString()).ToArray();
     try {
      Language.Mode=LanguageMode.English;
      string english=run.Report();
      Expect(english!=report && packets.All(p=>english.Contains(p)) && run.Recent.Select(p=>p.ToString()).SequenceEqual(packets),"raw language switch preserves packets");
      Language.Mode=LanguageMode.Traditional;
      string traditional=run.Report();
      Expect(traditional.Contains("原始資料") && packets.All(p=>traditional.Contains(p)),"Traditional raw view retains packets");
      Expect(english.Contains("Received  "+received+" B") && traditional.Contains("接收總量  "+received+" B"),"localized byte totals");
      Expect(english.Contains("manual raw stop") && !run.Report(false).Contains("digit_"),"preserve stop reason and exclude raw data from summary");
     } finally {Language.Mode=LanguageMode.Simplified;}
     Expect(run.Report()==report,"restore raw report in Chinese");
    }
    Console.WriteLine("raw "+qty+" = "+run.Summary());
   }
  }
  static void Pump(ProbeRun run){
   for(int i=0;i<300;i++){
     lock(run){run.Tick();if(run.Finished)break;}
     Thread.Sleep(10);
   }
   Expect(run.Finished&&!run.Busy,"pump until stopped");
  }
  static void TestBytes(){
   for(int n=0;n<3;n++){
    foreach(var enc in new Encoding[]{Encoding.ASCII,Encoding.Unicode,Encoding.BigEndianUnicode}){
      Expect(Segment.FindSamples(Data(TestCodes.Text[n],enc))==(1<<n),"encoded sample");
    }
   }
   Expect(Segment.FindSamples(new byte[]{0x30,0x30,0x30})==0,"do not include report ID");
   Expect(Segment.FindSamples(new byte[]{})==0,"empty");
   Expect(Segment.FindSamples(new byte[]{1})==0,"only ID");
   var seg = new Segment();
   for(int i=0;i<15000;i++)seg.Record(1,1,i,new byte[]{0,5});
   seg.Record(1,2,15000,Data("000"));
   var b=new StringBuilder();
   seg.AppendTo(b,1);
   Expect(seg.Count==15001&&seg.Matches==1&&b.ToString().Contains("HID-2")&&b.Length<20000,"report cap retains late hit");
   Console.WriteLine("Byte encoding and cap checks completed");
  }
  [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
  static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr sec,uint create,uint flags,IntPtr template);
  static void Pipe(int mode){
   string name="HidProbeTemporaryMock_"+Guid.NewGuid().ToString("N");
   using(var server=new NamedPipeServerStream(name,PipeDirection.Out,1,PipeTransmissionMode.Message,PipeOptions.None,4096,4096))
   using(var file=CreateFile(@"\\.\pipe\"+name,0x80000000u,0,IntPtr.Zero,3,0x40000000u,IntPtr.Zero))
   using(var stop=new ManualResetEvent(false))
   using(var ready=new ManualResetEvent(false))
   using(var got=new AutoResetEvent(false)){
    if(file.IsInvalid)throw new Exception("local test pipe connect error="+Marshal.GetLastWin32Error());
    server.WaitForConnection();
    var mock=Target();
    var list=new List<byte[]>(); Exception error=null;
    byte[] data=Enumerable.Range(0,64).Select(i=>(byte)i).ToArray();
    int calls=0;
    if(mode==0)server.Write(data,0,data.Length);
    var thread=new Thread(new ThreadStart(delegate{
     try{
      typeof(HidTarget).GetMethod("ReadReports",priv).Invoke(mock,new object[]{file,stop,
        new Action(delegate{
         calls++;ready.Set();
         if(mode==5)throw new InvalidOperationException("READY");
         if(mode==7 && !stop.WaitOne(3000))throw new TimeoutException("stop after disconnect");
        }),
        new Action<byte[]>(bytes=>{list.Add(bytes);got.Set();if(mode==6)throw new InvalidOperationException("REPORT");})});
     }
     catch(TargetInvocationException e){error=e.InnerException;}
     catch(Exception e){error=e;}
    }));
    thread.IsBackground=true;
    thread.Start();
    bool isReady=ready.WaitOne(3000);
    Expect(isReady,"ready "+mode);
    if(isReady && mode<=1){
     for(int i=0;i<20;i++){
      data[0]=(byte)i; if(i!=0||mode!=0)server.Write(data,0,data.Length);
      if(!got.WaitOne(1000)){Expect(false,"no data");break;}
      Expect(list.Last().SequenceEqual(data),"report bytes");
     }
     Expect(list.Count==20 && list.First()[0]==0 && list.Last()[0]==19,"independent reports");
    }
    if(mode==4 || mode==6) {
      for(int i=1;i<65;i++){
       if(i%8==0) {GC.Collect();GC.WaitForPendingFinalizers();}
       server.Write(data,0,i);
       if(!got.WaitOne(1000)){Expect(false,"short packet missing");break;}
       Expect(list.Last().SequenceEqual(data.Take(i)),"partial packet");
       if(mode==6)break;
      }
    }
    if(mode==3 || mode==7)server.Disconnect();
    if(mode!=3)stop.Set();
    bool done=thread.Join(4000);Expect(done,"deterministic thread exit");
    if(!done) {stop.Set();throw new Exception("pipe timeout");}
    Expect(calls==1,"ready once");
    if(mode==3 || mode==7)Expect(error is IOException,"unplug pipe even when stop is signaled");
    else if(mode==5||mode==6)Expect(error is InvalidOperationException,"callback failure");else Expect(error==null,"no unexpected pipe errors");
    if(mode==2)Expect(list.Count==0,"idle stop");
    Console.WriteLine("Pipe case "+mode+" report count="+list.Count+", error="+(error==null?"none":error.Message));
   }
  }
  public static int Main(){
    TestPreferences();TestLanguage();TestFiltering();TestAbi();TestPhases();TestBytes();TestMore();
    TestSelection();TestInterfacePreview();TestRawPacket();TestRaw();TestTimeLimit();
    for(int i=0;i<8;i++)Pipe(i);
    Console.WriteLine("Total="+n+" failures="+failed);
    return failed;
  }
 }
}
