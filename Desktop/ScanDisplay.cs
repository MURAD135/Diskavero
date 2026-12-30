using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using Masaha.Core;

namespace Masaha.Desktop;

public partial class Workspace
{
    private const ScanMode DefaultMode = ScanMode.Smart;
    private ScanMode RequestedMode => Smart.IsChecked == true ? ScanMode.Smart : ScanMode.Standard;
    private readonly Stopwatch scanClock = new();
    private bool preparingFirstPage;

    private void ModeChanged(object sender, RoutedEventArgs e) => DescribeMode();
    private void DescribeMode()
    {
        ModeHint.Text = RequestedMode == ScanMode.Smart
            ? T("يختار الفحص المتوازي عند توفره، وإلا يستخدم القياسي.",
                "Uses parallel scanning when available and Standard otherwise.")
            : T("يفحص العناصر بالتتابع للتوافق مع الأقراص المختلفة.",
                "Checks one entry at a time for compatibility.");
        AutomationProperties.SetHelpText(RequestedMode == ScanMode.Smart ? Smart : Standard, ModeHint.Text);
    }

    private string EngineDescription(EngineKind engine, FallbackReason reason)
    {
        string actual = engine == EngineKind.ParallelNtfs
            ? T("فحص متوازٍ على ","Parallel ") + Ltr("NTFS")
            : T("فحص قياسي","Standard scan");
        if (reason == FallbackReason.None) return actual;
        string fallback = reason switch
        {
            FallbackReason.FileSystem => T("نظام الملفات غير مدعوم للتوازي","File system not eligible"),
            FallbackReason.Device => T("نوع القرص غير مؤهل للتوازي","Drive type not eligible"),
            FallbackReason.Capability => T("التوازي غير متاح هنا","Parallel scan unavailable"),
            FallbackReason.Error => T("تعذّر الفحص المتوازي","Parallel scan failed"),
            FallbackReason.Scope => T("النطاق غير مؤهل للتوازي","Scope not eligible"),
            FallbackReason.Access => T("رُفض استعلام البيانات الوصفية السريع","Fast metadata query was denied"),
            _ => T("تعذّر استخدام التوازي","Parallel scan unavailable")
        };
        return actual + T("   ·   عودة تلقائية من الوضع الذكي. ","   ·   Smart fell back. ") + fallback;
    }

    private string ActualMethod(Snapshot result)
    {
        if (result.Cancelled && result.Files == 0 && result.Folders == 0)
            return T("توقّف الفحص قبل تسجيل عناصر","Stopped before any entries were recorded");
        string method = EngineDescription(result.Engine,result.Fallback);
        if (result.Engine != EngineKind.ParallelNtfs || result.Files == 0 || result.FastFiles == result.Files)
            return method;
        if (result.FastFiles == 0)
            return method + T("   ·   لم يستفد أي ملف من المسار السريع","   ·   No fast-path hits");
        return method + T("   ·   فحص مختلط، خارج المسار السريع  ","   ·   Mixed scan, outside fast path  ") +
            Ltr($"{result.Files-result.FastFiles:N0}");
    }

    private static string DurationText(TimeSpan duration) =>
        $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    private void DrawPulse()
    {
        var sample = Volatile.Read(ref latest)?.Data;
        PresentPulse(sample, scanClock.Elapsed, running?.IsCancellationRequested == true);
        if (sample is { Files: > 0 } && running != null) firstValues ??= scanClock.Elapsed;
    }

    private void PresentPulse(Pulse? sample, TimeSpan time, bool cancelling)
    {
        var stage = sample?.Stage ?? ScanStage.Reading;
        ScanPhase.Text = cancelling ? T("جارٍ إيقاف الفحص…","Stopping scan…") : stage switch
        {
            ScanStage.Aggregating => T("اكتملت القراءة. جارٍ تجميع الأحجام…","Reading finished. Summing sizes…"),
            ScanStage.Ready => T("اكتمل التجميع. جارٍ إعداد العرض…","Totals ready. Preparing the view…"),
            _ => T("جارٍ قراءة بيانات الملفات…","Reading file metadata…")
        };
        ProgressMethod.Text = sample is Pulse p ? EngineDescription(p.Engine,p.Fallback) :
            RequestedMode == ScanMode.Smart ? T("فحص ذكي   ·   جارٍ اختيار الطريقة…","Smart scan   ·   Choosing a method…")
            : T("فحص قياسي","Standard scan");
        SeenFiles.Text = (sample?.Files ?? 0).ToString("N0");
        SeenFolders.Text = (sample?.Folders ?? 0).ToString("N0");
        Elapsed.Text = DurationText(time);
        // Average across the elapsed run, including waiting for I/O. Never extrapolate completion.
        Rate.Text = sample is Pulse progress && time.TotalSeconds >= .1
            ? (((long)progress.Files + progress.Folders) / time.TotalSeconds).ToString("N0") : "—";
        Live.Text = T("حجم المحتوى  ","Content  ") + Ltr(Query.Bytes(sample?.Logical)) +
            T("     ·     المخصّص المحتسب  ","     ·     Counted allocation  ") + Ltr(Query.Bytes(sample?.Counted)) +
            T("     ·     تنبيهات  ","     ·     Issues  ") + Ltr((sample?.Issues ?? 0).ToString("N0"));
        Current.Text = DisplayPath(sample?.Current ?? Target.Text.Trim());
        Completeness.Text = cancelling ? T("سنعرض الجزء الذي أمكن قياسه.","Only the measured portion will be shown.") :
            T("الأرقام مؤقتة. ستظهر التغطية بعد التجميع.","Provisional totals. Coverage follows aggregation.");
        Notice.Text = cancelling
            ? T("يجري إيقاف القراءة وتجميع الجزء المفحوص…","Stopping and summarizing the scanned portion…")
            : T("قراءة محلية فقط. يمكنك إلغاء الفحص بمفتاح الخروج.","Local, read-only scan. Press Esc to cancel.");
    }

    private void SummarizeDrive(Snapshot r)
    {
        // Keep each quantity and its unit together in the narrow drive strip.
        string Bytes(long? value) => Ltr(Query.Bytes(value).Replace(' ', '\u00a0'));
        long? free = r.VolumeSize - r.VolumeUsed;
        Capacity.Text = T("السعة  ","Capacity  ") + Bytes(r.VolumeSize);
        Used.Text = T("المستخدم  ","OS used  ") + Bytes(r.VolumeUsed);
        Available.Text = T("المتاح  ","Free  ") + Bytes(free);
        Gap.Text = !r.WholeVolume ? T("فحص مجلد فقط","Folder scan only") :
            (r.Difference < 0 ? T("فرق سالب  ","Negative gap  ") : T("غير منسوب  ","Unattributed  ")) + Bytes(r.Difference);
        Gap.SetResourceReference(ForegroundProperty,r.Difference < 0 ? "Warn" : "Muted");
        DiskNote.Text = ActualMethod(r) +
            T("   ·   المجلدات  ","   ·   Folders  ") + Ltr($"{r.Folders:N0}");
        DiskNote.SetResourceReference(ForegroundProperty, r.Fallback != FallbackReason.None ? "Warn" : "Muted");
    }

    private void OpenUsage(object sender, RoutedEventArgs e)
    {
        if (snapshot == null) return;
        DescribeUsage(snapshot);
        Dialog(UsagePanel);
    }

    private void DescribeUsage(Snapshot r)
    {
        string Exact(long? value) => value is long x ? Ltr($"{x:N0} B") : T("غير متاح","Unavailable");
        UsageTotals.Text = T("حجم المحتوى لكل اسم  ","Content by file name  ") + Exact(r.Root.Logical) +
            T("\nالمخصّص المحتسب مرة واحدة  ","\nAllocation counted once  ") + Exact(r.Root.Counted) +
            T("\nالأسماء الإضافية للملفات نفسها  ","\nAdditional names for the same files  ") + Ltr($"{r.Aliases:N0}") +
            T("\nيُسند التخصيص لأول اسم مرصود. يشمل القياس التدفق الأساسي فقط، دون التدفقات البديلة. التخصيص الذي يبلّغ عنه النظام قد يختلف عن المساحة الفعلية الإضافية لملف صغير مقيم داخل سجلّه.",
              "\nThe first name seen gets the allocation. Only the default stream is measured. OS allocation may differ from the extra physical space used by small files resident in a file record.");
        UsageDrive.Text = T("السعة  ","Capacity  ") + Exact(r.VolumeSize) +
            T("\nالمستخدم وفق ويندوز  ","\nUsed according to Windows  ") + Exact(r.VolumeUsed) +
            T("\nالمتاح على القرص  ","\nFree on drive  ") + Exact(r.VolumeSize - r.VolumeUsed) +
            (r.WholeVolume
                ? T("\nالفرق بين المستخدم والمحتسب  ","\nOS used minus counted  ") + Exact(r.Difference) +
                  (r.Difference < 0 ? T("\nتجاوز المحتسب استخدام النظام. قد يكون القرص تغيّر أثناء الفحص.",
                      "\nCounted bytes exceed OS usage. The drive may have changed during scanning.") :
                      T("\nقد يشمل الفرق بيانات النظام وعناصر لم تُقَس. لا يقدّر المساحة القابلة للتحرير.",
                      "\nThe gap may include system data or unmeasured items. It does not estimate reclaimable space."))
                : T("\nتشمل بيانات ويندوز القرص كله. يُحسب الفرق فقط عند فحص القرص كاملًا.",
                    "\nWindows reports usage for the entire drive. The gap is calculated only for whole-drive scans."));
        UsageEngine.Text = ActualMethod(r) + (r.Format is string format && r.Engine != EngineKind.ParallelNtfs
            ? "   ·   " + Ltr(format) : "") +
            (r.Engine == EngineKind.ParallelNtfs
                ? T("\nتُقرأ البيانات الوصفية بالتوازي حيثما أمكن، مع التحقق الإضافي للحالات الخاصة.",
                    "\nMetadata is queried in parallel where possible. Special cases use additional checks.")
                : "") +
            T("\nالتغطية حسب عدد الأسماء المقيسة من المكتشفة. تُحسب الحصص من التخصيص المحتسب في العرض.",
              "\nCoverage uses measured vs. seen names. Shares use counted allocation in the current view.");
    }
}
