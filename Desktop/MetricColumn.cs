using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Masaha.Desktop;

// One pair of controls per realized cell. Rebind on recycling, without rebuilding a DataTemplate.
public sealed class MetricColumn : DataGridTextColumn
{
    protected override FrameworkElement GenerateElement(DataGridCell cell,object dataItem)
    {
        var text=(TextBlock)base.GenerateElement(cell,dataItem);
        if(SortMemberPath=="name")
        {
            var icon=new TextBlock {Style=(Style)cell.FindResource("Icon"),Margin=new Thickness(0,0,10,0)};
            var panel=new DockPanel();
            panel.Children.Add(icon);
            panel.Children.Add(text);
            void Update(object? item)
            {
                if(item is not ResultRow row) return;
                text.TextAlignment=row.Alignment;
                text.ToolTip=row.Source.Name;
                icon.Foreground=row.Color;
                icon.Text=row.Glyph;
            }
            Update(dataItem);
            panel.DataContextChanged+=(_,e)=>Update(e.NewValue);
            return panel;
        }
        var meter=new Meter { Margin=new Thickness(0,0,68,0),IsHitTestVisible=false };
        text.TextAlignment=TextAlignment.Right;
        var grid=new Grid { FlowDirection=FlowDirection.LeftToRight };
        grid.Children.Add(meter);
        grid.Children.Add(text);
        return grid;
    }

    private sealed class Meter : FrameworkElement
    {
        public Meter()
        {
            DataContextChanged+=(_,_)=>InvalidateVisual();
        }
        protected override void OnRender(DrawingContext dc)
        {
            if(DataContext is not ResultRow row || ActualWidth<=0 || row.Percent=="—") return;
            double y=(ActualHeight-6)/2;
            dc.DrawRoundedRectangle((Brush)FindResource("Line"),null,new Rect(0,y,ActualWidth,6),3,3);
            dc.DrawRoundedRectangle(row.Color,null,new Rect(0,y,ActualWidth*row.Fraction,6),3,3);
        }
    }
}
