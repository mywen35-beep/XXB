using System.IO;
using System.Text.Json;
using NUnit.Framework;
using XXB.Core.CreatureOcr;
using XXB.Desktop.Session;
using XXB.Windows.Storage;

namespace XXB.Tests;

[TestFixture]
public sealed class RecognitionHistoryTests
{
    private static readonly string[] Names =
    [
        "黑珍珠鳉", "酢漿灰蝶", "彩虹鱥", "彩虹鳟", "彩虹鲷",
        "蜣螂", "螳螂", "鳇鱼", "彩石鳑鲏", "脊尾齿指虾蛄", "电蛱蝶", "鲫鱼", "河鲀"
    ];

    [TestCase("黑珍珠鱂", "黑珍珠鳉")]
    [TestCase("酢浆灰蝶", "酢漿灰蝶")]
    [TestCase("彩虹鳜", "彩虹鱥")]
    [TestCase("蟑螂", "蜣螂")]
    [TestCase("黄鱼", "鳇鱼")]
    [TestCase("彩石磅皱", "彩石鳑鲏")]
    [TestCase("脊尾齿指虾姑", "脊尾齿指虾蛄")]
    [TestCase("电夹蝶", "电蛱蝶")]
    [TestCase("即鱼", "鲫鱼")]
    [TestCase("羌郎", "蜣螂")]
    [TestCase("河纯", "河鲀")]
    public void Corrects_missing_glyph_variants(string reading, string expected)
    {
        var history = CreateHistory();
        Assert.That(history.Observe(reading), Is.Null);
        Assert.That(history.Observe(reading), Is.Null);
        Assert.That(history.Observe(reading), Is.EqualTo(expected));
        Assert.That(history.Total, Does.ContainKey(expected));
    }

    [TestCase("醍鱼", "鳀鱼")]
    [TestCase("赤紅", "赤魟")]
    [TestCase("黄脚立1", "黄脚立")]
    [TestCase("红鲜", "红鲑")]
    [TestCase("翡翠玫斑马鱼", "翡翠斑马鱼")]
    [TestCase("彩石磅螃皱", "彩石鳑鲏")]
    public void Corrects_explicit_aliases_and_merges_existing_counts_using_bundled_catalog(
        string reading, string expected)
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "creature_catalog.xlsx");
        var catalog = CreatureCatalog.ReadWorkbook(path);
        var history = new RecognitionHistory(catalog, new() { [reading] = 2, [expected] = 1 });

        Assert.That(history.Total, Is.EquivalentTo(new Dictionary<string, int> { [expected] = 3 }));
        Assert.That(history.Observe(reading), Is.Null);
        Assert.That(history.Observe(reading), Is.Null);
        Assert.That(history.Observe(reading), Is.EqualTo(expected));
        Assert.That(history.Total, Is.EquivalentTo(new Dictionary<string, int> { [expected] = 4 }));
    }

    [TestCase("彩虹鳟")]
    [TestCase("彩虹鲷")]
    [TestCase("螳螂")]
    public void Preserves_valid_catalog_names_that_resemble_ocr_aliases(string reading)
    {
        var history = CreateHistory();
        Assert.That(history.Observe(reading), Is.EqualTo(reading));
        Assert.That(history.Observe(reading), Is.Null);
        Assert.That(history.Total[reading], Is.EqualTo(1));
    }

    [Test]
    public void Corrects_extra_prefix_for_alligator_gar_and_merges_existing_counts()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "creature_catalog.xlsx");
        var catalog = CreatureCatalog.ReadWorkbook(path);
        var history = new RecognitionHistory(catalog, new() { ["鱼鳄雀鳝"] = 2, ["鳄雀鳝"] = 1 });

        Assert.That(history.Total, Is.EquivalentTo(new Dictionary<string, int> { ["鳄雀鳝"] = 3 }));
        Assert.That(history.Observe("鱼鳄雀鳝"), Is.Null);
        Assert.That(history.Observe("鱼鳄雀鳝"), Is.Null);
        Assert.That(history.Observe("鱼鳄雀鳝"), Is.EqualTo("鳄雀鳝"));
        Assert.That(history.Total, Is.EquivalentTo(new Dictionary<string, int> { ["鳄雀鳝"] = 4 }));
    }

    [Test]
    public void Noise_does_not_enter_the_vote_or_change_popup_reset()
    {
        var history = CreateHistory();
        foreach (var noise in new[] { "虫", "ABC", "123", "A1", "12 34" })
        {
            for (var index = 0; index < 3; index++)
                Assert.That(history.Observe(noise), Is.Null);
        }
        Assert.That(history.Total, Is.Empty);
        Assert.That(history.Observe("鲫鱼"), Is.EqualTo("鲫鱼"));
        for (var index = 0; index < 3; index++)
            Assert.That(history.Observe("ABC"), Is.Null);
        Assert.That(history.Observe("鲫鱼"), Is.Null);
        for (var index = 0; index < 3; index++)
        {
            Assert.That(history.Observe(""), Is.Null);
            Assert.That(history.Observe("123"), Is.Null);
        }
        Assert.That(history.Observe("鲫鱼"), Is.EqualTo("鲫鱼"));
        Assert.That(history.Total["鲫鱼"], Is.EqualTo(2));
    }

    [Test]
    public void Public_beta_catalog_reads_unique_names_and_verified_insect_habitats()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "creature_catalog.xlsx");
        var entries = CreatureCatalog.ReadWorkbookEntries(path);
        var locations = CreatureCatalog.Locations(entries);

        Assert.That(entries, Has.Count.EqualTo(322));
        Assert.That(locations, Has.Count.EqualTo(322));
        Assert.That(locations.Values.Count(category => category == "海鱼"), Is.EqualTo(68));
        Assert.That(locations.Values.Count(category => category == "赶海生物"), Is.EqualTo(82));
        Assert.That(locations.Values, Does.Not.Contain("昆虫"));
        var insects = entries.Where(entry => entry.Id == CreatureCatalog.StableId("昆虫", entry.Name))
            .GroupBy(entry => entry.Habitat)
            .ToDictionary(group => group.Key, group => group.Count());
        Assert.That(insects, Is.EquivalentTo(new Dictionary<string, int>
        {
            ["空中"] = 34, ["树木枝干上"] = 21, ["草地"] = 14, ["花朵附近"] = 11,
            ["河流"] = 6, ["灌木丛附近"] = 5, ["矿石附近"] = 5, ["作物附近"] = 1, ["崖壁"] = 1
        }));
        Assert.That(locations.Values.Count(category => category == "河流"), Is.EqualTo(50));
        var history = new RecognitionHistory(locations, new Dictionary<string, int>());
        Assert.That(history.Observe("黑珍珠鱂"), Is.EqualTo("黑珍珠鱂"));
        Assert.That(locations["黑珍珠鳉"], Is.EqualTo("平原湖泊"));
        Assert.That(locations["黑珍珠鱂"], Is.EqualTo("平原湖泊"));
        Assert.That(locations["暴风雪豹纹守宫"], Is.EqualTo("崖壁"));
        Assert.That(locations["幸运的弧丽金龟"], Is.EqualTo("树木枝干上"));
    }

    [TestCase(0, "金色")]
    [TestCase(1, "金色")]
    [TestCase(2, "蓝色")]
    public void Saved_catalog_uses_verified_insect_habitats_without_changing_user_data(
        int version, string expectedQuality)
    {
        var root = Path.Combine(TestContext.CurrentContext.TestDirectory, $"insect-catalog-{Guid.NewGuid():N}");
        var store = new PortableStore(root);
        var totals = new Dictionary<string, int> { ["电蛱蝶"] = 7, ["海角蜜蜂"] = 3 };
        try
        {
            var entries = new CatalogEntry[]
            {
                new("saved-id", "电蛱蝶", "昆虫", "蓝色"),
                new("other-id", "海角蜜蜂", "我的花园", "金色"),
                new("custom-id", "自定义昆虫", "昆虫", "白色"),
                new("fish-id", "草鱼", "昆虫", "白色"),
            };
            if (version == 0)
            {
                store.Write("config/creature-catalog.json", entries.ToDictionary(entry => entry.Name, entry => entry.Habitat));
                store.Write("config/settings.json", new { CreatureTotals = totals });
            }
            else
            {
                var document = CreatureCatalog.ToDocument(entries);
                store.Write("config/settings.json", new
                {
                    Catalog = new { version, categories = document.GetProperty("categories") },
                    CreatureTotals = totals
                });
            }

            using var session = new WorkingSession(store);
            var catalog = session.GetCatalog();
            var locations = CreatureCatalog.Locations(catalog);
            Assert.That(locations["电蛱蝶"], Is.EqualTo("空中"));
            Assert.That(locations["海角蜜蜂"], Is.EqualTo("我的花园"));
            Assert.That(locations["自定义昆虫"], Is.EqualTo("昆虫"));
            Assert.That(locations["草鱼"], Is.EqualTo("昆虫"));
            Assert.That(catalog.Single(entry => entry.Name == "电蛱蝶"),
                Is.EqualTo(new CatalogEntry(version == 0 ? CreatureCatalog.StableId("昆虫", "电蛱蝶") : "saved-id",
                    "电蛱蝶", "空中", expectedQuality)));

            session.SaveCatalog(catalog);
            Assert.That(session.GetCatalog(), Is.EquivalentTo(catalog));
            Assert.That(store.Read<JsonElement>("config/settings.json").GetProperty("CreatureTotals")
                .Deserialize<Dictionary<string, int>>(), Is.EquivalentTo(totals));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static RecognitionHistory CreateHistory() =>
        new(Names.ToDictionary(name => name, _ => "图鉴"), new Dictionary<string, int>());
}
