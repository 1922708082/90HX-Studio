// 直接加载成品程序集。只调用枚举、采样、页面数据和签名验证，绝不调用程序入口或写入操作。
using System;
using System.IO;
using System.IO.Compression;
using System.Collections;
using System.Reflection;
using System.Text;
using System.Globalization;

class ReadOnly
{
    static Assembly product;
    const BindingFlags Flags=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
    static object Call(string type,string method,params object[] args) {
        return product.GetType("CMP90HXToolbox."+type).GetMethod(method,Flags).Invoke(null,args);
    }
    static object Field(object o,string key) {
        return o.GetType().GetField(key,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).GetValue(o);
    }
    static void Check(bool ok,string why) { if(!ok)throw new Exception(why); }
    static void Main(string[] args) {
        product=Assembly.LoadFrom(Path.GetFullPath(args[0]));
        bool preview=Array.IndexOf(args,"--preview")>=0;
        Check(!Array.Exists(product.GetManifestResourceNames(),s=>s=="assets.zip"),"unverified resource embedded");
        Check(!(bool)Call("StudioInfo","FirmwareAvailable","50HX"),"no 50HX");
        Check((bool)Call("StudioInfo","FirmwareAvailable","40HX")==!preview,"40HX manifest");
        foreach(string action in new[]{"unlock.gen3","unlock.bench40","unlock.install40","unlock.remove40","unlock.install","unlock.rollback","factory.reset"}) {
            Check(!(bool)Call("WebShellWindow","PreviewAction",action),"preview write");
            Check((int)Call("WebShellWindow","GroupOf",action)==1,"write serialization");
        }
        Check((bool)Call("WebShellWindow","PreviewAction","unlock.query40"),"preview query");
        string report=@"{""schema"":""40hxcheck/v2"",""gpu"":{""cmp40hx_present"":true,""bdf"":""0A:00.0"",""gsp"":""ON""},""gpus"":[{""bdf"":""0A:00.0"",""compute"":{""measured"":true,""unlocked"":true,""dp4a_tops"":12.4,""wmma_fp16_tflops"":16.2},""pcie"":{""measured"":true,""link_speed_gen"":3,""link_width"":8},""rebar"":{""measured"":true,""enabled"":false,""bar1_mib"":256}}]}";
        string parsed=(string)Call("StudioInfo","Json",Call("FortyTools","Parse",report,"0000:0a:00.0"));
        Check(parsed.Contains("\"gen\":3") && parsed.Contains("\"width\":8") && parsed.Contains("\"int8\":12.4") &&
              parsed.Contains("\"fp16\":16.2") && parsed.Contains("\"barMiB\":256"),"JSON diagnostic");
        foreach(string bad in new[]{report.Replace("v2","v1"),report.Replace("0A:00","0B:00"),report.Replace("true","false"),"{}"}) {
            bool rejected=false;
            try { Call("FortyTools","Parse",bad,"0000:0A:00.0"); }
            catch(TargetInvocationException ex) { rejected=ex.InnerException is InvalidDataException; }
            Check(rejected,"diagnostic identity");
        }
        Console.WriteLine("40HX v3 diagnostics and PCI identity checks passed");
        Check((bool)Call("StudioInfo","FirmwareAvailable","90HX")==!preview,"90HX manifest");
        foreach(string name in product.GetManifestResourceNames()) {
            string lower=name.ToLowerInvariant();
            if(name=="cmp40hx/40HXInstaller.exe" || name=="cmp40hx/40HXCheck.exe") {
                Check(!preview,"unexpected preview helper");
                continue;
            }
            Check(!lower.EndsWith(".sys") && !lower.EndsWith(".exe") && !lower.EndsWith(".bat") && !lower.EndsWith(".ps1") && !lower.EndsWith(".cmd") && !lower.EndsWith(".b64") && !lower.StartsWith("40hx/"),"external toolkit");
            if(lower.EndsWith(".efi")) Check(!preview && (name=="cmp40hx/40HXUNLK.EFI" || name=="mode1/NVPermissiveCompat.efi" || name=="mode2/Shell.efi" || name=="mode2/NVPermissiveEFI.efi"),"unexpected EFI");
            if(name.EndsWith(".efi")) Check(!preview && ((byte[])Call("NativeCore","GetPackagedResource",name)).Length>0,"firmware resource");
        }
        if(!preview) {
            using(var zip=new ZipArchive(new MemoryStream((byte[])Call("StudioInfo","Create40Archive")),ZipArchiveMode.Read)) {
                Check(zip.Entries.Count==4 && zip.GetEntry("LICENSE.txt")!=null && zip.GetEntry("README.txt")!=null,"40HX notice");
                using(var file=zip.GetEntry("40HXUNLK.EFI").Open())
                using(var sha=System.Security.Cryptography.SHA256.Create())
                using(var sums=new StreamReader(zip.GetEntry("SHA256SUMS.txt").Open())) {
                    var hash=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant();
                    Check(hash=="d38effee0a36e674778c3251f19492b3dfcb5d08e06911fe421bb06a6620e8f0" && sums.ReadLine()==hash+"  40HXUNLK.EFI","40HX digest");
                }
            }
            foreach(bool train in new[]{true,false}) {
                var binary=(byte[])Call("FortyTools","Resource",train);
                Check((bool)Call("FortyTools","Valid",train,binary),"v3 helper");
                binary[43]^=1;
                Check(!(bool)Call("FortyTools","Valid",train,binary),"v3 helper tamper");
            }
            var bytes=(byte[])Call("StudioInfo","Firmware40");
            Check(bytes.Length==431104 && (bool)Call("FortyBoot","ValidImage",bytes),"pinned EFI");
            bytes[123]^=8;
            Check(!(bool)Call("FortyBoot","ValidImage",bytes),"reject tampered EFI");
            Console.WriteLine("40HX v3.1.0 resource, export and tamper checks passed");
        } else {
            bool denied=false;
            try {Call("StudioInfo","Create40Archive");}catch(TargetInvocationException e){denied=e.InnerException is InvalidDataException;}
            Check(denied,"preview must refuse archive export");
        }
        Check(((string)Call("HardwareBridge","VersionEvt")).Contains(preview?"\"preview\":true":"\"preview\":false"),"preview flag");
        foreach(string s in new[]{"auto","github","gitee","gitcode"})
            Check((bool)Call("ReleaseFeed","IsSource",s),"source");
        Check(!(bool)Call("ReleaseFeed","IsSource","other"),"untrusted source");
        Check(((string)Call("ReleaseFeed","DescribeHttp",429)).Contains("限流"),"rate limit");
        Check(((string)Call("ReleaseFeed","DescribeHttp",404)).Contains("未同步"),"unsynced");
        if(Array.IndexOf(args,"--online")>=0) {
            System.Net.ServicePointManager.SecurityProtocol=(System.Net.SecurityProtocolType)3072;
            foreach(string source in new[]{"github","gitee","gitcode"}) {
                try {
                    var release=source=="github"?Call("UpdateChecker","CheckGithub"):Call("UpdateChecker","Mirror",source);
                    Console.WriteLine(source+" v"+release.GetType().GetProperty("Version").GetValue(release,null));
                } catch(TargetInvocationException e) {
                    if(e.InnerException is FileNotFoundException && source!="github") {
                        Console.WriteLine(source+" missing release files - refused");continue;
                    }
                    var cause=e.InnerException;
                    var web=cause as System.Net.WebException;
                    if(web!=null) {
                        var resp=web.Response as System.Net.HttpWebResponse;
                        string status=resp==null?web.Status.ToString():((int)resp.StatusCode).ToString();
                        Console.WriteLine(source+" "+status+" "+Call("ReleaseFeed","Reason",web));
                    } else {
                        Console.WriteLine(source+" "+cause.GetType().Name+" "+cause.Message.Substring(0,Math.Min(125,cause.Message.Length)));
                    }
                    Environment.ExitCode=1;
                }
            }
        }
        foreach(string id in new[]{"220D","1F0B","2189","248A","1E09","20C2","2082"})
            Check(Call("Devices","Match",@"PCI\VEN_10DE&DEV_"+id)!=null,id);
        foreach(string id in new[]{@"PCI\VEN_10DE&DEV_2208&SUBSYS_220D1234",@"PCI\VEN_1002&DEV_220D",@"PCI\VEN_10DE&DEV_21C4","NVIDIA GeForce RTX 3080 Ti",""})
            Check(Call("Devices","Match",id)==null,id);
        var csv="00000000:02:00.0,GPU-B,72,88,165,200,1,200,220,5000,8192,81,600,1000,700,1100,P2,3,8\n"+
            "00000000:01:00.0,GPU-A,43.03,0,N/A,350,100,350,370,1200,12288,0,400,1000,3200,4000,P3,4,16";
        var sample=Call("Telemetry","Parse",csv,"0000:01:00.0","GPU-A");
        Check((double)Field(sample,"temp")==43.03 && (double)Field(sample,"fanPercent")==0 && Field(sample,"powerDraw")==null,"sensors");
        Check(Field(Call("Telemetry","Parse",csv,"0000:01:00.0","GPU-B"),"temp")==null,"mixed GPU");
        Check(Call("Telemetry","Number","N/A")==null && Call("Telemetry","Number","NaN")==null,"missing");
        Check((bool)Call("UpdateChecker","IsNewer","7.10.0","7.9.0"),"version");
        Check(!(bool)Call("UpdateChecker","IsNewer","6.2.1","7.0.0"),"downgrade");
        if(args.Length>=3 && !args[2].StartsWith("--")) {
            string signed=File.ReadAllText(args[2]);
            Call("UpdateChecker","Verify",signed);
            bool rejected=false;
            try { Call("UpdateChecker","Verify",signed.Replace("\"payload\":\"","\"payload\":\"XXXX")); }
            catch(TargetInvocationException) { rejected=true; }
            Check(rejected,"signature");
            Console.WriteLine("Signature valid, tampered payload refused");
        }
        Call("Devices","Refresh",new object[]{null});
        var output=new System.Collections.Generic.List<string>();
        output.Add((string)Call("HardwareBridge","GpuListEvt"));
        output.Add((string)Call("HardwareBridge","SensorsTickEvt"));
        output.Add((string)Call("HardwareBridge","GpuListEvt"));
        output.Add((string)Call("HardwareBridge","SpoofStateEvt"));
        output.Add((string)Call("HardwareBridge","SettingsStateEvt"));
        output.Add((string)Call("ReleaseFeed","State"));
        output.Add((string)Call("HardwareBridge","DeviceSnapshotEvt",new object[]{null}));
        output.Add((string)Call("BoardTemperatures","Read"));
        output.Add((string)Call("StudioInfo","About"));
        output.Add((string)Call("HardwareBridge","VersionEvt"));
        string[] sources={"123pan","quark","baidu","lanzou"};
        string[] links={"https://1829975176.share.123pan.cn/123pan/8Qgtjv-3mlm?pwd=fTk5#",
            "https://pan.quark.cn/s/6f512d5df669?pwd=cwBx",
            "https://pan.baidu.com/s/1BPibQyKLdO_S4_NAYMoDjw?pwd=5mzw",
            "https://wwapj.lanzouc.com/b00l3crvja"};
        for(int i=0;i<sources.Length;i++)
            Check((string)Call("StudioInfo","Link","pcs2."+sources[i])==links[i],"unexpected PCS2 source");
        bool blocked=false;
        try { Call("StudioInfo","Link","pcs2.https://example.org"); }
        catch(TargetInvocationException e) { blocked=e.InnerException is ArgumentException; }
        Check(blocked,"PCS2 must reject unlisted links");
        File.WriteAllText(args[1],"["+String.Join(",",output)+"]",new UTF8Encoding(false));
        Console.WriteLine("Read-only tests passed");
    }
}
