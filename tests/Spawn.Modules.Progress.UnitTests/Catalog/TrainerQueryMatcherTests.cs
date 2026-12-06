using System.Diagnostics;
using System.Net;
using System.Text;
using Spawn.Contracts;
using Spawn.Modules.Progress.Catalog;
using Xunit;

namespace Spawn.Modules.Progress.UnitTests.Catalog;

/// <summary>
/// Offline, foreground-quiet unit tests for Issue #118: clean-room <see cref="TrainerQueryMatcher"/>
/// and <see cref="FlingCleanRoomDiscoveryClient"/> fuzzy matching, numeral normalization,
/// English acronyms, Chinese Pinyin + fuzzy pronunciation, relevance ranking, and throughput.
/// </summary>
public sealed class TrainerQueryMatcherTests
{
    [Theory]
    [InlineData("GTA 3", "GTA III")]
    [InlineData("GTA III", "GTA 3")]
    [InlineData("Dark Souls 3", "Dark Souls III")]
    [InlineData("Dark Souls III", "Dark Souls 3")]
    [InlineData("Final Fantasy 7", "Final Fantasy VII")]
    [InlineData("Final Fantasy VII", "Final Fantasy 7")]
    [InlineData("Final Fantasy 10", "Final Fantasy X")]
    [InlineData("Final Fantasy X", "Final Fantasy 10")]
    [InlineData("Final Fantasy 16", "Final Fantasy XVI")]
    [InlineData("Final Fantasy XVI", "Final Fantasy 16")]
    [InlineData("Street Fighter 4", "Street Fighter IV")]
    [InlineData("Civilization 5", "Civilization V")]
    [InlineData("Civilization 6", "Civilization VI")]
    [InlineData("Diablo 1", "Diablo I")]
    [InlineData("Game 20", "Game XX")]
    [InlineData("巫师三", "巫师 3")]
    [InlineData("巫师 3", "巫师三")]
    [InlineData("博德之门三", "博德之门 3")]
    [InlineData("博德之门 3", "博德之门三")]
    [InlineData("最终幻想十六", "最终幻想 16")]
    [InlineData("最终幻想XVI", "最终幻想十六")]
    public void NumeralNormalization_ArabicRomanAndChineseSequels_MatchBidirectionally(string query, string target)
    {
        TrainerQueryMatchResult result = TrainerQueryMatcher.Match(query, target);
        Assert.True(result.IsMatch, $"Expected '{query}' to match '{target}'.");
        Assert.True(result.Score >= 0.90, $"Expected high numeral-normalized score for '{query}' vs '{target}', got {result.Score:F3}.");
    }

    [Fact]
    public void NumeralNormalization_SingleLetterRomanAndLeadingChineseNumeralGuards_PreventFalseManglings()
    {
        // "i" inside "Civilization" must NEVER be rewritten to "1".
        Assert.Equal("civilization", TrainerQueryMatcher.NormalizeForSearch("Civilization"));
        Assert.Equal("civilization 6", TrainerQueryMatcher.NormalizeForSearch("Civilization VI"));

        // Leading standalone I / V / X must NOT be converted to 1 / 5 / 10.
        Assert.Equal("i am bread", TrainerQueryMatcher.NormalizeForSearch("I Am Bread"));
        Assert.Equal("v rising", TrainerQueryMatcher.NormalizeForSearch("V Rising"));
        Assert.Equal("x men", TrainerQueryMatcher.NormalizeForSearch("X-Men"));

        Assert.False(TrainerQueryMatcher.Match("1 Am Bread", "I Am Bread").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("5 Rising", "V Rising").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("10 Men", "X-Men").IsMatch);

        // Leading Chinese numeral in title like "三国无双" must remain intact.
        Assert.Equal("三国无双", TrainerQueryMatcher.NormalizeForSearch("三国无双"));
        Assert.True(TrainerQueryMatcher.Match("sanguowushuang", "三国无双").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("3国无双", "三国无双").IsMatch);
    }

    [Theory]
    [InlineData("女神异闻录3", "女神异闻录３ Reload")]
    [InlineData("50", "Game ５０ Edition")]
    [InlineData("Pokemon", "Pokémon Legends")]
    [InlineData("Okami", "Ōkami HD")]
    [InlineData("Baldurs Gate III", "Baldur’s Gate 3")]
    [InlineData("Baldur's Gate 3", "Baldurs Gate III")]
    [InlineData("nier automata", "NieR:Automata")]
    [InlineData("spiderman", "Spider-Man Remastered")]
    [InlineData("黑神话悟空", "黑神话：悟空")]
    [InlineData("elden ring", "Elden Ring™")]
    public void PunctuationFullwidthAndDiacritics_NormalizeCleanly(string query, string target)
    {
        TrainerQueryMatchResult result = TrainerQueryMatcher.Match(query, target);
        Assert.True(result.IsMatch, $"Expected '{query}' to match '{target}'.");
        Assert.True(result.Score >= 0.88, $"Expected normalized score >= 0.88 for '{query}' vs '{target}', got {result.Score:F3}.");
    }

    [Fact]
    public void Normalization_TrademarkGlyphsAndFullwidthDigits_CleanOutput()
    {
        Assert.Equal("elden ring", TrainerQueryMatcher.NormalizeForSearch("Elden Ring™"));
        Assert.Equal("女神异闻录 3 reload", TrainerQueryMatcher.NormalizeForSearch("女神异闻录３ Reload"));
        Assert.Equal("50", TrainerQueryMatcher.NormalizeForSearch("５０"));
    }

    [Theory]
    [InlineData("P3R", "Persona 3 Reload")]
    [InlineData("GTA", "Grand Theft Auto: San Andreas")]
    [InlineData("GTASA", "Grand Theft Auto: San Andreas")]
    [InlineData("GTA SA", "Grand Theft Auto: San Andreas")]
    [InlineData("GTA 3", "Grand Theft Auto III")]
    [InlineData("GTA III", "Grand Theft Auto III")]
    [InlineData("GTAV", "Grand Theft Auto V")]
    [InlineData("GTA5", "Grand Theft Auto V")]
    [InlineData("BG3", "Baldur's Gate 3")]
    [InlineData("ER", "Elden Ring")]
    [InlineData("ER", "Elden Ring: Deluxe Edition")]
    [InlineData("DS3", "Dark Souls III")]
    [InlineData("DSIII", "Dark Souls III")]
    [InlineData("FF7R", "Final Fantasy VII Remake")]
    [InlineData("CP2077", "Cyberpunk 2077")]
    [InlineData("MHW", "Monster Hunter: World")]
    [InlineData("TW3", "The Witcher 3: Wild Hunt")]
    [InlineData("W3", "The Witcher 3: Wild Hunt")]
    [InlineData("TES5", "The Elder Scrolls V: Skyrim")]
    [InlineData("LOZ", "The Legend of Zelda")]
    [InlineData("TLOZ", "The Legend of Zelda")]
    public void EnglishAcronyms_MatchExpectedGameTitles(string acronym, string title)
    {
        TrainerQueryMatchResult result = TrainerQueryMatcher.Match(acronym, title);
        Assert.True(result.IsMatch, $"Expected acronym '{acronym}' to match '{title}'.");
        Assert.Equal(TrainerQueryMatchKind.Acronym, result.MatchKind);
    }

    [Theory]
    [InlineData("nvshen", "女神异闻录３ Reload", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("nvshenyiwenlu3", "女神异闻录３ Reload", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("nsywl", "女神异闻录３ Reload", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("nsywl3", "女神异闻录３ Reload", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("heishenhua", "黑神话：悟空", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("hei shen hua", "黑神话：悟空", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("hsh", "黑神话：悟空", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("hshwk", "黑神话：悟空", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("heisenhua", "黑神话：悟空", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("heishenghua", "黑神话：悟空", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("feishenhua", "黑神话：悟空", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("aierdeng", "艾尔登法环", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("aierden", "艾尔登法环", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("aedfh", "艾尔登法环", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("aierdenfahuan", "艾尔登法环", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("bodezhimen3", "博德之门 3", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("bdzm3", "博德之门 3", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("bdzmIII", "博德之门 3", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("bodezimen3", "博德之门 3", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("bodezhimeng3", "博德之门 3", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("xixuegui", "吸血鬼幸存者", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("xixiegui", "吸血鬼幸存者", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("xxgxcz", "吸血鬼幸存者", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("xincunze", "吸血鬼幸存者", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("ws3", "巫师 3", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("ws3", "巫师三", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("lvshen", "女神异闻录３ Reload", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("lenwang", "仁王 2", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("cuanshuo", "塞尔达传说", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("angheipohuaishen", "暗黑破坏神", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("zuizhonghuanxianqi", "最终幻想七", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("huanyedabiaoke", "荒野大镖客", TrainerQueryMatchKind.FuzzyPinyin)]
    [InlineData("chongsheng", "重生细胞", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("zhongsheng", "重生细胞", TrainerQueryMatchKind.FullPinyin)]
    [InlineData("csxb", "重生细胞", TrainerQueryMatchKind.PinyinInitials)]
    [InlineData("zsxb", "重生细胞", TrainerQueryMatchKind.PinyinInitials)]
    public void ChinesePinyin_FullSpacedInitialsPolyphonesAndFuzzy_MatchWithExpectedKind(
        string query,
        string target,
        TrainerQueryMatchKind expectedKind)
    {
        TrainerQueryMatchResult result = TrainerQueryMatcher.Match(query, target);
        Assert.True(result.IsMatch, $"Expected '{query}' to match '{target}'.");
        Assert.Equal(expectedKind, result.MatchKind);
    }

    [Theory]
    [InlineData("hydbk", "荒野大镖客 2")]
    [InlineData("dabiaoke", "荒野大镖客 2")]
    [InlineData("xqtd", "崩坏：星穹铁道")]
    [InlineData("nvshenyiwenlu", "女神異聞錄 5")]
    [InlineData("aierdengfahuan", "艾爾登法環")]
    [InlineData("bodezhimen", "博德之門 3")]
    [InlineData("shishenzhe", "弑神者 3")]
    [InlineData("longcunzheng", "胧村正")]
    [InlineData("feihong", "绯红结系")]
    [InlineData("tiansuizhixiaodaoji", "天穗之咲稻姬")]
    [InlineData("longzhixintiao", "龍之信條 2")]
    [InlineData("zhancheng", "戰城")]
    public void ChinesePinyin_Level2AndTraditionalSupplementCharacters_MatchAccurately(string query, string target)
    {
        TrainerQueryMatchResult result = TrainerQueryMatcher.Match(query, target);
        Assert.True(result.IsMatch, $"Expected supplement query '{query}' to match '{target}'.");
    }

    [Fact]
    public void CrossFieldMatching_MixedEnglishAndChineseQuery_MatchesAcrossTitleAndCanonicalName()
    {
        var doc = TrainerQueryMatcher.IndexDocument(
            ("艾尔登法环", 1.0, true),
            ("Elden Ring", 0.98, true));

        TrainerQueryMatchResult result = TrainerQueryMatcher.MatchFields(
            TrainerQueryMatcher.PrepareQuery("elden 环"),
            doc);

        Assert.True(result.IsMatch);
        Assert.Equal(TrainerQueryMatchKind.TokenMatch, result.MatchKind);
    }

    [Fact]
    public void RelevanceScoring_StrictPriorityOrder_ExactAbovePrefixAboveSubstringAboveAcronymAbovePinyinAboveFuzzy()
    {
        // On a Chinese title: Exact > Prefix > Substring > Full Pinyin > Pinyin Initials > Fuzzy Pinyin.
        const string title = "黑神话：悟空";
        double exact = TrainerQueryMatcher.Match("黑神话：悟空", title).Score;
        double prefix = TrainerQueryMatcher.Match("黑神话", title).Score;
        double substring = TrainerQueryMatcher.Match("悟空", title).Score;
        double fullPinyin = TrainerQueryMatcher.Match("heishenhua", title).Score;
        double initials = TrainerQueryMatcher.Match("hshwk", title).Score;
        double fuzzyPinyin = TrainerQueryMatcher.Match("heisenhua", title).Score;

        Assert.True(exact > prefix, $"exact ({exact}) should beat prefix ({prefix})");
        Assert.True(prefix > substring, $"prefix ({prefix}) should beat substring ({substring})");
        Assert.True(substring > fullPinyin, $"substring ({substring}) should beat fullPinyin ({fullPinyin})");
        Assert.True(fullPinyin > initials, $"fullPinyin ({fullPinyin}) should beat initials ({initials})");
        Assert.True(initials > fuzzyPinyin, $"initials ({initials}) should beat fuzzyPinyin ({fuzzyPinyin})");

        // Exact Pinyin candidate must outrank fuzzy Pinyin candidate for the same query.
        double exactPyMatch = TrainerQueryMatcher.Match("heisenhua", "黑森花").Score;
        double fuzzyPyMatch = TrainerQueryMatcher.Match("heisenhua", "黑神话：悟空").Score;
        Assert.True(exactPyMatch > fuzzyPyMatch, $"Exact Pinyin ({exactPyMatch}) must outrank fuzzy Pinyin ({fuzzyPyMatch}).");

        // On an English title: Exact > Numeral-normalized > Prefix > Acronym.
        const string bg3 = "Baldur's Gate 3";
        double enExact = TrainerQueryMatcher.Match("Baldur's Gate 3", bg3).Score;
        double enNumeral = TrainerQueryMatcher.Match("Baldur's Gate III", bg3).Score;
        double enPrefix = TrainerQueryMatcher.Match("Baldur's Gate", bg3).Score;
        double enAcronym = TrainerQueryMatcher.Match("BG3", bg3).Score;

        Assert.True(enExact > enNumeral);
        Assert.True(enNumeral > enPrefix);
        Assert.True(enPrefix > enAcronym);
    }

    [Fact]
    public void NegativeCasesAndEmptyQueries_BehaveCleanlyWithoutFalsePositives()
    {
        // Empty and whitespace queries pass through.
        Assert.True(TrainerQueryMatcher.Match("", "黑神话：悟空").IsMatch);
        Assert.True(TrainerQueryMatcher.Match("   ", "Elden Ring").IsMatch);
        Assert.True(TrainerQueryMatcher.Match(null, "Baldur's Gate 3").IsMatch);

        // Unrelated queries must NOT match.
        Assert.False(TrainerQueryMatcher.Match("xyzzy", "黑神话：悟空").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("mario kart", "艾尔登法环").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("minecraft", "博德之门 3").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("qwerty", "Elden Ring").IsMatch);

        // Non-transitive n/l/r guard: n <-> l and r <-> l are valid, but n must NOT match r!
        Assert.False(TrainerQueryMatcher.Match("nenwang", "仁王").IsMatch);

        // Single-char Latin query must NOT match via acronym or Pinyin initials.
        Assert.False(TrainerQueryMatcher.Match("h", "黑神话：悟空").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("e", "艾尔登法环").IsMatch);
        Assert.Equal(0.0, FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("e", "Elden Ring Trainer"));

        // 2-char acronym "er" matches Elden Ring, NOT Witcher / Cyberpunk / Monster Hunter in FLiNG discovery!
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("ER", "Elden Ring Trainer") >= 0.70);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("ER", "The Witcher 3: Wild Hunt Trainer") < 0.48);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("ER", "Cyberpunk 2077 Trainer") < 0.48);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("ER", "Monster Hunter: World Trainer") < 0.48);
    }

    [Fact]
    public void GetPinyinReadings_GbkLevel4CharactersOutsideGb2312Level1_ReturnEmptyWithoutFabricatedSyllables()
    {
        // Unmapped GBK Level-4 characters (lead 0xB0..0xD7, trail 0x40..0xA0) must NEVER leak into
        // the GB 2312-80 Level-1 binary search table and fabricate neighboring syllables.
        char[] unmappedGbk4Chars = ['諸', '臨', '義', '諜', '詛', '識', '盡', '監', '盤'];
        foreach (char ch in unmappedGbk4Chars)
        {
            Assert.Empty(TrainerQueryMatcher.GetPinyinReadings(ch));
        }

        // Exact GB2312 Level-1 bounds still resolve accurately.
        Assert.Equal(["a"], TrainerQueryMatcher.GetPinyinReadings('啊'));
        Assert.Equal(["zuo"], TrainerQueryMatcher.GetPinyinReadings('座'));
        Assert.Contains("nv", TrainerQueryMatcher.GetPinyinReadings('女'));

        // Regression assertions against fabricated syllable false positives.
        Assert.False(TrainerQueryMatcher.Match("zheng", "戰神：諸神黃昏").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("ning", "天國降臨：救贖").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("bao", "血盡之盤").IsMatch);
    }

    [Fact]
    public void RawRomanAcronyms_PreserveFullRomanTokensAndBlockCrossSequelFalsePositives()
    {
        // Positive exact raw-Roman acronyms across discovery scoring and sidebar matching.
        (string Query, string Candidate)[] validRomanAcronyms =
        [
            ("GTAIV", "Grand Theft Auto IV Trainer"),
            ("GTAIII", "Grand Theft Auto III Trainer"),
            ("GTAV", "Grand Theft Auto V Trainer"),
            ("FFV", "Final Fantasy V Trainer"),
            ("FFVII", "Final Fantasy VII Trainer"),
            ("FFVII", "Final Fantasy VII Remake Trainer"),
            ("FFX", "Final Fantasy X Trainer"),
            ("FFXVI", "Final Fantasy XVI Trainer"),
            ("DSII", "Dark Souls II Trainer"),
            ("DSIII", "Dark Souls III Trainer"),
            ("MGSV", "Metal Gear Solid V Trainer"),
            ("DMCV", "Devil May Cry V Trainer"),
        ];

        foreach (var (query, candidate) in validRomanAcronyms)
        {
            double discoveryScore = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore(query, candidate);
            Assert.True(discoveryScore >= 0.70, $"Expected '{query}' to match '{candidate}' in discovery, got {discoveryScore:F3}.");

            TrainerQueryMatchResult sidebarMatch = TrainerQueryMatcher.Match(query, candidate, stripTrainerNoise: true);
            Assert.True(sidebarMatch.IsMatch, $"Expected '{query}' to match '{candidate}' in sidebar matcher.");
        }

        // Negative cross-sequel pairs must be rejected in BOTH discovery (< 0.48) and sidebar Match (IsMatch == false).
        (string Query, string Candidate)[] crossSequelNonMatches =
        [
            ("FFV", "Final Fantasy VII Trainer"),
            ("FFV", "Final Fantasy VIII Trainer"),
            ("FF V", "Final Fantasy VII Trainer"),
            ("FF V", "Final Fantasy VIII Trainer"),
            ("FFX", "Final Fantasy XII Trainer"),
            ("FFX", "Final Fantasy XVI Trainer"),
            ("FF X", "Final Fantasy XII Trainer"),
            ("FF X", "Final Fantasy XVI Trainer"),
            ("GTAI", "Grand Theft Auto III Trainer"),
            ("GTAI", "Grand Theft Auto IV Trainer"),
            ("DSI", "Dark Souls II Trainer"),
            ("DSI", "Dark Souls III Trainer"),
            ("DS I", "Dark Souls II Trainer"),
            ("DS I", "Dark Souls III Trainer"),
            ("FF1", "Final Fantasy X Trainer"),
            ("FF1", "Final Fantasy XII Trainer"),
            ("FF1", "Final Fantasy XVI Trainer"),
            ("FF 1", "Final Fantasy XVI Trainer"),
        ];

        foreach (var (query, candidate) in crossSequelNonMatches)
        {
            double discoveryScore = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore(query, candidate);
            Assert.True(discoveryScore < 0.48, $"Cross-sequel '{query}' must NOT match '{candidate}' in discovery, got {discoveryScore:F3}.");

            string bareTitle = candidate.Replace(" Trainer", string.Empty, StringComparison.Ordinal);
            TrainerQueryMatchResult sidebarMatch = TrainerQueryMatcher.Match(query, bareTitle);
            Assert.False(sidebarMatch.IsMatch, $"Cross-sequel '{query}' must NOT match '{bareTitle}' in sidebar matcher (got {sidebarMatch.MatchKind} {sidebarMatch.Score:F3}).");
        }
    }

    [Fact]
    public void TwoLetterCjkHeadSegmentInitials_MatchColonSeparatedTitlesWhileBlockingMidWordNoise()
    {
        (string Query, string Title)[] headSegmentMatches =
        [
            ("zl", "只狼：影逝二度"),
            ("zs", "战神：诸神黄昏"),
            ("zs", "戰神：諸神黃昏"),
            ("rl", "如龙：维新"),
            ("rw", "仁王：完全版"),
            ("fs", "辐射：新维加斯"),
        ];

        foreach (var (query, title) in headSegmentMatches)
        {
            TrainerQueryMatchResult res = TrainerQueryMatcher.Match(query, title);
            Assert.True(res.IsMatch, $"Expected 2-letter head-segment initials '{query}' to match '{title}'.");
            Assert.Equal(TrainerQueryMatchKind.PinyinInitials, res.MatchKind);
        }

        // Mid-word 2-letter prefixes inside a longer unseparated CJK word remain blocked.
        Assert.False(TrainerQueryMatcher.Match("zz", "战争机器").IsMatch);
        Assert.False(TrainerQueryMatcher.Match("hs", "黑神话：悟空").IsMatch);
    }

    [Fact]
    public void FlingDiscoveryScoring_NumeralAcronymPunctuationAndSequelPenalty_RankAccurately()
    {
        // Exact > numeral-normalized > acronym; sequel mismatches stay below threshold.
        double dsExact = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Dark Souls III", "Dark Souls III Trainer");
        double dsNumeral = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Dark Souls 3", "Dark Souls III Trainer");
        double dsAcronym = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("DS3", "Dark Souls III Trainer");
        double dsWrongSequel = FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Dark Souls 3", "Dark Souls II Trainer");

        Assert.Equal(1.0, dsExact);
        Assert.True(dsNumeral >= 0.90 && dsNumeral < dsExact);
        Assert.True(dsAcronym >= 0.70 && dsAcronym < dsNumeral);
        Assert.True(dsWrongSequel < 0.48, $"Sequel mismatch should stay below 0.48, got {dsWrongSequel:F3}.");

        // Key FLiNG queries from #118.
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("P3R", "Persona 3 Reload Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("P3R", "Persona 3 Portable Trainer") < 0.48);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("GTA 3", "Grand Theft Auto III Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("GTA III", "Grand Theft Auto III Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("GTA 3", "Grand Theft Auto V Trainer") < 0.48);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("GTASA", "Grand Theft Auto: San Andreas Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("BG3", "Baldur’s Gate 3 Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("FF7R", "Final Fantasy VII Remake Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("CP2077", "Cyberpunk 2077 Trainer") >= 0.70);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("shen", "Shenmue III Trainer") >= 0.75);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("NieR Automata", "NieR:Automata Trainer") >= 0.95);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Pokemon", "Pokémon Trainer") >= 0.95);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Final Fantasy 10", "Final Fantasy X Trainer") >= 0.90);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Civilization 5", "Civilization V Trainer") >= 0.90);
        Assert.True(FlingCleanRoomDiscoveryClient.ComputeTitleMatchScore("Elden Ring", "Hollow Knight Trainer") < 0.48);
    }

    [Fact]
    public async Task FlingDiscoverySearchAsync_LocalCachedIndex_RanksAcronymNumeralAndPrefixQueriesAtTop()
    {
        await using var sandbox = new ProgressTestSandbox();
        const string syntheticIndexHtml = """
            <!DOCTYPE html>
            <html><body><main class="entry-content"><ul>
              <li><a href="https://flingtrainer.com/trainer/persona-3-reload-trainer/">Persona 3 Reload Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/persona-3-portable-trainer/">Persona 3 Portable Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/grand-theft-auto-iii-trainer/">Grand Theft Auto III Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/grand-theft-auto-san-andreas-trainer/">Grand Theft Auto: San Andreas Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/grand-theft-auto-v-trainer/">Grand Theft Auto V Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/shenmue-iii-trainer/">Shenmue III Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/elden-ring-trainer/">Elden Ring Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/the-witcher-3-wild-hunt-trainer/">The Witcher 3: Wild Hunt Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/cyberpunk-2077-trainer/">Cyberpunk 2077 Trainer</a></li>
              <li><a href="https://flingtrainer.com/trainer/final-fantasy-vii-remake-trainer/">Final Fantasy VII Remake Trainer</a></li>
            </ul></main></body></html>
            """;

        using var handler = new RecordingMockHttpHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Equals(FlingUrlPolicy.AllTrainersIndexUrl, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(syntheticIndexHtml, Encoding.UTF8, "text/html"),
                };
            }

            if (url.StartsWith(FlingUrlPolicy.WpJsonPostsEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        using var discovery = new FlingCleanRoomDiscoveryClient(sandbox.Paths, httpClient);

        TrainerMatchResult p3r = await discovery.SearchAsync("g1", "P3R", TrainerTitleSource.User, includeArchive: false);
        Assert.True(p3r.Succeeded);
        Assert.Equal("Persona 3 Reload Trainer", Assert.Single(p3r.Candidates).Title);

        TrainerMatchResult gta3 = await discovery.SearchAsync("g2", "GTA 3", TrainerTitleSource.User, includeArchive: false);
        Assert.Equal("Grand Theft Auto III Trainer", gta3.Candidates[0].Title);
        Assert.DoesNotContain(gta3.Candidates, c => c.Title == "Grand Theft Auto V Trainer");

        TrainerMatchResult gtaIii = await discovery.SearchAsync("g3", "GTA III", TrainerTitleSource.User, includeArchive: false);
        Assert.Equal("Grand Theft Auto III Trainer", gtaIii.Candidates[0].Title);

        TrainerMatchResult shen = await discovery.SearchAsync("g4", "shen", TrainerTitleSource.User, includeArchive: false);
        Assert.Equal("Shenmue III Trainer", shen.Candidates[0].Title);

        TrainerMatchResult er = await discovery.SearchAsync("g5", "ER", TrainerTitleSource.User, includeArchive: false);
        Assert.Equal("Elden Ring Trainer", Assert.Single(er.Candidates).Title);

        // /all-trainers/ fetched strictly once thanks to 24h local cache.
        Assert.Equal(1, handler.Calls.Count(c => c.Uri.AbsoluteUri.Equals(FlingUrlPolicy.AllTrainersIndexUrl, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Performance_1000PreIndexedTitles_SearchCompletesWithinLatencyBudget()
    {
        string[] baseSamples =
        [
            "女神异闻录３ Reload",
            "黑神话：悟空",
            "艾尔登法环",
            "博德之门 3",
            "吸血鬼幸存者",
            "巫师 3：狂猎",
            "赛博朋克 2077",
            "只狼：影逝二度",
            "空洞骑士",
            "荒野大镖客 2",
        ];

        string[] englishSamples =
        [
            "Persona 3 Reload",
            "Black Myth: Wukong",
            "Elden Ring",
            "Baldur's Gate 3",
            "Vampire Survivors",
            "The Witcher 3: Wild Hunt",
            "Cyberpunk 2077",
            "Sekiro: Shadows Die Twice",
            "Hollow Knight",
            "Red Dead Redemption 2",
        ];

        var docs = new TrainerQueryMatcher.IndexedDocument[1000];
        for (int i = 0; i < docs.Length; i++)
        {
            int idx = i % baseSamples.Length;
            docs[i] = TrainerQueryMatcher.IndexDocument(
                ($"{baseSamples[idx]} {i}", 1.0, true),
                ($"{englishSamples[idx]} {i}", 0.98, true));
        }

        // Warm up JIT & static tables once.
        TrainerQueryMatcher.PreparedQuery warmupQuery = TrainerQueryMatcher.PrepareQuery("heisenhua");
        foreach (var d in docs)
        {
            _ = TrainerQueryMatcher.MatchFields(warmupQuery, d);
        }

        // Measure median over 5 search passes across all 1,000 titles.
        string[] testQueries = ["heisenhua", "nsywl3", "P3R", "bdzmIII", "aedfh"];
        var elapsedMs = new double[testQueries.Length];
        for (int run = 0; run < testQueries.Length; run++)
        {
            var sw = Stopwatch.StartNew();
            TrainerQueryMatcher.PreparedQuery pq = TrainerQueryMatcher.PrepareQuery(testQueries[run]);
            int hitCount = 0;
            for (int i = 0; i < docs.Length; i++)
            {
                if (TrainerQueryMatcher.MatchFields(pq, docs[i]).IsMatch)
                {
                    hitCount++;
                }
            }

            sw.Stop();
            Assert.True(hitCount >= 100, $"Expected >=100 matches for '{testQueries[run]}', got {hitCount}.");
            elapsedMs[run] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(elapsedMs);
        double medianMs = elapsedMs[elapsedMs.Length / 2];
        // Typical isolated latency is ~3ms for 1,000 pre-indexed titles; allow headroom for parallel
        // BELOW_NORMAL_PRIORITY_CLASS test runs and shared CI runners while still catching O(N^2) regressions.
        Assert.True(medianMs < 150.0, $"Median 1,000-title search latency was {medianMs:F2}ms (expected well under 150ms budget).");
    }
}
