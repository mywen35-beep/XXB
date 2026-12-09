using System.IO;
using NUnit.Framework;
using XXB.Core.CreatureOcr;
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
    public void Public_beta_catalog_reads_as_four_unique_category_groups()
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "assets", "creature_catalog.xlsx");
        var entries = CreatureCatalog.ReadWorkbookEntries(path);
        var locations = CreatureCatalog.Locations(entries);

        Assert.That(entries, Has.Count.EqualTo(322));
        Assert.That(locations, Has.Count.EqualTo(322));
        Assert.That(locations.Values.Count(category => category == "河鱼"), Is.EqualTo(74));
        Assert.That(locations.Values.Count(category => category == "海鱼"), Is.EqualTo(68));
        Assert.That(locations.Values.Count(category => category == "赶海生物"), Is.EqualTo(82));
        Assert.That(locations.Values.Count(category => category == "昆虫"), Is.EqualTo(98));
        var history = new RecognitionHistory(locations, new Dictionary<string, int>());
        Assert.That(history.Observe("黑珍珠鱂"), Is.EqualTo("黑珍珠鱂"));
        Assert.That(locations["黑珍珠鳉"], Is.EqualTo("河鱼"));
        Assert.That(locations["黑珍珠鱂"], Is.EqualTo("河鱼"));
    }

    private static RecognitionHistory CreateHistory() =>
        new(Names.ToDictionary(name => name, _ => "图鉴"), new Dictionary<string, int>());
}
