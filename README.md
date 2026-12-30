# Diskavero · ديسكافيرو

**Local storage analysis for Windows 11 x64** · **0.5.2-alpha** · C# / WPF · العربية / English

Created & Developed by Murad Adnan Khayoon · إنشاء وتطوير مراد عدنان خيون

[الموقع والتجربة التفاعلية](https://murad135.github.io/Diskavero/) · [Website in English](https://murad135.github.io/Diskavero/en.html) · [Privacy and security](SECURITY.md) · [Rights](NOTICE.txt)

Diskavero helps you understand what takes up space on a local drive or in a folder. Compare logical, allocated and counted bytes, explore an interactive treemap and folder tree, filter files and export a CSV or JSON report. Incomplete scans and unknown allocations are marked separately.

![Diskavero start screen with synthetic storage data](docs/app-en.png)

## تشغيل التطبيق

هذه نسخة مصدرية تجريبية. تحتاج إلى Windows 11 بنواة x64 وحزمة تطوير ‎.NET 10 SDK محدّثة تتضمن أدوات WPF. فكّ المصدر وافتح PowerShell من مجلد المشروع، ثم استخدم أوامر البناء والتشغيل أدناه. اختر مجلدًا تجريبيًا ثم «ذكي» و«تحليل المساحة». راجع التغطية عبر Ctrl+D. يعمل التحليل محليًا ويخفي التصدير الأسماء والمسارات والتواريخ افتراضيًا. راجع [الخصوصية](SECURITY.md) قبل مشاركة أي تقرير.

## Build and run

Use a current [Microsoft .NET 10 SDK for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0) with the Windows Desktop targeting pack installed. No external NuGet sources are configured. From the extracted repository root in PowerShell, run

```powershell
dotnet build Diskavero.slnx -c Release
dotnet run --project Desktop/Desktop.csproj -c Release --no-build
```

Choose a small test folder, start a Smart scan and compare Standard mode on the same unchanged folder. Press **Ctrl+D** for diagnostics. Avoid sharing real file paths. Close the application to end the session.

This public snapshot contains the desktop app, its scanning core, selected regression tests, experimental library sources and the static site. The desktop build has no dependency on the MFT or incremental research libraries. Smart mode can use parallel NTFS scanning with a standard fallback. No live raw-volume engine is enabled in the app.

## Scope and verification

- The Windows desktop and core libraries were rebuilt and compared with the locally tested 0.5.2-alpha candidate. The standalone package did not pass startup qualification in a clean Windows guest. No executable or installer is distributed here. Keep Windows protections enabled.
- The public project was tested with 28 core cases, 90 UI component cases, 11 synthetic MFT cases and a journal boundary suite. Tests use generated fixtures. For test runs use a dedicated local NTFS test directory. Some tests create links or generate sizable files. Do not point diagnostics at personal data.
- Private development history, field diagnostics, machine-specific comparisons, guest provisioning, disk images, reports and internal evidence are excluded. Test-only constants and entry points were adapted for this snapshot. The treemap demo uses fictional data.
- Public visibility does not grant an additional software license. See [NOTICE.txt](NOTICE.txt).

© 2026 Murad Adnan Khayoon
