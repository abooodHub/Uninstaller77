<p align="center"><img src="docs/site/assets/logo.png" width="112" height="112" alt="Uninstaller 77"></p>
<h1 align="center">Uninstaller 77</h1>
<p align="center">إدارة برامج ويندوز، مع سجل واضح لكل محاولة إزالة.</p>
<p align="center"><b>الإصدار 1.1.2 · Windows 10 / 11 x64 · العربية والإنجليزية · MIT</b></p>
<p align="center"><a href="https://abooodhub.github.io/Uninstaller77/ar/">صفحة البرنامج</a> · <a href="README.md">English</a> · <a href="https://github.com/abooodHub/Uninstaller77/releases/tag/v1.1.2">التحميل</a></p>

## الخصائص

- **جرد البرامج:** بحث وفرز لبرامج Registry وحزم MSIX/AppX للمستخدم الحالي، مع معلومات الناشر والإصدار والحجم وأمر الإزالة عند توفرها.
- **إزالة متتابعة:** معالجة البرامج التي اخترتها واحدًا تلو الآخر، مع المرحلة الحالية والوقت وعدادات منفصلة للنجاح والفشل والتخطي.
- **نتيجة خاصة بكل برنامج:** حفظ رمز الخروج المرصود وتشخيص الفشل مع العنصر الصحيح، حتى بعد اكتمال العنصر التالي.
- **مراجعة المخلفات:** فحص المخلفات بعد الإزالة المؤكدة. يمكن تنظيف العناصر المؤهلة المحددة، مع نسخ احتياطية قابلة للاستعادة لإدخالات Registry المدعومة.
- **إضافات المتصفحات:** عرض الإضافات بحسب المتصفح والملف الشخصي، وفتح صفحة الإدارة في المتصفحات المدعومة لإجراء التغييرات.
- **بدء التشغيل ومراقبة التثبيت:** تفعيل إدخالات بدء التشغيل المؤهلة وتعطيلها، وتسجيل تغييرات التثبيت في مجلد مختار ومفتاح Registry اختياري، وتصدير التقرير.
- **تجربة سطح مكتب:** دعم RTL للعربية وLTR للإنجليزية، وتصدير CSV، وسجل محلي، وإجراء في قائمة Explorer لاختصارات التطبيقات.

[▶ مشاهدة فيديو البرنامج](https://youtu.be/bUDDOJ_9fTo)

## صور البرنامج

[افتح معرض الصور بالحجم الكامل](https://abooodhub.github.io/Uninstaller77/#gallery)

<table>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-programs-ar.webp"><img src="docs/site/assets/release-1-programs-ar.webp" width="480" alt="البرامج بالعربية"></a><br>البرامج بالعربية</td>
<td width="50%"><a href="docs/site/assets/release-1-windows-apps.webp"><img src="docs/site/assets/release-1-windows-apps.webp" width="480" alt="تطبيقات ويندوز"></a><br>تطبيقات ويندوز</td>
</tr>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-monitor.webp"><img src="docs/site/assets/release-1-monitor.webp" width="480" alt="مراقب التثبيت"></a><br>مراقب التثبيت</td>
<td width="50%"><a href="docs/site/assets/release-1-queue.webp"><img src="docs/site/assets/release-1-queue.webp" width="480" alt="طابور الإزالة"></a><br>طابور الإزالة</td>
</tr>
<tr>
<td width="50%"><a href="docs/site/assets/release-1-leftovers.webp"><img src="docs/site/assets/release-1-leftovers.webp" width="480" alt="مراجعة المخلفات"></a><br>مراجعة المخلفات</td>
<td width="50%"><a href="docs/site/assets/release-1-startup.webp"><img src="docs/site/assets/release-1-startup.webp" width="480" alt="برامج بدء التشغيل"></a><br>برامج بدء التشغيل</td>
</tr>
</table>

*لقطات تاريخية من نسخة 1 (1.0.3) ببيانات عرض توضيحية.*

## الإصدار 1.1.2

يضم مثبت Windows x64 للعمل دون اتصال بيئة .NET ومثبّت WebView2 المستقل. المثبّت غير موقع ما لم تُستخدم شهادة توقيع. راجع بصمة SHA-256 قبل التثبيت.

تضم الأدوات الجديدة مقارنة جرد البرامج والمجموعات المحفوظة وعرض المساحة واكتشاف الملفات التنفيذية المحمولة ومراجعة حزم WinGet وصحة البرامج.

يحتوي مجلد المرشح على Setup وبصمته وملف manifest وجرد الحمولة. قارن SHA-256 مع ملف `.sha256` المجاور قبل الاختبار.

```powershell
Get-FileHash .\Uninstaller77-Setup-1.1.2-x64-Offline.exe -Algorithm SHA256
```

## فهم النتائج

يشغّل البرنامج مزيل التثبيت المسجّل، ثم يفحص دليل هوية الإزالة. لا يثبت نجاح الإزالة مجرد بدء العملية أو رمز خروج `0`. إذا كان launcher غير متزامن أو ظل التسجيل يعرّف البرنامج، تبقى النتيجة غير محسومة حتى إعادة تحقق للقراءة فقط. تعني نسبة **100%** انتهاء معالجة الطابور، وليس نجاح إزالة جميع البرامج. لا ينهي طلب الإيقاف مزيل الشركة بالقوة.

يحافظ المحرك على أوامر EXE المسجّلة حتى عندما يكون اسم مفتاح Registry على شكل GUID. قد يرفض مزيل شركة أخرى العملية أو يحتاج إلى تدخلك. قد تمنع حماية Windows إزالة بعض الحزم.

## البناء والاختبارات

ابنِ من جذر مساحة العمل النظيفة على Windows x64 مع .NET 10 SDK وNode.js 24 وInno Setup 6.7.3 أو أحدث. يشغّل الأمر المعزول `npm ci` المقفل والاختبارات وTypeScript/Vite وNuGet locked restore ونشر .NET ذاتي التضمين وإنشاء manifest/SBOM وتجميع Setup دون استخدام الحمولة القديمة كمدخل نشر:

```powershell
./installer/Build-Release.ps1 -Isolated -WebView2Installer ./_build/installer-prerequisites/MicrosoftEdgeWebView2RuntimeInstallerX64.exe -OutputName Uninstaller77-Setup-1.1.2-x64-Offline
```

راجع [docs/BUILDING.md](docs/BUILDING.md) و[docs/TESTING.md](docs/TESTING.md). لا تزيل الاختبارات أي برنامج فعلي من جهاز المستخدم.

التفاصيل في [دليل البناء](docs/BUILDING.md) و[نطاق الاختبارات](docs/TESTING.md).

```powershell
.\Build.ps1

dotnet run --project .\tests\Engine.Tests\Engine.Tests.csproj -c Release -- --report-dir .\_build\engine-tests
```

التطبيق مبني بـWPF وWebView2 وواجهة React/CSS مرفقة محليًا. صفحة التعريف الثابتة في `docs/site/`. لا تُرفع قواعد البيانات أو السجلات المحلية أو مخرجات البناء أو الأدلة الهندسية الخاصة إلى Git.

## الترخيص

المصدر بترخيص [MIT](LICENSE). تبقى المكونات الخارجية وشعارات المتصفحات تحت شروط أصحابها؛ راجع [الإشعارات](THIRD_PARTY_NOTICES.md). احذف البيانات الشخصية من السجلات والصور قبل فتح بلاغ عام.

## حدود الميزات الجديدة

- تحديد النافذة يفتح تأكيد الإزالة المعتاد عند وجود تطابق واحد.
- فحص WinGet وتحديث حزمة محددة يتطلبان إجراءً من المستخدم. يعاد الفحص للتحقق بعد انتهاء WinGet.
- جرد Firefox يقرأ ملفات التعريف المحلية، وتتم إدارة الإضافات من Firefox.
- المكونات المرتبطة تعتمد على تسجيل ParentKeyName وتبقى محمية من الإزالة المباشرة.
- تصنيف الاستخدام القديم يعتمد على أثر التركيز في Explorer للملف المطابق للأيقونة. قد تكون السجلات ناقصة، وغيابها لا يثبت عدم الاستخدام.
