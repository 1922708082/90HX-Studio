using System;
using System.IO;
using System.Net;

namespace CMP90HXToolbox
{
    internal static class ReleaseFeed
    {
        internal static readonly string[] Sources={"github","gitee","gitcode"};
        internal static bool IsSource(string s) { return s=="auto" || Array.IndexOf(Sources,s)>=0; }
        internal static UpdateChecker.ReleaseInfo Latest {get; private set;}
        internal static string CheckedAt,Origin,Transport;
        internal static bool FromMirror;
        internal static string Repository(string source)
        {
            switch(source) {
                case "github":return StudioInfo.Github;
                case "gitee":return StudioInfo.Gitee;
                case "gitcode":return StudioInfo.Gitcode;
                default:throw new ArgumentException("未知下载平台");
            }
        }
        internal static string Package(string source,UpdateChecker.ReleaseInfo info)
        {
            return Repository(source)+"/releases/download/v"+info.Version+"/"+info.Name;
        }
        internal static string DescribeHttp(int status)
        {
            switch(status) {
                case 404:return "发行附件未同步";
                case 429:return "平台限流，请稍后重试";
                case 403:return "平台拒绝访问";
                case 401:return "需要登录，无法匿名访问";
                default:return status==0?"网络不可达":"HTTP "+status;
            }
        }
        internal static string Reason(Exception e)
        {
            var network=e as WebException;
            if(network==null) return e.Message;
            var response=network.Response as HttpWebResponse;
            if(response==null) return network.Status==WebExceptionStatus.Timeout?"请求超时":DescribeHttp(0);
            using(response) return DescribeHttp((int)response.StatusCode);
        }
        internal static void Check(Action<string,bool> log)
        {
            UpdateInstaller.Reset();
            Latest=null;Origin=null;Transport=null;CheckedAt=null;FromMirror=false;
            UpdateChecker.ReleaseInfo info=null;
            try { info=UpdateChecker.CheckGithub(); Origin="github"; }
            catch(WebException ex) {
                FromMirror=true;
                string failure="GitHub · "+Reason(ex);
                log(failure+"，尝试签名清单",true);
                foreach(string src in Sources) {
                    UpdateChecker.ReleaseInfo candidate;
                    try { candidate=UpdateChecker.Mirror(src); }
                    catch(WebException e) {
                        string detail=src+" · "+Reason(e); log(detail,true);
                        if(src!="github") failure+="，"+detail;
                        continue;
                    }
                    catch(FileNotFoundException) {
                        string detail=src+" · 镜像未同步"; log(detail,true);failure+="，"+detail;continue;
                    }
                    if(info!=null && (candidate.Version==info.Version || candidate.Sequence==info.Sequence)
                        && !String.Equals(info.Sha256,candidate.Sha256,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("镜像的签名清单互相冲突，停止更新");
                    if(info==null || candidate.Sequence>info.Sequence) {info=candidate;Origin=src;}
                }
                if(info==null) throw new IOException(failure);
            }
            if(info.Signed && info.Sequence>AppSettings.LatestSequence) {
                int previous=AppSettings.LatestSequence;
                AppSettings.LatestSequence=info.Sequence;
                if(!AppSettings.Save()) {AppSettings.LatestSequence=previous; throw new IOException("无法保存已核实的发布序号");}
            }
            Latest=info;CheckedAt=DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        }
        // 将用户确认的版本和摘要绑定到当前清单，拒绝迟到的安装请求。
        internal static bool Matches(string version,string sha256)
        {
            var p=Latest;
            return UpdateChecker.Usable(p) && UpdateChecker.IsNewer(p.Version,HardwareBridge.CurrentVersion()) &&
                p.Version==version && String.Equals(p.Sha256,sha256,StringComparison.OrdinalIgnoreCase);
        }
        internal static string State()
        {
            var p=Latest;
            string cur=HardwareBridge.CurrentVersion();
            bool newer=p!=null && UpdateChecker.IsNewer(p.Version,cur);
            return StudioInfo.Event("update.state",new {
                currentVersion=cur, latestVersion=p==null?null:p.Version,hasUpdate=newer,
                checkedAt=CheckedAt,origin=Origin,fromMirror=FromMirror,source=Transport,sourceSetting=AppSettings.UpdateSource,
                verified=UpdateInstaller.HasVerifiedPackage,signed=UpdateChecker.Usable(p),
                size=p==null?0:p.Size,assetName=p==null?null:p.Name,sha256=p==null?null:p.Sha256,releaseNotes=p==null?null:p.Notes
            });
        }
    }
}
