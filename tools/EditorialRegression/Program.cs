using System.Net;
using System.Reflection;
using System.Text.Json;
using HtmlAgilityPack;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Webezida.Controllers;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

var output = args.FirstOrDefault() ?? Path.Combine(Path.GetTempPath(), "webezida-editorial-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(output);
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
    ["Newsroom:DeterministicOnly"]="true", ["Newsroom:LocalAgentEnabled"]="false",
    ["Newsroom:ResearchEnabled"]="false", ["Pipeline:AutoPublish"]="true",
    ["Translation:UseSourceLanguageAsTarget"]="true", ["Images:Finder:AutoSelect"]="false"
}).Build();
var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=" + Path.Combine(output,"test.db")).Options;
await using var db = new AppDbContext(opts);
await db.Database.EnsureCreatedAsync();
var http = new DenyHttp();
var extractor = new ArticleExtractor(http,NullLogger<ArticleExtractor>.Instance);
var research = new ResearchEngine(db,null!,cfg,NullLogger<ResearchEngine>.Instance);
var pipeline = new NewsPipeline(db,null!,extractor,null!,null!,null!,new BackendSwitches(),
    new TranslationQualityGate(),NullLogger<NewsPipeline>.Instance,cfg,
    new TargetLanguageResolver(cfg,NullLogger<TargetLanguageResolver>.Instance),
    new DomainProfileRegistry(cfg,NullLogger<DomainProfileRegistry>.Instance),null!,research,null!);
var results = new List<object>();
var checks=0;
void Check(bool pass,string message) { checks++; if(!pass) throw new Exception("FAIL: "+message); }

foreach(var type in new[]{"technical","company","product","gaming"})
foreach(var lang in new[]{"ru","en"})
    await GenerateAndPublish(type, lang, Fixture(type,lang).Item1, string.Join(" ", Fixture(type,lang).Item2), null);

async Task GenerateAndPublish(string type, string lang, string title, string source, JsonElement? realRow)
{
    // Explicit synthetic acceptance fixtures, kept in this isolated SQLite database only.
    var html="<html><body><article>"+string.Join("",FactExtractor.SplitSentences(source).Select(p=>"<p>"+WebUtility.HtmlEncode(p)+"</p>"))+"</article></body></html>";
    var doc=new HtmlDocument();doc.LoadHtml(html);
    var parse=typeof(ArticleExtractor).GetMethod("ParseDocument",BindingFlags.NonPublic|BindingFlags.Instance)!;
    var parsed=((string Text,string? ImageUrl,string? ImageSource))parse.Invoke(extractor,[doc,new Uri("https://example.com/fixture/"+type+"/"+lang)])!;
    string? RowString(string name)=>realRow is { } row && row.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String?value.GetString():null;
    var canonicalUrl=RowString("CanonicalUrl")??"https://example.com/fixture/"+type+"/"+lang;
    var item=new NewsItem {Title=title,ExtractedText=parsed.Text,Language=lang,SourceName=RowString("SourceName")??"Isolated fixture "+type,
        CanonicalUrl=canonicalUrl, NormalizedUrl=TextUtil.NormalizeUrl(canonicalUrl),
        NormalizedTitle=TextUtil.NormalizeTitle(title),TitleHash=TextUtil.Sha256(TextUtil.NormalizeTitle(title)),
        ContentHash=TextUtil.Sha256(parsed.Text),Fingerprint=TextUtil.Fingerprint(title,canonicalUrl),Category=type=="gaming"?"games":"tech",
        ImageUrl=RowString("ImageUrl"),OriginalImageUrl=RowString("OriginalImageUrl"),
        LocalImagePath=RowString("LocalImagePath")??(realRow is null?"/images/fixture.jpg":null),
        SelectedImagePath=RowString("SelectedImagePath")??(realRow is null?"/images/fixture.jpg":null),ImageStatus="ready",
        SourceTags="fixture,"+type,PublishedAt=new DateTime(2026,12,1,0,0,0,DateTimeKind.Utc),Status=NewsStatus.New};
    db.NewsItems.Add(item);await db.SaveChangesAsync();
    db.NewsItemSources.Add(new NewsItemSource {NewsItemId=item.Id,SourceName=item.SourceName,SourceUrl=item.CanonicalUrl,Title=title});
    await db.SaveChangesAsync();
    var draft=await pipeline.GenerateForItemAsync(item.Id,CancellationToken.None);
    Check(item.Status==NewsStatus.Published,$"{type}/{lang}: pipeline published source-only article: {item.QualityJson}");
    Check(item.GenerationModel=="deterministic-v2" && item.QualityStatus=="pass",$"{type}/{lang}: source fidelity and quality decision persisted");
    Check(!NewsPublicationText.ContainsScaffolding(draft.Lead+draft.Summary+draft.Body),"no technical phrases");
    var active=await db.GeneratedPosts.SingleAsync(x=>x.NewsItemId==item.Id && x.IsActive);
    var normalizedSource=System.Text.RegularExpressions.Regex.Replace(TextUtil.StripHtml(parsed.Text),@"!+",".");
    normalizedSource=System.Text.RegularExpressions.Regex.Replace(normalizedSource,@"([.!?])\1+","$1");
    normalizedSource=System.Text.RegularExpressions.Regex.Replace(normalizedSource,@"\s+"," ");
    Check(NewsPipeline.ParseFacts(active.FactsJson).All(f=>normalizedSource.Contains(f,StringComparison.Ordinal)),"all stored provenance sentences occur in source after the bounded punctuation cleanup");
    Check(await db.NewsItemSources.CountAsync(x=>x.NewsItemId==item.Id)==1, "source provenance record persisted");
    if(realRow is null) Check(item.LocalImagePath=="/images/fixture.jpg", "isolated fixture image metadata preserved");
    var api=new PublicNewsApiController(db,NullLogger<PublicNewsApiController>.Instance){ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext()}};
    var apiResult=(FileContentResult)await api.Get(item.Id);
    using var payload=JsonDocument.Parse(apiResult.FileContents);
    Check(payload.RootElement.GetProperty("body").GetString()==draft.Body,"stored source-only article reaches public API projection");
    Check(payload.RootElement.GetProperty("originalUrl").GetString()==item.CanonicalUrl,"original link preserved");
    var words=(draft.Lead+" "+draft.Body).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length;
    await File.WriteAllTextAsync(Path.Combine(output,type+"-"+lang+".txt"),draft.Title+"\n\n"+draft.Lead+"\n\n"+draft.Body);
    results.Add(new {type,lang,words,sourceWords=parsed.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length,item.Id,item.Status,item.QualityStatus,realSource=realRow is not null});
    var before=await db.NewsItems.CountAsync();
    await pipeline.GenerateForItemAsync(item.Id,CancellationToken.None);
    Check(await db.NewsItems.CountAsync()==before && await db.GeneratedPosts.CountAsync(x=>x.NewsItemId==item.Id && x.IsActive)==1,"regeneration preserves identity and one active version");
    // Forging the first eight words of an excerpt must not qualify an invented tail.
    item.GeneratedBody += " The company gained 987654321 customers.";
    var forged=NewsPipeline.ApplyQuality(item,null,item.ValidationStatus);
    Check(!forged.Ok,"source-only fidelity gate rejects fabricated detail");
    db.Entry(item).State=EntityState.Unchanged;
}
if(args.Length>1 && File.Exists(args[1]))
{
    using var real=JsonDocument.Parse(await File.ReadAllTextAsync(args[1]));
    foreach(var row in real.RootElement.EnumerateArray())
    {
        var title=row.GetProperty("Title").GetString()??"";
        var language=row.GetProperty("Language").GetString()??"en";
        var text=row.GetProperty("ExtractedText").GetString()??"";
        var id=row.GetProperty("Id").GetInt32();
        await GenerateAndPublish("real-"+id,language,title,text,row.Clone());
    }
}
var legacy="Короткая выдержка из собранных данных: «Изменение работает только в версии 2.0 и сохраняет существующие настройки пользователя.». Контекст записи сохранён. Факты, которых нет в источнике, не добавлялись.";
Check(NewsPublicationText.Clean(legacy)=="Изменение работает только в версии 2.0 и сохраняет существующие настройки пользователя.","old RU body cleaned without losing fact");
var en="Short excerpt from the collected material: \"The change is available in version 2.0 and retains the existing user settings.\". The original report remains linked, and no facts absent from the source were added.";
Check(NewsPublicationText.Clean(en)=="The change is available in version 2.0 and retains the existing user settings.","old EN body cleaned without losing fact");
Check(NewsPublicationText.Clean("Короткая выдержка из собранных данных не заменяет полную статью.")=="Короткая выдержка из собранных данных не заменяет полную статью.","ordinary sentence stays intact");
foreach(var lang in new[]{"ru","en"})
{
    var legacyText=lang=="ru"
        ? "Короткая выдержка из собранных данных: «Изменение работает только в версии 2.0 и сохраняет существующие настройки пользователя.». Контекст записи сохранён. Факты, которых нет в источнике, не добавлялись."
        : "Short excerpt from the collected material: \"The change is available in version 2.0 and retains the existing user settings.\". The original report remains linked, and no facts absent from the source were added.";
    var published=new NewsItem{Title="Published localization regression",GeneratedTitle="Published localization regression",GeneratedLead=legacyText,GeneratedSummary=legacyText,
        GeneratedBody=legacyText,Language=lang,GeneratedLanguage=lang,SourceName="Actual source",CanonicalUrl="https://example.com/source/"+lang,
        PublishedAt=DateTime.UtcNow,Status=NewsStatus.PublishedManual,Category="tech",ContentType=NewsContentType.News,
        NormalizedUrl="https://example.com/published/"+lang,NormalizedTitle="published localization regression",TitleHash=TextUtil.Sha256("published"),
        ContentHash=TextUtil.Sha256(legacyText),Fingerprint=TextUtil.Fingerprint("published localization regression","https://example.com/published/"+lang)};
    db.NewsItems.Add(published);await db.SaveChangesAsync();
    var api=new PublicNewsApiController(db,NullLogger<PublicNewsApiController>.Instance){ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext()}};
    var response=(FileContentResult)await api.Get(published.Id);
    using var json=JsonDocument.Parse(response.FileContents);
    Check(json.RootElement.GetProperty("body").GetString()==NewsPublicationText.Clean(legacyText),$"legacy persisted {lang} publication is cleaned by the actual API");
    Check(json.RootElement.GetProperty("originalUrl").GetString()==published.CanonicalUrl,$"legacy persisted {lang} source link stays intact");
}
Check(http.Calls==0,"no network, LLM, gateway, translation or AI request during deterministic generation");
await File.WriteAllTextAsync(Path.Combine(output,"results.json"),JsonSerializer.Serialize(new{checks,results,aiCalls=0},new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine("EDITORIAL REGRESSION PASS "+checks+" checks; "+JsonSerializer.Serialize(results));

static (string,string[]) Fixture(string type,string lang)
{
    var labels=type switch {"technical"=>("производительность нового процессора","processor performance"),"company"=>("открытие исследовательского центра","research centre opening"),"product"=>("обновление редактора проектов","project editor update"),_=>("обновление сетевой игры","multiplayer game update")};
    var title=lang=="ru"?"Тестовый материал: "+labels.Item1:"Acceptance fixture: "+labels.Item2;
    var content=(type,lang) switch {
        ("technical","ru") => "Инженеры представили результаты испытаний нового сетевого контроллера с двумя портами по 25 Гбит/с. Испытания проводились на четырёх серверах с одинаковой операционной системой и разными сетевыми нагрузками. В режиме последовательной передачи контроллер обработал 24 Гбит/с на каждом порту. При включении шифрования пропускная способность снизилась до 21 Гбит/с. Потребление энергии измерялось отдельно от остальных компонентов сервера и составило 18 Вт под полной нагрузкой. Авторы испытаний указали, что приведённые показатели относятся только к использованной конфигурации. Драйвер поддерживает Linux 6.8 и более новые версии ядра. Поддержка Windows Server пока проходит проверку совместимости. Производитель не опубликовал дату розничных продаж и стоимость устройства.",
        ("technical","en") => "Engineers have published test results for a network controller with two 25 Gbit/s ports. The tests used four servers running the same operating system under different network loads. During sequential transfers, the controller handled 24 Gbit/s on each port. Enabling encryption reduced throughput to 21 Gbit/s. Power consumption was measured separately from the other server components and reached 18 watts at full load. The test authors state that these figures apply only to the configuration used in the trials. The driver supports Linux 6.8 and later kernel versions. Windows Server support is still undergoing compatibility testing. The manufacturer has not announced a retail release date or a price.",
        ("company","ru") => "Компания открыла исследовательский центр в Казани и объявила набор сотрудников. На первом этапе в центре будут работать 40 инженеров, занимающихся промышленными датчиками. Площадка включает лабораторию климатических испытаний и помещение для сборки прототипов. Компания арендовала здание на пять лет и не приобретала его в собственность. Центр будет сотрудничать с местным университетом по программе стажировок. Первые десять стажёров приступят к работе в феврале. По условиям программы студенты смогут использовать оборудование лаборатории под руководством сотрудников. Компания сообщила о планах расширения, но не раскрыла бюджет проекта. Решение о втором этапе будет принято после оценки результатов первого года.",
        ("company","en") => "The company has opened a research centre in Kazan and started recruiting staff. The first phase will employ 40 engineers working on industrial sensors. The site includes a climate testing laboratory and a room for assembling prototypes. The company leased the building for five years rather than purchasing it. The centre will work with a local university on an internship programme. The first ten interns are scheduled to start in February. Under the programme, students will be able to use laboratory equipment under staff supervision. The company has announced expansion plans without disclosing the project budget. A decision on the second phase will follow an assessment of the first year's results.",
        ("product","ru") => "Разработчики выпустили версию 2.4 редактора проектов с поддержкой истории изменений. Пользователь может сравнить две сохранённые версии и восстановить отдельный документ. История хранится локально и не требует регистрации в облачном сервисе. Обновление также добавляет экспорт таблиц в CSV с выбором кодировки. Для старых проектов формат хранения остаётся прежним, поэтому повторный импорт не нужен. При первом открытии новой версии приложение создаёт резервную копию настроек. Разработчики исправили ошибку, из-за которой большие документы открывались без последних комментариев. Обновление доступно для Windows и Linux. Версия для macOS будет опубликована после завершения проверки подписи приложения.",
        ("product","en") => "The developers have released version 2.4 of the project editor with revision history support. Users can compare two saved versions and restore an individual document. History is stored locally and does not require an account with a cloud service. The update also adds CSV table export with a choice of character encoding. Existing projects retain their storage format, so they do not need to be imported again. When the new version starts for the first time, the application backs up its settings. The developers fixed a bug that caused large documents to open without their latest comments. The update is available for Windows and Linux. The macOS version will follow once application signature checks are complete.",
        ("gaming","ru") => "Студия выпустила обновление сетевой игры с новой картой для командных боёв. На карте расположены три точки захвата и два маршрута обхода центральной площади. Матчи используют прежний лимит времени в 20 минут. Разработчики изменили систему подбора игроков, чтобы учитывать размер заранее собранных групп. В одиночной очереди это изменение не применяется. Обновление исправляет потерю звука двигателя после повторного подключения к серверу. Сохранённые повторы предыдущей версии остаются доступными для просмотра. На выходных студия проведёт сбор отзывов о балансе карты. Дата следующего изменения рейтингов пока не объявлена.",
        _ => "The studio has released a multiplayer game update with a new map for team battles. The map contains three capture points and two routes around the central square. Matches retain the existing time limit of 20 minutes. The developers changed matchmaking to take the size of organised groups into account. This change does not apply to the solo queue. The update fixes an engine audio bug that occurred after reconnecting to a server. Saved replays from the previous version remain available to watch. The studio will collect feedback on map balance over the weekend. A date for the next rating adjustment has not been announced."
    };
    var facts=FactExtractor.SplitSentences(content).Chunk(3).Select(x=>string.Join(" ",x)).ToArray();
    return (title,facts);
}

sealed class DenyHttp:IHttpClientFactory
{
    public int Calls {get;private set;}
    public HttpClient CreateClient(string name){Calls++;throw new Exception("Unexpected HTTP client during source-only fixture: "+name);}
}
