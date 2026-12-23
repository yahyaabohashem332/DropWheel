# دليل نشر DropWheel وبيعه على Microsoft Store

كل ما يحتاجه المتجر جاهز في المستودع. هذا الدليل يرتب الخطوات من إنشاء الحساب حتى النشر، ويذكر القيم التي
ستنسخها، والقرارات التي تبقى لك.

---

## 1. ما الذي جُهّز

الإطلاق الأول بالإنجليزية وحدها: صفحة المتجر ولقطات الشاشة ونصوص الحزمة. واجهة البرنامج نفسه تبقى بلغاتها
الثماني. ملفات اللغات السبع الأخرى في `store\listing` و`store\screenshots\ar-SA` قديمة (فيها اسم DropWheel
وأرقامه السابقة): لا ترفعها قبل تحديثها.

| الشيء | مكانه |
|---|---|
| سكربت بناء حزمة المتجر (`.msix`) | `tools\scripts\build-store.ps1` |
| قالب البيان (AppxManifest) بكل أنواع الملفات التي يقرؤها DropWheel | `tools\store\AppxManifest.xml` (يُولَّد بـ `make_manifest.py`) |
| أيقونات الحزمة وبلاطاتها (77 صورة بكل المقاسات) | `tools\store\Assets` (تُولَّد بـ `make_assets.py`) |
| نصوص الحزمة (بالإنجليزية) | `tools\store\Strings\en-us` |
| صفحة المتجر بالإنجليزية | `store\listing\en-US.md` |
| لقطات الشاشة 1920×1080 (عشر، بالإنجليزية) | `store\screenshots\en-US` (تُولَّد بـ `tools\store\make_screenshots.ps1`) |
| صور المتجر (Box art وPoster وأيقونة 300×300) | `store\logos` |
| سياسة الخصوصية (صفحة واحدة بالعربية والإنجليزية) | `store\privacy-policy.html` |
| شروط الترخيص الإضافية | `store\license-terms.md` |
| إشعارات الطرف الثالث والتراخيص | `store\THIRD-PARTY-NOTICES.md` (وتُنسخ مع البرنامج في مجلد `licenses`) |

وفي البرنامج نفسه، حين يعمل من حزمة المتجر:

- يبدأ مع Windows عبر «مهمة بدء» تابعة للحزمة (يراها المستخدم ويوقفها من إدارة المهام)، لا عبر السجل.
- لا يبحث عن تحديثات بنفسه؛ المتجر يحدّثه. وتقول بطاقة التحديثات في الإعدادات ذلك.
- يأتي «التحويل باستخدام DropWheel» في قائمة النقر بالزر الأيمن من الحزمة لكل أنواع الملفات التي يعرفها
  (184 امتدادًا)، ولا يكتب في السجل.
- يقرأ ترخيص المتجر: أثناء الفترة التجريبية يظهر في رأس الإعدادات «الفترة التجريبية: بقي N يوم» وزر
  «شراء DropWheel»؛ وحين تنتهي تظهر نافذة «انتهت الفترة التجريبية» بزر شراء يفتح نافذة الشراء الخاصة بالمتجر،
  ويتوقف DropWheel حتى الشراء.
- يحمل معه البرامج التي كانت تُنزَّل عند الحاجة (Piper، وllama.cpp للمعالج ولبطاقة الرسوميات، وDeepFilterNet)، فلا ينزّل نسخة
  المتجر أي برنامج تنفيذي؛ تُنزَّل بيانات النماذج فقط.
- يعمل الأمر `petal` في الطرفية (اسم مستعار للتطبيق).
- يحفظ إعداداته في مجلد AppData المعتاد نفسه، فيفتحها Notepad ومستكشف الملفات، وتنتقل إعدادات من كان
  يستخدم نسخة برنامج التثبيت كما هي.

---

## 2. قبل البدء: قرارات لك

1. **الاسم.** DropWheel. ابحث عنه في [WIPO Global Brand Database](https://branddb.wipo.int) وفي مكتب العلامات
   في بلدك قبل البيع. وإن كان محجوزًا في المتجر فاحجز اسمًا أطول مثل «DropWheel: File Converter»، ومرّره كما
   هو إلى السكربت عبر `-DisplayName`.
2. **السعر.** اقتراح: سعر لمرة واحدة بين 7.99 و14.99 دولارًا (أداة إنتاجية تعمل دون اشتراك). المتجر يحوّله
   لكل سوق تلقائيًا.
3. **الفترة التجريبية.** البرنامج جاهز لأي مدة يختارها المتجر. الأنسب «15 يومًا» أو «30 يومًا»؛ أو «لا فترة
   تجريبية» إن أردت.
4. **سياسة الخصوصية.** منشورة على https://yahyaabohashem332.github.io/DropWheel/privacy-policy.html (بريد الدعم فيها: supportdropwheel@gmail.com).
   تنشرها GitHub Pages من `store\privacy-policy.html` كلما تغيّر الملف في master (`.github/workflows/pages.yml`).
5. **نسخة برنامج التثبيت.** يمكن أن تبقى بجانب نسخة المتجر (تحديثاتها موقّعة)، أو تتوقف عنها. لا تثبّت
   النسختين على جهاز واحد معًا: تتشاركان الإعدادات، ولا يعمل إلا DropWheel واحد في المرة.

---

## 3. حساب المطوّر

1. افتح [Partner Center](https://partner.microsoft.com/dashboard) وسجّل في برنامج Windows and Xbox بحساب
   Microsoft.
2. اختر نوع الحساب: **فردي** (Individual) يكفي للبيع باسمك، أو **شركة** إن كان لديك كيان مسجّل (يحتاج تحققًا
   من الشركة، ويتيح اسم ناشر باسمها). تظهر الرسوم إن وُجدت عند التسجيل.
3. أكمل التحقق من الهوية.
4. لبيع تطبيق مدفوع: **Payout and tax profiles** — أضف حسابًا بنكيًا أو PayPal، واملأ نموذج الضرائب (لغير
   المقيمين في الولايات المتحدة: W-8BEN للأفراد). بدونه لا يمكن تسعير التطبيق.

---

## 4. حجز الاسم وأخذ قيم الهوية

1. **Apps and games › New product › MSIX or PWA app**، واكتب الاسم واحجزه.
2. افتح المنتج › **Product management › Product identity**، وانسخ القيم الثلاث:
   - `Package/Identity/Name` (مثل `12345Publisher.DropWheel`)
   - `Package/Identity/Publisher` (مثل `CN=ABCD1234-5678-...`)
   - `Package/Properties/PublisherDisplayName` (اسم الناشر كما سجّلته)

---

## 5. بناء الحزمة

من مجلد المستودع، في PowerShell 7:

```powershell
# 1) نسخة الإصدار (إن لم تكن مبنية بعد)
pwsh tools\scripts\build.ps1 -Version 1.32.1 -Notes "..."

# 2) حزمة المتجر بقيم الهوية من الخطوة 4
pwsh tools\scripts\build-store.ps1 -Version 1.32.1 `
    -IdentityName "12345Publisher.DropWheel" `
    -Publisher "CN=ABCD1234-5678-..." `
    -PublisherDisplayName "اسم الناشر" `
    -DisplayName "DropWheel"
```

الناتج: `dist\store\DropWheel-1.32.1.msix` . لا يحتاج توقيعًا: المتجر يوقّع ما ينشره.

- السكربت يجلب أدوات Windows SDK (makeappx وmakepri) من NuGet إن لم تكن مثبتة.
- ويتحقق من SHA-256 لكل برنامج يضمّه، بالقيم نفسها التي يتحقق بها DropWheel.
- كل إصدار جديد: غيّر `-Version` فقط (المتجر يرفض رقمًا أصغر من السابق أو مساويًا له).
- عند إضافة صيغة جديدة إلى DropWheel: شغّل `python tools\store\make_manifest.py` (يذكّرك به اختبار إن نسيت).

**تجربة الحزمة قبل الرفع (اختيارية):** إمّا تفعيل «وضع المطوّر» في Windows على جهاز تجربة ثم
`build-store.ps1 ... -KeepLayout` و`Add-AppxPackage -Register dist\store\layout\AppxManifest.xml`، وإمّا
توقيعها بشهادة اختبار يثق بها جهاز التجربة (`-CertificatePfx`، ويجب أن يطابق موضوع الشهادة قيمة
`-Publisher`). يمكن أيضًا فحصها بـ Windows App Certification Kit من Windows SDK. جرّبها على جهاز لا يحمل
نسخة برنامج التثبيت.

---

## 6. التقديم (Submission) خطوة بخطوة

افتح المنتج › **Start your submission**.

### Pricing and availability
- **Markets:** كل الأسواق (أو اختر).
- **Pricing:** السعر الذي قررته في الخطوة 2.
- **Free trial:** المدة التي اخترتها.
- **Visibility:** Public.

### Properties
- **Category:** Productivity (أو Utilities & tools).
- **Privacy policy URL:** https://yahyaabohashem332.github.io/DropWheel/privacy-policy.html
- **Website / Support contact:** موقعك وبريد الدعم.
- **System requirements:** Windows 10 الإصدار 2004 فما بعد، x64. الموصى به: ذاكرة 8 غيغابايت، وبطاقة رسوميات
  تدعم DirectX 12 لتسريع أدوات الذكاء الاصطناعي.
- **Product declarations:** اتركها كما هي (DropWheel لا يعتمد على تعريفات أو خدمات NT خارجية)، ولا تفعّل خيار
  اختبار إمكانية الوصول ما لم تختبره بنفسك.

### Age ratings
املأ استبيان IARC: تطبيق أدوات (Utility/Productivity)؛ لا عنف ولا محتوى للبالغين؛ لا تواصل بين المستخدمين
(الإرسال إلى الهاتف يكون بين أجهزتك أنت على شبكتك)؛ لا مشاركة للموقع؛ لا مشتريات داخل التطبيق. النتيجة
المتوقعة: مناسب للجميع (3+).

### Packages
ارفع `dist\store\DropWheel-1.32.1.msix`. العائلة: Desktop.

### Store listings
أضف **English (United States)** وحدها، وانسخ كل جزء من `store\listing\en-US.md`: الوصف، والوصف القصير،
والمزايا، وكلمات البحث، والتعليقات. اترك «What's new» فارغًا في أول تقديم. ثم:
- **Screenshots:** الصور العشر من `store\screenshots\en-US` بالترتيب، مع تعليقاتها.
- **Store logos:** `store\logos\box-art-2160x2160.png` (1:1 Box art)، و`poster-art-1440x2160.png` (Poster)،
  و`tile-icon-300x300.png` (App tile icon).
- **Additional license terms:** من `store\license-terms.md`.

### Submission options › Restricted capabilities
سيطلب المتجر تبريرًا لصلاحيتين. انسخ النص الإنجليزي كما هو:

**runFullTrust:**
> DropWheel is a desktop (Win32/WPF) app packaged with MSIX. It shows its wheel while files are dragged in File
> Explorer, which needs a low-level keyboard and mouse hook and full access to the files the user drops. It
> also runs its own bundled command-line programs (FFmpeg, ExifTool, llama.cpp, Piper, DeepFilterNet) on those
> files, so it must run as a full-trust desktop application.

**unvirtualizedResources:**
> DropWheel's quick toggles change the user's own Windows settings, only when the user presses them: dark mode
> (HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize), showing hidden files and file name
> extensions in File Explorer (HKCU\...\Explorer\Advanced). With registry virtualization these changes would
> not reach Windows. DropWheel also keeps its settings and log in %APPDATA%\Petal and %LOCALAPPDATA%\Petal
> without file system virtualization, so the "Open the Settings Folder" and "Open activity log" buttons work in
> File Explorer and Notepad, and settings carry over from the copy installed with DropWheel's own setup.
> DropWheel installs no services or drivers and writes none of its settings outside the current user's profile.

**تنبيه مهم:** تقول وثائق Microsoft إن `unvirtualizedResources` مصمَّمة لأنواع من الألعاب ولا يُقصد بها غير
ذلك، فقد يرفضها المراجع رغم التبرير. إن حدث فالحل إزالتها من `tools\store\AppxManifest.xml` (ومن
`make_manifest.py`) مع تعديل في البرنامج: تُخفى مفاتيح الوضع الداكن والملفات المخفية والامتدادات في نسخة المتجر،
ويبقى كل ما عداها.

### الذكاء الاصطناعي التوليدي (البند 11.16)
- أعلِن في الإقرارات أن المنتج يستخدم ذكاءً اصطناعيًا توليديًا حيًّا، إن ظهر السؤال في التقديم. والوصف يذكره أصلًا
  في فقرة Generative AI.
- طريق الإبلاغ الذي يشترطه البند موجود في البرنامج: Settings › System › Help and Reports، وفي صفحة AI.

### Notes for certification
> No account or sign-in is needed. To try DropWheel: start dragging any picture in File Explorer, tap Shift, and
> drop it on a petal; the result is saved next to the original. Ctrl and Alt switch to the tools and actions
> wheels. With nothing selected, Ctrl + Win + Z opens the wheels without files. Tray menu › Practice lets you
> try every wheel on a sample photo without changing anything. Some AI tools download their model's data the
> first time they are used (from Hugging Face or GitHub); their licences are shown before the download. The
> package downloads no programs. HEIC and HEVC files need Microsoft's HEIF and HEVC Video Extensions.
> Live generative AI (policy 11.16): Study File, Ask a File, Ask DropWheel, Dub, summaries, rewriting and
> translation. The models run on the PC, or in a cloud service the user chooses with their own key. Users report
> inappropriate content from Settings › System › Help and Reports.
> FFmpeg (LGPL) and espeak-ng (GPL-3.0, with Piper) are separate programs; see the licenses folder.

ثم **Submit to the Store**. المراجعة تأخذ عادةً من يوم إلى ثلاثة أيام عمل. إن رُفضت الحزمة فالتقرير يذكر
السبب والبند، وأغلب الأسباب تُحل بتعديل النص أو التبرير.

---

## 7. التزامات التراخيص (مهم قبل البيع)

- **FFmpeg تحت LGPL، بلا أي جزء GPL**، وشيفرته المصدرية وشيفرة مكتباته تُشحن مع البرنامج في
  `licenses\sources`، فلا يلزمك شيء بعدها.
- **espeak-ng وحدها تحت GPL-3.0**، وتأتي داخل Piper (برنامج منفصل يشغّله DropWheel، فلا يلزم فتح شيفرتك). احفظ
  نسخة من شيفرة [rhasspy/espeak-ng](https://github.com/rhasspy/espeak-ng) وأرسلها لمن يطلبها عبر بريد الدعم، كما
  تعد الإشعارات.
- **شروط الترخيص الإضافية** في الصفحة توضح أن هذه المكوّنات تبقى تحت تراخيصها، فلا تتعارض شروط المتجر
  القياسية مع GPL.
- كل المكتبات والنماذج الأخرى بتراخيص متساهلة (MIT وApache-2.0 وBSD) تسمح بالبيع، ومذكورة في الإشعارات.

---

## 8. بعد النشر

- **تحديث:** ابنِ النسخة الجديدة بـ `build.ps1` ثم `build-store.ps1 -Version <الجديد>`، وفي Partner Center
  اختر **Update** على آخر تقديم، واستبدل الحزمة، وحدّث «What's new».
- **العروض والخصومات:** من Pricing and availability › Sale pricing.
- **التقييمات والتعليقات:** من Ratings and reviews، ويمكنك الرد عليها.
- **الأعطال:** Health › Failures يجمع تقارير الأعطال من أجهزة المستخدمين (دون بيانات شخصية).
- **روابط المتجر:** بعد النشر تجد رابط صفحة التطبيق في Product identity › URL، وشارة «Get it from
  Microsoft» من [Microsoft Store badge](https://apps.microsoft.com/badge).
