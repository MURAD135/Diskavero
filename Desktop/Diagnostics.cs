using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    private TimeSpan? firstValues, firstRows, firstProjection, firstMap;

    private static string FastShare(long fast, long seen)
    {
        if (seen <= 0 || fast < 0 || fast > seen) return "—";
        decimal value = 100m * fast / seen;
        return value switch
        {
            > 0 and < .01m => "<0.01%",
            > 99.99m and < 100 => ">99.99%",
            _ => value.ToString("0.##",CultureInfo.InvariantCulture) + "%"
        };
    }

    // Create the optional view only when requested. Its text contains only counters, timings,
    // phase labels and file system metadata. Never put a path, file name or timestamp here.
    private void OpenDiagnostics(object sender, RoutedEventArgs e)
    {
        if (snapshot is not { } data || preparingFirstPage) return;
        var d = data.Diagnostics;
        DiagnosticsPanel.Children.Clear();
        string Count(long value) => value.ToString("N0",CultureInfo.InvariantCulture);
        string Ms(double? value) => value switch
        {
            null or < 0 => "—",
            > 0 and < .01 => "<0.01 ms",
            _ => value.Value.ToString("#,##0.##",CultureInfo.InvariantCulture) + "\u00a0ms"
        };

        void Note(string message, bool warn=false)
        {
            var text = new TextBlock { Text = message, Style = (Style)FindResource("Hint"),
                Margin = new Thickness(2,2,2,4), LineHeight = 19 };
            if (warn) text.SetResourceReference(TextBlock.ForegroundProperty,"Warn");
            DiagnosticsPanel.Children.Add(text);
        }

        void Group(string title, params (string Tag,string Title,string Value)[] values)
        {
            DiagnosticsPanel.Children.Add(new TextBlock { Text = title, Style=(Style)FindResource("Label"), TextWrapping=TextWrapping.Wrap,
                Margin = new Thickness(2,11,2,4) });
            var grid = new UniformGrid { Columns=3 };
            foreach (var (tag,label,value) in values)
            {
                var column = new StackPanel { Margin = new Thickness(12,6,12,7) };
                column.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Hint") });
                var number = new TextBlock
                {
                    Text = value, Tag = tag, FontWeight = FontWeights.SemiBold, FontSize = 15,
                    FlowDirection = FlowDirection.LeftToRight, TextAlignment = ar ? TextAlignment.Right : TextAlignment.Left
                };
                AutomationProperties.SetName(number, label + " " + value);
                column.Children.Add(new Viewbox { StretchDirection = StretchDirection.DownOnly, Child = number,
                    HorizontalAlignment = HorizontalAlignment.Left });
                var card = new Border { CornerRadius = new CornerRadius(8), Margin = new Thickness(2), Child=column };
                card.SetResourceReference(Border.BackgroundProperty,"Base");
                grid.Children.Add(card);
            }
            DiagnosticsPanel.Children.Add(grid);
        }

        string expected = data.Requested == ScanRequest.Smart ? T("ذكي","Smart") : T("قياسي","Standard");
        string status = data.Cancelled ? T("ملغى","Cancelled") :
            data.Root.Partial ? T("تغطية جزئية","Partial coverage") : T("مكتمل","Complete");
        Note(T("المطلوب  ","Selected  ") + expected + "   ·   " + ActualMethod(data) +
            "   ·   " + status, data.Cancelled || data.Root.Partial || data.Fallback != FallbackReason.None);
        if(data.Root.Issue!=Issue.None) Note(T("جذر النطاق  ","Scope root  ")+Explain(data.Root.Issue),true);
        if(data.Root.Partial || data.Coverage.Unmeasured>0)
        {
            Note(T("تعذّر قياس ملفات مكتشفة  ","Unmeasured file entries  ")+Ltr(Count(data.Coverage.Unmeasured))+
                T(". قد تخفي المجلدات غير المقروءة عناصر أخرى.",". Unreadable folders can hide additional entries."),true);
            foreach(var reason in data.Coverage.Reasons)
            {
                var c=data.Coverage[reason];
                if(reason==Issue.Cloud && c.Files>0)
                    Note(T("حجم المحتوى السحابي المعروف بالبايت  ","Known cloud content in bytes  ")+
                        Ltr(c.KnownLengths>0 ? c.Logical.ToString("N0",CultureInfo.InvariantCulture) : "—")+
                        T("   ·   التخصيص المحلي غير متاح. لم تُفتح الملفات السحابية.","   ·   Local allocation unavailable. Cloud entries were skipped."));
                Note(Explain(reason)+T("   ·   ملفات  ","   ·   Files  ")+Ltr(Count(c.Files))+
                    T("   ·   مجلدات  ","   ·   Folders  ")+Ltr(Count(c.Folders)));
            }
        }
        string files = Count(data.Files);
        Group(T("مسار الملفات المكتشفة","Discovered file entries"),
            ("fast", T("المسار السريع","Fast path"), $"{Count(data.FastFiles)} / {files}   {FastShare(data.FastFiles,data.Files)}"),
            ("rechecks", T("تحقق إضافي بالمقبض","Handle rechecks"), Count(d.Rechecks)),
            ("special", T("حالات خاصة مباشرة","Direct special cases"), Count(d.Special)));
        Note(T("من أسباب التحقق الإضافي  ","Recheck reasons  ") +
            T("روابط صلبة  ","Hard links  ") + Ltr(Count(d.MultiLink)) +
            T("   ·   اختلاف البيانات  ","   ·   Metadata mismatch  ") + Ltr(Count(d.MetadataMismatch)) +
            T("   ·   فشل الاستعلام  ","   ·   Query failure  ") + Ltr(Count(d.NameFailures)));
        Note(data.Fallback != FallbackReason.None ?
            T("تخصّ العدّادات المسار القياسي النهائي. يشمل الزمن الإجمالي أي محاولة سابقة.",
              "Counters cover the final Standard pass. Total time includes any earlier attempt.") :
            data.Engine == EngineKind.ParallelNtfs ?
            T("النسبة من أسماء الملفات المكتشفة. قد يُفحص أول ملف بالطريقة القياسية للتحقق.",
              "Share uses all file names seen. The first file may use Standard for verification.") :
            T("يستخدم الفحص القياسي التحقق المتتابع بالمقابض.","Standard uses sequential handle checks."));

        Group(T("الاستعلامات   ·   العمال  ","Queries   ·   Workers  ") + Ltr(Count(d.Workers)) +
            T("   ·   حجم الدفعة  ","   ·   Batch size  ") + Ltr(Count(d.BatchSize)) +
            T("   ·   استعلامات بالمقبض  ","   ·   Handle queries  ") + Ltr(Count(d.Queries)),
            ("queries", T("استعلامات بالاسم","Name queries"), Count(d.NamedQueries)),
            ("opens", T("عمليات الفتح","Open operations"), Count(d.Opens)),
            ("batches", T("دفعات الأدلة","Directory batches"), Count(d.DirectoryBatches)));

        Group(T("توقيت الفحص","Scan timing"),
            ("engine", T("المحرّك كاملًا","Engine total"), Ms(data.Elapsed.TotalMilliseconds)),
            ("read", T("القراءة","Read"), Ms(data.ReadElapsed.TotalMilliseconds)),
            ("reduce", T("التجميع","Aggregation"), Ms(data.ReduceElapsed.TotalMilliseconds)),
            ("discovery", T("اكتشاف العناصر","Discovery"), Ms(d.DiscoveryMs)),
            ("tree", T("بناء الشجرة","Tree building"), Ms(d.TreeMs)),
            ("account", T("احتساب الأحجام","Accounting"), Ms(d.AccountMs)));
        Note(T("مجموع وقت العمال للفتح  ","Worker time for opens  ") + Ltr(Ms(d.OpenMs)) +
            T("   ·   البيانات الوصفية  ","   ·   Metadata  ") + Ltr(Ms(d.MetadataMs)) +
            T(". تتداخل الأزمنة. لا تجمعها.",". Timings overlap. Do not add them."));

        Group(T("من بدء الفحص في الواجهة","From scan request"),
            ("first", T("أول أرقام في الواجهة","First UI values"), Ms(firstValues?.TotalMilliseconds)),
            ("rows", T("ربط الصفحة الأولى","First page bound"), Ms(firstRows?.TotalMilliseconds)),
            ("coverage", T("المقيس من المكتشف","Measured / seen"), $"{Count(data.Measured)} / {files}"));
        Note(T("مدة إعداد العرض الأول  ","Initial view preparation  ") + Ltr(Ms(firstProjection?.TotalMilliseconds)) +
            T("   ·   بناء الخريطة  ","   ·   Map construction  ") + Ltr(Ms(firstMap?.TotalMilliseconds)) +
            T(". تستثني القياسات اكتمال الرسم على الشاشة.",". Screen presentation is excluded."));
        Dialog(DiagnosticsPanel);
    }
}
