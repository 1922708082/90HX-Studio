using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CMP90HXToolbox
{
    internal static class UpdateChecker
    {
        internal class ReleaseInfo
        {
            public string Version { get; set; }
            public string Notes { get; set; }
            public string Sha256 { get; set; }
            public string Name { get; set; }
            public string Product { get; set; }
            public long Size { get; set; }
            public int Sequence { get; set; }
            public long Expires { get; set; }
            public string Architecture { get; set; }
            public bool Signed { get; set; }
        }
        private class SignedEnvelope { public string payload { get; set; } public string signature { get; set; } }
        private class Asset { public string name {get;set;} public string digest {get;set;} public long size {get;set;} }
        private class Release { public string tag_name {get;set;} public string body {get;set;} public Asset[] assets {get;set;} }
        internal static bool IsNewer(string next,string current)
        {
            Version a,b;
            return Version.TryParse(next,out a) && Version.TryParse(current,out b) && a>b;
        }
        private static string Get(string url)
        {
            var req=(HttpWebRequest)WebRequest.Create(url);
            req.UserAgent="90HX-Studio/"+HardwareBridge.CurrentVersion();
            req.Timeout=req.ReadWriteTimeout=8500;
            using(var res=req.GetResponse()) using(var s=res.GetResponseStream()) using(var r=new StreamReader(s,Encoding.UTF8)) {
                if(res.ResponseUri.Scheme!="https") throw new InvalidDataException("版本来源不是 HTTPS");
                var buf=new char[512*1024];
                int count=r.ReadBlock(buf,0,buf.Length);
                if(count==buf.Length) throw new InvalidDataException("版本信息超出限制");
                return new string(buf,0,count);
            }
        }
        internal static bool Usable(ReleaseInfo p)
        {
            return p!=null && p.Signed && p.Sequence>=AppSettings.LatestSequence && p.Sequence>0 &&
                p.Expires>(long)(DateTime.UtcNow-new DateTime(1970,1,1)).TotalSeconds;
        }
        internal static ReleaseInfo Verify(string text)
        {
            var serializer=new JavaScriptSerializer();
            var env=serializer.Deserialize<SignedEnvelope>(text);
            byte[] bytes=Convert.FromBase64String(env.payload);
            using(var rsa=new RSACryptoServiceProvider(new CspParameters(24) {Flags=CspProviderFlags.CreateEphemeralKey}))
            using(var key=new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("update-public.xml"))) {
                rsa.FromXmlString(key.ReadToEnd());
                if(!rsa.VerifyData(bytes,"SHA256",Convert.FromBase64String(env.signature))) throw new InvalidDataException("清单签名不匹配");
            }
            var p=serializer.Deserialize<ReleaseInfo>(Encoding.UTF8.GetString(bytes));
            p.Signed=true;
            if(p.Product!="90HX-Studio" || p.Architecture!="win-x64" ||
                !Regex.IsMatch(p.Version??"",@"^\d{1,5}\.\d{1,5}\.\d{1,5}$") ||
                p.Name!="HX-Toolbox-v"+p.Version+".exe" || !Regex.IsMatch(p.Sha256??"","^[a-fA-F0-9]{64}$") ||
                p.Size<1 || p.Size>1024L*1024*1024 || !Usable(p)) throw new InvalidDataException("清单版本、有效期或文件信息不匹配");
            return p;
        }
        internal static ReleaseInfo CheckGithub()
        {
            var r=new JavaScriptSerializer().Deserialize<Release>(Get("https://api.github.com/repos/1922708082/90HX-Studio/releases/latest"));
            if(!Regex.IsMatch(r.tag_name??"",@"^v\d+\.\d+\.\d+$")) throw new InvalidDataException("未知发布标签");
            string version=r.tag_name.Substring(1),name="HX-Toolbox-"+r.tag_name+".exe";
            var asset=Array.Find(r.assets??new Asset[0],a=>a!=null && a.name==name);
            if(asset==null) throw new InvalidDataException("正式版附件不存在");
            if(!IsNewer(version,HardwareBridge.CurrentVersion()))
                return new ReleaseInfo {Version=version,Name=name,Size=asset.size,Notes=r.body,Sha256=(asset.digest??"").Replace("sha256:","")};
            var info=Verify(Get(StudioInfo.Github+"/releases/download/"+r.tag_name+"/stable.json"));
            if(info.Version!=version || asset.size!=info.Size || (!String.IsNullOrEmpty(asset.digest) &&
                !String.Equals(asset.digest,"sha256:"+info.Sha256,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("主仓库与签名清单不一致");
            return info;
        }
        internal static ReleaseInfo Mirror(string source)
        {
            string repo=ReleaseFeed.Repository(source);
            if(source=="github") return Verify(Get(repo+"/releases/latest/download/stable.json"));
            string api=source=="gitee"?"https://gitee.com/api/v5/repos":"https://api.gitcode.com/api/v5/repos";
            var r=new JavaScriptSerializer().Deserialize<Release>(Get(api+new Uri(repo).AbsolutePath+"/releases/latest"));
            if(r==null || !Regex.IsMatch(r.tag_name??"",@"^v\d{1,5}\.\d{1,5}\.\d{1,5}$") || r.assets==null ||
               !Array.Exists(r.assets,a=>a!=null && a.name=="stable.json") ||
               !Array.Exists(r.assets,a=>a!=null && a.name=="HX-Toolbox-"+r.tag_name+".exe"))
                throw new FileNotFoundException("镜像未同步完整版本");
            var info=Verify(Get(repo+"/releases/download/"+r.tag_name+"/stable.json"));
            if("v"+info.Version!=r.tag_name) throw new InvalidDataException("镜像标签与签名版本不匹配");
            return info;
        }
    }
}
