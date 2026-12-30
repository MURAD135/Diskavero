using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Masaha.Desktop;
using Masaha.Core;

namespace Masaha.UiChecks;

// Offscreen WPF component test. No host window, shell, clipboard or input injection.
internal static class Program
{
    private static Workspace ui = null!;
    private static string lab = "";
    private static int assertions;
    private static T Get<T>(string name) where T: FrameworkElement => (T)ui.FindName(name);
    private static void Click(string name) => Get<ButtonBase>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static void Check(bool ok, string msg)
    {
        if (!ok) throw new InvalidDataException(msg);
        Console.WriteLine("PASS " + msg);
        assertions++;
    }
    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    private static void Layout(int w = 1280, int h = 880)
    {
        ui.Measure(new Size(w,h));
        ui.Arrange(new Rect(0,0,w,h));
        ui.UpdateLayout();
    }
    private static async Task Wait(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            await Task.Delay(10);
            Layout();
            if (clock.Elapsed.TotalSeconds > 12) throw new TimeoutException();
        } while (!condition());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Layout();
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject control)
    {
        yield return control;
        for(int i=0; i<VisualTreeHelper.GetChildrenCount(control); i++)
            foreach(var child in Visuals(VisualTreeHelper.GetChild(control,i))) yield return child;
    }

    // Hide only the test lab's absolute prefix in captures. Never modify sizes or data.
    private static void Capture(string file, int width=1280, int height=880)
    {
        Layout(width,height);
        string prefix = lab.Replace("\\","\u200e\\\u200e");
        var texts = Visuals(ui).OfType<TextBlock>().Where(t=>t.Text.Contains(lab,StringComparison.OrdinalIgnoreCase) ||
            t.Text.Contains(prefix,StringComparison.OrdinalIgnoreCase)).Select(t=>(t,t.Text)).ToArray();
        var boxes = Visuals(ui).OfType<TextBox>().Where(t=>t.Text.Contains(lab,StringComparison.OrdinalIgnoreCase)).Select(t=>(t,t.Text)).ToArray();
        foreach(var (t,text) in texts) t.SetCurrentValue(TextBlock.TextProperty,text.Replace(prefix,"…",StringComparison.OrdinalIgnoreCase)
            .Replace(lab,"…",StringComparison.OrdinalIgnoreCase));
        foreach(var (t,text) in boxes) t.SetCurrentValue(TextBox.TextProperty,text.Replace(lab,"…",StringComparison.OrdinalIgnoreCase));
        Layout(width,height);
        var bitmap = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        bitmap.Render(ui);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(Path.Combine(lab,file+".png"),FileMode.CreateNew);
        png.Save(stream);
        foreach(var (t,text) in texts) t.SetCurrentValue(TextBlock.TextProperty,text);
        foreach(var (t,text) in boxes) t.SetCurrentValue(TextBox.TextProperty,text);
    }

    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int exit = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await Verify(); exit = 0; }
            catch (Exception e)
            {
                Console.WriteLine("FAILED " + e.GetType().Name + " after " + assertions);
                if (e is InvalidDataException) Console.WriteLine(e.Message);
                Console.WriteLine(e.StackTrace);
            }
            finally { ui?.Dispose(); app.Shutdown(exit); }
        });
        return app.Run();
    }

    private static async Task Verify()
    {
        var home = new DirectoryInfo(Environment.CurrentDirectory);
        for (var p=home; p!=null; p=p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException();
        if (new DriveInfo(home.Root.FullName).DriveType != DriveType.Fixed) throw new InvalidOperationException();
        string id = "view-"+Guid.NewGuid().ToString("N");
        lab = Path.Combine(home.FullName,id);
        if (Directory.Exists(lab)) throw new InvalidOperationException();
        string root = Directory.CreateDirectory(Path.Combine(lab,"Storage Lab")).FullName;
        var cases = new (string Name, int KiB)[] {
            (@"صور\وعود.png",3120), (@"صور\Sky.jpg",2020), (@"صور\شاطئ.jpg",1200),
            (@"Design\April.psd",3840), (@"Design\Poster.pdf",560),
            (@"فيديو\رحلة.mp4",8600), (@"Audio\Morning.wav",2760),
            (@"Documents\دليل.pdf",712), (@"Documents\Notes.txt",93),
            ("Archive.zip",1500), ("بيانات.csv",520), ("Readme.txt",16), ("Empty.txt",0)
        };
        foreach (var item in cases)
        {
            string path = Path.Combine(root,item.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            stream.Write(new byte[item.KiB*1024]);
            stream.Flush(true);
        }
        long expected = cases.Sum(x=>x.KiB)*1024L;
        Console.WriteLine($"run={id} UTC={DateTime.UtcNow:O} expectLogical={expected} desktop={Hash(typeof(Workspace).Assembly.Location)} core={Hash(typeof(Node).Assembly.Location)}");
        var sw = Stopwatch.StartNew();
        ui = new Workspace();
        Layout();
        ui.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        await Wait(()=>Get<UniformGrid>("DriveTiles").Children.Count>0);
        var rows = Get<DataGrid>("Rows");
        var target = Get<TextBox>("Target");
        Check(ui.FlowDirection == FlowDirection.RightToLeft && !Get<Button>("Analyze").IsEnabled,"Arabic and no auto-scan");
        Console.WriteLine($"offscreenFirstLayoutMs={sw.Elapsed.TotalMilliseconds:F1}");
        Capture("start-ar");
        Click("About");Layout();
        Check(Get<StackPanel>("AboutPanel").Visibility==Visibility.Visible && (string)ui.Resources["Developer"]=="مراد عدنان خيون" &&
            Get<TextBlock>("ReleaseNumber").Text.Contains("0.5.2-alpha"),"About Arabic identity and version");
        Check((string)ui.Resources["Brand"]=="ديسكافيرو" && (string)ui.Resources["ProductName"]=="Diskavero" && (string)ui.Resources["ProductTagline"]=="Understand every byte.","localized identity"); Check(Get<TextBox>("ProfileLink").IsReadOnly && Get<TextBox>("ProfileLink").Text=="https://github.com/MURAD135","public credit");
        Click("ClosePanel");Click("LanguageButton");Click("About");Layout();
        Check((string)ui.Resources["Developer"]=="Murad Adnan Khayoon" && (string)ui.Resources["Brand"]=="Diskavero" &&
             (string)ui.Resources["Rights"]=="© 2026 Murad Adnan Khayoon","About English rights");
        Click("ClosePanel");Click("LanguageButton");Layout();
        target.Text = root;
        Check(Get<Button>("Analyze").IsEnabled,"select explicit test scope");
        sw.Restart();
        Click("Analyze");
        await Wait(()=>rows.Items.Count==9);
        Console.WriteLine($"scanToGridMs={sw.Elapsed.TotalMilliseconds:F1}");
        Check(Get<TextBlock>("LogicalTotal").Text == Query.Bytes(expected) &&
            Get<TextBlock>("FileCount").Text == "13","13 names and independently summed logical bytes");
        var map=Get<Canvas>("Map");
        Console.WriteLine($"mapChildren={map.Children.Count} mapWidth={map.ActualWidth} selected={rows.SelectedItem!=null}");
        Check(map.Children.Count==8 && rows.SelectedItem!=null, "eight positive tiles, empty item retained in table");
        Check(Visuals(rows).OfType<TextBlock>().Any(t=>t.Text.Contains("فيديو")), "visible Arabic cell");
        Capture("results-ar");
        var details = Get<CheckBox>("ShowDetails");
        details.IsChecked=true; Click("ShowDetails");
        Check(Get<TextBox>("SelectedPath").Text == Path.Combine(root,"فيديو"),"selected largest folder and path");
        Capture("details-ar");
        Check(Visuals(rows).OfType<ScrollViewer>().All(s => s.ScrollableWidth < 2),
            "all size columns fit with details and tree visible");
        var tree = Get<TreeView>("Tree");
        var treeRoot = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
        var branch = (TreeViewItem)treeRoot.ItemContainerGenerator.ContainerFromIndex(0);
        branch.IsSelected = true;
        await Wait(()=>rows.Items.Count is >0 and <4);
        Click("Up");
        await Wait(()=>rows.Items.Count==9);
        Check(tree.SelectedItem==null,"up clears stale child selection");
        branch.IsSelected=true;
        await Wait(()=>rows.Items.Count is >0 and <4);
        Check(Get<Button>("Up").IsEnabled,"same child can be selected again");
        Click("Largest");
        await Wait(()=>rows.Items.Count==13);
        Check(Get<TextBox>("SelectedPath").Text.EndsWith("رحلة.mp4"),"largest file by content length");
        Click("LanguageButton");
        Click("Theme");
        await Wait(()=>rows.Items.Count==13 && ui.FlowDirection==FlowDirection.LeftToRight);
        Capture("files-en");
        var search = Get<TextBox>("Search");
        var times = new List<double>();
        for (int i=0;i<=20;i++)
        {
            sw.Restart();
            search.Text=i%2==0?".pdf":".txt";
            await Wait(()=>rows.Items.Count==(i%2==0?2:3));
            if(i>0)times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Console.WriteLine($"nameFilterVisible n=20 p95Ms={times[18]:F2} maxMs={times[^1]:F2} budgetMs=150");
        Check(times[18] <= 150,"small sample filter p95");
        Get<TextBox>("MinBox").Text="4000000";
        Click("Apply");
        await Wait(()=>rows.Items.Count==0 && Get<TextBlock>("Range").Text.Contains("Filtered"));
        Check(Get<TextBlock>("Empty").Text.Contains("No matching"),"active filter visible with zero results");
        Click("Clear");
        await Wait(()=>rows.Items.Count==13);
        Get<CheckBox>("ShowMap").IsChecked=false; Click("ShowMap");
        Check(Get<Border>("MapBox").Visibility==Visibility.Collapsed,"map can be hidden");
        Get<CheckBox>("Redact").IsChecked=false;
        Click("ChangeScope");
        Check(Get<CheckBox>("Redact").IsChecked==true,"new scan resets private export");
        target.Text=Path.Combine(root,"missing");
        Click("Analyze");
        await Wait(()=>Get<TextBlock>("Empty").Text.Contains("missing"));
        Check(Get<TextBlock>("GrandTotal").Text=="—", "unreadable scope is not zero");
        Click("ChangeScope");
        target.Text = root;
        Click("Analyze");
        Click("CancelScan");
        await Wait(()=>Get<TextBlock>("State").Text.Contains("Cancelled"));
        Click("Rescan");
        await Wait(()=>rows.Items.Count==9);
        Check(!Get<TextBlock>("State").Text.Contains("Cancelled") && Get<TextBlock>("LogicalTotal").Text==Query.Bytes(expected),
            "rescan after cancellation without stale data");
        await CheckNavigation(rows,map,target);
        await CheckRedesign(rows,map,root);
        await CheckScanModes(rows,map,root,expected);
        await CheckDiagnostics(rows,root);
        CheckStageRendering(root);
        Console.WriteLine($"passed={assertions} failed=0 componentOnly=true");
    }

    private static string TextOf(string name) => Get<TextBlock>(name).Text;

    private static async Task CheckScanModes(DataGrid rows,Canvas map,string root,long expected)
    {
        Layout();
        Click("ExplainUsage");
        Layout();
        Check(Get<StackPanel>("UsagePanel").Visibility == Visibility.Visible &&
            TextOf("PanelTitle") == "شرح الأحجام" && TextOf("UsageTotals").Contains(expected.ToString("N0")) &&
            TextOf("UsageDrive").Contains("القرص كله") && !Get<ScrollViewer>("Viewport").IsEnabled,
            "Arabic guide includes raw bytes and volume scope in a modal");
        Click("ClosePanel");
        Click("ExportPanel");
        Get<CheckBox>("Redact").IsChecked = false;
        Click("ClosePanel");
        Click("ExportPanel");
        Check(Get<CheckBox>("Redact").IsChecked == true, "reopening export defaults to private");
        Click("ClosePanel");
        Click("ChangeScope");
        var smart = Get<RadioButton>("Smart");
        var standard = Get<RadioButton>("Standard");
        Check(smart.IsChecked == true && standard.IsChecked == false &&
            new RadioButtonAutomationPeer(smart).GetName() == "ذكي", "Smart defaults on and has Arabic peer name");
        Click("LanguageButton");
        standard.IsChecked = true;
        Check(smart.IsChecked == false && TextOf("ModeHint").Contains("one entry") &&
            new RadioButtonAutomationPeer(standard).GetName() == "Standard", "Standard is an exclusive session choice");
        Get<TextBox>("Target").Text = root;
        Click("Analyze");
        Check(Get<Border>("ProgressPane").Visibility == Visibility.Visible &&
            TextOf("ProgressMethod").Contains("Standard") && TextOf("Completeness").Contains("Provisional") &&
            Get<Button>("CancelScan").IsEnabled && !TextOf("Live").Contains('%'), "scan starts provisional with cancel and no percent");
        Click("Prefs");
        await Wait(()=>rows.Items.Count == 9);
        Check(Get<Grid>("Overlay").Visibility == Visibility.Visible && !Get<ScrollViewer>("Viewport").IsEnabled &&
            TextOf("PanelTitle") == "Settings", "finishing a scan preserves open settings");
        Click("ClosePanel");
        string counted = TextOf("GrandTotal");
        Check(TextOf("DiskNote").Contains("Standard scan") && !TextOf("DiskNote").Contains("fell back") &&
            TextOf("CoverageCount") == "13 / 13" && TextOf("LogicalTotal") == Query.Bytes(expected),
            "Standard shows the actual method and measured vs discovered files");
        Check(TextOf("Gap") == "Folder scan only" && TextOf("Used").Contains("OS used") &&
            TextOf("Capacity").Contains("Capacity") && TextOf("Available").Contains("Free"),
            "folder totals never subtracted from the drive");
        Get<CheckBox>("ShowDetails").IsChecked = true;
        Click("ShowDetails");
        Check(Get<TextBlock>("TechnicalDetails").Visibility == Visibility.Collapsed, "advanced detail starts collapsed");
        Get<CheckBox>("TechnicalToggle").IsChecked = true;
        Click("TechnicalToggle");
        Check(Get<TextBlock>("TechnicalDetails").Visibility == Visibility.Visible &&
            TextOf("TechnicalDetails").Contains("Raw allocation") && TextOf("Properties").Contains("Counted"),
            "technical detail expands without hiding the counted amount");
        Click("CloseDetails");
        Layout();
        void HitVideo() => map.Children.OfType<Border>().Single(b => b.Tag is Node n && n.Name == "فيديو")
            .RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        HitVideo();
        HitVideo();
        await Wait(()=>rows.Items.Count == 1);
        var trail = Get<StackPanel>("Breadcrumbs");
        var link = trail.Children.OfType<Button>().Single();
        Check(TextOf("ContextLabel") == "فيديو" && new ButtonAutomationPeer(link).GetName().Contains("Storage Lab") &&
            Get<TextBox>("SelectedPath").Text == Path.Combine(root,"فيديو","رحلة.mp4"),
            "breadcrumb and raw selection agree after map navigation");
        link.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Wait(()=>rows.Items.Count == 9);
        Check(trail.Children.Count == 0 && !Get<Button>("Up").IsEnabled && TextOf("ContextLabel") == "Storage Lab" &&
            map.Children.OfType<Border>().Any(b => b.Tag is Node n && n.Name == "فيديو" && b.BorderThickness.Left == 3),
            "breadcrumb returns to root with synchronized map and table");
        Click("ChangeScope");
        smart.IsChecked = true;
        Click("Analyze");
        await Wait(()=>rows.Items.Count == 9);
        string actual = TextOf("DiskNote");
        Console.WriteLine("smartResult=" + actual);
        Check(TextOf("GrandTotal") == counted && TextOf("LogicalTotal") == Query.Bytes(expected) &&
            TextOf("CoverageCount") == "13 / 13" &&
            (actual.Contains("Parallel NTFS") || actual.Contains("Standard scan") && actual.Contains("fell back")),
            "Smart matches Standard and discloses the actual method");
    }

    // Deterministic rendering inputs only. Fast scans need not remain on a stage until a timer tick.
    private static void CheckStageRendering(string root)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var render = typeof(Workspace).GetMethod("PresentPulse",flags)!;
        var elapsed = TimeSpan.FromSeconds(2);
        var p = new Pulse(98,2,1,4096,null,root,elapsed) { Engine = EngineKind.ParallelNtfs };
        void Present(Pulse pulse,bool stopping=false) => render.Invoke(ui,[pulse,elapsed,stopping]);
        Present(p);
        Check(TextOf("SeenFiles") == "98" && TextOf("SeenFolders") == "2" && TextOf("Rate") == "50" &&
            TextOf("Elapsed") == "00:00:02" && TextOf("Live").Contains("—") && TextOf("ProgressMethod").Contains("Parallel"),
            "synthetic pulse separates unknown allocation, counts, time and rate");
        Present(p with { Stage = ScanStage.Aggregating });
        Check(TextOf("ScanPhase").Contains("Summing sizes"), "aggregation visibly distinct from reading");
        Present(p with { Stage = ScanStage.Ready });
        Check(TextOf("ScanPhase").Contains("Preparing the view"), "core readiness distinct from view completion");
        Present(p with { Stage = ScanStage.Ready }, true);
        Check(TextOf("ScanPhase").Contains("Stopping") && TextOf("Completeness").Contains("portion"),
            "cancellation takes precedence over a queued stage");
        var reasons = new HashSet<string>();
        foreach (var reason in Enum.GetValues<FallbackReason>().Where(v => v != FallbackReason.None))
        {
            Present(p with { Engine = EngineKind.Standard, Fallback = reason });
            string method = TextOf("ProgressMethod");
            if (method.Contains("Standard scan") && method.Contains("fell back")) reasons.Add(method);
        }
        Check(reasons.Count == Enum.GetValues<FallbackReason>().Length - 1,
            "every fallback reason gets a distinct description");
        // Exercise the whole-drive formula on an in-memory snapshot. No real drive scan.
        var volume = (Snapshot)Activator.CreateInstance(typeof(Snapshot),flags,null,[Path.GetPathRoot(root)!],null)!;
        typeof(Snapshot).GetProperty("VolumeSize")!.SetValue(volume,16384L);
        typeof(Snapshot).GetProperty("VolumeUsed")!.SetValue(volume,12288L);
        var summarize = typeof(Workspace).GetMethod("SummarizeDrive",flags)!;
        summarize.Invoke(ui,[volume]);
        Check(TextOf("Gap").Contains("—") && TextOf("Available").Contains("4\u00a0KiB"), "unknown whole-drive attribution remains unavailable");
        typeof(Node).GetProperty("Counted")!.SetValue(volume.Root,8192L);
        summarize.Invoke(ui,[volume]);
        Check(TextOf("Gap").Contains("4\u00a0KiB"), "whole-drive gap is OS usage minus counted bytes");
        typeof(Node).GetProperty("Counted")!.SetValue(volume.Root,16384L);
        summarize.Invoke(ui,[volume]);
        Check(TextOf("Gap").Contains("Negative gap") && TextOf("Gap").Contains("-4\u00a0KiB"), "negative gap is not clamped");
    }

    private static async Task CheckDiagnostics(DataGrid rows,string root)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var report = (Snapshot)typeof(Workspace).GetField("snapshot",flags)!.GetValue(ui)!;
        var panel = Get<StackPanel>("DiagnosticsPanel");
        Check(panel.Children.Count == 0 && Get<Button>("Diagnostics").IsEnabled, "diagnostics deferred until requested");
        Click("Diagnostics");
        Layout();
        var values = Visuals(panel).OfType<TextBlock>().ToList();
        string Value(string name) => values.Single(t => t.Tag as string == name).Text;
        Check(panel.Visibility == Visibility.Visible && TextOf("PanelTitle")=="Diagnostics" &&
            !Get<ScrollViewer>("Viewport").IsEnabled && values.All(t => !t.Text.Contains(root) &&
            !t.Text.Contains("Storage Lab") && !t.Text.Contains("رحلة") && !t.Text.Contains("Reference")),
            "diagnostics isolated from folder and file names");
        Check(Value("coverage") == "13 / 13" && Value("fast").StartsWith($"{report.FastFiles} / 13") &&
            Value("rechecks") == report.Diagnostics.Rechecks.ToString() &&
            Value("queries") == report.Diagnostics.NamedQueries.ToString(), "fast share and actual query counters");
        Check(new[]{"engine","read","reduce","first","rows"}.All(k=>Value(k).EndsWith("ms")),
            "engine, aggregation and table binding timings");
        Layout(860,640);
        var scroll = Get<ScrollViewer>("OverlayScroll");
        scroll.ScrollToBottom(); Layout(860,640);
        Check(scroll.ScrollableHeight > 0 && Get<Button>("ClosePanel").TranslatePoint(new Point(),ui).Y >= 0 &&
            !Visuals(scroll).Contains(Get<Button>("ClosePanel")), "compact diagnostics keep the close button outside scrolling content");
        Layout();
        Click("ClosePanel");
        Check(panel.Visibility==Visibility.Collapsed && panel.Children.Count==0, "close releases diagnostic controls");
        var share = typeof(Workspace).GetMethod("FastShare",System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static)!;
        string Share(long fast,long seen) => (string)share.Invoke(null,[fast,seen])!;
        Check(Share(0,0)=="—" && Share(0,8)=="0%" && Share(100,100)=="100%" &&
            Share(99999,100000)==">99.99%" && Share(1,100000)=="<0.01%" && Share(20,10)=="—",
            "fast share never rounds a partial numerator to complete or invents an empty fraction");
        var sample = (Snapshot)Activator.CreateInstance(typeof(Snapshot),flags,null,[root],null)!;
        typeof(Snapshot).GetProperty("Engine")!.SetValue(sample,EngineKind.ParallelNtfs);
        typeof(Snapshot).GetProperty("Files")!.SetValue(sample,100);
        typeof(Snapshot).GetProperty("FastFiles")!.SetValue(sample,95);
        var describe = typeof(Workspace).GetMethod("ActualMethod",flags)!;
        string Method() => (string)describe.Invoke(ui,[sample])!;
        Check(Method().Contains("Mixed scan") && Method().EndsWith("5") && !Method().Contains("fell back"),
            "mixed processing distinguished from full fallback");
        typeof(Snapshot).GetProperty("FastFiles")!.SetValue(sample,0);
        Check(Method().Contains("No fast-path hits"), "zero fast hits are not represented as an accelerated result");
        Click("ChangeScope");
        Get<RadioButton>("Standard").IsChecked=true;
        Get<TextBox>("Target").Text=root;
        Click("Analyze");
        Check(!Get<Button>("Diagnostics").IsEnabled && panel.Children.Count==0, "rescan prevents stale diagnostics");
        await Wait(()=>rows.Items.Count==9);
        Click("Diagnostics");
        Layout();
        values = Visuals(panel).OfType<TextBlock>().ToList();
        Check(Value("fast")=="0 / 13   0%" && Value("queries")=="0" && values.Any(t=>t.Text.Contains("Standard scan")),
            "manual Standard has distinct counters after Smart");
        Click("ClosePanel");
    }

    private static async Task CheckLargeNavigation(DataGrid rows,Canvas map)
    {
        var chooser=Get<StackPanel>("PageChooser");
        var input=Get<TextBox>("PageNumber");
        Check(chooser.Visibility==Visibility.Visible && input.Text=="1" && TextOf("PageCount")=="/ 2" &&
            new TextBoxAutomationPeer(input).GetName()=="Page number", "page chooser exposes numeric range and peer label");
        input.Text="3"; Click("JumpPage");
        Check(rows.Items.Count==200 && TextOf("Notice").Contains("Enter a page"), "invalid jump preserves the current page");
        input.Text="٢"; Click("JumpPage"); Layout();
        Check(rows.Items.Count==5 && !TextOf("Notice").Contains("Enter a page") &&
            Get<TextBox>("SelectedPath").Text.EndsWith("unit-200.dat") &&
            rows.Columns[1].SortDirection==System.ComponentModel.ListSortDirection.Ascending,
            "Arabic digits jump to last page with global ordering intact");
        Check(Visuals(map).OfType<TextBlock>().Any(text=>text.Tag as string=="GroupedSelection" && text.Text.Contains("unit-200.dat")),
            "grouped map tile identifies the selected item outside the top eighteen");
        rows.SelectedIndex=1;
        Check(Visuals(map).OfType<TextBlock>().Any(text=>text.Tag as string=="GroupedSelection" && text.Text.Contains("unit-201.dat")),
            "changing selection within an aggregate updates its label");
        var key = typeof(Workspace).GetMethod("MapKey",System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!;
        bool Press(Key k) => (bool)key.Invoke(ui,[k])!;
        Check(Get<Border>("MapBox").Focusable && Press(Key.Home) && rows.Items.Count==200 &&
            Get<TextBox>("SelectedPath").Text.EndsWith("unit-000.dat"), "map Home jumps back to correct page by indexed tile");
        Check(Press(Key.End) && Get<TextBox>("SelectedPath").Text.EndsWith("unit-017.dat") &&
            Press(Key.Right) && Get<TextBox>("SelectedPath").Text.EndsWith("unit-000.dat"),
            "keyboard traversal wraps within eighteen actual map entries");
        var search=Get<TextBox>("Search");
        search.Text="unit-20";
        await Wait(()=>rows.Items.Count==5);
        Check(map.Children.Count==5 && !Get<Button>("Next").IsEnabled &&
            chooser.Visibility==Visibility.Collapsed && Press(Key.End) &&
            Get<TextBox>("SelectedPath").Text.EndsWith("unit-204.dat"),
            "filtered map uses filtered positions and hides single-page jump");
        search.Text="";
        await Wait(()=>rows.Items.Count==200);
        Check(Get<TextBox>("SelectedPath").Text.EndsWith("unit-000.dat") && chooser.Visibility==Visibility.Visible &&
            rows.Columns[1].SortDirection==System.ComponentModel.ListSortDirection.Ascending,
            "clearing search restores the full sorted result without stale offsets");
    }

    private static async Task CheckNavigation(DataGrid rows, Canvas map, TextBox target)
    {
        Click("ChangeScope");
        var inputPeer = new TextBoxAutomationPeer(target);
        var goPeer = new ButtonAutomationPeer(Get<Button>("Analyze"));
        Check(inputPeer.GetName()=="Drive or folder path" && goPeer.GetName()=="Analyze space" &&
            target.IsTabStop && Get<Button>("Analyze").IsTabStop, "English peer names and tab stops");
        string scope = Directory.CreateDirectory(Path.Combine(lab,"Pages")).FullName;
        for(int i=0; i<205; i++)
        {
            using var stream = new FileStream(Path.Combine(scope,$"unit-{i:D3}.dat"),FileMode.CreateNew);
            stream.Write(new byte[4097 + i]);
            stream.Flush(true);
        }
        ((IValueProvider)inputPeer.GetPattern(PatternInterface.Value)!).SetValue(scope);
        ((IInvokeProvider)goPeer.GetPattern(PatternInterface.Invoke)!).Invoke();
        await Wait(()=>rows.Items.Count==200);
        Check(Get<Button>("Next").IsEnabled && !Get<Button>("Previous").IsEnabled, "bounded first page via automation peer");
        Get<CheckBox>("ShowMap").IsChecked=true; Click("ShowMap"); Layout();
        Check(map.Children.Count==19,"18 largest tiles and grouped remainder");
        Click("Next"); Layout();
        Check(rows.Items.Count==5 && !Get<Button>("Next").IsEnabled && Get<Button>("Previous").IsEnabled,
            "last page size and boundary");
        // All 205 files have equal allocation. Heap enumeration is not table order.
        var rankedTiles = map.Children.OfType<Border>().Where(t=>t.Tag is Node).OrderBy(t=>((Node)t.Tag).Id).ToList();
        var tile = rankedTiles.First();
        var second = (Node)rankedTiles[1].Tag;
        string path = ((Node)tile.Tag).Path;
        tile.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        Layout();
        Console.WriteLine($"mappedRows={rows.Items.Count} selection={rows.SelectedIndex} expected={Path.GetFileName(path)} actual={Path.GetFileName(Get<TextBox>("SelectedPath").Text)}");
        Check(rows.Items.Count==200 && Get<TextBox>("SelectedPath").Text==path,"map selects correct page and detail path");
        rows.SelectedIndex=second.Id-1;
        Layout();
        Check(map.Children.OfType<Border>().Any(b=>b.BorderThickness.Left==3 && b.Tag is Node n &&
            n.Path==Get<TextBox>("SelectedPath").Text), "table selects matching tile");
        var header = Visuals(rows).OfType<DataGridColumnHeader>().Single(h => h.Column == rows.Columns[1]);
        // A detached WPF header does not supply the Invoke pattern. Exercise the
        // real control's click handler separately from the input and button peers.
        typeof(DataGridColumnHeader).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(header, null);
        await Wait(()=>rows.Items.Count==200 && Get<TextBox>("SelectedPath").Text.EndsWith("unit-204.dat"));
        Check(rows.Columns[1].SortDirection == System.ComponentModel.ListSortDirection.Descending,
            "logical sort runs across pages");
        Click("Next");
        Check(rows.Columns[1].SortDirection == System.ComponentModel.ListSortDirection.Descending &&
            Get<TextBox>("SelectedPath").Text.EndsWith("unit-004.dat"), "sort direction survives page change");
        typeof(DataGridColumnHeader).GetMethod("OnClick", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(header, null);
        await Wait(()=>rows.Items.Count==200 && Get<TextBox>("SelectedPath").Text.EndsWith("unit-000.dat"));
        Check(rows.Columns[1].SortDirection == System.ComponentModel.ListSortDirection.Ascending,
            "second click reverses sort direction");
        await CheckLargeNavigation(rows,map);
        Layout(900,700);
        Check(Get<Border>("TreeBox").Visibility == Visibility.Collapsed && Get<Border>("Details").Visibility==Visibility.Visible,
            "narrow layout reserves space for details");
    }

    private static async Task CheckRedesign(DataGrid rows,Canvas map,string root)
    {
        Layout();
        var overlay=Get<Grid>("Overlay");
        var viewport=Get<ScrollViewer>("Viewport");
        Click("Prefs"); Layout();
        Check(overlay.Visibility==Visibility.Visible && !viewport.IsEnabled &&
              Get<TextBlock>("PanelTitle").Text=="Settings" &&
              KeyboardNavigation.GetTabNavigation(overlay)==KeyboardNavigationMode.Cycle,
              "modal settings and bounded Tab navigation");
        var motion=Get<CheckBox>("Motion");
        motion.IsChecked=false;
        Click("Plus"); Layout();
        Check(((ScaleTransform)Get<Grid>("Sheet").LayoutTransform).ScaleX>1,"settings changes zoom");
        Click("Minus");Click("ClosePanel");Layout();
        Check(viewport.IsEnabled && overlay.Visibility==Visibility.Collapsed &&
              !motion.IsChecked!.Value && ((ScaleTransform)Get<Grid>("Sheet").LayoutTransform).ScaleX==1,
              "restore zoom and keep motion off");
        Click("FilterButton");Get<TextBox>("MinBox").Text="!!";Click("Apply");Layout();
        Check(Get<TextBlock>("FilterError").Text.Contains("Check") && overlay.Visibility==Visibility.Visible &&
            rows.Items.Count==200,"invalid filter stays in dialog and preserves results");
        Click("Clear");await Wait(()=>rows.Items.Count==200);
        Click("ExportPanel");Layout();
        Check(Get<CheckBox>("Redact").IsChecked==true && Get<StackPanel>("ExportOptions").Visibility==Visibility.Visible &&
              Get<Button>("Csv").IsEnabled && Get<Button>("Json").IsEnabled,"export options start private");
        Click("ClosePanel");
        Click("CloseDetails");Layout();
        Check(!Get<CheckBox>("ShowDetails").IsChecked!.Value && Get<Border>("Details").Visibility==Visibility.Collapsed,"close details synchronizes switch");
        var split=Get<GridSplitter>("Divider");
        double before=map.ActualHeight;
        split.RaiseEvent(new DragStartedEventArgs(0,0){RoutedEvent=Thumb.DragStartedEvent});
        split.RaiseEvent(new DragDeltaEventArgs(0,-32){RoutedEvent=Thumb.DragDeltaEvent});
        split.RaiseEvent(new DragCompletedEventArgs(0,-32,false){RoutedEvent=Thumb.DragCompletedEvent});
        Layout();
        Check(map.ActualHeight>before+20 && split.Focusable && !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(split)),
              "splitter drag resizes map and exposes keyboard target");
        Click("ChangeScope");
        var input=Get<TextBox>("Target");
        input.Text="relative";Click("Analyze");Layout();
        Check(Get<TextBlock>("InputError").Visibility==Visibility.Visible,"invalid path inline message");
        input.Text=root;
        Check(Get<TextBlock>("InputError").Visibility==Visibility.Collapsed,"inline message clears on edit");
        Click("Analyze");await Wait(()=>rows.Items.Count==9);
        void Hit() => map.Children.OfType<Border>().Single(b=>b.Tag is Node n && n.Name=="فيديو")
            .RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                {RoutedEvent=UIElement.MouseLeftButtonDownEvent});
        Hit();Hit();await Wait(()=>rows.Items.Count==1);
        var path=Get<TextBox>("SelectedPath");
        Check(Get<Button>("Up").IsEnabled && path.Text==Path.Combine(root,"فيديو","رحلة.mp4") &&
              path.Tag.ToString()!.Contains("فيديو\u200e\\\u200eرحلة.mp4"),"map folder navigation and isolated display, raw path unchanged");
        Click("Up");await Wait(()=>rows.Items.Count==9);
        Click("LanguageButton");await Wait(()=>rows.Items.Count==9 && ui.FlowDirection==FlowDirection.RightToLeft);
        Click("Prefs"); Layout();
        Check(Get<TextBlock>("PanelTitle").Text=="الإعدادات" && new ButtonAutomationPeer(Get<Button>("ClosePanel")).GetName()=="إغلاق",
              "Arabic settings and accessible close name");
        Click("ClosePanel");
        foreach(var (width,height) in new[]{(860,640),(960,540),(1024,720),(1280,720),(1536,864),(1920,1080),(2560,1440),(3840,2160)})
        {
            Layout(width,height);
            Check(viewport.ScrollableWidth<2 && (height<608 || viewport.ScrollableHeight<2) &&
                rows.ActualHeight>64 && map.ActualHeight>25 &&
                Visuals(rows).OfType<ScrollViewer>().All(sc=>sc.ScrollableWidth<2),$"usable table and map at {width}x{height} DIP");
        }
    }
}
