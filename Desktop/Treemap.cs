using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Automation;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    private Node? lastTile;
    private long lastTap;
    private sealed record Tile(Node? Item, long Bytes);
    private void MapResize(object s, SizeChangedEventArgs e) => DrawMap();
    private bool IsSelectedTile(Node? item) => item != null ? item == Selection :
        Selection?.Counted > 0 && view != null && !view.Largest.Contains(Selection);
    private void ChooseTile(Node node)
    {
        int index = view?.RowIndex(node) ?? -1;
        if (index < 0) return;
        if (index / Projection.PageSize == page)
        {
            Rows.SelectedIndex = index % Projection.PageSize;
            if (Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        }
        else
        {
            page = index / Projection.PageSize;
            ShowPage(node);
        }
    }

    private bool MapKey(Key key)
    {
        if (view == null || view.Largest.Count == 0 || view.Total is not > 0) return false;
        var items = view.Largest;
        int here = Selection == null ? -1 : items.IndexOf(Selection);
        if (key == Key.Enter)
        {
            if (Selection != null) Activate(); else ChooseTile(items[0]);
            return true;
        }
        int destination = key switch
        {
            Key.Home => 0,
            Key.End => items.Count - 1,
            Key.Right or Key.Down => (here + 1) % items.Count,
            Key.Left or Key.Up => here <= 0 ? items.Count - 1 : here - 1,
            _ => -1
        };
        if (destination < 0) return false;
        ChooseTile(items[destination]);
        return true;
    }

    private void SetGroupValue(TextBlock label, Node? item)
    {
        label.Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        label.Text = item == null ? "" : T("المحدّد في المجموعة  ","Selected in group  ") + Ltr(item.Name) +
            "   ·   " + Ltr(Query.Bytes(item.Counted));
    }

    private void HighlightMap()
    {
        if (MapBox.Visibility != Visibility.Visible) return;
        foreach (var block in Map.Children.OfType<Border>())
        {
            bool selected = IsSelectedTile(block.Tag as Node);
            if (block.Tag == null && block.Child is StackPanel group &&
                group.Children.OfType<TextBlock>().LastOrDefault() is { Tag: "GroupedSelection" } label)
                SetGroupValue(label,selected ? Selection : null);
            if (selected == (block.BorderThickness.Left == 3)) continue;
            block.BorderThickness = new Thickness(selected ? 3 : 1);
            block.SetResourceReference(Border.BorderBrushProperty,
                SystemParameters.HighContrast || selected ? "Ink" : block.IsMouseOver ? "Accent" : "Surface");
        }
    }
    private void DrawMap()
    {
        if (Map == null || MapBox.Visibility != Visibility.Visible) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        Map.Children.Clear();
        if (view == null || Map.ActualWidth <= 0 || Map.ActualHeight <= 0) return;
        if (view.Total is not > 0)
        {
            Map.Children.Add(new TextBlock { Text = T("لا يوجد تخصيص موجب مقيس لعرضه.","No positive measured allocation to display."), Width=Map.ActualWidth,TextAlignment=TextAlignment.Center,FlowDirection=FlowDirection,Foreground=ColorOf("Muted"),Margin=new Thickness(0,Math.Max(0,Map.ActualHeight/2-10),0,0) });
            return;
        }
        var tiles = view.Largest.Select(n => new Tile(n,n.Counted!.Value)).ToList();
        long rest = view.Total.Value - tiles.Sum(t => t.Bytes);
        if (rest > 0) tiles.Add(new(null,rest));
        Split(tiles,0,tiles.Count,view.Total.Value,new Rect(0,0,Map.ActualWidth,Map.ActualHeight));
        if (snapshot != null) firstMap ??= System.Diagnostics.Stopwatch.GetElapsedTime(start);
    }

    private void Split(List<Tile> tiles,int start,int end,long weight,Rect rect)
    {
        if (end-start == 1)
        {
            var tile = tiles[start];
            if (rect.Width <= 0 || rect.Height <= 0) return;
            double gap = Math.Min(rect.Width,rect.Height) < 5 ? 0 : 1;
            bool selected = IsSelectedTile(tile.Item);
            string title = tile.Item?.Name ?? (T("بقية العناصر","Other entries") + "  " + Ltr($"({view!.OtherPositiveEntries:N0})"));
            string size = Query.Bytes(tile.Bytes);
            string share=view!.Share(tile.Bytes);
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,3,10,3) };
            if (rect.Width >= 68 && rect.Height >= 35)
                stack.Children.Add(new TextBlock { Text = title, FontSize=rect.Width>180 && rect.Height>90?16:13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (rect.Width >= 104 && rect.Height >= 60)
                stack.Children.Add(new TextBlock { Text = Ltr(size+(rect.Width>178 && share!=""?"    ·    "+share:"")), FontSize = 12, FlowDirection=FlowDirection.LeftToRight, TextAlignment=ar?TextAlignment.Right:TextAlignment.Left, Margin=new Thickness(0,4,0,0),TextTrimming=TextTrimming.CharacterEllipsis });
            if (tile.Item == null && rect.Width >= 220 && rect.Height >= 98)
            {
                var label = new TextBlock { Tag="GroupedSelection",FontWeight=FontWeights.SemiBold,
                    Margin=new Thickness(0,8,0,0), TextTrimming=TextTrimming.CharacterEllipsis };
                SetGroupValue(label,selected ? Selection : null);
                stack.Children.Add(label);
            }
            var block = new Border
            {
                Child = stack, Width = rect.Width - 2*gap, Height = rect.Height - 2*gap, CornerRadius = new CornerRadius(Math.Min(8,Math.Min(rect.Width,rect.Height)/5)*gap),
                BorderThickness = new Thickness(selected ? 3 : 1), ToolTip = title + "\n" + size+"  "+share, ClipToBounds = true,
                Cursor = tile.Item == null ? Cursors.Arrow : Cursors.Hand, Tag = tile.Item
            };
            bool high = SystemParameters.HighContrast;
            AutomationProperties.SetName(block,title + "  " + size + "  " + share);
            block.Background = Hue(tile.Item,true);
            block.SetResourceReference(Border.BorderBrushProperty, high || selected ? "Ink" : "Surface");
            if (tile.Item is Node node)
            {
                if (!high)
                {
                    block.MouseEnter+=(_,_)=>{ if(!IsSelectedTile(node)) block.SetResourceReference(Border.BorderBrushProperty,"Accent"); };
                    block.MouseLeave+=(_,_)=>{ if(!IsSelectedTile(node)) block.SetResourceReference(Border.BorderBrushProperty,"Surface"); };
                }
                block.MouseLeftButtonDown += (_, e) =>
                {
                    if (view == null) return;
                    long now=Environment.TickCount64;
                    if(node.IsDirectory && node.Issue==Issue.None && mode==0 && node==lastTile && now-lastTap<=450)
                    {
                        lastTile=null; e.Handled=true; Navigate(node); return;
                    }
                    lastTile=node; lastTap=now;
                    ChooseTile(node);
                    Rows.Focus();
                    e.Handled = true;
                };
            }
            Canvas.SetLeft(block,rect.Left+gap);
            Canvas.SetTop(block,rect.Top+gap);
            Map.Children.Add(block);
            return;
        }
        int boundary = start+1;
        long left = tiles[start].Bytes;
        while (boundary < end-1 && left < weight/2.0 &&
               Math.Abs(left + tiles[boundary].Bytes - weight/2.0) < weight/2.0 - left)
            left += tiles[boundary++].Bytes;
        double fraction = (double)left / weight;
        bool horizontal = rect.Width >= rect.Height;
        double w = horizontal ? rect.Width * fraction : rect.Width;
        double h = horizontal ? rect.Height : rect.Height * fraction;
        Split(tiles,start,boundary,left,new Rect(rect.X,rect.Y,w,h));
        var second = horizontal ? new Rect(rect.X+w,rect.Y,Math.Max(0,rect.Width-w),rect.Height) :
            new Rect(rect.X,rect.Y+h,rect.Width,Math.Max(0,rect.Height-h));
        Split(tiles,boundary,end,weight-left,second);
    }
}
