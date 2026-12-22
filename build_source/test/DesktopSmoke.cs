// 隔离的测试窗口，只读设备。测试模式下配置和快照都写入本次专用的临时目录。
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

internal class DesktopSmoke
{
    private static bool preview,online;
    private static string session;
    private static Window window;
    private static object view;
    private static MethodInfo evaluate;
    private static int result=1;
    private static int loadedCore;
    private const BindingFlags Internal=BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Stopwatch timer=Stopwatch.StartNew();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr handle,int id,IntPtr w,IntPtr l);
    private static async Task<string> Js(string expr) {
        return await (Task<string>)evaluate.Invoke(view,new object[]{expr});
    }
    private static async Task WaitFor(string expr,string label,int timeout=6000) {
        long start=timer.ElapsedMilliseconds;
        do {
            if(await Js("!!("+expr+")")=="true") {
                Console.WriteLine("OK "+label+" ("+timer.ElapsedMilliseconds+" ms)");return;
            }
            await Task.Delay(100);
        } while(timer.ElapsedMilliseconds-start<timeout);
        throw new Exception("Timeout: "+label);
    }
    private static async void Test(object sender,RoutedEventArgs args)
    {
        try {
            var core=view.GetType().GetProperty("CoreWebView2");
            while(core.GetValue(view,null)==null) {
                if(timer.ElapsedMilliseconds>14000) throw new Exception("WebView2 runtime did not start");
                await Task.Delay(80);
            }
            if(loadedCore!=1) throw new Exception("WebView2.Core load count "+loadedCore);
            await WaitFor("document.querySelector('#titlebarVersionBadge')?.textContent.includes('v7.2.2') && document.querySelector('#titlebarVersionBadge').textContent.includes('只读预览')==="+(preview?"true":"false"),"edition handshake");
            await WaitFor("document.querySelector('#deviceSelector option')?.innerText!=='读取设备中…' && document.querySelector('#heroGpuDisplayName').textContent!=='未知显卡设备'","actual device snapshot",15000);
            await WaitFor("document.querySelector('#gpu3dCard').style.transform.length>0","GPU animation started");
            Console.WriteLine("Temperature "+await Js("document.querySelector('#textGpuTemp').textContent"));
            IntPtr handle=new WindowInteropHelper(window).Handle;
            SendMessage(handle,0x0231,IntPtr.Zero,IntPtr.Zero);
            await WaitFor("document.body.classList.contains('window-moving')","move started");
            await Task.Delay(100);
            await Js("window.__testFrame=document.querySelector('#gpu3dCard').style.transform");
            for(int i=0;i<16;i++) {window.Left+=2;await Task.Delay(20);}
            await WaitFor("window.__testFrame===document.querySelector('#gpu3dCard').style.transform","animation paused during move",500);
            SendMessage(handle,0x0232,IntPtr.Zero,IntPtr.Zero);
            await WaitFor("!document.body.classList.contains('window-moving') && window.__testFrame!==document.querySelector('#gpu3dCard').style.transform","animation resumed");
            window.WindowState=WindowState.Minimized;
            await Task.Delay(350);
            window.WindowState=WindowState.Normal;
            await WaitFor("!document.body.classList.contains('window-moving') && !document.hidden","restored after minimize");
            window.Width=1160;window.Height=660;
            await Js("document.querySelector('nav [data-page=about]').click()");
            await WaitFor("document.querySelectorAll('#aboutRepos .about-repo').length===3 && Array.from(document.querySelectorAll('#view-about .about-avatar img')).filter(i=>i.naturalWidth>0 && !i.hidden).length===3 && !document.querySelector('#view-about').textContent.includes('刷新头像')","author and group images, no refresh button");
            await WaitFor("Array.from(document.querySelectorAll('#aboutRepos img')).filter(i=>i.naturalWidth>0).length===3 && document.querySelector('#pcs2Launch img').naturalWidth===128 && !document.querySelector('#pcs2Launch').hidden","repository icons and PCS2 icon");
            await Js("document.querySelector('#pcs2Launch').click()");
            await WaitFor("document.querySelector('#pcs2Dialog').open && document.querySelectorAll('#pcs2List .pcs-open').length===4 && document.querySelector('#pcs2Dialog header img').naturalWidth===128","PCS2 dialog");
            await Js("document.querySelector('#pcs2Dialog .pcs-close').click()");
            await Js("document.querySelector('nav [data-page=unlock]').click();document.querySelector('[data-card=\"40HX\"]').click()");
            await WaitFor("document.querySelector('#btnUnlockInstall').disabled && document.querySelector('#unlockToolRow').offsetHeight>0 && !document.querySelector('[data-card=\"50HX\"]')","40HX controls");
            await Js("document.querySelector('#unlockToolRow [data-op=check]').click()");
            await WaitFor("document.querySelector('#query40Result').textContent.includes('CMP 40HX') && !document.querySelector('#unlockToolRow [data-op=check]').disabled && !document.querySelector('#query40Result').textContent.includes('正在查询') && document.querySelector('#btnUnlockInstall').disabled","40HX read-only query");
            await Js("document.querySelector('#safetyCover').click()");
            await WaitFor("document.querySelector('#safetyCover').classList.contains('open') && document.querySelector('#btnUnlockInstall').disabled==="+(preview?"true":"false"),"40HX open cover in preview and full editions");
            await Js("document.querySelector('nav [data-page=update]').click()");
            await WaitFor("document.querySelector('#btnUnlockInstall').disabled && document.querySelector('#cfgUpdateSource').options.length===4 && document.querySelector('#btnUpdateApply').disabled","cover relocked and update gated");
            if(!preview) {
                await Js("document.querySelector('#cfgUpdateSource').value='gitee';document.querySelector('#cfgUpdateSource').dispatchEvent(new Event('change',{bubbles:true}))");
                await WaitFor("!document.querySelector('#sourceWrap').inert && document.querySelector('#cfgUpdateSource').value==='gitee'","settings saved");
                if(!File.ReadAllText(Path.Combine(session,"settings.ini")).Contains("updateSource=gitee")) throw new Exception("wrong source setting");
                await Js("document.querySelector('nav [data-page=maintenance]').click();document.querySelector('#snapshotLabelInput').value='桌面回归';document.querySelector('#btnSnapshotCreate').click()");
                await WaitFor("document.querySelector('#view-maintenance .timeline-item')","snapshot created",12000);
                if(Directory.GetFiles(Path.Combine(session,"backup"),"snap_*.txt").Length!=1) throw new Exception("snapshot mismatch");
                await Js("document.querySelector('#view-maintenance [data-action=\"snapshot.delete\"]').click();document.querySelector('#modalConfirmBtn').click()");
                await WaitFor("!document.querySelector('#view-maintenance .timeline-item')","test snapshot removed");
                if(Directory.GetFiles(Path.Combine(session,"backup"),"snap_*.txt").Length!=0) throw new Exception("snapshot retained");
            }
            await Js("document.querySelector('nav [data-page=device]').click()");
            await WaitFor("document.querySelector('#view-device').classList.contains('active')","overview restored");
            await Js("document.querySelector('nav [data-page=logs]').click()");
            await WaitFor("!document.querySelector('nav [data-page=logs]').disabled","log response");
            await Js("document.querySelector('nav [data-page=about]').click()");
            await Task.Delay(50);
            if (online && !preview) {
                Console.WriteLine("Waiting for automatic startup check");
                await WaitFor("document.querySelector('#updateLatestVerText').textContent.startsWith('v') && !document.querySelector('#btnUpdateCheck').disabled","automatic update check",76000);
                Console.WriteLine("Remote version "+await Js("document.querySelector('#updateLatestVerText').textContent"));
            }
            result=0;
        } catch(Exception ex) { Console.WriteLine("FAIL "+ex.GetBaseException().Message); }
        finally {window.Close();}
    }
    [STAThread]
    public static int Main(string[] args)
    {
        online=Array.IndexOf(args,"--online")>=0;
        var product=Assembly.LoadFrom(Path.GetFullPath(args[0]));
        preview=(bool)product.GetType("CMP90HXToolbox.StudioInfo").GetField("Preview",BindingFlags.Static|BindingFlags.NonPublic).GetValue(null);
        if(Array.IndexOf(product.GetManifestResourceNames(),"assets.zip")>=0 || preview!=(args[1]=="preview"))
            throw new Exception("Wrong build or mixed toolkit present");
        session=Path.Combine(Path.GetDirectoryName(typeof(DesktopSmoke).Assembly.Location),"会话-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        product.GetType("CMP90HXToolbox.NativeCore").GetField("_customDataDir",BindingFlags.Static|BindingFlags.NonPublic).SetValue(null,session);
        AppDomain.CurrentDomain.AssemblyLoad+=delegate(object sender,AssemblyLoadEventArgs e) {
            var name=e.LoadedAssembly.GetName();
            if(name.Name=="Microsoft.Web.WebView2.Core") loadedCore++;
            if(name.Name.StartsWith("Microsoft.Web.WebView2.")) Console.WriteLine("Loaded "+name.Name+" "+name.Version);
        };
        RuntimeHelpers.RunClassConstructor(product.GetType("CMP90HXToolbox.App").TypeHandle);
        System.Net.ServicePointManager.SecurityProtocol=(System.Net.SecurityProtocolType)3072;
        var app=new Application();
        Type host=product.GetType("CMP90HXToolbox.WebShellWindow");
        window=(Window)Activator.CreateInstance(host);
        window.ShowInTaskbar=false;window.ShowActivated=false;
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=SystemParameters.VirtualScreenLeft-1800;
        window.Top=SystemParameters.VirtualScreenTop;
        view=host.GetField("_webView",Internal).GetValue(window);
        evaluate=view.GetType().GetMethod("ExecuteScriptAsync",new Type[]{typeof(string)});
        window.Loaded+=Test;
        Task.Run(async delegate { await Task.Delay(42000); Environment.Exit(2); });
        app.Run(window);
        return result;
    }
}
