using System;
using System.IO;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace CMP90HXToolbox
{
    /// <summary>
    /// HX Studio 7.x 的 WebView2 宿主窗口。
    ///
    /// 设计约束（对应迁移方案 V2.2 第 4 章）：
    /// 1. 无边框 + WindowChrome，靠 app-region: drag 实现标题栏拖动；
    /// 2. HTML 从内存流直出，零磁盘落盘，避免 ProgramData 被篡改写导致提权；
    /// 3. WebView2Loader.dll 按进程位数从嵌入资源解压，再用 SetLoaderDllFolderPath 指定；
    /// 4. 外部导航一律拦截，交由系统浏览器打开；
    /// 5. 桥接只走 WebMessage（JSON 文本），不注入 HostObject。
    ///
    /// 无宿主响应时显示连接提示，不生成演示设备。
    /// </summary>
    internal sealed class WebShellWindow : Window
    {
        private const string StartUrl = "https://hx.local/index.html";
        private const string HostOrigin = "https://hx.local";

        private WebView2 _webView;
        private CoreWebView2Environment _env;
        /* 后端单飞锁。
           前端超时只是「别让用户再点」，两个窗口各点一次照样会并发：
           引导组并发 = 两串 bcdedit 交错（可以写坏 BCD）；
           下载组并发 = 两个线程写同一个 .part（文件损坏）。
           锁在收到该组的 ReplyOk/ReplyFail 时释放。 */
        private static System.Threading.Semaphore _systemWrite;
        private static int _lockPcie;      // unlock.install / unlock.rollback
        private static int _lockDlss;      // dlss.deploy / dlss.remove / dlss.checkUpdate
        private static volatile bool _updateRestarting;
        private static int _lockUpdate;    // update.download / update.apply
        private static string _lockPcieToken = "";
        private static string _lockPcieOwner = "";
        private static DateTime _lockPcieAt = DateTime.MinValue;
        private static string _lockDlssToken = "";
        private static string _lockDlssOwner = "";
        private static DateTime _lockDlssAt = DateTime.MinValue;
        private static string _lockUpdateToken = "";
        private static string _lockUpdateOwner = "";
        private static DateTime _lockUpdateAt = DateTime.MinValue;

        private static int GroupOf(string action)
        {
            if (action == null) return 0;
            // factory.reset 和 unlock.install/rollback 同组：都会改 BCD/ESP，
            // 两边并发执行等于两串 bcdedit 交错，可以把 BCD 写坏。
            if (action == "unlock.gen3" || action == "unlock.bench40" || action == "unlock.install40" || action == "unlock.remove40" || action == "power.disable" || action == "unlock.install" || action == "unlock.rollback" || action == "factory.reset" || action == "spoof.apply" || action == "spoof.restore" || action == "snapshot.restore") return 1;
            if (action == "dlss.deploy" || action == "dlss.remove" || action == "dlss.checkUpdate") return 2;
            if (action == "update.download" || action == "update.apply" || action == "update.check" || action == "settings.save") return 3;
            return 0;
        }

        /// <summary>尝试取组锁；已被占用则返回 false。</summary>
        private static bool TryEnterGroup(string action, string id)
        {
            int g = GroupOf(action);
            if (g == 1)
            {
                if (System.Threading.Interlocked.CompareExchange(ref _lockPcie, 1, 0) != 0) return false;
                try {
                    var systemWrite = new System.Threading.Semaphore(1,1,@"Global\HXStudio.SystemWrite.v71");
                    if (!systemWrite.WaitOne(0)) {
                        systemWrite.Dispose();
                        System.Threading.Interlocked.Exchange(ref _lockPcie,0);
                        return false;
                    }
                    _systemWrite=systemWrite;
                } catch {
                    System.Threading.Interlocked.Exchange(ref _lockPcie,0);
                    throw;
                }
                _lockPcieToken = id; _lockPcieOwner = action; _lockPcieAt = DateTime.UtcNow; return true;
            }
            if (g == 2)
            {
                if (System.Threading.Interlocked.CompareExchange(ref _lockDlss, 1, 0) != 0) return false;
                _lockDlssToken = id; _lockDlssOwner = action; _lockDlssAt = DateTime.UtcNow; return true;
            }
            if (g == 3)
            {
                if (System.Threading.Interlocked.CompareExchange(ref _lockUpdate, 1, 0) != 0) return false;
                _lockUpdateToken = id; _lockUpdateOwner = action; _lockUpdateAt = DateTime.UtcNow; return true;
            }
            return true;
        }

        /// <summary>BUSY 时告诉用户「谁在跑、跑了多久」，避免一句「请稍等」被当成敷衍。</summary>
        private static string BusyMessage(string action)
        {
            int g = GroupOf(action);
            string owner = ""; DateTime at = DateTime.MinValue;
            if (g == 1) { owner = _lockPcieOwner; at = _lockPcieAt; }
            else if (g == 2) { owner = _lockDlssOwner; at = _lockDlssAt; }
            else if (g == 3) { owner = _lockUpdateOwner; at = _lockUpdateAt; }
            int secs = at == DateTime.MinValue ? 0 : (int)(DateTime.UtcNow - at).TotalSeconds;
            string who = string.IsNullOrEmpty(owner) ? "同类操作" : owner;
            return who + " 仍在执行（已 " + secs + " 秒），完成前不能重复触发。";
        }

        /// <summary>回执时释放组锁。任何操作最终都会回执，所以这里释放是可靠的。</summary>
        /// <summary>
        /// 只释放「自己持有的那把锁」。
        /// 按 action 直接清 0 是错的：BUSY 分支也会走到这里，
        /// 于是「提示忙」反而把正在运行那一方的锁放掉，第三次点击就真并发了。
        /// 用命令 id 做 token，id 不匹配（含 BUSY、迟到回执）一律不放。
        /// </summary>
        private static void ExitGroup(string action, string id)
        {
            int g = GroupOf(action);
            if (g == 1)
            {
                if (_lockPcieOwner!=action || !string.Equals(_lockPcieToken, id, StringComparison.Ordinal)) return;
                var systemWrite=_systemWrite;
                _systemWrite=null;
                if(systemWrite!=null) {systemWrite.Release();systemWrite.Dispose();}
                _lockPcieToken = ""; _lockPcieOwner = "";
                System.Threading.Interlocked.Exchange(ref _lockPcie, 0);
            }
            else if (g == 2)
            {
                if (!string.Equals(_lockDlssToken, id, StringComparison.Ordinal)) return;
                _lockDlssToken = ""; _lockDlssOwner = "";
                System.Threading.Interlocked.Exchange(ref _lockDlss, 0);
            }
            else if (g == 3)
            {
                if (!string.Equals(_lockUpdateToken, id, StringComparison.Ordinal)) return;
                _lockUpdateToken = ""; _lockUpdateOwner = "";
                System.Threading.Interlocked.Exchange(ref _lockUpdate, 0);
            }
        }

        private static byte[] _htmlCache;

        public WebShellWindow()
        {
            Title = "HX家族多功能工具箱";
            Width = 1280;
            Height = 800;
            MinWidth = 1160;
            MinHeight = 660;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            AllowsTransparency = false;   // 必须 false：HwndHost 无法在分层窗口里渲染
            Background = new SolidColorBrush(Color.FromRgb(7, 9, 14));

            WindowChrome chrome = new WindowChrome();
            chrome.CaptionHeight = 0;
            chrome.ResizeBorderThickness = new Thickness(6);
            chrome.GlassFrameThickness = new Thickness(0);
            chrome.CornerRadius = new CornerRadius(0);
            chrome.UseAeroCaptionButtons = false;
            WindowChrome.SetWindowChrome(this, chrome);

            _webView = new WebView2();
            _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 7, 9, 14);
            _webView.HorizontalAlignment = HorizontalAlignment.Stretch;
            _webView.VerticalAlignment = VerticalAlignment.Stretch;
            Content = _webView;

            AppSettings.Load();
            _theme = AppSettings.Theme == "dark" ? "dark" : "light";
            StateChanged += delegate { NotifyActivity(); };
            Loaded += OnWindowLoaded;
            Closing += (sender,evt) => {
                if(System.Threading.Volatile.Read(ref _lockPcie)!=0) {
                    evt.Cancel=true;
                    LogInfo("正在执行系统操作，请等待结果后退出。");
                }
            };
            Closed += OnWindowClosed;
        }

        private async void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await StartAsync();
            }
            catch (Exception ex)
            {
                LogCrash("WebShell 启动失败", ex);
                ModernMessageBox.Show(
                    "界面启动失败，请检查 WebView2 运行时。\n\n原因：" + ex.Message +
                    "\n\n如需排查，请查看日志目录下的 crash.log。",
                    "HX Studio 7.x", MessageBoxButton.OK, MessageBoxImage.Warning);
                try { Close(); } catch { }
            }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            _closed=true;
            try
            {
                if (_sensorTimer != null) _sensorTimer.Stop();
            }
            catch { }
            try
            {
                if (_webView != null) _webView.Dispose();
            }
            catch { }
        }

        // ---------- 窗口圆角（Windows 11）----------

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // 无边框窗口默认是直角。让系统给窗口本身上圆角，
            // 这样内容可以铺满窗口、四边不留空隙，同时外轮廓仍是圆角。
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                HwndSource.FromHwnd(hwnd).AddHook(TrackWindowMove);
                int pref = DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref pref, sizeof(int));
            }
            catch { }
        }

        private volatile bool _closed;
        private volatile bool _moving;
        private int _aboutBusy;
        private IntPtr TrackWindowMove(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if ((msg==0x0219 && wParam.ToInt64()==7) || (msg==0x0218 && wParam.ToInt64()==18)) _refreshNeeded=true;
            // WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE，仅在系统移动循环的两个边界通知页面。
            if (msg == 0x0231 || msg == 0x0232) {
                _moving = msg == 0x0231;
                NotifyActivity();
            }
            return IntPtr.Zero;
        }
        private void NotifyActivity()
        {
            if (!_handshakeSent) return;
            bool minimized = WindowState == WindowState.Minimized;
            if (_sensorTimer != null) _sensorTimer.Interval = TimeSpan.FromMilliseconds(minimized ? 15000 : 1500);
            PostToPage(StudioInfo.Event("window.activity",new { moving=_moving, minimized=minimized }));
        }

        private async Task StartAsync()
        {
            // 1. 加载器必须在任何 CoreWebView2Environment API 之前指定
            string loaderDir = ExtractLoader();
            CoreWebView2Environment.SetLoaderDllFolderPath(loaderDir);

            // 2. 运行时探测（缺失会在这里抛）
            string runtimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
            LogInfo("WebView2 Runtime: " + runtimeVersion);

            // 3. 环境（独立用户数据目录，避免污染系统盘默认位置）
            string udf = Path.Combine(NativeCore.GetDataDirectory(), "webview2_udf");
            if (!Directory.Exists(udf)) Directory.CreateDirectory(udf);
            CoreWebView2EnvironmentOptions options = new CoreWebView2EnvironmentOptions();
            _env = await CoreWebView2Environment.CreateAsync(null, udf, options);

            // 4. 控件初始化
            await _webView.EnsureCoreWebView2Async(_env);
            CoreWebView2 core = _webView.CoreWebView2;

            // 5. 安全基线（全部关闭）
            CoreWebView2Settings st = core.Settings;
            st.AreDevToolsEnabled = false;
            st.AreDefaultContextMenusEnabled = false;
            st.AreBrowserAcceleratorKeysEnabled = false;
            st.IsStatusBarEnabled = false;
            st.IsZoomControlEnabled = false;
            st.IsPasswordAutosaveEnabled = false;
            st.IsGeneralAutofillEnabled = false;
            try { st.IsNonClientRegionSupportEnabled = true; } catch { }

            // 6. 事件
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.ProcessFailed += OnProcessFailed;

            // 在 DOM 就绪后同步主题和版本，加载完成事件用于补发和启动采样。
            core.DOMContentLoaded += OnDomContentLoaded;
            core.NavigationCompleted += OnNavigationCompleted;

            // 7. 资源路由：只放行 hx.local，其余一律 403
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;

            core.Navigate(StartUrl);
            LogInfo("已导航到 " + StartUrl);
        }

        // ---------- 资源 ----------

        private static byte[] GetHtmlBytes()
        {
            if (_htmlCache != null) return _htmlCache;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html"))
            {
                if (s == null) throw new FileNotFoundException("内置资源 index.html 缺失，程序包不完整。");
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    _htmlCache = ms.ToArray();
                }
            }
            return _htmlCache;
        }

        private static string ExtractLoader()
        {
            string arch = IntPtr.Size == 8 ? "x64" : "x86";
            string resName = IntPtr.Size == 8 ? "wv2loader64.dll" : "wv2loader32.dll";
            string dir = Path.Combine(NativeCore.GetDataDirectory(), "webview2loader", arch);
            string file = Path.Combine(dir, "WebView2Loader.dll");

            if (File.Exists(file) && new FileInfo(file).Length > 0) return dir;

            Directory.CreateDirectory(dir);
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName))
            {
                if (s == null) throw new FileNotFoundException("内置 WebView2Loader 资源缺失：" + resName);
                using (FileStream fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    s.CopyTo(fs);
                }
            }
            LogInfo("已解压 WebView2Loader -> " + file);
            return dir;
        }

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                if (e.Request.Uri.StartsWith(StartUrl, StringComparison.OrdinalIgnoreCase))
                {
                    MemoryStream ms = new MemoryStream(GetHtmlBytes(), false);
                    e.Response = _env.CreateWebResourceResponse(
                        ms, 200, "OK",
                        "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
                    return;
                }

                // 任何其他请求（含外链、子资源）一律阻断——本界面是单文件，不该有别的请求
                e.Response = _env.CreateWebResourceResponse(
                    null, 403, "Forbidden", "Content-Type: text/plain; charset=utf-8");
            }
            catch { }
        }

        // ---------- 导航守卫 ----------

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri != null && e.Uri.StartsWith(HostOrigin, StringComparison.OrdinalIgnoreCase))
            {
                // 重新加载时允许重新握手
                _handshakeSent = false;
                return;
            }

            e.Cancel = true;
            try
            {
                if (e.Uri != null && (e.Uri.StartsWith("http://") || e.Uri.StartsWith("https://")))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = e.Uri,
                        UseShellExecute = true
                    });
                }
            }
            catch { }
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            try
            {
                if (e.Uri != null && (e.Uri.StartsWith("http://") || e.Uri.StartsWith("https://")))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = e.Uri,
                        UseShellExecute = true
                    });
                }
            }
            catch { }
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            LogInfo("WebView2 进程异常: " + e.ProcessFailedKind);
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        try { _webView.CoreWebView2.Reload(); } catch { }
                    }));
                }
                catch { }
            }
        }

        // ---------- 数据推送 ----------

        private DispatcherTimer _sensorTimer;
        private bool _handshakeSent;
        private string _theme = "light";   // 启动后由 AppSettings 覆盖

        /// <summary>
        /// 握手时机尽量早：DOMContentLoaded 早于页面里的 800ms 看门狗，
        /// 才能让页面认为「有宿主」，命令才会真正发到 C#。
        /// </summary>
        private void OnDomContentLoaded(object sender, CoreWebView2DOMContentLoadedEventArgs e)
        {
            PushHandshake();
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                LogInfo("页面导航失败: " + e.WebErrorStatus);
                return;
            }
            PushHandshake();

            StartSensorTimer();
        }

        private void PushHandshake()
        {
            if (_handshakeSent) return;
            _handshakeSent = true;
            PostToPage(HardwareBridge.ThemeEvt(_theme));
            PostToPage(HardwareBridge.VersionEvt());
            LogInfo("已发送握手事件 theme.apply / app.version");

            // 启动只加载状态。旧守护清理由用户在动态节能页明确触发。
        }

        private int _sampling;
        private readonly object _scanGate=new object();
        private volatile bool _started;
        private volatile bool _refreshNeeded;
        private void RefreshDevices(string key,bool initial)
        {
            lock(_scanGate) {
                Devices.Refresh(key);
                foreach(string evt in HardwareBridge.AllInitialEvents(initial)) PostToPage(evt);
                _started=true;
            }
        }

        private void StartSensorTimer()
        {
            if (_sensorTimer == null)
            {
                _sensorTimer = new DispatcherTimer();
                _sensorTimer.Interval = TimeSpan.FromMilliseconds(1500);
                _sensorTimer.Tick += delegate
                {
                    if (_moving || !_started || System.Threading.Interlocked.Exchange(ref _sampling,1)!=0) return;
                    if(WindowState!=WindowState.Minimized) BoardTemperatures.Poll(PostToPage);
                    Task.Run(delegate {
                        try {
                            if(_refreshNeeded) { _refreshNeeded=false; RefreshDevices(null,false); }
                            else lock(_scanGate) { PostToPage(HardwareBridge.SensorsTickEvt()); }
                        } catch (Exception ex) { _refreshNeeded=true; LogCrash("硬件采集失败",ex); }
                        finally { System.Threading.Interlocked.Exchange(ref _sampling,0); }
                    });
                };
            }
            _sensorTimer.Start();
        }

        private void PostToPage(string json)
        {
            if (_closed || Dispatcher.HasShutdownStarted || string.IsNullOrEmpty(json)) return;
            try
            {
                if (Dispatcher.CheckAccess()) DoPost(json);
                else Dispatcher.BeginInvoke(new Action(delegate { DoPost(json); }));
            }
            catch (Exception ex)
            {
                LogCrash("推送数据失败", ex);
            }
        }

        private void DoPost(string json)
        {
            if(_closed) return;
            try
            {
                if (_webView != null && _webView.CoreWebView2 != null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
        }

        // ---------- 消息桥接 ----------

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            // 提到 try 外层：兜底 catch 里也要能拿到 id/action 才能回执，
            // 否则一条消息处理炸了，前端那个按钮就永久 disabled + is-loading。
            string id = null;
            string action = null;
            try
            {
                if (!string.Equals(e.Source, StartUrl, StringComparison.OrdinalIgnoreCase)) return;

                string json = e.WebMessageAsJson;
                if (string.IsNullOrEmpty(json)) return;

                var command=new JavaScriptSerializer {MaxJsonLength=65536,RecursionLimit=8}
                    .Deserialize<Dictionary<string,object>>(json);
                if(Field(command,"kind")!="cmd") return;
                action=Field(command,"action");
                id=Field(command,"id");
                if(!System.Text.RegularExpressions.Regex.IsMatch(id??"", @"^c-[0-9]{1,15}$") ||
                   !System.Text.RegularExpressions.Regex.IsMatch(action??"", @"^[a-zA-Z0-9.]{1,64}$")) return;
                object raw;
                var payload=command.TryGetValue("payload",out raw)?raw as Dictionary<string,object>:null;

                if(_updateRestarting ||
                   (action=="update.apply" && (System.Threading.Volatile.Read(ref _lockPcie)!=0 ||
                                              System.Threading.Volatile.Read(ref _lockDlss)!=0)) ||
                   ((GroupOf(action)==1 || GroupOf(action)==2) && _lockUpdateOwner=="update.apply")) {
                    ReplyFail(id,action,"BUSY","请等待系统操作或软件更新完成。");return;
                }
                if ((action=="update.download" || action=="update.apply") &&
                    !ReleaseFeed.Matches(Field(payload,"version"),Field(payload,"sha256"))) {
                    ReplyFail(id,action,"VALIDATION_FAILED","版本信息已变化，请重新检查更新。");return;
                }
                if (StudioInfo.Preview && !PreviewAction(action)) {
                    ReplyFail(id,action,"FEATURE_DISABLED","预览版只提供界面与监控，不执行系统写入或启动外部工具。");
                    return;
                }
                if (action == "about.open")
                {
                    StudioInfo.Open(Field(payload, "key"));
                }
                else if (action == "about.load")
                {
                    if (System.Threading.Interlocked.Exchange(ref _aboutBusy,1) != 0) { ReplyOk(id,action); return; }
                    string rid = id;
                    Task.Run(delegate {
                        try {
                            PostToPage(StudioInfo.About());
                            PostToPage(StudioInfo.Refresh());
                            ReplyOk(rid,action);
                        } catch (Exception ex) { ReplyFail(rid,action,"NETWORK",ex.Message); }
                        finally { System.Threading.Interlocked.Exchange(ref _aboutBusy,0); }
                    });
                    return;
                }
                else if (action == "window.min")
                {
                    WindowState = WindowState.Minimized;
                }
                else if (action == "window.max")
                {
                    WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
                }
                else if (action == "window.close")
                {
                    Close();
                }
                else if (action == "device.refresh" || action == "app.init" || action == "device.select")
                {
                    string rid=id,key=action=="device.select"?Field(payload,"deviceKey"):null;
                    Task.Run(delegate {
                        try { RefreshDevices(key,action=="app.init"); ReplyOk(rid,action); }
                        catch (Exception ex) { LogCrash("设备枚举失败",ex); ReplyFail(rid,action,"INTERNAL",ex.Message); }
                    });
                    return;
                }
                else if (action == "app.ready")
                {
                    if(!StudioInfo.Preview && _started) UpdateInstaller.ConfirmStartup();
                }
                else if (action == "spoof.apply" || action == "spoof.restore")
                {
                    string rid=id,key=Field(payload,"deviceKey");
                    string target=action=="spoof.apply"?Field(payload,"targetName"):null;
                    if (String.IsNullOrEmpty(key) || (action=="spoof.apply" && String.IsNullOrWhiteSpace(target))) {
                        ReplyFail(id,action,"VALIDATION_FAILED","请选择目标显卡和型号");return;
                    }
                    if (!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action)); return; }
                    Task.Run(delegate {
                        try {
                            lock(_scanGate) { Devices.Rename(key,target,LogPower); RefreshDevices(null,false); }
                            ReplyDataJson(rid,action,StudioInfo.Json(new {message="显示名已回读确认"}));
                        } catch(Exception ex) { ReplyFail(rid,action,"DRIVER_REJECT",ex.Message); }
                    });
                    return;
                }
                else if (action == "theme.set")
                {
                    string t = Field(payload, "theme");
                    _theme = (t == "dark") ? "dark" : "light";
                    AppSettings.Load();
                    AppSettings.SetTheme(_theme);
                }
                else if (action == "power.setPreset")
                {
                    // 6.2.1：动态节能已暂停（多位用户反馈开启后风扇不转），
                    // 后端硬拦，避免旧界面、脚本或残留页面把限制重新写回驱动。
                    ReplyFail(id, action, "FEATURE_DISABLED",
                        "动态节能已暂停：本版本不接受新的节能设置");
                    return;
                }
                else if (action == "power.enable")
                {
                    // 同上：连守护进程都不再启动，直接拒绝
                    ReplyFail(id, action, "FEATURE_DISABLED",
                        "动态节能已暂停：本版本不再安装或启动省电守护");
                    return;
                }
                else if (action == "power.disable")
                {
                    if(!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action)); return; }
                    string rid=id;
                    Task.Run(delegate {
                        try {
                            PowerPresets.StopAll(LogPower);
                            PostToPage(HardwareBridge.PowerStateEvt());
                            ReplyDataJson(rid,action,StudioInfo.Json(new {message="旧守护已关闭，若仍有限频请重启系统"}));
                        } catch(Exception ex) { ReplyFail(rid,action,"INTERNAL",ex.Message); }
                    });
                    return;
                }
                else if (action == "logs.query")
                {
                    int limit = NumberField(payload, "limit");
                    int offset = NumberField(payload, "offset");
                    string level = Field(payload, "level");
                    if (limit <= 0) limit = 200;
                    if (offset < 0) offset = 0;
                    string rid = id;

                    // 必须离开 UI 线程：ReadLogTail 会整文件读入内存，
                    // 日志到几十万行时同步执行会把界面冻住，并且触发前端 15 秒超时，
                    // 超时后的迟到回执还会把同一批日志再追加一遍。
                    Task.Run(new Action(delegate
                    {
                        try
                        {
                            // 读尾部 offset+limit 行，再切出这一页——
                            // 原来完全忽略 offset，「加载更多」只是把最近 N 行重复插一遍。
                            System.Collections.Generic.List<string[]> tail =
                                Diagnostics.ReadLogTail(offset + limit, level);
                            int total = tail.Count;
                            int end = Math.Max(0, total - offset);
                            int start = Math.Max(0, end - limit);

                            StringBuilder sb = new StringBuilder(8192);
                            sb.Append("{\"offset\":").Append(offset)
                              .Append(",\"total\":").Append(total)
                              .Append(",\"items\":[");
                            for (int i = start; i < end; i++)
                            {
                                if (i > start) sb.Append(',');
                                sb.Append("{\"at\":").Append(HardwareBridge.Quote(tail[i][0]))
                                  .Append(",\"level\":").Append(HardwareBridge.Quote(tail[i][1]))
                                  .Append(",\"text\":").Append(HardwareBridge.Quote(tail[i][2])).Append('}');
                            }
                            sb.Append("]}");
                            // 记一行「本轮取的是哪一段」，用来证明 offset 真的生效：
                            // 只看界面行数会被前端去重骗过，只有这个区间能说明取到了更早的记录。
                            LogInfo("[日志] offset=" + offset + " limit=" + limit +
                                    " → 取第 " + start + "~" + (end - 1) + " 行 / 共 " + total + " 行" +
                                    (offset > 0 && start == 0 ? "（已到最早）" : ""));
                            ReplyDataJson(rid, action, sb.ToString());
                        }
                        catch (Exception ex)
                        {
                            LogCrash("读取日志失败", ex);
                            ReplyFail(rid, action, "INTERNAL", "读取日志失败：" + ex.Message);
                        }
                    }));
                    return;
                }
                else if (action == "logs.copy")
                {
                    string text = Diagnostics.ReadLogText();
                    if (string.IsNullOrEmpty(text))
                    {
                        ReplyFail(id, action, "INTERNAL", "没有可复制的日志内容");
                        return;
                    }
                    string rid = id;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        try
                        {
                            System.Windows.Forms.Clipboard.SetText(text);
                            LogInfo("日志已复制到剪贴板（" + text.Length + " 字符）");
                            ReplyOk(rid, action);
                        }
                        catch (Exception ex)
                        {
                            ReplyFail(rid, action, "INTERNAL", "复制失败：" + ex.Message);
                        }
                    }));
                    return;
                }
                else if (action == "logs.export")
                {
                    // SaveFileDialog 是 WinForms 控件，必须在 STA 的 UI 线程上开。
                    // 原来放在 Task.Run（线程池 MTA）里 → ThreadStateException 被
                    // ShowSaveDialog 的 catch 吞掉 → 返回 null → 永远报「已取消导出」，
                    // 导出功能 100% 失效，还伪装成用户主动取消。
                    string target = ShowSaveDialog("hx-studio-log.txt");
                    if (string.IsNullOrEmpty(target))
                    {
                        ReplyFail(id, action, "CANCELLED", "已取消导出");
                        return;
                    }
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        string okPath = Diagnostics.ExportLog(target);
                        if (string.IsNullOrEmpty(okPath))
                        {
                            ReplyFail(rid, action, "INTERNAL", "导出失败，请检查目标路径权限");
                            return;
                        }
                        // 带上 message，前端才会 toast 出「已导出到 X」；
                        // 原来只回 path，用户点完没有任何反馈。
                        ReplyDataJson(rid, action,
                            "{\"path\":" + HardwareBridge.Quote(okPath) +
                            ",\"message\":" + HardwareBridge.Quote("日志已导出：" + okPath) + "}");
                    }));
                    return;
                }
                else if (action == "logs.clear")
                {
                    if (!Diagnostics.ClearLog())
                    {
                        ReplyFail(id, action, "INTERNAL", "清空日志失败，文件可能被占用");
                        return;
                    }
                    LogInfo("日志已清空");
                }
                else if (action == "snapshot.create")
                {
                    string label = Field(payload, "label");
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        string sid = Diagnostics.CreateSnapshot(label);
                        if (string.IsNullOrEmpty(sid))
                        {
                            ReplyFail(rid, action, "INTERNAL", "创建快照失败，请检查 ProgramData 写入权限");
                            return;
                        }
                        LogInfo("已创建系统快照: " + sid);
                        PostToPage(HardwareBridge.SnapshotsEvt());
                        ReplyDataJson(rid, action, "{\"snapshotId\":" + HardwareBridge.Quote(sid) + "}");
                    }));
                    return;
                }
                else if (action == "snapshot.delete")
                {
                    string snapId = Field(payload, "snapshotId");
                    if (!Diagnostics.DeleteSnapshot(snapId))
                    {
                        ReplyFail(id, action, "FILE_LOCKED", "快照不存在或无法删除");
                        return;
                    }
                    LogInfo("已删除系统快照: " + snapId);
                    PostToPage(HardwareBridge.SnapshotsEvt());
                }
                else if (action == "snapshot.restore")
                {
                    if (!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action)); return; }
                    string snapId = Field(payload, "snapshotId");
                    if (string.IsNullOrEmpty(snapId))
                    {
                        ReplyFail(id, action, "VALIDATION_FAILED", "缺少 snapshotId");
                        return;
                    }
                    string rid = id;
                    LogInfo("回滚快照: " + snapId);
                    // 要写 HKLM 驱动类键并逐项回读，不能占 UI 线程
                    Task.Run(new Action(delegate
                    {
                        Diagnostics.SnapshotRestoreResult r = null;
                        try { r = Diagnostics.RestoreSnapshot(snapId, LogPower); }
                        catch (Exception ex) { LogCrash("回滚快照失败", ex); }

                        if (r == null || !r.Ok)
                        {
                            string why = r == null ? "回滚未返回结果" : (r.Message ?? "未知原因");
                            LogInfo("回滚快照失败: " + why);
                            ReplyFail(rid, action, r == null ? "INTERNAL" : (r.Code ?? "INTERNAL"), why);
                            return;
                        }

                        LogInfo(r.Message);
                        Devices.Refresh(null);
                        // 驱动类描述变了：型号名/显卡列表必须重推，否则界面还显示旧名字
                        PostToPage(HardwareBridge.SpoofStateEvt());
                        PostToPage(HardwareBridge.DeviceSnapshotEvt());
                        PostToPage(HardwareBridge.GpuListEvt());
                        ReplyDataJson(rid, action, "{\"message\":" + HardwareBridge.Quote(r.Message) + "}");
                    }));
                    return;
                }
                else if (action == "settings.save")
                {
                    if (!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action));return; }
                    string source=Field(payload,"updateSource");
                    if(!ReleaseFeed.IsSource(source)) { ReplyFail(id,action,"VALIDATION_FAILED","请选择有效的下载平台");return; }
                    string old=AppSettings.UpdateSource;
                    AppSettings.UpdateSource=source;
                    if(!AppSettings.Save()) { AppSettings.UpdateSource=old;ReplyFail(id,action,"INTERNAL",AppSettings.LastError);return; }
                    PostToPage(HardwareBridge.SettingsStateEvt());
                    ReplyDataJson(id,action,StudioInfo.Json(new {message="已保存下载平台"})); return;
                }
                else if (action == "update.cancel")
                {
                    UpdateInstaller.Cancel();
                }
                else if (action == "update.check")
                {
                    if (!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action));return; }
                    string rid=id;
                    Task.Run(delegate {
                        try { ReleaseFeed.Check(LogPower); PostToPage(ReleaseFeed.State()); ReplyOk(rid,action); }
                        catch(Exception ex) {
                            PostToPage(ReleaseFeed.State());
                            LogInfo("检查更新失败："+ex.Message);
                            ReplyFail(rid,action,ex is InvalidDataException || ex is FormatException ||
                                ex is ArgumentException ? "VALIDATION_FAILED":"NETWORK",ex.Message);
                        }
                    });
                    return;
                }
                else if (action == "update.download")
                {
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    string rid = id;
                    UpdateInstaller.PrepareDownload();
                    LogInfo("开始下载更新包…");
                    // 安装包动辄上百 MB，下载绝不能占 UI 线程——历史事故里同步执行直接闪退
                    Task.Run(new Action(delegate
                    {
                        UpdateInstaller.UpdateResult r = null;
                        try
                        {
                            r = UpdateInstaller.Download(LogPower, delegate (int pct, long read, long total)
                            {
                                // 进度按 prg 推给页面：percent=-1 表示无 Content-Length，显示不确定进度
                                string detail = total > 0
                                    ? (read / 1048576) + "/" + (total / 1048576) + " MB"
                                    : (read / 1048576) + " MB";
                                PostToPage("{\"kind\":\"prg\",\"id\":\"" + (rid == null ? "" : rid) +
                                           "\",\"action\":\"update.download\",\"payload\":{\"percent\":" + pct +
                                           ",\"readBytes\":" + read + ",\"totalBytes\":" + total +
                                           ",\"stage\":\"正在下载更新包\",\"detail\":" +
                                           HardwareBridge.Quote(detail) + "}}");
                            });
                        }
                        catch (Exception ex)
                        {
                            LogCrash("下载更新包异常", ex);
                            ReplyFail(rid, action, "INTERNAL", "下载更新包异常：" + ex.Message);
                            return;
                        }

                        if (r == null || !r.Ok)
                        {
                            PostToPage(ReleaseFeed.State());
                            LogInfo("更新包下载失败: " + (r == null ? "未返回结果" : r.Message));
                            ReplyFail(rid, action, r == null ? "INTERNAL" : r.Code,
                                      r == null ? "下载更新包未返回结果" : r.Message);
                            return;
                        }

                        PostToPage(ReleaseFeed.State());
                        ReplyDataJson(rid, action, "{\"version\":" + HardwareBridge.Quote(r.Version) +
                                      ",\"package\":" + HardwareBridge.Quote(r.PackagePath) +
                                      ",\"sha256\":" + HardwareBridge.Quote(r.Sha256) + "}");
                        LogInfo("更新包就绪: " + r.PackagePath);
                    }));
                    return;
                }
                else if (action == "update.apply")
                {
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    string rid = id;
                    LogInfo("准备应用更新…");
                    // 备份 exe、写脚本、起 cmd 都不能占 UI 线程
                    Task.Run(new Action(delegate
                    {
                        UpdateInstaller.UpdateResult r = null;
                        try { r = UpdateInstaller.Apply(LogPower); }
                        catch (Exception ex)
                        {
                            LogCrash("应用更新异常", ex);
                            ReplyFail(rid, action, "INTERNAL", "应用更新异常：" + ex.Message);
                            return;
                        }

                        if (r == null || !r.Ok)
                        {
                            PostToPage(ReleaseFeed.State());
                            LogInfo("应用更新失败: " + (r == null ? "未返回结果" : r.Message));
                            ReplyFail(rid, action, r == null ? "INTERNAL" : r.Code,
                                      r == null ? "应用更新未返回结果" : r.Message);
                            return;
                        }

                        _updateRestarting=true;
                        ReplyDataJson(rid, action, "{\"restarting\":true,\"version\":" +
                                      HardwareBridge.Quote(r.Version) + "}");
                        // 回执要先让前端把 loading 放掉再退出；
                        // 立刻 Shutdown 会把这条消息掐死在 WebView2 的发送队列里。
                        try { System.Threading.Thread.Sleep(800); } catch { }
                        try
                        {
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                try { Application.Current.Shutdown(); }
                                catch (Exception ex) { LogCrash("退出主程序失败", ex); }
                            }));
                        }
                        catch (Exception ex) { LogCrash("调度退出失败", ex); }
                    }));
                    return;
                }
                else if (action == "unlock.gen3" || action == "unlock.bench40")
                {
                    bool train=action=="unlock.gen3";
                    string key=Field(payload,"deviceKey");
                    if(Field(payload,"cardType")!="40HX" || Field(payload,"intent")!=(train?"request-gen3":"cuda-check") ||
                       !System.Text.RegularExpressions.Regex.IsMatch(key??"","^[A-F0-9]{64}$") ||
                       !StudioInfo.FirmwareAvailable("40HX")) {
                        ReplyFail(id,action,"VALIDATION_FAILED","请重新核对 40HX 设备。");return;
                    }
                    if(!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action));return; }
                    string rid=id;
                    Task.Run(delegate {
                        try {
                            LogInfo(train?"40HX 正在向驱动请求 PCIe Gen3":"40HX 正在执行 CUDA 算力与链路测试");
                            object result=FortyTools.Run(train,key);
                            ReplyDataJson(rid,action,StudioInfo.Json(result));
                        } catch(Exception ex) {
                            LogInfo("40HX 操作未完成 "+ex.Message);
                            ReplyFail(rid,action,"VALIDATION_FAILED",ex.Message);
                        }
                    });
                    return;
                }
                else if (action == "unlock.install40" || action == "unlock.remove40")
                {
                    bool remove=action=="unlock.remove40";
                    string key=Field(payload,"deviceKey");
                    if (!TryEnterGroup(action,id)) { ReplyFail(id,action,"BUSY",BusyMessage(action));return; }
                    if(!StudioInfo.FirmwareAvailable("40HX") || Field(payload,"cardType")!="40HX" ||
                       Field(payload,"intent")!=(remove?"remove-owned":"next-boot") ||
                       (!remove && !System.Text.RegularExpressions.Regex.IsMatch(key??"","^[A-F0-9]{64}$"))) {
                        ReplyFail(id,action,"VALIDATION_FAILED","请重新检查 40HX 固件与操作。");return;
                    }
                    string rid=id;
                    Task.Run(delegate {
                        try {
                            LogInfo(remove?"正在撤销本工具的 40HX 单次引导…":"正在核对 CMP 40HX 和单次启动环境…");
                            string message=FortyWindows.Change(remove,key,Field(payload,"bootKey"));
                            LogInfo(message);
                            NativeCore.InvalidateBootRecord();
                            ReplyDataJson(rid,action,StudioInfo.Json(new {message=message}));
                        } catch(Exception ex) {
                            LogCrash("40HX 单次引导未完成",ex);
                            ReplyFail(rid,action,"VALIDATION_FAILED",ex.Message);
                        }
                    });
                    return;
                }
                else if (action == "unlock.install")
                {
                    if(!StudioInfo.FirmwareAvailable("90HX")) {
                        ReplyFail(id,action,"FEATURE_DISABLED","90HX 固件来源待核验，本次未修改引导。");
                        return;
                    }
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    string chGuard = Field(payload, "channel");
                    if ((chGuard != "A" && chGuard != "B") || Field(payload, "cardType") != "90HX")
                    {
                        ReplyFail(id, action, "NOT_SUPPORTED",
                                  "只接受 90HX 的 A / B 通道");
                        return;
                    }
                    NativeCore.BcdReadAllowed = true;
                    // channel: A=UEFI 直启(Mode1) / B=UEFI Shell 链启(Mode2)
                    bool useMode2 = chGuard=="B";
                    LogInfo("安装解锁载荷: " + (useMode2 ? "Mode2 UEFI Shell" : "Mode1 UEFI 直启"));
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        bool ok;
                        try
                        {
                            NativeCore.InvalidateBootRecord();
                            var status=SystemDetector.DetectAll();
                            if(!NativeCore.BootRecordKnown || !status.FirmwareKnown || !status.IsUefi ||
                               !status.SecureBootKnown || status.SecureBootEnabled ||
                               status.PcieMode==NativeCore.PcieUnlockMode.DirtyState) {
                                ReplyFail(rid,action,"VALIDATION_FAILED","当前引导环境未通过核对，未写入。"); return;
                            }
                            if (!Devices.OneModel("CMP 90HX")) {
                                ReplyFail(rid, action, "VALIDATION_FAILED", "未检测到唯一在场的 CMP 90HX，操作已终止"); return;
                            }
                            FortyWindows.Guard90();
                            ok = useMode2
                                ? NativeCore.InstallPcieMode2Async(LogPower).Result
                                : NativeCore.InstallPcieMode1Async(LogPower).Result;
                        }
                        catch (Exception ex) { LogCrash("安装解锁载荷失败", ex); ok = false; }
                        NativeCore.InvalidateBootRecord();
                        // 只在成功时记账。
                        // 失败时写 0 是错的：失败可能发生在预清理就中止（此时机器仍处于
                        // 已解锁状态），写 0 会把「已解锁」翻成「未解锁」，比不写更糟。
                        // 开机路径会用 BCD 回读自我校正，不写也能恢复正确值。
                        if (ok) { try { NativeCore.MarkPcieUnlocked(true); } catch { } }

                        PostToPage(HardwareBridge.UnlockStateEvt());
                        PostToPage(HardwareBridge.GpuListEvt());   // PCIe 标志变了，列表要跟着刷新
                        if (ok)
                        {
                            // 带 message：这项操作的关键是「冷启动才生效」，
                            // 普通「操作完成」的绿字不够，用户会直接重启（热重启不生效）。
                            ReplyDataJson(rid, action,
                                "{\"message\":" + HardwareBridge.Quote(
                                    "载荷已写入。请完全关机（断电 10 秒以上）再开机生效，热重启不生效。") + "}");
                        }
                        // 原来用 NEED_REBOOT，而前端码表里它的标签是
                        // 「操作已提交，需重启系统生效」——成功语气，与「安装未完成」矛盾。
                        else ReplyFail(rid, action, "INTERNAL", "载荷安装未完成，详见日志");
                    }));
                    return;
                }
                else if (action == "unlock.rollback")
                {
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    if(Field(payload,"cardType")!="90HX") {
                        ReplyFail(id,action,"NOT_SUPPORTED","该恢复入口仅适用于 90HX。");return;
                    }
                    if(!NativeCore.BcdReadAllowed || !NativeCore.BootRecordKnown) {
                        ReplyFail(id,action,"VALIDATION_FAILED","请先检测并确认本机引导记录。");return;
                    }
                    LogInfo("回滚引导与解锁载荷…");
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        bool ok = false;
                        try {
                            NativeCore.InvalidateBootRecord();
                            string detail;
                            var mode=NativeCore.DetectCurrentPcieUnlockMode(out detail);
                            if(!NativeCore.BootRecordKnown || mode==NativeCore.PcieUnlockMode.None) {
                                ReplyFail(rid,action,"VALIDATION_FAILED","当前没有可核对的引导记录，已停止恢复。");return;
                            }
                            FortyWindows.Guard90();
                            ok=NativeCore.CleanAllPcieUnlocks(LogPower);
                            NativeCore.InvalidateBootRecord();
                        }
                        catch (Exception ex) { LogCrash("回滚失败", ex); }
                        // 还原成功后清除状态：开机不读 BCD 也能显示「未解锁」
                        // 同样只在成功时写：回滚失败时机器可能仍是解锁状态，
                        // 写 0 会造成「显示未解锁、实际仍解锁」的反向误导。
                        if (ok) { try { NativeCore.MarkPcieUnlocked(false); } catch { } }

                        PostToPage(HardwareBridge.UnlockStateEvt());
                        PostToPage(HardwareBridge.GpuListEvt());   // PCIe 标志变了，列表要跟着刷新
                        if (ok) ReplyOk(rid, action);
                        else ReplyFail(rid, action, "INTERNAL", "回滚未完成，详见日志");
                    }));
                    return;
                }
                else if (action == "factory.reset")
                {
                    // 与改名和快照还原串行，避免同时写同一显卡。
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    // confirmText 由前端二次确认弹窗填写，必须是完整大写 RESET
                    string confirm = Field(payload, "confirmText");
                    if (!string.Equals(confirm, "RESET", StringComparison.Ordinal))
                    {
                        ReplyFail(id, action, "VALIDATION_FAILED", "需要输入大写 RESET 确认");
                        return;
                    }

                    LogInfo("===== 开始恢复出厂设置 =====");
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        ResetReport rep = new ResetReport();

                        // ---- 步骤 1：还原显卡型号名 ----
                        LogInfo("[恢复出厂 1/2] 还原显卡型号名…");
                        try
                        {
                            Devices.Refresh(null);
                            foreach(Device d in Devices.All) if(d.Supported && d.Renamed) Devices.Rename(d.Key,null,LogPower);
                            rep.Pass("已核对在场 CMP 设备显示名");
                        }
                        catch (Exception ex)
                        {
                            LogCrash("恢复出厂-还原显卡型号失败", ex);
                            rep.Fail("步骤1 显卡型号: " + ex.Message);
                        }

                        // 常规重置不修改系统引导，不移除引导备份或恢复标记。
                        // ---- 步骤 2：删除省电计划任务 ----
                        LogInfo("[恢复出厂 2/2] 移除省电计划任务…");
                        try
                        {
                            if (!NativeCore.IsPowerSaverTaskInstalled())
                            {
                                rep.Pass("步骤2 省电计划任务: 本来就没安装，跳过");
                            }
                            else
                            {
                                NativeCore.UninstallPowerSaverTask(LogPower);
                                // 该方法的 schtasks 兜底分支无论成败都 return true，
                                // 必须重新查询确认，不能信返回值。
                                if (NativeCore.IsPowerSaverTaskInstalled())
                                    rep.Fail("步骤2 省电计划任务: 删除后仍能查询到该任务");
                                else
                                    rep.Pass("步骤2 省电计划任务已移除");
                            }
                        }
                        catch (Exception ex)
                        {
                            LogCrash("恢复出厂-移除省电任务失败", ex);
                            rep.Fail("步骤2 省电计划任务: " + ex.Message);
                        }

                        // 回读型号与任务状态。
                        PostToPage(HardwareBridge.SpoofStateEvt());
                        PostToPage(HardwareBridge.DeviceSnapshotEvt());
                        PostToPage(HardwareBridge.GpuListEvt());
                        PostToPage(HardwareBridge.UnlockStateEvt());
                        PostToPage(HardwareBridge.PowerStateEvt());

                        string summary = rep.Summary();
                        if (rep.Failed.Count == 0)
                        {
                            LogInfo(summary);
                            ReplyDataJson(rid, action,
                                "{\"ok\":true,\"successCount\":" + rep.Ok.Count +
                                ",\"failedCount\":0,\"message\":" + HardwareBridge.Quote(summary) + "}");
                        }
                        else
                        {
                            // 还有步骤失败时绝不能回「重置成功」——
                            // 用户会以为机器已经回到出厂状态，实际没有。
                            LogInfo(summary);
                            ReplyFail(rid, action, "INTERNAL", summary);
                        }
                    }));
                    return;
                }
                else if (action == "dlss.checkUpdate" || action == "dlss.deploy" || action == "dlss.preflight")
                {
                    ReplyFail(id, action, "NOT_SUPPORTED", "DLSS 5 / 帧生成已暂停，仅支持移除旧版部署");
                    return;
                }
                else if (action == "dlss.remove")
                {
                    if (!TryEnterGroup(action, id))
                    {
                        ReplyFail(id, action, "BUSY", BusyMessage(action));
                        return;
                    }
                    string gd = Field(payload, "gameDir");
                    if (string.IsNullOrEmpty(gd))
                    {
                        ReplyFail(id, action, "CHECKSUM_MISMATCH", "请先选择游戏目录");
                        return;
                    }
                    LogInfo("移除补丁 → " + gd);
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        bool ok = false;
                        try { ok = NativeCore.RemoveDlssG(gd, LogPower); }
                        catch (Exception ex) { LogCrash("移除帧生成失败", ex); }

                        PostToPage(HardwareBridge.DlssStateEvt());
                        if (ok) ReplyOk(rid, action);
                        else ReplyFail(rid, action, "VALIDATION_FAILED", "未完成移除，请检查旧版部署记录和文件占用情况。详见日志。");
                    }));
                    return;
                }
                else if (action == "unlock.selectCard")
                {
                    // 只是切换界面上的显卡卡片，属于前端选择态；
                    // 但命令仍要应答，否则会掉进「尚未接入新版界面」兜底。
                    string cardSel = Field(payload, "card");
                    LogInfo("选择显卡: " + (string.IsNullOrEmpty(cardSel) ? "90HX" : cardSel));
                    PostToPage(HardwareBridge.UnlockStateEvt());
                    // 必须回执：页面的 sendCmd 收到同 id 的 res 才会解除按钮的
                    // disabled + is-loading 状态，否则整个界面会永远卡在等待。
                    ReplyOk(id, action);
                    return;
                }
                else if (action == "unlock.export40")
                {
                    if(StudioInfo.Preview || StudioInfo.Export40Version==null) {
                        ReplyFail(id,action,"FEATURE_DISABLED","当前没有通过校验的 40HX 固件。"); return;
                    }
                    var save=new Microsoft.Win32.SaveFileDialog {
                        Title="导出 40HX 独立固件与校验信息", DefaultExt=".zip", Filter="ZIP 压缩文件|*.zip",
                        AddExtension=true, OverwritePrompt=false, FileName="CMP40HX-v"+StudioInfo.Export40Version+".zip"
                    };
                    if(save.ShowDialog(this)!=true) { ReplyFail(id,action,"CANCELLED","已取消导出"); return; }
                    if(!String.Equals(Path.GetExtension(save.FileName),".zip",StringComparison.OrdinalIgnoreCase)) {
                        ReplyFail(id,action,"INVALID_ARGUMENT","请选择 ZIP 文件。"); return;
                    }
                    if(File.Exists(save.FileName)) { ReplyFail(id,action,"INVALID_ARGUMENT","文件已存在，请另选文件名。"); return; }
                    var data=StudioInfo.Create40Archive();
                    using(var output=new FileStream(save.FileName,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                        output.Write(data,0,data.Length);
                    ReplyDataJson(id,action,StudioInfo.Json(new {message="已导出 40HX 固件和校验文件，未修改系统引导。"}));
                    return;
                }
                else if (action == "unlock.query40")
                {
                    string rid=id;
                    Task.Run(delegate {
                        try {
                            ReplyDataJson(rid,action,StudioInfo.Json(FortyWindows.Inspect()));
                        } catch(Exception ex) { ReplyFail(rid,action,"INTERNAL",ex.Message); }
                    });
                    return;
                }
                else if (action == "dual.scanGames")
                {
                    string drive = Field(payload, "drive");
                    string scope = string.IsNullOrEmpty(drive) ? "全部磁盘 + Steam/Epic" : drive;
                    LogInfo("扫描游戏: " + scope);
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        System.Collections.Generic.List<GameScanner.GameEntry> games = null;
                        string scanErr = null;
                        try { games = GameScanner.Scan(drive); }
                        catch (Exception ex)
                        {
                            scanErr = ex.Message;
                            LogCrash("扫描游戏目录失败", ex);
                        }

                        // 扫描抛异常时绝不能回「扫描完成：0 个」——
                        // 用户会以为机器上真的没装游戏，而实际是盘掉线/权限不足。
                        if (games == null)
                        {
                            // 失败路径不推 DualStateEvt：它会去枚举注册表「图形首选项」，
                            // 而这次扫描根本没成功，刷新状态纯属浪费。
                            ReplyFail(rid, action, "INTERNAL",
                                      "扫描失败：" + (scanErr ?? "未知原因") + "（请检查磁盘是否在线、是否有读取权限）");
                            return;
                        }

                        for (int i = 0; i < games.Count && i < 60; i++)
                            LogInfo("  发现 " + games[i].Source + " 游戏: " + games[i].Name + " → " + games[i].Path);

                        LogInfo("扫描完成: " + games.Count + " 个");
                        PostToPage(HardwareBridge.DualStateEvt());
                        string scanMsg = games.Count > 0
                            ? "扫描完成：发现 " + games.Count + " 个游戏（绑定功能尚未接入）"
                            : "扫描完成：未发现游戏（可能未安装，或安装路径不在扫描范围内）";
                        ReplyDataJson(rid, action, "{\"count\":" + games.Count +
                                ",\"message\":" + HardwareBridge.Quote(scanMsg) + "}");
                    }));
                    return;
                }
                else if (action == "dual.bind" || action == "dual.unbind")
                {
                    bool isBind = (action == "dual.bind");
                    // 前端用 postMessage(object)，WebMessageAsJson 给出的是原始 JSON 文本：
                    // Windows 路径里的 \ 在文本里是 \\，不还原就会把双反斜杠当成路径本体
                    // 写进注册表值名（界面回显也会变成双斜杠）。
                    string exePath = Field(payload, "exePath");
                    if (string.IsNullOrEmpty(exePath) || exePath.Trim().Length == 0)
                    {
                        ReplyFail(id, action, "VALIDATION_FAILED",
                                  isBind ? "请提供要绑定的程序路径（exePath）" : "请提供要解绑的程序路径（exePath）");
                        return;
                    }
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        NativeCore.GpuBindingResult r = null;
                        try
                        {
                            r = isBind
                                ? NativeCore.BindAppToHighPerformanceGpu(exePath, LogPower)
                                : NativeCore.UnbindAppFromGpuPreference(exePath, LogPower);
                        }
                        catch (Exception ex) { LogCrash(isBind ? "绑定高性能 GPU 失败" : "解除 GPU 绑定失败", ex); }

                        if (r == null || !r.Ok)
                        {
                            string why = r == null ? "未返回结果" : (r.Error ?? "未知原因");
                            LogInfo((isBind ? "绑定" : "解绑") + "失败: " + why);
                            // 错误码由 NativeCore 给出：路径/文件问题 VALIDATION_FAILED，权限 NO_ADMIN，其余 INTERNAL
                            string code = (r != null && !string.IsNullOrEmpty(r.Code)) ? r.Code : "INTERNAL";
                            ReplyFail(rid, action, code, (isBind ? "绑定失败：" : "解绑失败：") + why);
                            return;
                        }

                        // 名单与计数必须同源：页面列表读的是 dual.state 里的 bindings，
                        // 只回 count 不推事件会出现「共 3 款」+「暂无绑定游戏」自相矛盾。
                        PostToPage(HardwareBridge.DualStateEvt());

                        string name = SafeFileName(exePath);
                        string msg;
                        if (isBind)
                        {
                            msg = (r.Existed ? "已更新 " : "已绑定 ") + name +
                                  " → 高性能 GPU（GpuPreference=2），当前共 " + r.Count + " 个绑定";
                        }
                        else if (r.Existed)
                        {
                            msg = "已解除 " + name + " 的绑定，当前共 " + r.Count + " 个绑定";
                        }
                        else
                        {
                            msg = name + " 本来就没有绑定高性能 GPU（当前共 " + r.Count + " 个绑定）";
                        }
                        if (r.OtherUserFailures > 0)
                            msg += "；另有 " + r.OtherUserFailures + " 个其它用户配置" +
                                   (isBind ? "未能写入" : "无法访问、未做处理") + "（不影响当前用户）";
                        LogInfo(msg);
                        ReplyDataJson(rid, action,
                            "{\"count\":" + r.Count + ",\"message\":" + HardwareBridge.Quote(msg) + "}");
                    }));
                    return;
                }
                else if (action == "overlay.unlock")
                {
                    LogInfo("解锁覆盖层…");
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        // 硬性前置：没有备份就不许打补丁。
                        // 之前就是备份名对不上还照样改，结果改完无法还原。
                        int backed = Diagnostics.BackupOverlayFiles(LogPower);
                        if (backed == 0 && !Diagnostics.HasOverlayBackup())
                        {
                            LogInfo("未找到可备份的覆盖层文件，已中止解锁");
                            ReplyFail(rid, action, "FILE_LOCKED", "找不到 NVIDIA App 前端文件，未做任何修改");
                            return;
                        }
                        bool ok = false;
                        try { ok = NativeCore.UnlockNvAppOverlayAsync(LogPower).Result; }
                        catch (Exception ex) { LogCrash("解锁覆盖层失败", ex); }

                        if (ok) ReplyOk(rid, action);
                        else ReplyFail(rid, action, "NOT_SUPPORTED", "覆盖层解锁失败，详见日志（可能未安装 NVIDIA App）");
                        PostToPage(HardwareBridge.OverlayStateEvt()); // overlay.state
                    }));
                    return;
                }
                else if (action == "overlay.restore")
                {
                    LogInfo("还原覆盖层…");
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        int mine = Diagnostics.RestoreOverlayFiles(LogPower);
                        if (mine > 0)
                        {
                            LogInfo("已从 .hxbak 还原 " + mine + " 个文件");
                            PostToPage(HardwareBridge.OverlayStateEvt());
                            ReplyOk(rid, action);
                            return;
                        }
                        LogInfo("没有 .hxbak 备份，走官方备份还原…");
                        bool ok = false;
                        try { ok = NativeCore.RestoreNvAppOverlayAsync(LogPower).Result; }
                        catch (Exception ex) { LogCrash("还原覆盖层失败", ex); }

                        if (ok) ReplyOk(rid, action);
                        else ReplyFail(rid, action, "FILE_LOCKED", "还原失败，NVIDIA App 可能正在运行");
                        PostToPage(HardwareBridge.OverlayStateEvt());
                    }));
                    return;
                }
                else if (action == "overlay.cleanCache")
                {
                    string rid = id;
                    Task.Run(new Action(delegate
                    {
                        long freed = 0;
                        int count = 0;
                        string detail = Diagnostics.CleanGpuCache(out freed, out count);
                        LogInfo("已清理 GPU 缓存: " + count + " 个文件 / " + (freed / 1024.0 / 1024.0).ToString("0.0") + " MB （" + detail + "）");
                        ReplyDataJson(rid, action, "{\"freedBytes\":" + freed + ",\"fileCount\":" + count +
                            ",\"message\":" + HardwareBridge.Quote(
                                "已清理 " + count + " 个文件，释放 " + (freed / 1048576.0).ToString("0.0") + " MB") + "}");
                    }));
                    return;
                }
                else if (action == "unlock.scan")
                {
                    // 用户显式重扫时才允许读 BCD（调用 bcdedit 会有控制台闪窗）
                    NativeCore.BcdReadAllowed = true;
                    NativeCore.InvalidateBootRecord();
                    LogInfo("重扫引导状态…");
                    Task.Run(new Action(delegate
                    {
                        try {
                            PostToPage(HardwareBridge.UnlockStateEvt());
                            ReplyOk(id, action);
                        } catch(Exception ex) { ReplyFail(id,action,"INTERNAL",ex.Message); }
                    }));
                    return;
                }
                else if (action == "app.diag")
                {
                    // 页面诊断：把页面侧真实状态原样写进日志，用于定位“界面看不到数据”
                    LogInfo("[DIAG] " + json);
                }
                else if (action == "dialog.browse")
                {
                    string kind = Field(payload, "kind");
                    string picked = ShowBrowseDialog(kind);
                    if (!string.IsNullOrEmpty(picked))
                    {
                        ReplyWithPath(id, action, picked);
                        return;
                    }
                    ReplyFail(id, action, "CANCELLED", "已取消选择");
                    return;
                }
                else
                {
                    // 关键：未接入的动作绝不假装成功。
                    // 否则用户看到「操作成功」，实际什么都没发生——比报错更危险。
                    ReplyFail(id, action, "NOT_SUPPORTED", "该功能尚未接入当前版本");
                    return;
                }

                // 必须回 res：页面 sendCmd 时会把触发按钮置 disabled + is-loading，
                // 只有收到同 id 的 res 才恢复。不回的话按钮点一次就永久卡死。
                ReplyOk(id, action);
            }
            catch (Exception ex)
            {
                LogCrash("处理网页消息失败", ex);
                // 兜底回执：宁可让用户看到一个明确的错误，也不要让按钮静默卡死。
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(action))
                {
                    try { ReplyFail(id, action, "INTERNAL", ex.Message); } catch { }
                }
            }
        }

        internal static bool PreviewAction(string action)
        {
            switch(action) {
                case "app.init": case "app.ready": case "app.diag": case "theme.set":
                case "window.min": case "window.max": case "window.close":
                case "unlock.query40": case "device.refresh": case "device.select": case "about.open": case "about.load":
                case "update.check": case "settings.save": case "logs.query": return true;
                default:return false;
            }
        }

        private static string Field(Dictionary<string,object> fields,string name)
        {
            object value;
            return fields!=null && fields.TryGetValue(name,out value)?value as string:null;
        }

        private static int NumberField(Dictionary<string,object> fields,string name)
        {
            object value;
            return fields!=null && fields.TryGetValue(name,out value) && value is int ? Math.Max(0,(int)value) : 0;
        }

        // 统一在本线程释放所属任务锁，回执的 UI 调度、已关闭检查均由 PostToPage 负责。
        private void ReplyOk(string id,string action)
        {
            ReplyDataJson(id,action,"null");
        }
        private void ReplyWithPath(string id,string action,string path)
        {
            ReplyDataJson(id,action,StudioInfo.Json(new {path=path}));
        }
        private void ReplyFail(string id,string action,string code,string message)
        {
            if (code!="BUSY") ExitGroup(action,id);
            PostToPage(StudioInfo.Json(new {kind="res",id=id,action=action,
                payload=new {ok=false,data=(object)null,error=new {code=code,message=message}}}));
        }
        private void ReplyDataJson(string id,string action,string dataJson)
        {
            ExitGroup(action,id);
            PostToPage("{\"kind\":\"res\",\"id\":"+HardwareBridge.Quote(id)+",\"action\":"+HardwareBridge.Quote(action)+
                ",\"payload\":{\"ok\":true,\"data\":"+(dataJson??"null")+"}}");
        }

        private static string failingText(int failed)
        {
            return failed == 0 ? "全部通过" : (failed + " 项未通过");
        }

        /// <summary>
        /// 出厂重置的逐步结果。成功/失败分开记，
        /// 最后统一拼成「成功 N 步 / 失败 M 步 + 明细」，
        /// 避免各步骤自己回一条半截消息、用户看不到全貌。
        /// </summary>
        private sealed class ResetReport
        {
            public readonly System.Collections.Generic.List<string> Ok =
                new System.Collections.Generic.List<string>();
            public readonly System.Collections.Generic.List<string> Failed =
                new System.Collections.Generic.List<string>();

            public void Pass(string detail) { Ok.Add(detail); }
            public void Fail(string detail) { Failed.Add(detail); }

            public string Summary()
            {
                StringBuilder sb = new StringBuilder(320);
                sb.Append("恢复出厂结果：成功 ").Append(Ok.Count)
                  .Append(" 步，失败 ").Append(Failed.Count).Append(" 步。");
                for (int i = 0; i < Ok.Count; i++)
                    sb.Append(" [成功] ").Append(Ok[i]).Append('；');
                for (int i = 0; i < Failed.Count; i++)
                    sb.Append(" [失败] ").Append(Failed[i]).Append('；');
                return sb.ToString().TrimEnd('；');
            }
        }

        /// <summary>取文件名用于提示；路径异常时退回原文，不让拼消息把整个操作搞挂。</summary>
        private static string SafeFileName(string path)
        {
            try { return Path.GetFileName(path); }
            catch { return path; }
        }

        private string ShowSaveDialog(string defaultName)
        {
            try
            {
                using (System.Windows.Forms.SaveFileDialog dlg = new System.Windows.Forms.SaveFileDialog())
                {
                    dlg.Title = "导出日志";
                    dlg.FileName = defaultName;
                    dlg.Filter = "文本文件 (*.txt)|*.txt|日志文件 (*.log)|*.log|所有文件 (*.*)|*.*";
                    if (dlg.ShowDialog(OwnerForm) != System.Windows.Forms.DialogResult.OK) return null;
                    return dlg.FileName;
                }
            }
            catch (Exception ex)
            {
                LogCrash("打开保存对话框失败", ex);
                return null;
            }
        }

        private static void LogPower(string message, bool isError)
        {
            LogInfo((isError ? "[WARN] " : "") + message);
        }

        /// <summary>
        /// 原生对话框的 owner 窗口。
        /// 不指定 owner 时对话框可能出现在主窗口之后，WPF 视觉上完全没变化，
        /// 用户会判定"卡死了"；指定后对话框始终挂在主窗口上方、任务栏归属正确。
        /// </summary>
        private System.Windows.Forms.IWin32Window OwnerForm
        {
            get
            {
                try
                {
                    IntPtr h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                    return h == IntPtr.Zero ? null : new Win32Owner(h);
                }
                catch { return null; }
            }
        }

        private sealed class Win32Owner : System.Windows.Forms.IWin32Window
        {
            private readonly IntPtr _h;
            public Win32Owner(IntPtr h) { _h = h; }
            public IntPtr Handle { get { return _h; } }
        }

        private string ShowBrowseDialog(string kind)
        {
            try
            {
                if (string.Equals(kind, "file", StringComparison.OrdinalIgnoreCase))
                {
                    using (System.Windows.Forms.OpenFileDialog dlg = new System.Windows.Forms.OpenFileDialog())
                    {
                        dlg.Title = "选择游戏主程序";
                        dlg.Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                        dlg.CheckFileExists = true;
                        return (dlg.ShowDialog(OwnerForm) == System.Windows.Forms.DialogResult.OK) ? dlg.FileName : null;
                    }
                }
                using (System.Windows.Forms.FolderBrowserDialog dlg2 = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dlg2.Description = "选择目录";
                    return (dlg2.ShowDialog(OwnerForm) == System.Windows.Forms.DialogResult.OK) ? dlg2.SelectedPath : null;
                }
            }
            catch (Exception ex)
            {
                LogCrash("打开文件选择框失败", ex);
                return null;
            }
        }

        // ---------- 日志 ----------

        private static void LogInfo(string msg)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(NativeCore.GetLogsDirectory(), "webshell.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + msg + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }

        private static void LogCrash(string title, Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(NativeCore.GetLogsDirectory(), "crash.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + title + ": " + ex + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }
    }
}
