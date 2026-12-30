using Masaha.Core;
using System.Windows;

namespace Masaha.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var view = new Workspace();
        var window = new Window
        {
            Title = Identity.Product+"   •   "+Identity.Summary, Content = view,
            Width = Math.Min(1280, SystemParameters.WorkArea.Width),
            Height = Math.Min(880, SystemParameters.WorkArea.Height),
            MinHeight = Math.Min(600, SystemParameters.WorkArea.Height),
            MinWidth = Math.Min(860, SystemParameters.WorkArea.Width),
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        window.Closing += (_, args) => args.Cancel = !view.CanClose();
        window.Closed += (_, _) => view.Dispose();
        if(e.Args is [string flag] && flag is "--qualify-identity" or "--qualify-smoke" or "--qualify-hour" or "--qualify-six")
        {
            if(!Workspace.CanQualify()) { Shutdown(3); return; }
            view.Qualification=true;
            window.ShowActivated=false;
            window.ShowInTaskbar=false;
            window.IsHitTestVisible=false;
            window.Opacity=0;
            window.ContentRendered+=async (_,_)=>{
                if(!view.QualificationStarted)
                    await view.Qualify(window,flag);
            };
        }
        window.Show();
    }
}
