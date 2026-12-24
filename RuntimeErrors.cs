using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacDrawer;

// Dispatcher errors must never open a nested message loop: window-position/render
// callbacks can fail again inside that loop before the first dialog is dismissed.
internal sealed class RuntimeErrors
{
    readonly Dictionary<string,long> logged=new();
    long quietUntil,nextNotice;
    int notices,renderFailures;
    bool recovering,software,exhausted;
    internal bool RestartRequested {get;private set;}
    internal void DisplayTransition()=>System.Threading.Interlocked.Exchange(ref quietUntil,Environment.TickCount64+10000);
    internal static bool IsRenderFailure(Exception error)
    {
        string stack=error.StackTrace??"";
        return (error is OutOfMemoryException||error.HResult is unchecked((int)0x887A0005) or unchecked((int)0x887A0007))&&
            (stack.Contains("System.Windows.Interop.HwndTarget.",StringComparison.Ordinal)||stack.Contains("System.Windows.Media.Composition.",StringComparison.Ordinal));
    }
    internal bool ShouldNotify(string key,long now)
    {
        if(now<quietUntil||now<nextNotice||notices>=3)return false;
        if(logged.ContainsKey("notice:"+key))return false;
        if(logged.Count>=64)return false;
        logged["notice:"+key]=now;nextNotice=now+300000;notices++;return true;
    }
    internal void Handle(Exception error,Application app,Action<string>? notify)
    {
        string key=error.GetType().FullName+":"+error.HResult+":"+error.TargetSite;
        long now=Environment.TickCount64;
        if(!logged.TryGetValue(key,out long last)||now-last>=60000)
        {
            if(logged.Count>=64)logged.Clear();
            logged[key]=now;DiagnosticsLog.Error(error);
        }
        if(IsRenderFailure(error))
        {
            DisplayTransition();
            if(exhausted)return;
            if(renderFailures==0)DiagnosticsLog.RenderResources();
            // A render partition that remains poisoned after changing the preference
            // needs a fresh process/channel. Main permits only one software restart.
            if(++renderFailures>=8){exhausted=true;RestartRequested=true;DiagnosticsLog.Event("render.recovery.exhausted",new{renderFailures});app.Dispatcher.BeginInvoke(DispatcherPriority.Send,()=>app.Shutdown(1));return;}
            if(software||recovering)return;
            recovering=true;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Send,()=>
            {
                try
                {
                    RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
                    foreach(var source in PresentationSource.CurrentSources.OfType<HwndSource>().ToArray())
                        if(!source.IsDisposed&&source.CompositionTarget is {} target)target.RenderMode=RenderMode.SoftwareOnly;
                    software=true;
                    DiagnosticsLog.Event("render.recovery.software",new{renderFailures});
                }
                catch(Exception recovery){exhausted=true;RestartRequested=true;DiagnosticsLog.Error(recovery,"render.recovery.failed");app.Shutdown(1);}
                finally{recovering=false;}
            });
            return;
        }
        if(ShouldNotify(key,now))notify?.Invoke("操作未完成，错误已记录。可通过设置查看诊断日志。");
    }
}
