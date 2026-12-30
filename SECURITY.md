# Security and privacy · الأمان والخصوصية

## Reporting a concern

Use **Security → Report a vulnerability** on this repository when available. If private reporting is unavailable, ask for a private channel without disclosing the issue. Never put sensitive details in a public issue. Use synthetic file names and sizes. Do not attach real reports, private paths, drive images, credentials, crash dumps or screenshots containing personal information.

This is a source preview of Diskavero 0.5.2-alpha. It is not a certified release. No signed installer is provided. Use an up-to-date .NET SDK and keep Windows security controls enabled.

## What stays on your PC

- The desktop app scans file metadata in the selected scope. No analytics, cloud upload or remote scan service is part of this build. The app requests the caller's privileges. Run as a standard user.
- File names and paths are visible on screen. **Copy path** sends a path to the system clipboard. Clipboard history or sync can retain it. **Show in Explorer** passes a path to Windows Explorer.
- Exports write a file only on request. Redaction hides names, paths and timestamps by default. File sizes, link relationships, hierarchy, coverage and issue types remain. This can still identify data. Check the destination, especially synced folders. Review the report before sharing it. A failed export may leave a partial file.
- Unknown sizes and incomplete access are distinct from measured zero. The scan concerns the default data stream. It is not a backup or a promise of recoverable space.
- Research libraries are separate from the desktop application. Do not run privileged experiments against a personal drive.
- The website uses bundled assets and synthetic demo values. No analytics, upload form, third-party scripts or client-side storage are added. [GitHub Pages logs visitor IP addresses for security](https://docs.github.com/en/pages/getting-started-with-github-pages/what-is-github-pages). GitHub and external links have their own policies.

## للمستخدم العربي

يعمل الفحص على جهازك بصلاحيات حسابك. لا يتضمن التطبيق خدمة لرفع الفحوص. تظهر الأسماء في الواجهة، وقد تبقى المسارات المنسوخة في سجل الحافظة أو المزامنة. يفتح أمر العرض مستكشف Windows.

يخفي التصدير الأسماء والمسارات والتواريخ افتراضيًا. تبقى الأحجام وبنية المجلدات والروابط وأخطاء التغطية، وقد تكشف معلومات خاصة. تحقق من محتوى التقرير ووجهته قبل المشاركة، خصوصًا عند استخدام مجلد متزامن. قد يبقى ملف جزئي عند فشل الحفظ.

للإبلاغ عن مشكلة أمنية استخدم قناة الإبلاغ الخاصة من تبويب Security عند توفرها، ولا تنشر تفاصيل حساسة علنًا. استخدم أمثلة مصطنعة فقط. لا ترفع التقارير الشخصية أو صور الأقراص أو مفاتيح الوصول. موقع العرض يستخدم أرقامًا تجريبية ولا يصل إلى ملفاتك. تسجل GitHub Pages عناوين IP لأغراض الأمان.
