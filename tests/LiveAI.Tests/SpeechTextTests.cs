using LiveAI.Core.Voice;

namespace LiveAI.Tests;

/// <summary>Cases carried over from the Python app's test_app.py and test_audiocpp.py.</summary>
public class SpeechTextTests
{
    [Fact]
    public void WaitsForACompleteSentence()
    {
        const string text = "First sentence. Second sentence is still";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["First sentence."], sentences);
        Assert.Equal("Second sentence is still", text[consumed..]);

        (sentences, consumed) = SpeechText.CompletedSentences("Second sentence is done", final: true);
        Assert.Equal(["Second sentence is done"], sentences);
        Assert.Equal("Second sentence is done".Length, consumed);
    }

    [Fact]
    public void BlankLinesSplitTablesWithoutPunctuation()
    {
        const string text = "传统团本合剂（持续2小时）\n合剂\n\t效果\n\n超级能量合剂\n\t+150法伤\n\n"
                            + "海加尔山还有四种新增合剂，同样持续2小时。\n\n泰坦合剂\n\t+1200生命";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["传统团本合剂（持续2小时）\n合剂\n\t效果", "超级能量合剂\n\t+150法伤", "海加尔山还有四种新增合剂，同样持续2小时。"], sentences);
        Assert.Equal("泰坦合剂\n\t+1200生命", text[consumed..]);

        (sentences, _) = SpeechText.CompletedSentences(text, final: true);
        Assert.Equal(4, sentences.Count);
        Assert.Equal("泰坦合剂\n\t+1200生命", sentences[^1]);
    }

    [Fact]
    public void ChineseSentencesNeedNoSpaceAfterPunctuation()
    {
        const string text = "打开 https://github.com/WowUp/WowUp/releases。下载 2.24.0-beta 的 Setup.exe！“装好了吗？”重新打开";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["打开 https://github.com/WowUp/WowUp/releases。", "下载 2.24.0-beta 的 Setup.exe！", "“装好了吗？”"], sentences);
        Assert.Equal("重新打开", text[consumed..]);
    }

    [Theory]
    [InlineData("It costs 3.5 dollars. Next", new[] { "It costs 3.5 dollars." })]
    [InlineData("It costs 3.", new string[0])]
    public void NumbersAreNotSentenceEnds(string text, string[] expected) =>
        Assert.Equal(expected, SpeechText.CompletedSentences(text, final: false).Sentences);

    [Fact]
    public void KeyIgnoresSpacingAndBullets() =>
        Assert.Equal(SpeechText.Key("- Hello  world."), SpeechText.Key("Hello world."));

    [Theory]
    [InlineData("Black Lotus 黑莲花\n\t8金\n\t★★★★★", "Black Lotus黑莲花，8金。")]
    [InlineData("**注意两张图纸需要单独购买：**瑟银零件在铁炉堡买", "注意两张图纸需要单独购买：瑟银零件在铁炉堡买。")]
    [InlineData("厚重的石头（Dense Stone）×88", "厚重的石头88。")]
    [InlineData("安戈洛环形山三座水晶塔（Northern / Eastern / Western Crystal Pylon）的坐标如下，直接按顺时针清过去最顺路：", "安戈洛环形山三座水晶塔的坐标如下，直接按顺时针清过去最顺路。")]
    [InlineData("北部水晶塔（Northern Crystal Pylon）：马绍尔营地东边高坡上", "北部水晶塔：马绍尔营地东边高坡上。")]
    [InlineData("艾萨拉 (Azshara) 悬崖，去菲拉斯萨兰纳尔（89.6，46.4）交任务（记得组队）", "艾萨拉悬崖，去菲拉斯萨兰纳尔交任务。")]
    [InlineData("Meet (quickly) at the inn (second floor).", "Meet at the inn.")]
    [InlineData("（仅括号内容）", "")]
    [InlineData("30～35级", "30到35级。")]
    [InlineData("225–300 推荐冲级路线", "225到300推荐冲级路线。")]
    [InlineData("你现在 49 级，差 1 级到 50 级找 High Priestess Laurena 即可。", "你现在49级，差1级到50级找 High Priestess Laurena即可。")]
    [InlineData("注意： 拿到奖励后） 推进后续：", "注意：拿到奖励后）推进后续。")]
    [InlineData("戒律10／神圣31／暗影0，劳瑞娜 / High Priestess Laurena，输入 /trade，进度3/3", "戒律10，神圣31，暗影0，劳瑞娜，High Priestess Laurena，输入 /trade，进度3/3。")]
    [InlineData("魔暴龙护手 + 魔暴龙皮护腿，自身全属性 +50，坐骑速度＋3%", "魔暴龙护手加魔暴龙皮护腿，自身全属性加50，坐骑速度加3%。")]
    [InlineData("「附魔盾牌－次级格挡」", "「附魔盾牌，次级格挡」。")]
    [InlineData("Flash Heal（快速治疗）：✅\nRenew（恢复）：❌", "Flash Heal：可以，Renew：不行。")]
    [InlineData("✅ Twilight Mementos. 🔥", "Twilight Mementos.")]
    [InlineData("①先清小怪 ②打尾王", "1、先清小怪，2、打尾王。")]
    [InlineData("要求>50且<60，误差±2，10÷2≠6", "要求大于50且小于60，误差正负2，10除以2不等于6。")]
    [InlineData("<|emotion:elation|>你现在49 级", "<|emotion:elation|>你现在49级。")]
    [InlineData("안녕하세요 저는 49 레벨입니다.", "안녕하세요 저는 49 레벨입니다.")]
    [InlineData("Level 35-42", "Level 35 to 42.")]
    [InlineData("好的～", "好的。")]
    [InlineData("～100金", "约100金。")]
    [InlineData("Hi-Explosive Bomb", "Hi-Explosive Bomb.")]
    [InlineData("调试器已连接 — 等待聊天页面", "调试器已连接，等待聊天页面。")]
    [InlineData("加基森 → 藏宝海湾", "加基森到藏宝海湾。")]
    [InlineData("- 40金：黑莲花", "40金：黑莲花。")]
    [InlineData("≥35级", "大于等于35级。")]
    [InlineData("★★★★★", "")]
    [InlineData("Hello.", "Hello.")]
    public void PrepareForTtsMatchesThePythonApp(string input, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(input));
}
