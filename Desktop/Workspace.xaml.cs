using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace : UserControl, IDisposable
{
    private bool ar = true, dark, disposed, exporting;
    private double zoom = 1;
    private CancellationTokenSource? running;
    private Snapshot? snapshot;
    private readonly DispatcherTimer ticker = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(18) };
    private sealed record Update(Pulse Data);
    private Update? latest;
    private int generation;
    private string T(string arabic, string english) => ar ? arabic : english;
    private string Ltr(string value) => ar ? "\u200e" + value + "\u200e" : value;

    public Workspace()
    {
        InitializeComponent();
        // All four columns are always visible. Virtualization is vertical only.
        foreach(var (key,field,width) in new[]{("name","Title",260),("logical","Logical",119),("counted","Counted",119),("share","Percent",157)})
        {
            DataGridTextColumn column=key is "name" or "share" ? new MetricColumn():new DataGridTextColumn();
            column.SortMemberPath=key;
            column.ElementStyle=(Style)FindResource("Cell");
            column.Width=new DataGridLength(width);
            column.Binding=new System.Windows.Data.Binding(field){Mode=System.Windows.Data.BindingMode.OneWay};
            Rows.Columns.Add(column);
        }
        Rows.SizeChanged += (_, _) => SizeTable();
        Divider.DragCompleted += (_,_) => RememberMap();
        Divider.KeyUp += (_,_) => RememberMap();
        ApplyStyle();
        (DefaultMode == ScanMode.Smart ? Smart : Standard).IsChecked = true;
        Localize();
        SizeChanged += (_, _) => { if (snapshot != null) Panels(); else Fit(); };
        Loaded += (_, _) => { Fit(); if(!Qualification) _ = LoadDrives(); };
        ticker.Tick += (_, _) => DrawPulse();
        debounce.Tick += (_, _) => { debounce.Stop(); ApplyQuery(searchOnly:true); };
        SystemParameters.StaticPropertyChanged += SystemChanged;
    }

    private void SystemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast)) ApplyStyle();
    }

    public bool CanClose()
    {
        if (exporting) { Notice.Text = T("انتظر انتهاء التصدير قبل الإغلاق.", "Wait for export to finish before closing."); return false; }
        return true;
    }

    public void Dispose()
    {
        disposed = true;
        generation++;
        running?.Cancel();
        projecting?.Cancel();
        debounce.Stop();
        ticker.Stop();
        SystemParameters.StaticPropertyChanged -= SystemChanged;
    }

    private void Fit()
    {
        if (Sheet.LayoutTransform is not ScaleTransform scale || scale.ScaleX != zoom)
            Sheet.LayoutTransform = new ScaleTransform(zoom,zoom);
        Sheet.MinWidth = snapshot != null && ShowDetails.IsChecked == true ? 1000 : 824;
        Sheet.MinHeight = snapshot != null ? 608 : 640;
        // Reserve space only for a needed axis. Auto/Auto can keep both bars after resizing.
        bool vertical = ActualHeight < Sheet.MinHeight*zoom;
        bool horizontal = ActualWidth - (vertical?18:0) < Sheet.MinWidth*zoom;
        vertical |= ActualHeight - (horizontal?18:0) < Sheet.MinHeight*zoom;
        Viewport.HorizontalScrollBarVisibility=horizontal?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
        Viewport.VerticalScrollBarVisibility=vertical?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
        Sheet.Width = Math.Max(Sheet.MinWidth,(ActualWidth-(vertical?18:0))/zoom);
        Sheet.Height = Math.Max(Sheet.MinHeight,(ActualHeight-(horizontal?18:0))/zoom);
        bool compact=Sheet.Height<720 && snapshot!=null;
        DriveScroll.MaxHeight = Math.Clamp(Sheet.Height - 516, 134, 268);
        TopBar.Margin=compact ? new Thickness(20,3,20,1) : new Thickness(23,14,23,9);
        ScopeBar.Margin=new Thickness(4,0,0,compact?3:11);
        Metrics.Padding=new Thickness(0,compact?5:12,0,compact?5:12);
        VolumeStrip.Margin=new Thickness(14,compact?4:9,14,0);
        VolumeStrip.Padding=new Thickness(0,compact?3:7,0,0);
        foreach (var label in new[] { GrandTotal, LogicalTotal, FileCount, CoverageCount })
            label.FontSize = Sheet.Width < 1050 ? 19 : 24;
        Rail.Width = Sheet.Width < 1090 ? 178 : 212;
        if (Sheet.Width < 1010) Diagnostics.Content = null;
        else if (Diagnostics.Content == null) Diagnostics.SetResourceReference(ContentControl.ContentProperty,"DiagnosticsTitle");
        ZoomText.Text = T("حجم الواجهة  ","Interface size  ")+Ltr($"{zoom:P0}");
        if(Overlay.LayoutTransform is not ScaleTransform transform || transform.ScaleX!=zoom)
            Overlay.LayoutTransform = new ScaleTransform(zoom,zoom);
    }

    private void Smaller(object s, RoutedEventArgs e) { zoom = Math.Max(1, zoom - .125); Panels(); }
    private void Larger(object s, RoutedEventArgs e) { zoom = Math.Min(1.75, zoom + .125); Panels(); }
    private void ThemeClick(object s, RoutedEventArgs e) { if (!SystemParameters.HighContrast) { dark = !dark; ApplyStyle(); if(snapshot != null) ApplyQuery(); } }
    private void LanguageClick(object s, RoutedEventArgs e)
    {
        ar = !ar;
        Localize();
        RefreshOverlay(); Fit();
        if (StartPane.Visibility == Visibility.Visible) _ = LoadDrives();
        else if (snapshot != null) { Summary(); ApplyQuery(); }
        else DrawPulse();
    }

    private void ApplyStyle()
    {
        bool contrast = SystemParameters.HighContrast;
        void Paint(string k, string light, string night, Brush system)
        {
            Resources[k] = contrast ? system : new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
        }
        Paint("Base", "#F3F5FA", "#141721", SystemColors.WindowBrush);
        Paint("Surface", "#FFFFFF", "#1E222F", SystemColors.WindowBrush);
        Paint("Ink", "#172033", "#F2F5FC", SystemColors.WindowTextBrush);
        Paint("Muted", "#53617A", "#B5BFD4", SystemColors.WindowTextBrush);
        Paint("Accent", "#4B4BD2", "#ABAFFF", SystemColors.HighlightBrush);
        Paint("OnAccent", "#FFFFFF", "#161644", SystemColors.HighlightTextBrush);
        Paint("Line", "#DBE0ED", "#343C51", SystemColors.WindowTextBrush);
        Paint("Soft", "#E8ECF5", "#2B3042", SystemColors.ControlBrush);
        Paint("Selected", "#E4E7FF", "#343958", SystemColors.HighlightBrush);
        Paint("SelInk", "#32349F", "#EEEFFF", SystemColors.HighlightTextBrush);
        Paint("Good", "#126F5A", "#79D5B6", SystemColors.WindowTextBrush);
        Paint("Warn", "#9F491C", "#FFC48E", SystemColors.WindowTextBrush);
        Paint("Focus", "#007482", "#60E8FF", SystemColors.WindowTextBrush);
        ThemeText();
        Theme.IsEnabled = !contrast;
        DrawMap();
    }

    private void ThemeText()
    {
        Resources["ThemeLabel"] = dark ? T("فاتح", "Light") : T("داكن", "Dark");
        Resources["SunMoon"]=dark?"\uE706":"\uE708";
        Resources["SwitchLang"]=T("التبديل إلى الإنجليزية","Switch to Arabic");
        Resources["SwitchMode"]=dark?T("التبديل إلى الفاتح","Switch to light"):T("التبديل إلى الداكن","Switch to dark");
        ThemePrefs.IsEnabled=!SystemParameters.HighContrast;
    }
    private static string DisplayPath(string raw) => raw.Replace("\\","\u200e\\\u200e");
    private void PathDisplay(object sender,TextChangedEventArgs e)
    {
        var field=(TextBox)sender;
        field.Tag=DisplayPath(field.Text);
    }

    private void Localize()
    {
        FlowDirection = ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Search.TextAlignment = ar ? TextAlignment.Right : TextAlignment.Left;
        foreach (var label in new[] { GrandTotal, LogicalTotal, FileCount, CoverageCount, ScopeName, RootLabel, ContextLabel })
            label.TextAlignment = ar ? TextAlignment.Right : TextAlignment.Left;
        Next.Tag = ar ? "\uE76B" : "\uE76C";
        Previous.Tag = ar ? "\uE76C" : "\uE76B";
        void L(string key, string a, string b) => Resources[key] = T(a,b);
        L("Close","إغلاق","Close"); L("PrefsTitle","الإعدادات","Settings");
        L("LanguageTitle","اللغة","Language"); L("Appearance","المظهر","Appearance");
        L("Animations","حركات الانتقال","Motion effects"); L("Resize","تغيير ارتفاع الخريطة","Resize map");
        L("SessionOnly","تسري هذه الخيارات خلال الجلسة الحالية فقط.","Preferences apply to this session only.");
        L("ExportLabel","تصدير التقرير","Export report");
        L("ExportNote","يشمل التقرير جميع النتائج المتاحة حتى ما أخفته التصفية. اختر ملفًا جديدًا. تبقى الأحجام وبنية المجلدات عند إخفاء الأسماء. راجع التقرير قبل مشاركته.","Export all available results to a new file, including filtered-out entries. Sizes and structure remain when names are hidden. Review before sharing.");
        L("Brand",Identity.ArabicProduct,Identity.Product);
        Resources["ProductName"]=Identity.Product;
        Resources["ProductSummary"]=Identity.Summary;
        Resources["ProductTagline"]=Identity.Tagline;
        Resources["AuthorProfile"]=Identity.Profile;
        L("AboutTitle","حول "+Identity.ArabicProduct,"About "+Identity.Product);
        L("Developer",Identity.ArabicAuthor,Identity.Author);
        L("Byline","تطوير: "+Identity.ArabicAuthor,"Developed by "+Identity.Author);
        L("Creator","إنشاء وتطوير","Created & Developed by");
        L("PublicProfile","حساب المطوّر العام، للنسخ","Developer profile, read-only");
        L("Rights",Identity.ArabicCopyright,Identity.Copyright);
        L("LocalPrivacy","تُقرأ البيانات الوصفية محليًا. لا يُحفظ فهرس الأسماء عند الإغلاق. قد تتضمن التقارير التي تصدّرها أسماء ومسارات إذا أوقفت الإخفاء.","Metadata is read locally. No file index is retained on exit. Exports can include names and paths when redaction is off.");
        L("AboutLicense","نسخة اختبار داخلية. الحقوق للأجزاء الأصلية فقط. تراخيص ‎.NET وWPF وإشعارات الغير في مجلد التطبيق بجوار ملفات LICENSE وNOTICE.","Internal preview. Copyright applies to original work only. See LICENSE-NET, LICENSE-WPF and NOTICE in the application folder for third-party terms."); L("Internal","تجريبي داخلي","Internal preview");
        L("Shrink","تصغير العرض","Zoom out"); L("Grow","تكبير العرض","Zoom in");
        L("OtherLanguage","English","العربية");
        ThemeText();
        L("Heading","ما الذي يشغل مساحتك؟","What’s taking up space?");
        L("Intro","حدّد قرصًا أو مجلدًا لاستكشاف توزيع الملفات.","Choose a drive or folder to see your largest files and how storage is used.");
        L("Drives","الأقراص المحلية","Local drives"); L("Refresh","تحديث الأقراص","Refresh drives");
        L("Scope","مسار القرص أو المجلد","Drive or folder path"); L("BrowseLabel","اختيار مجلد…","Browse…");
        L("ReadOnly","قراءة محلية فقط. تبقى ملفاتك دون تغيير.","Local, read-only analysis. Your files stay untouched.");
        L("Go","تحليل المساحة","Analyze space"); L("Reading","جارٍ حساب المساحة…","Measuring storage…");
        L("Cancel","إلغاء الفحص","Cancel scan"); L("New","اختيار آخر","Change scope"); L("Again","إعادة الفحص","Rescan");
        L("ScanMethod","طريقة الفحص","Scan method"); L("SmartLabel","ذكي","Smart"); L("StandardLabel","قياسي","Standard");
        L("Duration","الوقت المنقضي","Elapsed"); L("Speed","عنصر في الثانية","Items per second");
        L("DirectoryTitle","المجلدات","Folders"); L("Technical","تفاصيل متقدمة","Technical details");
        L("UsageTitle","شرح الأحجام","Size guide"); L("ScopeTotals","النطاق المفحوص","Scanned scope");
        L("DriveUsage","استخدام القرص","Drive usage"); L("UnitsTitle","وحدات القياس","Units");
        L("Trail","مسار التنقل","Folder path");
        L("UnitsHelp","نستخدم وحدات ثنائية. " + Ltr("1 GiB = 1,073,741,824 B") + "، بينما " + Ltr("1 GB = 1,000,000,000 B") + ". الشرطة تعني أن القيمة غير متاحة.",
           "Sizes use binary units. 1 GiB = 1,073,741,824 B and 1 GB = 1,000,000,000 B. A dash means unavailable.");
        DescribeMode();
        L("CountedTitle","المخصّص دون تكرار","Counted once"); L("LogicalTitle","حجم المحتوى","Content size");
        L("FileTitle","أسماء الملفات","File entries"); L("Coverage","المقيس من الملفات","Measured / seen");
        L("FolderTab","المجلدات","Folder contents"); L("FileTab","أكبر الملفات","Largest files"); L("Folders","شجرة المجلدات","Folders");
        L("Find","الاسم","Name"); L("FindHint","بحث بالاسم…","Search by name…"); L("Filters","عوامل التصفية","Filters");
        L("PathFilter","المسار","Path"); L("Extension","الامتداد","Extension"); L("Minimum","أدنى بايت","Min bytes");
        L("Maximum","أقصى بايت","Max bytes"); L("Since","التعديل من","Modified from"); L("To","إلى","Through");
        L("Apply","تطبيق","Apply"); L("Clear","مسح التصفية","Clear filters");
        L("UpLabel","المجلد الأعلى","Up"); L("Table","العناصر وأحجامها","Items and sizes");
        L("NextLabel","التالي","Next"); L("PrevLabel","السابق","Previous");
        L("PageLabel","رقم الصفحة","Page number");
        L("JumpHint","انتقل إلى الصفحة  "+Ltr("Ctrl+G"),"Go to page  Ctrl+G");
        L("MapKeys","افتح الخريطة بواسطة "+Ltr("Ctrl+M")+" ثم تنقّل بالأسهم وافتح العنصر بمفتاح الإدخال.",
           "Press Ctrl+M to focus the map. Use arrows to select and Enter to open.");
        L("DiagnosticsTitle","تشخيص الفحص","Diagnostics");
        L("DiagnosticsHint","تشخيص الفحص  "+Ltr("Ctrl+D"),"Scan diagnostics  Ctrl+D");
        L("PropertyTitle","الخصائص","Properties"); L("Copy","نسخ المسار","Copy path"); L("Locate","فتح الموقع","Show in folder");
        L("MapTitle","الخريطة","Map"); L("MapLabel","أكبر 18 حسب المخصّص والباقي مجمّع • انقر المجلد مرتين للدخول",
           "Top 18 by counted size + others  ·  Double-click a folder to open");
        L("Privacy","إخفاء الأسماء والمسارات والتواريخ","Hide names, paths and timestamps"); L("ExportCsv","تصدير CSV","Export CSV"); L("ExportJson","تصدير JSON","Export JSON");
        Rows.Columns[0].Header = T("الاسم","Name");
        Rows.Columns[1].Header = T("المحتوى","Logical");
        Rows.Columns[2].Header = T("المحتسب","Counted");
        Rows.Columns[3].Header = T("الحصة","Share");
        Notice.Text = T("البيانات تبقى على جهازك   •   الفحص يشمل التدفق الأساسي فقط، دون ADS.",
            "Data stays on this device   •   Default file stream only, excluding ADS.");
    }

    private int driveRequest;
    private async Task LoadDrives()
    {
        int request = ++driveRequest;
        var drives = await Task.Run(() =>
        {
            var items = new List<(string Name, long Free, long Size, string Type)>();
            try
            {
                foreach (DriveInfo info in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (info.DriveType is DriveType.Fixed or DriveType.Removable && info.IsReady)
                            items.Add((info.Name, info.TotalFreeSpace, info.TotalSize, info.DriveFormat));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return items;
        });
        if (disposed || request != driveRequest) return;
        DriveTiles.Children.Clear();
        DriveTiles.Columns = 1;
        foreach (var d in drives) DriveTiles.Children.Add(DriveButton(d.Name,d.Size,d.Free,d.Type));
        if (drives.Count == 0) DriveTiles.Children.Add(new TextBlock { Text = T("اختر مجلدًا محليًا.", "Browse for a local folder.") });
        HighlightDrive(); Fit();
    }

    private void HighlightDrive()
    {
        foreach (Button b in DriveTiles.Children.OfType<Button>())
            b.SetResourceReference(BackgroundProperty, Target.Text.Equals(b.CommandParameter as string, StringComparison.OrdinalIgnoreCase) ? "Selected" : "Surface");
    }

    private void RefreshDrives(object s, RoutedEventArgs e) => _ = LoadDrives();
    private void Choose(object s, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Multiselect = false, Title = (string)Resources["Scope"], AddToRecent = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) { Target.Text = dialog.FolderName; Analyze.Focus(); }
    }
    private void OnTargetChanged(object s, TextChangedEventArgs e)
    {
        if (Analyze == null) return;
        InputError.Visibility=Visibility.Collapsed;
        Analyze.IsEnabled = Target.Text.Trim().Length > 0;
        HighlightDrive();
    }

    private void Pane(FrameworkElement pane)
    {
        foreach (var section in new FrameworkElement[] { Results, StartPane, ProgressPane })
            section.Visibility = section == pane ? Visibility.Visible : Visibility.Collapsed;
        State.Text = "";
        Fit();
        Animate(pane);
        MotionSweep(pane==ProgressPane);
        Viewport.ScrollToTop();
    }

    private void ReleaseView()
    {
        debounce.Stop();
        projecting?.Cancel();
        snapshot = null;
        folder = null;
        view = null;
        orderedView = null;
        firstValues = firstRows = firstProjection = firstMap = null;
        DiagnosticsPanel.Children.Clear();
        Diagnostics.IsEnabled = false;
        lastTile=null;
        Rows.ItemsSource = null;
        Tree.ItemsSource = null;
        currentBranch = treeRoot = null;
        Breadcrumbs.Children.Clear();
        preparingFirstPage = false;
        TechnicalToggle.IsChecked = false;
        TechnicalDetails.Visibility = Visibility.Collapsed;
        TechnicalDetails.Text = UsageTotals.Text = UsageDrive.Text = UsageEngine.Text = "";
        Map.Children.Clear();
        Current.Text = RootLabel.Text = SelectedPath.Text = Properties.Text = ContextLabel.Text = "";
        ScopeName.Text = ItemTitle.Text = "";
        ContextLabel.ToolTip = null;
        Volatile.Write(ref latest, null);
        Redact.IsChecked = true;
        ResetFilter();
        FiltersPanel.Visibility = Visibility.Collapsed;
    }

    private void NewScan(object s, RoutedEventArgs e)
    {
        if (running != null || exporting) return;
        ReleaseView();
        Pane(StartPane);
        Localize();
        Target.Focus();
        _ = LoadDrives();
    }

    private async void Begin(object s, RoutedEventArgs e)
    {
        if (running != null || exporting) return;
        string path = Target.Text.Trim();
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/') ||
            path.AsSpan(2).IndexOfAny(":*?\"<>|") >= 0)
        {
            InputError.Visibility=Visibility.Visible;
            InputError.Text = T("اختر مسارًا محليًا كاملاً يبدأ بحرف القرص.", "Choose an absolute local path with a drive letter.");
            Target.Focus();
            return;
        }

        ReleaseView();
        int ticket = ++generation;
        using var owner = new CancellationTokenSource();
        running = owner;
        var requested = RequestedMode;
        int firstScheduled = 0;
        var dispatcher = Dispatcher;
        scanClock.Restart();
        DrawPulse();
        CancelScan.IsEnabled = true;
        Pane(ProgressPane);
        if(!Qualification)CancelScan.Focus();
        ticker.Start();
        try
        {
            var (result, root) = await Task.Run(() =>
            {
                var data = new Scanner(requested).Scan(path, owner.Token, pulse =>
                {
                    Volatile.Write(ref latest,new Update(pulse));
                    // Publish at most one early useful update. Subsequent pulses coalesce into the timer.
                    if (pulse.Stage == ScanStage.Reading && pulse.Files > 0 &&
                        Interlocked.Exchange(ref firstScheduled,1) == 0 && !dispatcher.HasShutdownStarted)
                        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        {
                            if (!disposed && generation == ticket && running == owner && firstValues == null)
                                DrawPulse();
                        });
                });
                // Discover the top-level directories on the worker, especially for wide root folders.
                var branch = new Branch(data.Root);
                _ = branch.Branches;
                return (data, branch);
            });
            if (disposed || ticket != generation) return;
            snapshot = result;
            treeRoot = root;
            folder = result.Root;
            mode = 0;
            sort = "counted";
            descending = true;
            preparingFirstPage = true;
            Pane(Results);
            Summary();
            firstValues ??= scanClock.Elapsed;
            MakeTree();
            ApplyQuery();
            if (!Qualification && Overlay.Visibility != Visibility.Visible) ByFolder.Focus();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            Pane(StartPane);
            Notice.Text = T("تعذّر فحص هذا المسار. تأكد من توفره وصلاحية قراءته.","Cannot scan this path. Check that it is available and readable.");
        }
        finally
        {
            if (!preparingFirstPage) scanClock.Stop();
            ticker.Stop();
            running = null;
            Volatile.Write(ref latest, null);
        }
    }
    private void Cancel(object s, RoutedEventArgs e)
    {
        running?.Cancel();
        CancelScan.IsEnabled = false;
        DrawPulse();
    }

    private void ShowStatus(Snapshot r)
    {
        var state = r.Cancelled ? T("فحص ملغى • نتائج جزئية","Cancelled • Partial results") :
            r.Root.Partial ? T("تغطية جزئية","Partial coverage") : T("اكتمل الفحص","Scan complete");
        if (r.Root.Issue != Issue.None) state += "   •   " + Explain(r.Root.Issue);
        State.Text = preparingFirstPage ? T("اكتمل التجميع. جارٍ إعداد العرض…","Totals ready. Preparing the view…") :
            state + "   ·   " + Ltr($"{r.Elapsed.TotalSeconds:0.###} s");
        State.SetResourceReference(ForegroundProperty,r.Cancelled || r.Root.Partial ? "Warn":"Good");
    }
    private void Summary()
    {
        var r = snapshot!;
        ShowStatus(r);
        ScopeName.Text = r.WholeVolume ? r.Root.Path : Path.GetFileName(r.Root.Path);
        RootLabel.Text = DisplayPath(r.Root.Path);
        GrandTotal.Text = Query.Bytes(r.Root.Counted);
        LogicalTotal.Text = Query.Bytes(r.Root.Logical);
        FileCount.Text = r.Files.ToString("N0");
        CoverageCount.Text = $"{r.Measured:N0} / {r.Files:N0}";
        Problems.Content = T("تنبيهات ","Issues ") + r.Issues.ToString("N0");
        SummarizeDrive(r);
        ViewHint();
    }
    private void ViewHint()
    {
        Notice.Text = T("الحصص من المخصّص المحتسب في العرض. الشرطة تعني غياب القياس.",
            "Shares use counted bytes in this view. A dash means unavailable.");
    }
}
