using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Automation;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    private IInputElement? previous;
    private double mapHeight = 220;
    private bool Animations => Motion.IsChecked == true && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    private Brush ColorOf(string key) => (Brush)Resources[key];

    private void Animate(FrameworkElement e)
    {
        if (!Animations) return;
        e.BeginAnimation(OpacityProperty,new DoubleAnimation(.46,1,TimeSpan.FromMilliseconds(130))
            { FillBehavior=FillBehavior.Stop });
    }
    private void MotionSweep(bool active)
    {
        Sweep.BeginAnimation(OpacityProperty,null);
        if(active && Animations) Sweep.BeginAnimation(OpacityProperty,new DoubleAnimation(.28,1,TimeSpan.FromMilliseconds(720))
            { AutoReverse=true,RepeatBehavior=RepeatBehavior.Forever });
    }
    private void SizeTable()
    {
        if(Rows.ActualWidth<1) return;
        bool tight=Rows.ActualWidth<650;
        int length=tight?94:119, percent=tight?107:157;
        if(Rows.Columns[1].Width.Value==length && Math.Abs(Rows.Columns[0].Width.Value-(Rows.ActualWidth-2*length-percent-24))<.1) return;
        Rows.Columns[1].Width=Rows.Columns[2].Width=new DataGridLength(length);
        Rows.Columns[3].Width=new DataGridLength(percent);
        Rows.Columns[0].Width=new DataGridLength(Math.Max(127,Rows.ActualWidth-2*length-percent-24));
    }
    private void RememberMap()
    {
        if(MapRow.ActualHeight>=96) mapHeight=MapRow.ActualHeight;
    }
    private void OpenSettings(object s,RoutedEventArgs e) => Dialog(Settings);
    private void OpenExport(object s,RoutedEventArgs e)
    {
        Redact.IsChecked = true;
        Dialog(ExportOptions);
    }
    private void HideDetails(object s,RoutedEventArgs e)
    {
        ShowDetails.IsChecked=false; Panels(); ShowDetails.Focus();
    }
    private void OpenAbout(object sender,RoutedEventArgs e)
    {
        var assembly=typeof(Workspace).Assembly;
        var version=System.Diagnostics.FileVersionInfo.GetVersionInfo(assembly.Location);
        ReleaseNumber.Text=$"{version.ProductVersion}    ·    {version.FileVersion}";
        Dialog(AboutPanel);
    }
    private void Dialog(StackPanel panel)
    {
        previous=Keyboard.FocusedElement;
        foreach(var p in new[]{Settings,ExportOptions,FiltersPanel,UsagePanel,DiagnosticsPanel,AboutPanel})
            p.Visibility=panel==p ? Visibility.Visible:Visibility.Collapsed;
        OverlayCard.MaxWidth=panel==DiagnosticsPanel?664:540;
        Overlay.Visibility=Visibility.Visible;
        OverlayScroll.ScrollToTop();
        RefreshOverlay();
        Viewport.IsEnabled=false;
        Animate(Overlay);
        if(Qualification)return; // never activate an invisible test window
        if(panel==FiltersPanel) PathBox.Focus(); else ClosePanel.Focus();
    }
    private void RefreshOverlay()
    {
        PanelTitle.Text=(string)Resources[Settings.Visibility==Visibility.Visible ? "PrefsTitle" :
            ExportOptions.Visibility==Visibility.Visible ? "ExportLabel":
            UsagePanel.Visibility==Visibility.Visible ? "UsageTitle":
            AboutPanel.Visibility==Visibility.Visible ? "AboutTitle":
            DiagnosticsPanel.Visibility==Visibility.Visible ? "DiagnosticsTitle":"Filters"];
        Motion.IsEnabled=SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
    }
    private void CloseOverlay(object s,RoutedEventArgs e)
    {
        Overlay.Visibility=Visibility.Collapsed;
        DiagnosticsPanel.Children.Clear();
        DiagnosticsPanel.Visibility=Visibility.Collapsed;
        FiltersPanel.Visibility=Visibility.Collapsed;
        Viewport.IsEnabled=true;
        if(Qualification){previous=null;MotionSweep(running!=null);return;}
        if(previous is UIElement el && el.IsVisible && el.IsEnabled) Keyboard.Focus(previous);
        else if (snapshot != null) ByFolder.Focus();
        else if (running != null) CancelScan.Focus();
        else Target.Focus();
        previous=null;
        MotionSweep(running!=null);
    }

    private Button DriveButton(string name,long size,long free,string format)
    {
        double ratio=size==0?0:Math.Clamp((size-free)/(double)size,0,1);
        string percent=ratio.ToString("P0",System.Globalization.CultureInfo.InvariantCulture);
        var grid=new DockPanel { LastChildFill=true, Margin=new Thickness(4) };
        var ring=new Grid { Width=94,Height=94,FlowDirection=FlowDirection.LeftToRight };
        var track=new System.Windows.Shapes.Ellipse { StrokeThickness=9,Margin=new Thickness(2) };
        track.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"Line");
        ring.Children.Add(track);
        if(ratio>0)
        {
            double theta=Math.Min(.99999,ratio)*2*Math.PI;
            var arc=new ArcSegment(new Point(47+40.5*Math.Sin(theta),47-40.5*Math.Cos(theta)),
                new Size(40.5,40.5),0,ratio>.5,SweepDirection.Clockwise,true);
            var path=new System.Windows.Shapes.Path { StrokeThickness=9, StrokeStartLineCap=PenLineCap.Round,
                StrokeEndLineCap=PenLineCap.Round,Data=new PathGeometry([new PathFigure(new Point(47,6.5),[arc],false)]) };
            path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"Accent");
            ring.Children.Add(path);
        }
        ring.Children.Add(new TextBlock {Text=percent,VerticalAlignment=VerticalAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Center,FontSize=18, FontWeight=FontWeights.SemiBold});
        grid.Children.Add(ring);
        var values=new StackPanel { Margin=new Thickness(26,0,0,0),VerticalAlignment=VerticalAlignment.Center };
        var heading=new StackPanel {Orientation=Orientation.Horizontal};
        heading.Children.Add(new TextBlock { Text="\uEDA2",Style=(Style)FindResource("Icon")});
        heading.Children.Add(new TextBlock { Text=T("قرص محلي","Local drive")+"   "+Ltr(name)+"   ·   "+format,
            FontSize=17,Margin=new Thickness(10,0,0,0)});
        values.Children.Add(heading);
        var stats=new System.Windows.Controls.Primitives.UniformGrid {Columns=3,Margin=new Thickness(0,12,0,0)};
        string description=name+" "+format;
        foreach(var (text,number) in new[]{(T("السعة","Capacity"),size),(T("المستخدم","Used"),size-free),(T("المتاح","Available"),free)})
        {
            var cell=new StackPanel { Margin=new Thickness(12,0,0,0) };
            cell.Children.Add(new TextBlock{Text=text,Style=(Style)FindResource("Hint"),FontWeight=FontWeights.Normal});
            cell.Children.Add(new TextBlock{Text=Ltr(Query.Bytes(number)), FontSize=18,Margin=new Thickness(0,2,0,0)});
            description+=" "+text+" "+Query.Bytes(number);
            stats.Children.Add(cell);
        }
        values.Children.Add(stats);grid.Children.Add(values);
        var b=new Button {Content=grid,CommandParameter=name,HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Padding=new Thickness(17,12,17,12),HorizontalAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetName(b,description);
        b.Click+=(_,_)=>{ Target.Text=name;Analyze.Focus(); };
        return b;
    }

    // A folder takes the hue of its largest immediate allocated child when that child is a file.
    private enum Kind { Folder, Video, Image, Audio, Document, Archive, Code, Other }
    private static Kind KindOf(Node node) => node.IsDirectory ? Kind.Folder :
        Path.GetExtension(node.Name).ToLowerInvariant() switch
        {
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" => Kind.Video,
            ".png" or ".psd" or ".jpg" or ".heic" or ".webp" or ".gif" or ".jpeg" or ".svg" => Kind.Image,
            ".wav" or ".aac" or ".mp3" or ".ogg" or ".flac" => Kind.Audio,
            ".pdf" or ".docx" or ".txt" or ".csv" or ".xlsx" or ".pptx" or ".md" => Kind.Document,
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => Kind.Archive,
            ".js" or ".py" or ".cs" or ".json" or ".html" or ".xml" => Kind.Code,
            _=>Kind.Other
        };
    private static string Glyph(Node n) => KindOf(n) switch
    {
        Kind.Folder=>"\uE8B7",Kind.Video=>"\uE714",Kind.Audio=>"\uE8D6",Kind.Image=>"\uE91B",
        Kind.Archive=>"\uF012",Kind.Code=>"\uE943",_=>"\uE8A5"
    };
    private static readonly string[] colors=["#566ACC","#9753BD","#167DAD","#02816C","#5367C2","#B45D20","#AC486D","#5C7085"];
    private static readonly string[] pale=["#D8DFFF","#ECD9FF","#C8EAFB","#C4EEE4","#DCE5FF","#FBE2CB","#FAD6E4","#DAE3EA"];
    private static readonly string[] deep=["#343F71","#54396E","#214D69","#174F49","#344470","#68432A","#67334C","#334454"];
    private static readonly Brush[][] swatches = new[]{colors,pale,deep}.Select(set=>set.Select(s=>
    {
        var b=new SolidColorBrush((Color)ColorConverter.ConvertFromString(s));b.Freeze();return (Brush)b;
    }).ToArray()).ToArray();
    private Brush Hue(Node? n,bool tile=false)
    {
        if(SystemParameters.HighContrast) return ColorOf(tile?"Surface":"Ink");
        Kind kind=n==null?Kind.Other:KindOf(n);
        if(n is {IsDirectory:true} && n.Children.Count is >0 and <=2048)
        {
            Node? largest=n.Children.MaxBy(child=>child.Counted??-1);
            if(largest!=null) kind=KindOf(largest);
        }
        return swatches[tile?(dark?2:1):(dark?1:0)][(int)kind];
    }
}
