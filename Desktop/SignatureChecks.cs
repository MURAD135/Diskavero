using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    // Explicit, redirected qualification session. Render only this process's test
    // view with a synthetic capacity card. No desktop capture, user input or file output.
    private async Task InspectIdentity(Window host)
    {
        string phase="guard";
        try
        {
            Console.WriteLine($"guard={CanQualify()} active={host.IsActive} highContrast={SystemParameters.HighContrast} title={host.Title==Identity.Product+"   •   "+Identity.Summary}");
            if(!Qualification || !CanQualify() || host.IsActive || SystemParameters.HighContrast ||
                host.Title!=Identity.Product+"   •   "+Identity.Summary)throw new InvalidOperationException();
            phase="style";
            Motion.IsChecked=false;
            foreach(bool arabic in new[]{true,false})
            foreach(bool night in new[]{false,true})
            {
                ar=arabic; dark=night; ApplyStyle(); Localize();
                DriveTiles.Children.Clear();
                DriveTiles.Columns=1;
                DriveTiles.Children.Add(DriveButton(@"X:\",512L<<30,230L<<30,"NTFS"));
                foreach(int width in new[]{1280,860})
                {
                    phase="layout";
                    host.Width=width;
                    host.Height=width==860 ? 640 : 880;
                    await Task.Delay(170);
                    Fit();UpdateLayout();
                    var expected=arabic ? "تطوير: "+Identity.ArabicAuthor : "Developed by "+Identity.Author;
                    var point=DeveloperSignature.TranslatePoint(new Point(0,0),this);
                    if(Target.Text.Length!=0 || snapshot!=null || host.IsActive || !DeveloperSignature.IsVisible ||
                        DeveloperSignature.Focusable || DeveloperSignature.Text!=expected ||
                        new TextBlockAutomationPeer(DeveloperSignature).GetName()!=expected ||
                        (FlowDirection==FlowDirection.RightToLeft)!=arabic ||
                        Theme.ActualWidth<95 || LanguageButton.ActualWidth<105 ||
                        (string)Theme.Content!=(night?(arabic?"فاتح":"Light"):(arabic?"داكن":"Dark")) ||
                        point.X<0 || point.X+DeveloperSignature.ActualWidth>ActualWidth ||
                        point.Y<0 || point.Y+DeveloperSignature.ActualHeight>80 || Viewport.HorizontalOffset!=0 ||
                        Viewport.VerticalOffset!=0 || !About.IsEnabled || !About.Focusable)
                        throw new InvalidDataException("signature");
                    string id=(arabic?"ar":"en")+"-"+(night?"dark":"light")+"-"+width;
                    phase="first";
                    Frame(id+"-start");
                    phase="open";
                    OpenAbout(About,new RoutedEventArgs());
                    await Task.Delay(100);
                    UpdateLayout();
                    if(!AboutPanel.IsVisible || !ClosePanel.IsEnabled || !ClosePanel.Focusable ||
                        Viewport.IsEnabled || !ReleaseNumber.Text.Contains("0.5.2-alpha") ||
                        (string)Resources["Developer"]!=(arabic?Identity.ArabicAuthor:Identity.Author))
                        throw new InvalidDataException("credit");
                    phase="about";
                    Frame(id+"-about");
                    CloseOverlay(ClosePanel,new RoutedEventArgs());
                    if(!Viewport.IsEnabled || Overlay.IsVisible)throw new InvalidDataException("dismiss");
                }
            }
            Console.WriteLine("signature=pass frames=16");
            host.Close();
        }
        catch(Exception e)
        {
            Console.WriteLine($"signature=fail phase={phase} type={e.GetType().Name} method={e.TargetSite?.Name}");
            Application.Current.Shutdown(2);
        }

        void Frame(string label)
        {
            if(host.IsActive || Target.Text.Length!=0 || snapshot!=null)throw new InvalidOperationException();
            var frame=new RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,PixelFormats.Pbgra32);
            frame.Render(this);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var buffer=new MemoryStream();
            encoder.Save(buffer);
            Console.WriteLine($"view {label} {frame.PixelWidth} {frame.PixelHeight} {Convert.ToBase64String(buffer.ToArray())}");
        }
    }
}
