using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Automation;
using Microsoft.Win32;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    private Node? folder;
    private Projection? view;
    private sealed record OrderedView(Node Folder, int Mode, string Sort, bool Down, Projection Projection);
    private OrderedView? orderedView;
    private CancellationTokenSource? projecting;
    private int mode, page;
    private string sort = "counted";
    private bool descending = true;
    private Filter filter = new();
    private Node? Selection => view==null ? null : (Rows.SelectedItem as ResultRow)?.Source;

    private string Explain(Issue issue) => issue switch
    {
        Issue.Denied => T("رُفض الوصول","Access denied"),
        Issue.Missing => T("المسار غير موجود","Path missing"),
        Issue.Io => T("خطأ في القراءة","Read error"),
        Issue.Changed => T("تغيّر أثناء الفحص","Changed during scan"),
        Issue.Mount => T("نقطة تحميل أو وصلة لم تُتبع","Mount or junction skipped"),
        Issue.Link => T("رابط رمزي لم يُتبع","Symbolic link skipped"),
        Issue.Reparse => T("نقطة إعادة تحليل غير مدعومة","Unsupported reparse point"),
        Issue.Cloud => T("عنصر سحابي أو غير محلي • لم يُفتح","Cloud or offline item • not opened"),
        Issue.Conflict => T("قراءات متعارضة","Conflicting readings"),
        Issue.Overflow => T("تجاوز حد الأعداد","Numeric overflow"),
        Issue.Offline => T("القرص غير متصل","Volume disconnected"),
        Issue.Unsupported => T("القياس غير مدعوم","Unsupported measurement"),
        _ => T("مقيس","Measured")
    };

    private Branch? treeRoot, currentBranch;
    private void MakeTree()
    {
        if (treeRoot?.Value != snapshot!.Root) treeRoot = new Branch(snapshot.Root);
        treeRoot.Current = true;
        currentBranch = treeRoot;
        Tree.ItemsSource = new[] { treeRoot };
    }

    private void FolderSelected(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is Branch item && snapshot != null) Navigate(item.Value);
    }

    private void Navigate(Node node)
    {
        if (Tree.SelectedItem is Branch prior && prior.Value != node) prior.Selected = false;
        if (currentBranch != null) currentBranch.Current = false;
        var chain = new Stack<Node>();
        for (Node? ancestor = node; ancestor?.Parent != null; ancestor = ancestor.Parent)
            chain.Push(ancestor);
        currentBranch = treeRoot;
        while (currentBranch != null && chain.TryPop(out var child))
        {
            currentBranch.Expanded = true;
            currentBranch = currentBranch.Branches.FirstOrDefault(b => b.Value == child);
        }
        if (currentBranch != null) currentBranch.Current = true;
        folder = node;
        mode = 0;
        ApplyQuery();
    }

    private void Trail(Node current)
    {
        Breadcrumbs.Children.Clear();
        ContextLabel.ToolTip = mode == 0 ? DisplayPath(current.Path) : null;
        if (mode != 0)
        {
            ContextLabel.Text = mode == 1 ? T("جميع الملفات في النطاق","All files in scope")
                : T("العناصر المتأثرة • لا تجمع أحجامها","Affected entries • Sizes may overlap");
            return;
        }
        ContextLabel.Text = current.Parent == null ? ScopeName.Text : current.Name;
        if (current.Parent == null) return;
        // Keep the root and parent reachable at narrow widths. Each Up exposes the next ancestor.
        void Link(Node node)
        {
            string label = node.Parent == null ? ScopeName.Text : node.Name;
            var text = new TextBlock { Text=label, MaxWidth=105, TextTrimming=TextTrimming.CharacterEllipsis,
                FlowDirection=FlowDirection.LeftToRight };
            var button = new Button { Content=text, Padding=new Thickness(5,2,5,2), MinHeight=30,
                ToolTip=DisplayPath(node.Path), CommandParameter=node };
            AutomationProperties.SetName(button,T("انتقال إلى ","Go to ") + label);
            button.SetResourceReference(ForegroundProperty,"Accent");
            button.Click += (_,_) => { Navigate(node); Rows.Focus(); };
            Breadcrumbs.Children.Add(button);
            Breadcrumbs.Children.Add(new TextBlock {Text=ar?"\uE76B":"\uE76C",FontSize=11,
                Style=(Style)FindResource("Icon"),Foreground=ColorOf("Muted")});
        }
        Link(snapshot!.Root);
        if (current.Parent.Parent != null)
        {
            if (current.Parent.Parent.Parent != null)
                Breadcrumbs.Children.Add(new TextBlock {Text="…", Margin=new Thickness(6,0,2,0),Style=(Style)FindResource("Hint")});
            Link(current.Parent);
        }
    }

    private void ModeClick(object s, RoutedEventArgs e)
    {
        mode = s == Largest ? 1 : s == Problems ? 2 : 0;
        sort = mode == 1 ? "logical" : "counted";
        descending = true;
        ApplyQuery();
    }
    private void SwitchPanel(object s, RoutedEventArgs e) => Panels();
    private void Panels()
    {
        Fit();
        bool details = ShowDetails.IsChecked == true;
        Details.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        TreeBox.Visibility = ShowTree.IsChecked == true && mode == 0 && (!details || Sheet.Width >= 1100) ? Visibility.Visible : Visibility.Collapsed;
        MapBox.Visibility = Divider.Visibility = ShowMap.IsChecked == true && mode != 2 ? Visibility.Visible : Visibility.Collapsed;
        ShowTree.IsEnabled = mode == 0 && (!details || Sheet.Width >= 1100);
        ShowMap.IsEnabled = mode != 2;
        MapRow.MinHeight = MapBox.Visibility==Visibility.Visible ? 96 : 0;
        MapRow.Height = new GridLength(MapRow.MinHeight==0 ? 0 : Math.Min(mapHeight,Math.Max(98,Sheet.Height-588)));
        SizeTable();
        DrawMap();
    }

    private void UpClick(object s, RoutedEventArgs e) { if (folder?.Parent is Node n) Navigate(n); }
    private void ActivateRow(object s, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Rows, e.OriginalSource as DependencyObject) is DataGridRow) Activate();
    }
    private void Activate()
    {
        if (Selection is not Node n) return;
        if (n.IsDirectory && mode == 0 && n.Issue == Issue.None) Navigate(n);
        else { ShowDetails.IsChecked = true; Panels(); SelectedPath.Focus(); }
    }

    private void Keys(object s, KeyEventArgs e)
    {
        if (Overlay.Visibility==Visibility.Visible)
        {
            if(e.Key==Key.Escape) {CloseOverlay(this,e);e.Handled=true;}
            else if(e.Key==Key.Enter && FiltersPanel.IsKeyboardFocusWithin && e.OriginalSource is TextBox)
            { ApplyFilters(this,e); e.Handled=true; }
            return;
        }
        if (e.Key == Key.Escape && running != null) { Cancel(this,e); e.Handled = true; }
        else if (e.Key == Key.Enter && Target.IsKeyboardFocusWithin && Analyze.IsEnabled) { Begin(this,e); e.Handled = true; }
        else if (snapshot != null)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Search.Focus(); Search.SelectAll(); }
            else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control && Diagnostics.IsEnabled)
                OpenDiagnostics(this,e);
            else if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control && PageChooser.Visibility == Visibility.Visible)
            { PageNumber.Focus(); PageNumber.SelectAll(); }
            else if (e.Key == Key.Enter && PageNumber.IsKeyboardFocusWithin) JumpClick(this,e);
            else if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Control && MapBox.Visibility==Visibility.Visible)
                MapBox.Focus();
            else if (MapBox.IsKeyboardFocused && MapKey(e.Key)) { }
            else if (e.Key == Key.F5) Begin(this,e);
            else if (e.Key == Key.Enter && Rows.IsKeyboardFocusWithin) Activate();
            else if (e.Key == Key.Back && Rows.IsKeyboardFocusWithin && mode == 0) UpClick(this,e);
            else if (e.Key == Key.Enter && FiltersPanel.IsKeyboardFocusWithin) ApplyFilters(this,e);
            else return;
            e.Handled = true;
        }
    }

    private void FilterClick(object s, RoutedEventArgs e)
    {
        FilterError.Text="";
        Dialog(FiltersPanel);
    }
    private void ResetFilter()
    {
        filter = new();
        Search.Clear(); PathBox.Clear(); ExtBox.Clear(); MinBox.Clear(); MaxBox.Clear(); FromBox.Clear(); ToBox.Clear();
        debounce.Stop();
    }
    private void SearchChanged(object s, TextChangedEventArgs e)
    {
        Placeholder.Visibility = Search.Text.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot == null) return;
        debounce.Stop();
        debounce.Start();
    }
    private void ClearFilters(object s, RoutedEventArgs e)
    {
        ResetFilter();
        CloseOverlay(this,e);
        Summary();
        ApplyQuery();
    }
    private void ApplyFilters(object s, RoutedEventArgs e)
    {
        long? Size(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null :
            long.Parse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
        DateTime? Date(TextBox box, bool through = false) => string.IsNullOrWhiteSpace(box.Text) ? null :
            DateTime.ParseExact(box.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal)
                .AddDays(through ? 1 : 0).ToUniversalTime();
        try
        {
            var next = new Filter(Search.Text.Trim(), PathBox.Text.Trim(), ExtBox.Text.Trim(), Size(MinBox), Size(MaxBox),
                Date(FromBox), Date(ToBox,true));
            if (next.Min > next.Max || next.FromUtc >= next.UntilUtc) throw new FormatException();
            filter = next;
            CloseOverlay(this,e);
            Summary();
            ApplyQuery();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            FilterError.Text = T("تحقق من ترتيب الحدود. استخدم أعداد بايت صحيحة وتواريخ YYYY-MM-DD.",
                "Check the range. Use whole bytes and dates in YYYY-MM-DD format.");
        }
    }

    private void SortRows(object s, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string key = e.Column.SortMemberPath;
        descending = sort == key ? !descending : key != "name";
        sort = key;
        ApplyQuery();
    }

    private async void ApplyQuery(bool searchOnly=false)
    {
        if (snapshot is not Snapshot data || folder is not Node current) return;
        projecting?.Cancel();
        using var owner = new CancellationTokenSource();
        projecting = owner;
        int tab = mode;
        string ordering = sort;
        bool down = descending;
        Filter active = filter with { Name = Search.Text.Trim() };
        // Retain one unfiltered ordering for this exact immutable folder and tab.
        if (orderedView != null && (orderedView.Folder != current || orderedView.Mode != tab ||
            orderedView.Sort != ordering || orderedView.Down != down))
            orderedView = null;
        var baseline = orderedView?.Projection;
        bool unfiltered = active == new Filter();
        if(!searchOnly)
        {
        foreach (var b in new[] { ByFolder,Largest,Problems })
        {
            bool on = b == (mode == 1 ? Largest : mode == 2 ? Problems : ByFolder);
            b.SetResourceReference(BackgroundProperty, on ? "Selected" : "Base");
            b.SetResourceReference(ForegroundProperty, on ? "SelInk" : "Ink");
            b.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
        }
        Up.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        Up.IsEnabled = current.Parent != null;
        Trail(current);
        }
        lastTile=null;
        view = null;
        if(searchOnly || Rows.Items.Count > 0)
        {
            // Keep realized cell containers while the worker runs. Never interact with stale rows.
            Rows.Visibility=Visibility.Hidden;
            DisplaySelection();
            Map.Children.Clear();
        }
        else Rows.ItemsSource = null;
        Range.Text = "";
        Next.IsEnabled = Previous.IsEnabled = false;
        PageChooser.Visibility = Visibility.Collapsed;
        Empty.Text = T("جارٍ إعداد العرض…","Preparing view…");
        if(!searchOnly) Panels();
        try
        {
            var startProjection = scanClock.Elapsed;
            var projection = baseline != null && unfiltered ? baseline : await Task.Run(() =>
                baseline == null ? Projection.Create(data,current,tab,active,ordering,down,owner.Token)
                                 : baseline.Narrow(data,current,tab,active,ordering,down,owner.Token));
            if (disposed || owner.IsCancellationRequested || projecting != owner || snapshot != data) return;
            if (preparingFirstPage) firstProjection = scanClock.Elapsed - startProjection;
            if (unfiltered) orderedView = new(current,tab,ordering,down,projection);
            view = projection;
            page = 0;
            ShowPage();
            Rows.Visibility=Visibility.Visible;
            if (preparingFirstPage)
            {
                firstRows = scanClock.Elapsed;
                scanClock.Stop();
                preparingFirstPage = false;
                ShowStatus(data);
                Diagnostics.IsEnabled = true;
            }
        }
        catch (Exception ex) when (owner.IsCancellationRequested && ex is OperationCanceledException or InvalidOperationException) { }
        finally { if (projecting == owner) projecting = null; }
    }

    private void PageClick(object s, RoutedEventArgs e)
    {
        if (view == null) return;
        int requested = page + (s == Next ? 1 : -1);
        if ((uint)requested >= PageTotal) return;
        page = requested;
        ShowPage();
    }

    private string? pageWarning;
    private int PageTotal => view == null || view.Items.Count == 0 ? 0 : 1 + (view.Items.Count - 1)/Projection.PageSize;
    private void JumpClick(object sender, RoutedEventArgs e)
    {
        if (view == null || PageTotal < 2) return;
        string digits = string.Concat(PageNumber.Text.Trim().Select(c => c is >= '٠' and <= '٩'
            ? (char)('0' + c - '٠') : c is >= '۰' and <= '۹' ? (char)('0' + c - '۰') : c));
        if (!int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out int number) || number < 1 || number > PageTotal)
        {
            Notice.Text = pageWarning = T("أدخل صفحة بين 1 و","Enter a page from 1 to ") + Ltr($"{PageTotal:N0}") + ".";
            PageNumber.Focus();
            PageNumber.SelectAll();
            return;
        }
        page = number - 1;
        ShowPage();
        Rows.Focus();
    }

    private bool selecting;
    private void ShowPage(Node? select = null)
    {
        if (view == null) return;
        if (Notice.Text == pageWarning) ViewHint();
        pageWarning = null;
        int first = page * Projection.PageSize;
        int count = view.Items.Count;
        var list = new List<ResultRow>(Math.Min(Projection.PageSize, count - first));
        for (int i = first; i < Math.Min(first + Projection.PageSize, count); i++)
        {
            var n = view.Items[i];
            string title = n.Name;
            if (n.Issue != Issue.None) title = Explain(n.Issue) + "  ·  " + title;
            else if (n.Partial) title += T("  (جزئي)","  (partial)");
            if (n.Alias) title += T("  (رابط)","  (link)");
            list.Add(new(n,title,Query.Bytes(n.Logical),Query.Bytes(n.Counted),view.Percent(n),
                Glyph(n),Hue(n), (double)(Query.Share(n.Counted,view.Total) ?? 0m)/100,
                ar ? TextAlignment.Right : TextAlignment.Left));
        }
        selecting=true;
        Rows.ItemsSource = list;
        // WPF clears each column's direction when ItemsSource changes.
        foreach (var c in Rows.Columns)
            c.SortDirection = c.SortMemberPath == sort ?
                descending ? ListSortDirection.Descending : ListSortDirection.Ascending : null;
        Previous.IsEnabled = page > 0;
        Next.IsEnabled = first + list.Count < count;
        PageChooser.Visibility = PageTotal > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (PageTotal > 1)
        {
            PageNumber.Text = (page + 1).ToString(CultureInfo.InvariantCulture);
            PageCount.Text = "/ " + PageTotal.ToString("N0");
        }
        Empty.Text = count == 0 ? T("لا توجد عناصر مطابقة","No matching entries") : "";
        if (count == 0 && mode == 0 && folder is { Partial:true } f)
            Empty.Text = f.Issue != Issue.None ? Explain(f.Issue) : T("الفحص غير مكتمل","Scan incomplete");
        Range.Text = (count == 0 ? "0" : Ltr($"{first+1:N0}–{first+list.Count:N0} / {count:N0}")) +
            (filter != new Filter() || Search.Text.Trim().Length != 0 ? T("  •  تصفية نشطة","  •  Filtered") : "") +
            (mode != 2 ? "  ·  " + Ltr(Query.Bytes(view.Total)) + (view.Incomplete || snapshot!.Cancelled ? T(" جزئي"," partial") : "") : "");
        Rows.SelectedItem = list.FirstOrDefault(r => r.Source == select) ?? list.FirstOrDefault();
        selecting=false;
        if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        DrawMap();
        DisplaySelection();
    }

    private void RowChanged(object s, SelectionChangedEventArgs e) { if(!selecting) { DisplaySelection(); HighlightMap(); } }
    private void ToggleTechnical(object s, RoutedEventArgs e)
    {
        TechnicalDetails.Visibility = TechnicalToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DisplaySelection();
        if (TechnicalToggle.IsChecked == true) TechnicalDetails.BringIntoView();
    }
    private void DisplaySelection()
    {
        if (CopyButton == null) return;
        SelectedPath.Text = Selection?.Path ?? "";
        Properties.Text = "";
        TechnicalDetails.Text = "";
        TechnicalToggle.Visibility = Selection == null ? Visibility.Collapsed : Visibility.Visible;
        CopyButton.IsEnabled = Selection != null;
        Location.IsEnabled = Selection is { Issue: Issue.None } n1 && n1.Parent != null;
        ItemTitle.Text = Selection?.Name ?? "—";
        ItemIcon.Text = Selection is Node item ? Glyph(item) : "";
        if (Selection is not Node n) return;
        ItemIcon.Foreground = Hue(n);
        string Metric(long? x) => x == null ? T("غير متاح","Unavailable") : Ltr($"{x:N0}\u00a0B");
        string label = n.Issue == Issue.None && n.Partial ? T("قياس جزئي","Partial reading") : Explain(n.Issue);
        var lines = new List<string> {
            label,
            T("المحتوى  ","Logical  ") + Metric(n.Logical),
            T("المحتسب  ","Counted  ") + Metric(n.Counted)
        };
        if (n.Alias || n.Links > 1) lines.Add(T("قد لا يؤدي حذف اسم واحد إلى تحرير المساحة.","Removing one name may free no space."));
        Properties.Text = string.Join("\n",lines);
        if (TechnicalToggle.IsChecked != true) return;
        lines.Clear();
        lines.Add(T("المخصّص قبل استبعاد التكرار  ","Raw allocation  ") + Metric(n.Allocated));
        if (n.ModifiedUtc is DateTime t) lines.Add(T("آخر تعديل محلي\n","Modified locally\n") + Ltr(t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")));
        if (n.Attributes.HasFlag(FileAttributes.SparseFile)) lines.Add(T("ملف متناثر","Sparse file"));
        if (n.Attributes.HasFlag(FileAttributes.Compressed)) lines.Add(T("مضغوط","Compressed"));
        if (n.Links > 1)
        {
            lines.Add(T("عدد الروابط على الوحدة  ","Links on volume  ") + n.Links);
        }
        if (n.Owner != null) lines.Add(T("أول ظهور  ","First appearance  ") + "\u2066" + DisplayPath(n.Owner.Path) + "\u2069");
        lines.Add(T("المساحة القابلة للتحرير غير مقدّرة.","Reclaimable space is not estimated."));
        TechnicalDetails.Text = string.Join("\n",lines);
    }
    private void CopyPath(object s, RoutedEventArgs e)
    {
        if (Selection is not Node n) return;
        try { Clipboard.SetText(n.Path); Notice.Text = T("نُسخ المسار إلى الحافظة.","Path copied to clipboard."); }
        catch (System.Runtime.InteropServices.ExternalException) { Notice.Text = T("الحافظة غير متاحة.","Clipboard unavailable."); }
    }
    private void OpenLocation(object s, RoutedEventArgs e)
    {
        if (Selection is not { Issue: Issue.None, Parent: not null } n) return;
        try { FileActions.Reveal(n); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
        { Notice.Text = T("تعذّر فتح الموقع بأمان. أعد الفحص.","Could not safely reveal the location. Rescan the folder."); }
    }

    private async void Export(object s, RoutedEventArgs e)
    {
        if (snapshot is not Snapshot scan || exporting) return;
        bool json = s == Json, hide = Redact.IsChecked == true;
        string extension = json ? ".json" : ".csv";
        var dialog = new SaveFileDialog { AddToRecent = false, AddExtension = true, DefaultExt = extension, Filter = json ? "JSON|*.json" : "CSV|*.csv",
            Title = T("حفظ الفحص الكامل في ملف جديد فقط","Export complete scan to a new file only"),
            FileName = Identity.Product+"-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + extension };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        CloseOverlay(this,e);
        var output = dialog.FileName;
        exporting = true;
        ExportPanel.IsEnabled = ChangeScope.IsEnabled = Rescan.IsEnabled = Csv.IsEnabled = Json.IsEnabled = false;
        Notice.Text = T("جارٍ التصدير…","Exporting…");
        try
        {
            await Task.Run(() => Report.Write(output,scan,hide,json));
            Notice.Text = hide ? T("حُفظ الفحص دون الأسماء والمسارات والتواريخ.","Exported without names, paths or timestamps.") :
                T("حُفظ الفحص متضمنًا الأسماء والمسارات. راجعه قبل مشاركته.","Report includes names and paths. Review before sharing.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Notice.Text = T("فشل التصدير. قد يبقى ملف ناقص. اختر اسمًا جديدًا ومجلدًا محليًا عاديًا وتحقق من المساحة.",
                "Export failed. A partial file may remain. Check free space and choose a new name in an ordinary local folder.");
        }
        finally
        {
            exporting = false;
            ExportPanel.IsEnabled = ChangeScope.IsEnabled = Rescan.IsEnabled = Csv.IsEnabled = Json.IsEnabled = true;
        }
    }
}
