using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ModernSearch;

int checks = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new Exception(name);
    checks++;
}

void Matches(string name, params string[] queries)
{
    var title = Title.Create(name);
    foreach (var query in queries) Check(title.Score(Query.Parse(query)) > 0, $"{query} -> {name}");
}

Matches("流浪地球", "流浪dq", "ll地球", "liu浪地球", "liulangdq", "lldiqiu", "liu l di q",
    "流lang地q", "地球 流浪", "lldq", "liu'lang di qiu", "地球");
Matches("流浪地球", "LL", "ld", "ｄｑ", "l l", "l.d.q");
Matches("進擊的巨人", "进击巨人", "進擊的巨人", "jjdjr", "JJ", "jr");
Matches("千与千寻", "千與千尋", "qyqx", "qianyuqianxun");
Matches("重慶森林", "cqsl", "chongqing", "cq");
Matches("音樂之聲", "yyzs", "yinyue");
Matches("绿皮书", "lvpi", "lüpi", "lu:pi", "lǜpíshū");
Matches("Léon: The Professional", "LEON", "proFessional leon", "Ｌｅｏｎ");
Matches("Müller", "muller", "MÜLLER");
Matches("进击的巨人", "jin击djr", "jinjidejuren");
Matches("Spider-Man", "spider man", "spiderman");
Matches("ＳＰＹ×ＦＡＭＩＬＹ", "spyfamily");
Matches("ぼっち・ざ・ろっく！", "ぼっちざろっく");
Matches("기생충", "기생충");
var film = Title.Create("流浪地球");
Check(film.Score(Query.Parse("lldq", false)) == 0, "pinyin disabled");
Check(film.Score(Query.Parse("dq", false)) == 0, "short initials disabled");
Check(film.Score(Query.Parse("dq", loose: false)) > 0, "contiguous initials without loose matching");
Check(film.Score(Query.Parse("li")) == 0, "two letters inside a syllable");
Check(film.Score(Query.Parse("lq")) == 0, "noncontiguous short initials");
Check(film.Score(Query.Parse("地球 流浪", true, false)) == 0, "loose disabled");
Check(film.Score(Query.Parse("l")) == 0, "single letter");
Check(film.Score(Query.Parse("...")) == 0, "empty normalized");
Check(film.Score(Query.Parse("流浪地球")) > film.Score(Query.Parse("流浪")), "exact > prefix");
Check(film.Score(Query.Parse("流浪")) > film.Score(Query.Parse("lldq")), "literal > initials");
var st = Query.Parse("st");
int exact = Title.Create("三体").Score(st);
int prefix = Title.Create("三体：黑暗森林").Score(st);
int fragment = Title.Create("我的三体").Score(st);
Check(Title.Create("ST").Score(st) > exact && exact > prefix && prefix > fragment && fragment > 0,
    "literal > full initials > initial prefix > initial fragment");
Check(Title.Create("Up").Score(Query.Parse("up")) > Title.Create("Up in the Air").Score(Query.Parse("up")), "short exact title");

var doc = new Document(Guid.NewGuid(), BaseItemKind.Movie, "Video", film, Title.Create("The Wandering Earth"));
Check(doc.Score(Query.Parse("wandering earth")) > 0, "original title");
Check((doc with { Name = doc.Original!, Original = film }).Score(Query.Parse("ld")) > 0, "original title initials");
var store = new IndexStore(Path.Combine(Path.GetTempPath(), $"modern-search-test-{Guid.NewGuid():N}.db"));
var docs = store.Load();
docs[doc.Id] = doc;
store.Save([doc.Id], docs, default);
var reloaded = store.Load()[doc.Id];
Check(reloaded.Score(Query.Parse("ll地球")) > 0, "reload");
Check(reloaded.Score(Query.Parse("dq")) > 0, "short initials after reload");
docs[doc.Id] = doc with { Name = Title.Create("千与千寻") };
store.Save([doc.Id], docs, default);
Check(store.Load()[doc.Id].Score(Query.Parse("qyqx")) > 0, "update");
docs.Clear();
store.Save([doc.Id], docs, default);
Check(store.Load().Count == 0, "delete");
Console.WriteLine($"{checks} checks passed");
