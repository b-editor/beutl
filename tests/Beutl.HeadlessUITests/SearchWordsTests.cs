using Beutl.Controls.PropertyEditors;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SearchWordsTests
{
    [TestCase("blur radial", true)]
    [TestCase("blur sharpen", false)]
    [TestCase("ｂｌｕｒ　ＲＡＤＩＡＬ", true)]
    [TestCase("ぶらー", true)]
    [TestCase("ﾌﾞﾗｰ 放射", true)]
    [TestCase("ぼかし", false)]
    public void Every_word_has_to_occur_in_one_of_the_texts(string query, bool matches)
    {
        Assert.That(SearchWords.Parse(query).Match("Radial Blur", "放射ブラー", null), Is.EqualTo(matches));
    }
}
