## Beutl'a Katkıda Bulunma Kılavuzu

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / __Türkçe__ / [Tiếng Việt](../vi/CONTRIBUTING.md)

Katkıda bulunmak istediğiniz için teşekkürler! Bu kılavuz, yerel bir derlemenin
nasıl hazırlanacağını, değişikliklerinizin nasıl test edilip biçimlendirileceğini
ve izlediğimiz kuralları anlatır.

### Ön koşullar

- **.NET SDK**: `11.0.100` veya daha yeni sürüm,
  [`global.json`](../../../global.json) dosyasında sabitlenmiştir
  (`rollForward: latestFeature`). Derlemenin CI ile aynı sürümü çözümlemesi için
  ilgili SDK'yı kurun.
- **Git**, bir özellik dalını push edebilecek durumda olmalıdır.
- Uygulamayı derlemek için `PATH` üzerinde **Node.js 24** veya daha yenisi ile
  **pnpm** veya **npm** (bkz. [harici aracı çalışma zamanı](../../development/external-agents.md)).
- FFmpeg derleme için gerekli **değildir**: IPC üzerinden erişilen ayrı bir
  `Beutl.FFmpegWorker` süreci olarak çalışır ve çalışma zamanında kurulur.

Beutl'un iki hedef framework'ü vardır: `net11.0` ve `net11.0-windows`. Yalnızca
Windows'a özgü hedefler Windows'ta derlenir; Linux/macOS'ta tek bir framework
gerektiğinde `-f net11.0` kullanın.

### Derleme / Test / Biçimlendirme

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs`, CI'da zorunludur ([Format check](../../../.github/workflows/format-check.yml));
bu yüzden push etmeden önce çalıştırın.

### Çalıştırma / Hata Ayıklama

Uygulamanın giriş noktası `src/Beutl` projesidir. Bu projeyi, geçerli platform
için hedef framework'ü seçen `./build.sh dev` (Windows'ta `.\build.ps1 dev`) ile
ya da `dotnet run --project src/Beutl -f net11.0` (Windows'ta
`-f net11.0-windows`) ile çalıştırın. IDE'nizde başlangıç projesi olarak da
ayarlayabilirsiniz.

### Pull request

Zaten devam ediyor olabilecek işin tekrarlanmaması için PR göndermeden önce bir
issue açmanız önerilir. Değişiklikler küçükse issue açmak gerekmeyebilir.

Geçmişi temiz tutmak için **rebase yapıp force push etmeyi unutmayın.**

PR şablonu bir açıklama, etkilenen alanlar, bir test planı ve varsa uyumsuz
değişiklikleri ister; lütfen şablonu doldurun. CI ve gözden geçirenlerin
uyguladığı bazı kurallar şunlardır:

- **Yeni mantık, `tests/` altında bir NUnit testiyle birlikte gelir** (örneğin
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Yeni XAML derlenmiş bağlamalar kullanır** (`x:CompileBindings="True"` +
  `x:DataType`).
- **GPL/MIT sınırını aşmayın**: MIT projelerinin `Beutl.FFmpegWorker` projesine
  bir `ProjectReference` vermemesi gerekir; ona yalnızca IPC üzerinden erişilir.
- **Mevcut dosyaların farklı göründüğü veya farklı duyulduğu durumları belirtin.**
  Bu tür bir değişikliğe izin verilir; sürüm notlarında anılabilmesi için bunu
  şablonun uyumsuz değişiklikler bölümünde açıklayın.

Derleme, test, kapsam ve mimariye ilişkin tüm gereksinimler
[geliştirme kalite kapılarında](../../development/quality-gates.md) listelenir.
FFmpeg worker'ını içeren paketleme değişiklikleri ayrıca
[GPL/MIT dağıtım gereksinimlerine](../../development/gpl-mit-boundary.md) de
uymalıdır.

### Genel API tasarımı

Rahatsız edici bir API'yi varsayılan olarak korumak yerine açıkça daha iyi bir
tasarımı tercih edin. Genel soyutlamaları dik (orthogonal) tutun; eklenti
yazarlarının mevcut uygulamanın dışındaki kullanım senaryolarını
karşılayabilmesini sağlayan arayüzleri, sanal genişletme noktalarını ve bir
araya getirilebilir ilkelleri (primitive) öne çıkarın.

Yalnızca çağrı noktalarını güncellemekten kaçınmak için `[Obsolete]`
bağdaştırıcıları, yinelenen `V2` türleri, eski (legacy) parametreler veya
uyumluluk sarmalayıcıları eklemeyin. Deponun kendi çağrı noktalarını aynı
değişiklikte güncelleyin. Yayımlanmış bir genişletilebilirlik sözleşmesi için
kullanımdan kaldırma dönemi yalnızca bakımcılar bunu açıkça kararlaştırdığında ve
PR ne zaman kaldırılacağını belgelediğinde uygulanabilir. Karar bariz olmadığında,
uyumluluğu ya da kapsamlı bir yeniden yazımı sessizce seçmek yerine bunu PR'da
açıklayın.

Genel bir arayüze eklenen üye soyuttur ve varsayılan bir uygulaması yoktur:
deponun kendi uygulamalarını aynı değişiklikte güncelleyin. `PackageApiChecker`,
Beutl'un başka bir sürümü için derlenmiş ve bu üyesi eksik olan bir genişletmeyi
yüklenirken bildirir.
Kod çözücüler ve yazı tipleri gibi ana makine (host) hizmetlerini zorunlu
parametre olarak geçirin, asla isteğe bağlı olarak değil. Bir yöntemin bir
hizmete ihtiyacı olmaya başladığında, hizmet olmadan da çalışan bir biçimi
korumak yerine imzasını değiştirin.

### Yeni kod nereye gider

- **`Beutl.Editor`**: kullanıcı arayüzü içermeyen düzenleme mantığı; kabuk (shell)
  olmadan headless bir host veya bir test tarafından kullanılabilir. Genişletme
  SDK'sıyla birlikte dağıtılır, bu nedenle genel türleri genel API'dir. Tek view
  model türü, özellik düzenleyicilerinin Avalonia içermeyen tabanıdır
  (`PropertyEditors/`); genişletmeler bundan türetilir.
- **`Beutl.Editor.Components`**: araç sekmeleri, düzenleyici görünümleri ve bunların
  view model'leri. SDK bunu içermez.
- **`Beutl`** (uygulama): yukarıdakilerin bir araya getirilmesi ve yalnızca
  uygulamanın kullandığı her şey.

Araç sekmeleri ve düzenleyiciler `EditViewModel` kullanmak yerine `IEditorContext`
üzerinden `IHistoryNavigator` gibi yetenek arayüzleri ister. `EditViewModel` bunları
kendi hizmet kayıt defterine kaydeder (`EditViewModel.Services.cs`). Yeni bir
yeteneği önce `internal` olarak ekleyin; `Beutl.Editor` içindeki genel bir yetenek
SDK API'sinin parçası olur.

Adı kaydedilen bir türü (örneğin bir genişletmeyi veya serileştirilmiş bir türü)
taşırken, kayıtlı yerleşimlerin, ayarların ve dosyaların yüklenmeye devam etmesi
için önceki adıyla `[FormerPersistedName]` ekleyin.

### Değişikliğin kapsamı ve dal güvenliği

Belirtilen değişikliğe ait kusurları ve gerilemeleri (regression) sonuna kadar
giderin. Bir iş gerçekten bağımsızsa veya yalnızca bir bakımcının sağlayabileceği
bilgi nedeniyle engellenmişse, belgelenmemiş bir TODO bırakmak yerine bu sınırı
açıkça belirtin.

Bir bakımcının açık onayı olmadan `.github/workflows/` altındaki mevcut dosyaları
değiştirmeyin. `main` veya `master` dalına asla force push yapmayın; bir özellik
dalı kullanın.

### Commit mesajları

[Conventional Commits](https://www.conventionalcommits.org/) kurallarına uyarız:

- `fix:`: hata düzeltmesi
- `feat:`: yeni özellik
- `refactor:`: davranışı koruyan yeniden düzenleme
- `docs:`: belgelendirme

Uyumsuz değişiklikler `feat!:` / `refactor!:` konusunu ve geçişi anlatan bir
`BREAKING CHANGE:` altbilgisini kullanır.

### Kod kılavuzu

[.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md) kullanıyoruz.

**Kullanıcı arayüzü uygulaması**
- Bir UserControl'ün olay işleyicisi karmaşıklaşırsa, onu bir Behavior'a ayırın veya `partial` kullanarak dosyayı bölün.

XAML dosyaları
- Girinti için dört boşluk kullanın.
- Bir denetime özellik eklerken ilk özelliği öğeyle aynı satıra koyun ve sonraki tüm özellikleri ayrı satırlarda, ilk özellikle hizalayın.
- `Binding` kullanırken [derlenmiş bağlamaları](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings) kullanın.
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Diğer belgeler

- [Proje yapısı kılavuzu](../../development/project-structure.md), modüllerin
  sorumluluklarını ve bağımlılık sınırlarını açıklar.
- [Arayüz tasarım kuralları](../../development/ui-design.md) ve
  [arayüz metni kuralları](../../development/ui-text-conventions.md), kullanıcı
  arayüzündeki her değişiklik için geçerlidir.
- [Genişletme yazarı kılavuzları](../../extension-authoring/README.md); işleme,
  araç sekmeleri, MCP araçları ve uyumsuz değişiklik geçişlerini kapsar. Bir
  genişletmeyi uygulamadan veya güncellemeden önce ilgili kılavuzu okuyun.
- Mağaza için malzeme veya nesne şablonu paketleme [veri paketlerinde](../../data-packages.md)
  anlatılır.
