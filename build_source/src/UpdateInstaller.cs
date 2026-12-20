using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CMP90HXToolbox
{
    internal static class UpdateInstaller
    {
        private static volatile bool cancelled;
        private static volatile HttpWebRequest active;
        private static string pendingKey;
        // 只在接受新请求时复位，不能在工作线程中覆盖用户刚发来的取消。
        internal static void PrepareDownload() { cancelled=false; }
        public static void Cancel() { cancelled=true; var req=active; if(req!=null) req.Abort(); }
        public static void Reset() { _pendingPackage=null; _pendingSha=null; _pendingVersion=null; }
        public static bool HasVerifiedPackage {
            get { var p=ReleaseFeed.Latest; return UpdateChecker.Usable(p) && _pendingSha==p.Sha256 &&
                _pendingVersion==p.Version && File.Exists(_pendingPackage); }
        }
        public sealed class UpdateResult
        {
            public bool Ok;
            public string Code;         // 失败错误码，与前端 ERROR_CODE_LABELS 对齐
            public string Message;      // 中文说明，直接展示给用户
            public string Version;      // 清单里的版本号
            public string PackagePath;  // 已通过校验的安装包绝对路径
            public string AssetName;    // 安装包文件名（界面展示）
            public string Sha256;       // 规整成小写的期望哈希
        }

        // 已校验的包只记在内存：程序重启后这个文件可能已被删掉或替换，
        // 与其让它变成「下次开机还能点应用」的暗坑，不如要求重新下载一次。
        private static string _pendingPackage;
        private static string _pendingVersion;
        private static string _pendingSha;
        public static string UpdateDir
        {
            get
            {
                try
                {
                    string root = NativeCore.GetDataDirectory();
                    if (string.IsNullOrEmpty(root)) return null;
                    string d = Path.Combine(root, "update");
                    if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                    return d;
                }
                catch (Exception ex)
                {
                    LogLine("获取更新目录失败: " + ex.Message, true);
                    return null;
                }
            }
        }

        public static UpdateResult Download(Action<string,bool> log,Action<int,long,long> progress)
        {
            Reset();
            var r=new UpdateResult();
            var p=ReleaseFeed.Latest;
            if(StudioInfo.Preview || !UpdateChecker.Usable(p) || !UpdateChecker.IsNewer(p.Version,HardwareBridge.CurrentVersion()))
                return Fail(r,"VALIDATION_FAILED","请先检查更新，只有已签名的新版本可以下载");
            string source=AppSettings.UpdateSource;
            string dest=Path.Combine(UpdateDir,p.Name), part=dest+"."+Guid.NewGuid().ToString("N")+".part";
            string failure="";
            foreach(string platform in source=="auto"?ReleaseFeed.Sources:new string[]{source}) {
                try {
                    if(cancelled) break;
                    ReleaseFeed.Transport=platform;
                    log("下载 "+p.Name+" · "+platform,false);
                    long bytes;
                    DownloadOnce(ReleaseFeed.Package(platform,p),part,progress,out bytes);
                    if(cancelled) break;
                    if(new FileInfo(part).Length!=p.Size || !String.Equals(Sha256Hex(part,log),p.Sha256,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("文件大小或 SHA-256 不匹配");
                    if(cancelled) break;
                    if(File.Exists(dest)) File.Delete(dest);
                    File.Move(part,dest);
                    _pendingPackage=dest;_pendingSha=p.Sha256;_pendingVersion=p.Version;
                    r.Ok=true;r.PackagePath=dest;r.Sha256=p.Sha256;r.Version=p.Version;r.AssetName=p.Name;
                    return r;
                }
                catch(Exception e) {
                    failure=platform+" · "+ReleaseFeed.Reason(e);
                    log(failure,true);
                    if(cancelled) break;
                    if(e is InvalidDataException) return Fail(r,"CHECKSUM_MISMATCH",failure+"，已停止安装");
                }
                finally {
                    active=null;
                    if(File.Exists(part)) File.Delete(part);
                }
            }
            return Fail(r,cancelled?"CANCELLED":"NETWORK",cancelled?"已取消下载":"下载未完成，请换源重试。"+failure);
        }

        private static void DownloadOnce(string url, string part, Action<int, long, long> progress,
                                         out long totalBytes)
        {
            totalBytes = 0;
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "Mozilla/5.0 HX-Studio";
            active=req;
            if(cancelled) throw new OperationCanceledException();
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            req.AllowAutoRedirect = true;
            string proxyDesc;
            req.Proxy = DlssPack.ResolveProxy(out proxyDesc);

            long total = 0;
            long read = 0;
            int lastPct = -5;   // 让 0% 也能推一次，用户点了就有反馈
            byte[] buf = new byte[131072];

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                if(resp.ResponseUri.Scheme!="https" || resp.ContentType.StartsWith("text/",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("该平台未提供公开下载");
                total = resp.ContentLength;
                if(total>0 && total!=ReleaseFeed.Latest.Size) throw new InvalidDataException("文件大小与签名清单不符");
                totalBytes = total < 0 ? 0 : total;

                using (Stream ns = resp.GetResponseStream())
                using (FileStream fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int n;
                    while ((n = ns.Read(buf, 0, buf.Length)) > 0)
                    {
                        if(cancelled) throw new OperationCanceledException();
                        if(read+n>ReleaseFeed.Latest.Size) throw new InvalidDataException("超过预期体积");
                        fs.Write(buf, 0, n);
                        read += n;

                        if (total > 0)
                        {
                            int pct = (int)(read * 100 / total);
                            if (pct > 100) pct = 100;
                            if (pct >= lastPct + 5 || pct == 100)
                            {
                                lastPct = pct;
                                if (progress != null)
                                {
                                    try { progress(pct, read, total); } catch { }
                                }
                            }
                        }
                        else if (progress != null)
                        {
                            // 无 Content-Length：每 4MB 报一次「进行中」，percent=-1
                            long before = (read - n) / 4194304;
                            long now = read / 4194304;
                            if (now != before)
                            {
                                try { progress(-1, read, 0); } catch { }
                            }
                        }
                    }
                }
            }

            if (read <= 0) throw new IOException("服务端返回空内容");
            if (total > 0 && read != total)
                throw new IOException("传输中断（" + Mb(read) + "/" + Mb(total) + "）");
        }

        // ==================== 应用 ====================

        /// <summary>
        /// 备份当前 exe → 生成替换脚本 → 启动脚本。主程序退出由调用方负责。
        /// 失败时保留已下载的包，用户可重试。
        /// </summary>
        public static UpdateResult Apply(Action<string, bool> log)
        {
            UpdateResult r = new UpdateResult();
            try
            {
                if (StudioInfo.Preview || !HasVerifiedPackage)
                    return Fail(r, "FILE_LOCKED", "请先下载更新包");

                string exe = CurrentExePath(log);
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                    return Fail(r, "INTERNAL", "无法定位当前程序文件，已中止更新");

                // 只允许替换自己目录里的包：将来若有人改了调用方，
                // 也不能靠一个任意路径把主程序换成别的 exe。
                string dir = UpdateDir;
                bool inside = false;
                try
                {
                    inside = string.Equals(
                        Path.GetDirectoryName(Path.GetFullPath(_pendingPackage)),
                        Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase);
                }
                catch { }
                if (!inside)
                    return Fail(r, "INTERNAL", "安装包不在更新目录内，已中止（安全检查）");

                {
                    string again = Sha256Hex(_pendingPackage, log);
                    if (again == null || !string.Equals(again, _pendingSha, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(_pendingPackage); } catch { }
                        _pendingPackage = null;
                        return Fail(r, "CHECKSUM_MISMATCH", "安装包在下载后被改动（SHA-256 不一致），已删除，请重新下载");
                    }
                }

                // 没有备份就绝不覆盖：回滚完全依赖这个文件
                string bak = exe + ".bak";
                try
                {
                    if (File.Exists(bak)) File.Delete(bak);
                    File.Copy(exe, bak, true);
                    if (log != null) log("已备份当前程序 → " + bak, false);
                }
                catch (Exception ex)
                {
                    return Fail(r, "FILE_LOCKED", "备份当前程序失败，已中止更新：" + ex.Message);
                }

                string script;
                try
                {
                    script = WriteScript(_pendingPackage, exe, bak);
                    if (log != null) log("已生成更新脚本 → " + script, false);
                }
                catch (Exception ex)
                {
                    return Fail(r, "INTERNAL", "生成更新脚本失败：" + ex.Message);
                }

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    // 用绝对路径调 cmd，避免 PATH 里被塞了同名程序
                    psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    psi.Arguments = "/c \"" + script + "\"";
                    // 关键：不弹黑窗。UseShellExecute=false 才能配合 CreateNoWindow
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    psi.WorkingDirectory = Path.GetDirectoryName(script);
                    Process proc = Process.Start(psi);
                    if (proc == null) return Fail(r, "INTERNAL", "更新脚本启动失败（进程未创建）");

                    // 脚本正常时会一直等着主进程退出（≥1 秒），所以 400ms 后还活着才算真起来了。
                    // 立刻退出说明脚本根本没跑起来（路径/权限/被杀软拦），
                    // 这种情况绝不能关主程序——否则用户看到的是「软件自己没了」。
                    System.Threading.Thread.Sleep(400);
                    bool scriptAlive = false;
                    try { scriptAlive = !proc.HasExited; }
                    catch (Exception ex) { if (log != null) log("检查更新脚本状态失败（按已启动处理）: " + ex.Message, true); scriptAlive = true; }
                    try { proc.Dispose(); } catch { }   // 脚本自己跑，句柄不用留
                    if (!scriptAlive)
                        return Fail(r, "INTERNAL", "更新脚本启动后立即退出，已取消本次更新（脚本保留在临时目录，可手工排查）");
                }
                catch (Exception ex)
                {
                    return Fail(r, "INTERNAL", "启动更新脚本失败：" + ex.Message);
                }

                r.Ok = true;
                r.PackagePath = _pendingPackage;
                r.Version = _pendingVersion;
                r.Sha256 = _pendingSha;
                r.AssetName = Path.GetFileName(_pendingPackage);
                r.Message = "更新脚本已启动，程序将在退出后自动替换并重启";
                if (log != null) log(r.Message, false);

                // 只能应用一次：脚本已经把包拷走了，再点一次没有意义
                _pendingPackage = null;

                return r;
            }
            catch (Exception ex)
            {
                if (log != null) log("应用更新异常: " + ex.Message, true);
                return Fail(r, "INTERNAL", "应用更新异常：" + ex.Message);
            }
        }

        /// <summary>
        /// 生成替换脚本。步骤固定为：
        /// 等主进程退出 → 覆盖 exe → 启动 → 启动失败则用 .bak 还原 → 删除自身。
        /// 回滚写在脚本里而不是 C# 里，因为回滚发生时主程序已经退出，C# 代码跑不到了。
        ///
        /// 覆盖采用「先 copy 成 .new 再 move 改名」：同目录改名是原子的，
        /// 中途断电/杀软拦截不会留下一个被截断的主程序。
        /// </summary>
        internal static void ConfirmStartup()
        {
            foreach(string arg in Environment.GetCommandLineArgs()) if(Regex.IsMatch(arg,@"^--update-ready=[a-f0-9]{32}$"))
                File.WriteAllText(Path.Combine(UpdateDir,"ready-"+arg.Substring(15)+"-"+HardwareBridge.CurrentVersion()),"ok");
        }
        private static string WriteScript(string package, string exe, string bak)
        {
            string dir = UpdateDir;
            if (string.IsNullOrEmpty(dir)) throw new InvalidOperationException("更新目录不可用");

            // 脚本放临时目录：它只活几秒，不该在 ProgramData 里越积越多。
            // 例外：%TEMP% 带中文（C:\Users\张三\...）时不是纯 ASCII，
            // cmd 按 OEM 码页读批处理容易跑偏，这种情况退回 ProgramData。
            string scriptDir = Path.GetTempPath();
            if (!IsAsciiPath(scriptDir)) scriptDir = dir;

            string exeDir = Path.GetDirectoryName(exe);
            string img = Path.GetFileName(exe);
            int pid = 0;
            try { pid = Process.GetCurrentProcess().Id; }
            catch (Exception ex) { LogLine("取当前进程号失败，改用映像名等待: " + ex.Message, true); }

            string waitLine = pid > 0
                ? "tasklist /FI \"PID eq " + pid + "\" /NH 2>nul | find /I \"%IMG%\" >nul"
                : "tasklist /FI \"IMAGENAME eq %IMG%\" /NH 2>nul | find /I \"%IMG%\" >nul";

            StringBuilder sb = new StringBuilder(4096);
            sb.AppendLine("@echo off");
            // 注意 rem 行里不能出现 > —— cmd 会把它当重定向，凭空建一个文件出来
            sb.AppendLine("rem HX Studio self-update script, generated by UpdateInstaller.");
            sb.AppendLine("rem steps: wait for old process, swap exe, start, rollback on failure, delete self");
            sb.AppendLine("setlocal");
            // 开头先停 1 秒：调用方会用「脚本是否在 400ms 内退出」判断它有没有真跑起来，
            // 这段等待保证任何真正的动作都发生在那个判断之后，避免误判成没起来。
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("set \"NEW=" + Q(package) + "\"");
            sb.AppendLine("set \"EXE=" + Q(exe) + "\"");
            sb.AppendLine("set \"BAK=" + Q(bak) + "\"");
            sb.AppendLine("set \"EXEDIR=" + Q(exeDir) + "\"");
            sb.AppendLine("set \"IMG=" + Q(img) + "\"");
            sb.AppendLine("");

            // 1) 等主进程退出。最多等约 60 秒，超时也往下走
            //    （后面覆盖本身还有重试，进程晚一点退也能接上）。
            sb.AppendLine("rem [1] wait for the main process to exit (max ~60s)");
            sb.AppendLine("set /a WAITN=0");
            sb.AppendLine(":waitloop");
            sb.AppendLine(waitLine);
            sb.AppendLine("if errorlevel 1 goto :swap");
            sb.AppendLine("set /a WAITN+=1");
            sb.AppendLine("if %WAITN% GEQ 60 goto :swap");
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("goto :waitloop");
            sb.AppendLine("");

            // 2) 覆盖。copy 可能被杀软/占用拖住，重试 30 次
            sb.AppendLine(":swap");
            sb.AppendLine("rem [2] replace exe: copy to .new then atomic rename");
            sb.AppendLine("set /a TRYN=0");
            sb.AppendLine(":swaploop");
            sb.AppendLine("copy /y \"%NEW%\" \"%EXE%.new\" >nul 2>nul");
            sb.AppendLine("if errorlevel 1 goto :swapretry");
            sb.AppendLine("move /y \"%EXE%.new\" \"%EXE%\" >nul 2>nul");
            sb.AppendLine("if not errorlevel 1 goto :launch");
            sb.AppendLine(":swapretry");
            sb.AppendLine("set /a TRYN+=1");
            sb.AppendLine("if %TRYN% GEQ 30 goto :rollback");
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("goto :swaploop");
            sb.AppendLine("");

            // 由新进程在页面确实就绪时回报本次更新编号和版本。
            pendingKey=Guid.NewGuid().ToString("N");
            string marker=Path.Combine(dir,"ready-"+pendingKey+"-"+_pendingVersion);
            sb.AppendLine(":launch");
            sb.AppendLine("cd /d \"%EXEDIR%\"");
            sb.AppendLine("start \"\" \"%EXE%\" --update-ready="+pendingKey);
            sb.AppendLine("set /a HEALTH=0");
            sb.AppendLine(":health");
            sb.AppendLine("if exist \""+Q(marker)+"\" goto :done");
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("set /a HEALTH+=1");
            sb.AppendLine("if %HEALTH% LSS 40 goto :health");
            // 4) 回滚：覆盖失败或新程序起不来，都用备份还原并重新拉起
            sb.AppendLine("rem [4] rollback from .bak");
            sb.AppendLine(":rollback");
            sb.AppendLine("set /a RBN=0");
            sb.AppendLine(":rbloop");
            sb.AppendLine("copy /y \"%BAK%\" \"%EXE%.new\" >nul 2>nul");
            sb.AppendLine("if errorlevel 1 goto :rbretry");
            sb.AppendLine("move /y \"%EXE%.new\" \"%EXE%\" >nul 2>nul");
            sb.AppendLine("if not errorlevel 1 goto :rbstart");
            sb.AppendLine(":rbretry");
            sb.AppendLine("set /a RBN+=1");
            sb.AppendLine("if %RBN% GEQ 15 goto :done");
            sb.AppendLine("ping -n 2 127.0.0.1 >nul");
            sb.AppendLine("goto :rbloop");
            sb.AppendLine(":rbstart");
            sb.AppendLine("cd /d \"%EXEDIR%\"");
            sb.AppendLine("start \"\" \"%EXE%\"");
            sb.AppendLine("");

            // 5) 清理：临时 .new 与脚本自身（del 必须放最后，删掉后 cmd 读不到后续行）
            sb.AppendLine(":done");
            sb.AppendLine("del /f /q \""+Q(marker)+"\" >nul 2>nul");
            sb.AppendLine("del /f /q \"%EXE%.new\" >nul 2>nul");
            sb.AppendLine("del /f /q \"%~f0\" >nul 2>nul");

            string script = Path.Combine(scriptDir, "hx-update-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".cmd");
            // cmd.exe 按系统 ANSI 码页读批处理，这里必须跟着用 Encoding.Default；
            // 写成 UTF-8 会让带中文的安装路径变成乱码，脚本直接跑偏。
            File.WriteAllText(script, sb.ToString(), Encoding.Default);
            return script;
        }

        /// <summary>批处理里 % 是变量展开符，路径里真出现必须写成 %%。</summary>
        private static string Q(string path)
        {
            if (path == null) return "";
            return path.Replace("%", "%%");
        }

        private static bool IsAsciiPath(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
                if (s[i] > 127) return false;
            return true;
        }

        // ==================== 工具 ====================

        private static string CurrentExePath(Action<string, bool> log)
        {
            try
            {
                Process p = Process.GetCurrentProcess();
                if (p.MainModule != null && !string.IsNullOrEmpty(p.MainModule.FileName))
                    return p.MainModule.FileName;
            }
            catch (Exception ex)
            {
                if (log != null) log("读取主模块路径失败，改用备用方式: " + ex.Message, true);
            }
            try
            {
                Assembly asm = Assembly.GetEntryAssembly();
                if (asm != null && !string.IsNullOrEmpty(asm.Location)) return asm.Location;
            }
            catch (Exception ex)
            {
                if (log != null) log("读取入口程序集路径失败: " + ex.Message, true);
            }
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                if (args != null && args.Length > 0) return args[0];
            }
            catch (Exception ex)
            {
                if (log != null) log("读取命令行路径失败: " + ex.Message, true);
            }
            return null;
        }

        private static string Sha256Hex(string path, Action<string, bool> log)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch (Exception ex)
            {
                if (log != null) log("计算 SHA-256 失败: " + ex.Message, true);
                return null;
            }
        }

        private static string Mb(long bytes)
        {
            return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        }

        private static UpdateResult Fail(UpdateResult r, string code, string message)
        {
            r.Ok = false;
            r.Code = code;
            r.Message = message;
            return r;
        }

        /// <summary>本类被 WebShell 调用时通常已传入日志回调；这里只兜没有回调的内部场景。</summary>
        private static void LogLine(string msg, bool isError)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(NativeCore.GetLogsDirectory(), "update.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " +
                    (isError ? "[WARN] " : "") + msg + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }
    }
}
