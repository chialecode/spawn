using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Spawn.Modules.Progress.Catalog;

/// <summary>
/// Categorizes how a search query matched a trainer or game text field,
/// ordered from lowest to highest relevance priority.
/// </summary>
public enum TrainerQueryMatchKind
{
    None = 0,
    FuzzyPinyin = 1,
    PinyinInitials = 2,
    FullPinyin = 3,
    Acronym = 4,
    TokenMatch = 5,
    NormalizedNumeral = 6,
    Substring = 7,
    Prefix = 8,
    ExactNormalized = 9,
    Exact = 10,
}

/// <summary>
/// Relevance result returned by <see cref="TrainerQueryMatcher"/>.
/// </summary>
public readonly record struct TrainerQueryMatchResult(
    bool IsMatch,
    double Score,
    TrainerQueryMatchKind MatchKind)
{
    public static TrainerQueryMatchResult NoMatch => new(false, 0.0, TrainerQueryMatchKind.None);
}

/// <summary>
/// Clean-room, zero-dependency local query normalization and fuzzy matching engine for trainer sidebar
/// filtering and FLiNG discovery ranking.
/// Supports:
/// <list type="bullet">
///   <item>Unicode <see cref="NormalizationForm.FormKD"/> fullwidth/diacritic/punctuation normalization;</item>
///   <item>Bidirectional Arabic ↔ Roman (<c>1..20</c>) and trailing Chinese sequel numeral normalization with single-letter guards;</item>
///   <item>English acronym matching (primary, subtitle-head, stop-word-stripped, CamelCase, and common compound words);</item>
///   <item>Chinese Pinyin full, spaced, initial, polyphone, and Mandarin fuzzy pronunciation matching powered by standard GB 2312-80 Level-1 order plus a compact game-title supplement.</item>
/// </list>
/// </summary>
public static partial class TrainerQueryMatcher
{
    private const int MaxMemoUnits = 48;
    private const int MaxMemoQueryLength = 64;

    private static readonly Encoding Gb2312Encoding = CreateGb2312Encoding();

    [GeneratedRegex(
        @"\b(?:Trainer|Plus\s*\d+|v\d+(?:\.\d+)*(?:\s*[-–—~]\s*v?\d+(?:\.\d+)*)?\+?|Early\s*Access\+?|Updated(?:\s+20\d{2}[.\-/]\d{1,2}[.\-/]\d{1,2})?|FLiNG)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrainerSuffixNoiseRegex();

    private static readonly HashSet<string> AcronymStopWords = new(StringComparer.Ordinal)
    {
        "the", "of", "and", "a", "an", "in", "on", "to", "for", "at", "by",
    };

    private static readonly HashSet<string> PronounTriggerWordsBeforeI = new(StringComparer.Ordinal)
    {
        "and", "or", "am", "that", "when", "if", "where", "who", "why", "how", "what", "as", "so", "for", "but",
    };

    private static readonly Dictionary<string, string> RomanToArabicMap = new(StringComparer.Ordinal)
    {
        ["i"] = "1",
        ["ii"] = "2",
        ["iii"] = "3",
        ["iv"] = "4",
        ["v"] = "5",
        ["vi"] = "6",
        ["vii"] = "7",
        ["viii"] = "8",
        ["ix"] = "9",
        ["x"] = "10",
        ["xi"] = "11",
        ["xii"] = "12",
        ["xiii"] = "13",
        ["xiv"] = "14",
        ["xv"] = "15",
        ["xvi"] = "16",
        ["xvii"] = "17",
        ["xviii"] = "18",
        ["xix"] = "19",
        ["xx"] = "20",
    };

    // Unmistakable multi-character Roman suffixes that never terminate normal English or Pinyin words,
    // ordered longest-first so "xviii" is checked before "viii" and "iii".
    private static readonly (string Suffix, string Arabic)[] UnmistakableTrailingRomans =
    [
        ("xviii", "18"),
        ("xvii", "17"),
        ("xiii", "13"),
        ("viii", "8"),
        ("xvi", "16"),
        ("xiv", "14"),
        ("xix", "19"),
        ("xii", "12"),
        ("vii", "7"),
        ("iii", "3"),
    ];

    // Trailing Chinese numerals (longest first) for sequel normalization (e.g., 巫师三 -> 巫师 3, 最终幻想十六 -> 最终幻想 16).
    private static readonly (string Suffix, string Arabic)[] TrailingChineseNumerals =
    [
        ("二十", "20"),
        ("十九", "19"),
        ("十八", "18"),
        ("十七", "17"),
        ("十六", "16"),
        ("十五", "15"),
        ("十四", "14"),
        ("十三", "13"),
        ("十二", "12"),
        ("十一", "11"),
        ("十", "10"),
        ("九", "9"),
        ("八", "8"),
        ("七", "7"),
        ("六", "6"),
        ("五", "5"),
        ("四", "4"),
        ("三", "3"),
        ("二", "2"),
        ("一", "1"),
        ("零", "0"),
        ("〇", "0"),
    ];

    // Ordinary English prefixes used solely to split single-word English compound nouns
    // into secondary acronym candidates (e.g., "cyberpunk 2077" -> "cp2077", "battlefield 4" -> "bf4").
    private static readonly string[] CommonEnglishCompoundPrefixes =
    [
        "counter", "border", "battle", "shadow", "dragon", "chrono", "master", "knight", "wonder",
        "cyber", "blood", "frost", "night", "under", "light", "heavy", "black", "white", "green",
        "steel", "stone", "storm", "flame", "ghost", "world", "space", "steam", "super", "hyper",
        "ultra", "multi", "micro", "macro", "after", "never", "watch", "heart", "spell", "sword",
        "blade", "witch", "demon", "angel", "power", "tower", "metal", "paper", "water", "earth",
        "over", "mine", "star", "hell", "dark", "dead", "half", "high", "fire", "moon", "wild",
        "iron", "gold", "path", "ever", "down", "back", "side", "auto", "mega", "meta", "zero",
        "wolf", "bear", "soul", "void", "grim", "rift", "rain", "wind", "snow", "sand", "king",
        "war", "pal", "sky", "out", "bio", "neo", "sub", "sun", "ice", "red", "rim", "gun",
    ];

    // Standard GB 2312-80 Level-1 (0xB0A1..0xD7F9, 3,755 Simplified Chinese characters) Pinyin block boundaries.
    // Every block starts at the listed GB2312 16-bit code and continues up to the next boundary.
    private static readonly (ushort StartCode, string Pinyin)[] Gb2312Level1Boundaries =
    [
        (0xB0A1, "a"), (0xB0A3, "ai"), (0xB0B0, "an"), (0xB0B9, "ang"), (0xB0BC, "ao"), (0xB0C5, "ba"), (0xB0D7, "bai"), (0xB0DF, "ban"),
        (0xB0EE, "bang"), (0xB0FA, "bao"), (0xB1AD, "bei"), (0xB1BC, "ben"), (0xB1C0, "beng"), (0xB1C6, "bi"), (0xB1DE, "bian"), (0xB1EA, "biao"),
        (0xB1EE, "bie"), (0xB1F2, "bin"), (0xB1F8, "bing"), (0xB2A3, "bo"), (0xB2B6, "bu"), (0xB2C1, "ca"), (0xB2C2, "cai"), (0xB2CD, "can"),
        (0xB2D4, "cang"), (0xB2D9, "cao"), (0xB2DE, "ce"), (0xB2E3, "ceng"), (0xB2E5, "cha"), (0xB2F0, "chai"), (0xB2F3, "chan"), (0xB2FD, "chang"),
        (0xB3AC, "chao"), (0xB3B5, "che"), (0xB3BB, "chen"), (0xB3C5, "cheng"), (0xB3D4, "chi"), (0xB3E4, "chong"), (0xB3E9, "chou"), (0xB3F5, "chu"),
        (0xB4A7, "chuai"), (0xB4A8, "chuan"), (0xB4AF, "chuang"), (0xB4B5, "chui"), (0xB4BA, "chun"), (0xB4C1, "chuo"), (0xB4C3, "ci"), (0xB4CF, "cong"),
        (0xB4D5, "cou"), (0xB4D6, "cu"), (0xB4DA, "cuan"), (0xB4DD, "cui"), (0xB4E5, "cun"), (0xB4E8, "cuo"), (0xB4EE, "da"), (0xB4F4, "dai"),
        (0xB5A2, "dan"), (0xB5B1, "dang"), (0xB5B6, "dao"), (0xB5C2, "de"), (0xB5C5, "deng"), (0xB5CC, "di"), (0xB5DF, "dian"), (0xB5EF, "diao"),
        (0xB5F8, "die"), (0xB6A1, "ding"), (0xB6AA, "diu"), (0xB6AB, "dong"), (0xB6B5, "dou"), (0xB6BC, "du"), (0xB6CB, "duan"), (0xB6D1, "dui"),
        (0xB6D5, "dun"), (0xB6DE, "duo"), (0xB6EA, "e"), (0xB6F7, "en"), (0xB6F8, "er"), (0xB7A2, "fa"), (0xB7AA, "fan"), (0xB7BB, "fang"),
        (0xB7C6, "fei"), (0xB7D2, "fen"), (0xB7E1, "feng"), (0xB7F0, "fo"), (0xB7F1, "fou"), (0xB7F2, "fu"), (0xB8C1, "ga"), (0xB8C3, "gai"),
        (0xB8C9, "gan"), (0xB8D4, "gang"), (0xB8DD, "gao"), (0xB8E7, "ge"), (0xB8F8, "gei"), (0xB8F9, "gen"), (0xB8FB, "geng"), (0xB9A4, "gong"),
        (0xB9B3, "gou"), (0xB9BC, "gu"), (0xB9CE, "gua"), (0xB9D4, "guai"), (0xB9D7, "guan"), (0xB9E2, "guang"), (0xB9E5, "gui"), (0xB9F5, "gun"),
        (0xB9F8, "guo"), (0xB9FE, "ha"), (0xBAA1, "hai"), (0xBAA8, "han"), (0xBABB, "hang"), (0xBABE, "hao"), (0xBAC7, "he"), (0xBAD9, "hei"),
        (0xBADB, "hen"), (0xBADF, "heng"), (0xBAE4, "hong"), (0xBAED, "hou"), (0xBAF4, "hu"), (0xBBA8, "hua"), (0xBBB1, "huai"), (0xBBB6, "huan"),
        (0xBBC4, "huang"), (0xBBD2, "hui"), (0xBBE7, "hun"), (0xBBED, "huo"), (0xBBF7, "ji"), (0xBCCE, "jia"), (0xBCDF, "jian"), (0xBDA9, "jiang"),
        (0xBDB6, "jiao"), (0xBDD2, "jie"), (0xBDED, "jin"), (0xBEA3, "jing"), (0xBEBC, "jiong"), (0xBEBE, "jiu"), (0xBECF, "ju"), (0xBEE8, "juan"),
        (0xBEEF, "jue"), (0xBEF9, "jun"), (0xBFA6, "ka"), (0xBFAA, "kai"), (0xBFAF, "kan"), (0xBFB5, "kang"), (0xBFBC, "kao"), (0xBFC0, "ke"),
        (0xBFCF, "ken"), (0xBFD3, "keng"), (0xBFD5, "kong"), (0xBFD9, "kou"), (0xBFDD, "ku"), (0xBFE4, "kua"), (0xBFE9, "kuai"), (0xBFED, "kuan"),
        (0xBFEF, "kuang"), (0xBFF7, "kui"), (0xC0A4, "kun"), (0xC0A8, "kuo"), (0xC0AC, "la"), (0xC0B3, "lai"), (0xC0B6, "lan"), (0xC0C5, "lang"),
        (0xC0CC, "lao"), (0xC0D5, "le"), (0xC0D7, "lei"), (0xC0E2, "leng"), (0xC0E5, "li"), (0xC1A9, "lia"), (0xC1AA, "lian"), (0xC1B8, "liang"),
        (0xC1C3, "liao"), (0xC1D0, "lie"), (0xC1D5, "lin"), (0xC1E0, "ling"), (0xC1EF, "liu"), (0xC1FA, "long"), (0xC2A5, "lou"), (0xC2AB, "lu"),
        (0xC2BF, "lv"), (0xC2CD, "luan"), (0xC2D3, "lve"), (0xC2D5, "lun"), (0xC2DC, "luo"), (0xC2E8, "ma"), (0xC2F1, "mai"), (0xC2F7, "man"),
        (0xC3A2, "mang"), (0xC3A8, "mao"), (0xC3B4, "me"), (0xC3B5, "mei"), (0xC3C5, "men"), (0xC3C8, "meng"), (0xC3D0, "mi"), (0xC3DE, "mian"),
        (0xC3E7, "miao"), (0xC3EF, "mie"), (0xC3F1, "min"), (0xC3F7, "ming"), (0xC3FD, "miu"), (0xC3FE, "mo"), (0xC4B1, "mou"), (0xC4B4, "mu"),
        (0xC4C3, "na"), (0xC4CA, "nai"), (0xC4CF, "nan"), (0xC4D2, "nang"), (0xC4D3, "nao"), (0xC4D8, "ne"), (0xC4D9, "nei"), (0xC4DB, "nen"),
        (0xC4DC, "neng"), (0xC4DD, "ni"), (0xC4E8, "nian"), (0xC4EF, "niang"), (0xC4F1, "niao"), (0xC4F3, "nie"), (0xC4FA, "nin"), (0xC4FB, "ning"),
        (0xC5A3, "niu"), (0xC5A7, "nong"), (0xC5AB, "nu"), (0xC5AE, "nv"), (0xC5AF, "nuan"), (0xC5B0, "nve"), (0xC5B2, "nuo"), (0xC5B6, "o"),
        (0xC5B7, "ou"), (0xC5BE, "pa"), (0xC5C4, "pai"), (0xC5CA, "pan"), (0xC5D2, "pang"), (0xC5D7, "pao"), (0xC5DE, "pei"), (0xC5E7, "pen"),
        (0xC5E9, "peng"), (0xC5F7, "pi"), (0xC6AA, "pian"), (0xC6AE, "piao"), (0xC6B2, "pie"), (0xC6B4, "pin"), (0xC6B9, "ping"), (0xC6C2, "po"),
        (0xC6CA, "pou"), (0xC6CB, "pu"), (0xC6DA, "qi"), (0xC6FE, "qia"), (0xC7A3, "qian"), (0xC7B9, "qiang"), (0xC7C1, "qiao"), (0xC7D0, "qie"),
        (0xC7D5, "qin"), (0xC7E0, "qing"), (0xC7ED, "qiong"), (0xC7EF, "qiu"), (0xC7F7, "qu"), (0xC8A6, "quan"), (0xC8B1, "que"), (0xC8B9, "qun"),
        (0xC8BB, "ran"), (0xC8BF, "rang"), (0xC8C4, "rao"), (0xC8C7, "re"), (0xC8C9, "ren"), (0xC8D3, "reng"), (0xC8D5, "ri"), (0xC8D6, "rong"),
        (0xC8E0, "rou"), (0xC8E3, "ru"), (0xC8ED, "ruan"), (0xC8EF, "rui"), (0xC8F2, "run"), (0xC8F4, "ruo"), (0xC8F6, "sa"), (0xC8F9, "sai"),
        (0xC8FD, "san"), (0xC9A3, "sang"), (0xC9A6, "sao"), (0xC9AA, "se"), (0xC9AD, "sen"), (0xC9AE, "seng"), (0xC9AF, "sha"), (0xC9B8, "shai"),
        (0xC9BA, "shan"), (0xC9CA, "shang"), (0xC9D2, "shao"), (0xC9DD, "she"), (0xC9E9, "shen"), (0xC9F9, "sheng"), (0xCAA6, "shi"), (0xCAD5, "shou"),
        (0xCADF, "shu"), (0xCBA2, "shua"), (0xCBA4, "shuai"), (0xCBA8, "shuan"), (0xCBAA, "shuang"), (0xCBAD, "shui"), (0xCBB1, "shun"), (0xCBB5, "shuo"),
        (0xCBB9, "si"), (0xCBC9, "song"), (0xCBD1, "sou"), (0xCBD5, "su"), (0xCBE1, "suan"), (0xCBE4, "sui"), (0xCBEF, "sun"), (0xCBF2, "suo"),
        (0xCBFA, "ta"), (0xCCA5, "tai"), (0xCCAE, "tan"), (0xCCC0, "tang"), (0xCCCD, "tao"), (0xCCD8, "te"), (0xCCD9, "teng"), (0xCCDD, "ti"),
        (0xCCEC, "tian"), (0xCCF4, "tiao"), (0xCCF9, "tie"), (0xCCFC, "ting"), (0xCDA8, "tong"), (0xCDB5, "tou"), (0xCDB9, "tu"), (0xCDC4, "tuan"),
        (0xCDC6, "tui"), (0xCDCC, "tun"), (0xCDCF, "tuo"), (0xCDDA, "wa"), (0xCDE1, "wai"), (0xCDE3, "wan"), (0xCDF4, "wang"), (0xCDFE, "wei"),
        (0xCEC1, "wen"), (0xCECB, "weng"), (0xCECE, "wo"), (0xCED7, "wu"), (0xCEF4, "xi"), (0xCFB9, "xia"), (0xCFC6, "xian"), (0xCFE0, "xiang"),
        (0xCFF4, "xiao"), (0xD0A8, "xie"), (0xD0BD, "xin"), (0xD0C7, "xing"), (0xD0D6, "xiong"), (0xD0DD, "xiu"), (0xD0E6, "xu"), (0xD0F9, "xuan"),
        (0xD1A5, "xue"), (0xD1AB, "xun"), (0xD1B9, "ya"), (0xD1C9, "yan"), (0xD1EA, "yang"), (0xD1FB, "yao"), (0xD2AC, "ye"), (0xD2BB, "yi"),
        (0xD2F0, "yin"), (0xD3A2, "ying"), (0xD3B4, "yo"), (0xD3B5, "yong"), (0xD3C4, "you"), (0xD3D8, "yu"), (0xD4A7, "yuan"), (0xD4BB, "yue"),
        (0xD4C5, "yun"), (0xD4D1, "za"), (0xD4D4, "zai"), (0xD4DB, "zan"), (0xD4DF, "zang"), (0xD4E2, "zao"), (0xD4F0, "ze"), (0xD4F4, "zei"),
        (0xD4F5, "zen"), (0xD4F6, "zeng"), (0xD4FA, "zha"), (0xD5AA, "zhai"), (0xD5B0, "zhan"), (0xD5C1, "zhang"), (0xD5D0, "zhao"), (0xD5DA, "zhe"),
        (0xD5E4, "zhen"), (0xD5F4, "zheng"), (0xD6A5, "zhi"), (0xD6D0, "zhong"), (0xD6DB, "zhou"), (0xD6E9, "zhu"), (0xD7A5, "zhua"), (0xD7A7, "zhuai"),
        (0xD7A8, "zhuan"), (0xD7AE, "zhuang"), (0xD7B5, "zhui"), (0xD7BB, "zhun"), (0xD7BD, "zhuo"), (0xD7C8, "zi"), (0xD7D7, "zong"), (0xD7DE, "zou"),
        (0xD7E2, "zu"), (0xD7EA, "zuan"), (0xD7EC, "zui"), (0xD7F0, "zun"), (0xD7F2, "zuo"),
    ];

    private static readonly string[][] Gb2312SingleReadingArrays = BuildSingleReadingArrays();

    // Compact clean-room supplement for common polyphones, ü-variants, Level-2 Hanzi, and Traditional Chinese
    // characters frequently seen in PC game titles.
    private static readonly Dictionary<char, string[]> SupplementAndPolyphoneReadings = new()
    {
        // Common polyphones & ü/v readings
        ['女'] = ["nv", "nu"],
        ['绿'] = ["lv", "lu"],
        ['旅'] = ["lv", "lu"],
        ['律'] = ["lv", "lu"],
        ['履'] = ["lv", "lu"],
        ['侣'] = ["lv", "lu"],
        ['铝'] = ["lv", "lu"],
        ['吕'] = ["lv", "lu"],
        ['虑'] = ["lv", "lu"],
        ['滤'] = ["lv", "lu"],
        ['率'] = ["lv", "shuai", "lu"],
        ['略'] = ["lve", "lue"],
        ['掠'] = ["lve", "lue"],
        ['虐'] = ["nve", "nue"],
        ['疟'] = ["nve", "nue"],
        ['重'] = ["zhong", "chong"],
        ['传'] = ["chuan", "zhuan"],
        ['长'] = ["chang", "zhang"],
        ['乐'] = ["le", "yue"],
        ['行'] = ["xing", "hang"],
        ['弹'] = ["dan", "tan"],
        ['藏'] = ["cang", "zang"],
        ['血'] = ["xue", "xie"],
        ['角'] = ["jiao", "jue"],
        ['露'] = ["lu", "lou"],
        ['降'] = ["jiang", "xiang"],
        ['秘'] = ["mi", "bi"],
        ['奇'] = ["qi", "ji"],
        ['恶'] = ["e", "wu"],
        ['朝'] = ["chao", "zhao"],
        ['调'] = ["tiao", "diao"],
        ['觉'] = ["jue", "jiao"],
        ['宿'] = ["su", "xiu"],
        ['将'] = ["jiang", "qiang"],
        ['塞'] = ["sai", "se"],
        ['折'] = ["zhe", "she"],
        ['什'] = ["shen", "shi"],
        ['省'] = ["sheng", "xing"],
        ['盛'] = ["sheng", "cheng"],
        ['石'] = ["shi", "dan"],
        ['识'] = ["shi", "zhi"],
        ['似'] = ["si", "shi"],
        ['说'] = ["shuo", "shui"],
        ['卡'] = ["ka", "qia"],
        ['还'] = ["hai", "huan"],
        ['解'] = ["jie", "xie"],
        ['校'] = ["xiao", "jiao"],
        ['系'] = ["xi", "ji"],
        ['都'] = ["du", "dou"],
        ['的'] = ["de", "di"],
        ['地'] = ["di", "de"],
        ['了'] = ["le", "liao"],
        ['着'] = ["zhe", "zhao", "zhuo"],
        ['和'] = ["he", "huo"],
        ['得'] = ["de", "dei"],
        ['度'] = ["du", "duo"],
        ['炮'] = ["pao", "bao"],
        ['堡'] = ["bao", "bu", "pu"],
        ['模'] = ["mo", "mu"],
        ['没'] = ["mei", "mo"],
        ['落'] = ["luo", "la"],
        ['脉'] = ["mai", "mo"],
        ['薄'] = ["bo", "bao"],
        ['剥'] = ["bo", "bao"],
        ['屏'] = ["ping", "bing"],
        ['强'] = ["qiang", "jiang"],
        ['圈'] = ["quan", "juan"],
        ['色'] = ["se", "shai"],
        ['拓'] = ["tuo", "ta"],
        ['提'] = ["ti", "di"],
        ['尾'] = ["wei", "yi"],
        ['钥'] = ["yao", "yue"],
        ['曾'] = ["ceng", "zeng"],
        ['属'] = ["shu", "zhu"],
        ['大'] = ["da", "dai"],
        ['阿'] = ["a", "e"],
        ['柏'] = ["bai", "bo"],
        ['暴'] = ["bao", "pu"],
        ['便'] = ["bian", "pian"],
        ['刹'] = ["sha", "cha"],
        ['禅'] = ["chan", "shan"],
        ['乘'] = ["cheng", "sheng"],
        ['仇'] = ["chou", "qiu"],
        ['盖'] = ["gai", "ge"],
        ['给'] = ["gei", "ji"],
        ['龟'] = ["gui", "jun"],
        ['吓'] = ["xia", "he"],
        ['虹'] = ["hong", "jiang"],
        ['会'] = ["hui", "kuai"],
        ['劲'] = ["jin", "jing"],
        ['壳'] = ["ke", "qiao"],
        ['陆'] = ["lu", "liu"],
        ['参'] = ["can", "shen"],
        ['单'] = ["dan", "shan"],
        ['差'] = ["cha", "chai"],
        ['称'] = ["cheng", "chen"],
        ['厦'] = ["sha", "xia"],
        ['泊'] = ["bo", "po"],
        ['艾'] = ["ai", "yi"],
        ['咯'] = ["ge", "lo", "ka"],

        // GB2312 Level-2 / CJK supplement characters common in game titles
        ['镖'] = ["biao"],
        ['飙'] = ["biao"],
        ['坂'] = ["ban"],
        ['岚'] = ["lan"],
        ['弑'] = ["shi"],
        ['胧'] = ["long"],
        ['绯'] = ["fei"],
        ['绮'] = ["qi"],
        ['咲'] = ["xiao"],
        ['狩'] = ["shou"],
        ['穹'] = ["qiong"],
        ['冥'] = ["ming"],
        ['铠'] = ["kai"],
        ['枭'] = ["xiao"],
        ['鸢'] = ["yuan"],
        ['隼'] = ["sun"],
        ['鹫'] = ["jiu"],
        ['蛟'] = ["jiao"],
        ['麟'] = ["lin"],
        ['麒'] = ["qi"],
        ['鲲'] = ["kun"],
        ['魇'] = ["yan"],
        ['渎'] = ["du"],
        ['亵'] = ["xie"],
        ['曜'] = ["yao"],
        ['曦'] = ["xi"],
        ['煜'] = ["yu"],
        ['烨'] = ["ye"],
        ['焱'] = ["yan"],
        ['淼'] = ["miao"],
        ['沐'] = ["mu"],
        ['冽'] = ["lie"],
        ['嶂'] = ["zhang"],
        ['矶'] = ["ji"],
        ['戟'] = ["ji"],
        ['铳'] = ["chong"],
        ['弩'] = ["nu"],
        ['铮'] = ["zheng"],
        ['绛'] = ["jiang"],
        ['黛'] = ["dai"],
        ['琥'] = ["hu"],
        ['珀'] = ["po"],
        ['翡'] = ["fei"],
        ['瑾'] = ["jin"],
        ['璇'] = ["xuan"],
        ['璀'] = ["cui"],
        ['璨'] = ["can"],
        ['奕'] = ["yi"],
        ['弈'] = ["yi"],
        ['羁'] = ["ji"],
        ['谛'] = ["di"],
        ['谕'] = ["yu"],
        ['诏'] = ["zhao"],
        ['敕'] = ["chi"],
        ['溟'] = ["ming"],
        ['昊'] = ["hao"],
        ['旻'] = ["min"],
        ['晏'] = ["yan"],
        ['晟'] = ["sheng"],
        ['晞'] = ["xi"],
        ['晗'] = ["han"],
        ['昕'] = ["xin"],
        ['缇'] = ["ti"],
        ['绫'] = ["ling"],
        ['缭'] = ["liao"],
        ['绾'] = ["wan"],
        ['薇'] = ["wei"],
        ['芙'] = ["fu"],
        ['柊'] = ["zhong"],
        ['凪'] = ["zhi"],
        ['雫'] = ["na"],
        ['喰'] = ["can"],
        ['塚'] = ["zhong"],
        ['冢'] = ["zhong"],
        ['澪'] = ["ling"],
        ['嗯'] = ["en"],
        ['喵'] = ["miao"],
        ['氪'] = ["ke"],
        ['靓'] = ["liang"],
        ['飒'] = ["sa"],
        ['〇'] = ["ling"],

        // Traditional Chinese characters common in Steam / GOG / Japanese PC game titles
        ['龍'] = ["long"],
        ['劍'] = ["jian"],
        ['傳'] = ["chuan", "zhuan"],
        ['錄'] = ["lu"],
        ['門'] = ["men"],
        ['環'] = ["huan"],
        ['戰'] = ["zhan"],
        ['國'] = ["guo"],
        ['風'] = ["feng"],
        ['靈'] = ["ling"],
        ['異'] = ["yi"],
        ['聞'] = ["wen"],
        ['賽'] = ["sai"],
        ['無'] = ["wu"],
        ['雙'] = ["shuang"],
        ['極'] = ["ji"],
        ['終'] = ["zhong"],
        ['夢'] = ["meng"],
        ['聖'] = ["sheng"],
        ['騎'] = ["qi"],
        ['俠'] = ["xia"],
        ['盜'] = ["dao"],
        ['獵'] = ["lie"],
        ['殺'] = ["sha"],
        ['滅'] = ["mie"],
        ['壞'] = ["huai"],
        ['惡'] = ["e", "wu"],
        ['獄'] = ["yu"],
        ['淵'] = ["yuan"],
        ['霧'] = ["wu"],
        ['輝'] = ["hui"],
        ['際'] = ["ji"],
        ['紀'] = ["ji"],
        ['歷'] = ["li"],
        ['記'] = ["ji"],
        ['憶'] = ["yi"],
        ['謎'] = ["mi"],
        ['語'] = ["yu"],
        ['話'] = ["hua"],
        ['說'] = ["shuo"],
        ['詩'] = ["shi"],
        ['樂'] = ["le", "yue"],
        ['響'] = ["xiang"],
        ['聲'] = ["sheng"],
        ['畫'] = ["hua"],
        ['圖'] = ["tu"],
        ['書'] = ["shu"],
        ['節'] = ["jie"],
        ['號'] = ["hao"],
        ['點'] = ["dian"],
        ['線'] = ["xian"],
        ['體'] = ["ti"],
        ['機'] = ["ji"],
        ['鐵'] = ["tie"],
        ['鋼'] = ["gang"],
        ['銀'] = ["yin"],
        ['銅'] = ["tong"],
        ['寶'] = ["bao"],
        ['幣'] = ["bi"],
        ['鑽'] = ["zuan"],
        ['鏡'] = ["jing"],
        ['鐘'] = ["zhong"],
        ['鎖'] = ["suo"],
        ['鑰'] = ["yao", "yue"],
        ['槍'] = ["qiang"],
        ['砲'] = ["pao"],
        ['彈'] = ["dan", "tan"],
        ['鎧'] = ["kai"],
        ['鎚'] = ["chui"],
        ['車'] = ["che"],
        ['飛'] = ["fei"],
        ['艦'] = ["jian"],
        ['島'] = ["dao"],
        ['陸'] = ["lu", "liu"],
        ['嶺'] = ["ling"],
        ['嶽'] = ["yue"],
        ['峽'] = ["xia"],
        ['灣'] = ["wan"],
        ['鎮'] = ["zhen"],
        ['鄉'] = ["xiang"],
        ['閣'] = ["ge"],
        ['樓'] = ["lou"],
        ['橋'] = ["qiao"],
        ['園'] = ["yuan"],
        ['場'] = ["chang"],
        ['廠'] = ["chang"],
        ['營'] = ["ying"],
        ['軍'] = ["jun"],
        ['隊'] = ["dui"],
        ['團'] = ["tuan"],
        ['會'] = ["hui"],
        ['幫'] = ["bang"],
        ['黨'] = ["dang"],
        ['眾'] = ["zhong"],
        ['師'] = ["shi"],
        ['將'] = ["jiang"],
        ['帥'] = ["shuai"],
        ['姫'] = ["ji"],
        ['賊'] = ["zei"],
        ['衛'] = ["wei"],
        ['護'] = ["hu"],
        ['鬥'] = ["dou"],
        ['爭'] = ["zheng"],
        ['競'] = ["jing"],
        ['決'] = ["jue"],
        ['勝'] = ["sheng"],
        ['敗'] = ["bai"],
        ['絕'] = ["jue"],
        ['斷'] = ["duan"],
        ['墮'] = ["duo"],
        ['墜'] = ["zhui"],
        ['歸'] = ["gui"],
        ['還'] = ["hai", "huan"],
        ['復'] = ["fu"],
        ['蘇'] = ["su"],
        ['覺'] = ["jue", "jiao"],
        ['啟'] = ["qi"],
        ['開'] = ["kai"],
        ['關'] = ["guan"],
        ['閉'] = ["bi"],
        ['進'] = ["jin"],
        ['過'] = ["guo"],
        ['達'] = ["da"],
        ['遠'] = ["yuan"],
        ['邊'] = ["bian"],
        ['區'] = ["qu"],
        ['處'] = ["chu"],
        ['層'] = ["ceng"],
        ['階'] = ["jie"],
        ['級'] = ["ji"],
        ['數'] = ["shu"],
        ['計'] = ["ji"],
        ['測'] = ["ce"],
        ['驗'] = ["yan"],
        ['試'] = ["shi"],
        ['練'] = ["lian"],
        ['習'] = ["xi"],
        ['學'] = ["xue"],
        ['館'] = ["guan"],
        ['廳'] = ["ting"],
        ['間'] = ["jian"],
        ['時'] = ["shi"],
        ['歲'] = ["sui"],
        ['曆'] = ["li"],
        ['晝'] = ["zhou"],
        ['曉'] = ["xiao"],
        ['陽'] = ["yang"],
        ['陰'] = ["yin"],
        ['雲'] = ["yun"],
        ['電'] = ["dian"],
        ['氣'] = ["qi"],
        ['溫'] = ["wen"],
        ['熱'] = ["re"],
        ['燒'] = ["shao"],
        ['熾'] = ["chi"],
        ['煉'] = ["lian"],
        ['爐'] = ["lu"],
        ['煙'] = ["yan"],
        ['塵'] = ["chen"],
        ['萬'] = ["wan"],
        ['億'] = ["yi"],
        ['兩'] = ["liang"],
        ['貳'] = ["er"],
        ['參'] = ["can", "san"],
        ['東'] = ["dong"],
        ['華'] = ["hua"],
        ['漢'] = ["han"],
        ['齊'] = ["qi"],
        ['魯'] = ["lu"],
        ['趙'] = ["zhao"],
        ['吳'] = ["wu"],
        ['晉'] = ["jin"],
        ['遼'] = ["liao"],
        ['滿'] = ["man"],
        ['臺'] = ["tai"],
        ['廣'] = ["guang"],
        ['慶'] = ["qing"],
        ['長'] = ["chang", "zhang"],
        ['馬'] = ["ma"],
        ['鳥'] = ["niao"],
        ['魚'] = ["yu"],
        ['獸'] = ["shou"],
        ['貓'] = ["mao"],
        ['獅'] = ["shi"],
        ['鷹'] = ["ying"],
        ['鳳'] = ["feng"],
        ['鶴'] = ["he"],
        ['龜'] = ["gui"],
        ['蟲'] = ["chong"],
        ['蟻'] = ["yi"],
        ['樹'] = ["shu"],
        ['葉'] = ["ye"],
        ['櫻'] = ["ying"],
        ['楓'] = ["feng"],
        ['蘭'] = ["lan"],
        ['紅'] = ["hong"],
        ['藍'] = ["lan"],
        ['綠'] = ["lv", "lu"],
        ['黃'] = ["huang"],
        ['蒼'] = ["cang"],
        ['緋'] = ["fei"],
        ['鮮'] = ["xian"],
        ['艷'] = ["yan"],
        ['麗'] = ["li"],
        ['愛'] = ["ai"],
        ['戀'] = ["lian"],
        ['緣'] = ["yuan"],
        ['願'] = ["yuan"],
        ['詭'] = ["gui"],
        ['隱'] = ["yin"],
        ['遺'] = ["yi"],
        ['跡'] = ["ji"],
        ['蹟'] = ["ji"],
        ['廢'] = ["fei"],
        ['墳'] = ["fen"],
        ['屍'] = ["shi"],
        ['喪'] = ["sang"],
        ['殭'] = ["jiang"],
        ['災'] = ["zai"],
        ['難'] = ["nan"],
        ['險'] = ["xian"],
        ['驚'] = ["jing"],
        ['懼'] = ["ju"],
        ['駭'] = ["hai"],
        ['慘'] = ["can"],
        ['傷'] = ["shang"],
        ['殘'] = ["can"],
        ['瘋'] = ["feng"],
        ['亂'] = ["luan"],
        ['雜'] = ["za"],
        ['罰'] = ["fa"],
        ['審'] = ["shen"],
        ['運'] = ["yun"],
        ['動'] = ["dong"],
        ['為'] = ["wei"],
        ['與'] = ["yu"],
        ['從'] = ["cong"],
        ['來'] = ["lai"],
        ['對'] = ["dui"],
        ['於'] = ["yu"],
        ['後'] = ["hou"],
        ['裡'] = ["li"],
        ['裏'] = ["li"],
        ['內'] = ["nei"],
        ['發'] = ["fa"],
        ['現'] = ["xian"],
        ['見'] = ["jian"],
        ['觀'] = ["guan"],
        ['視'] = ["shi"],
        ['聽'] = ["ting"],
        ['問'] = ["wen"],
        ['題'] = ["ti"],
        ['應'] = ["ying"],
        ['該'] = ["gai"],
        ['當'] = ["dang"],
        ['這'] = ["zhe"],
        ['個'] = ["ge"],
        ['們'] = ["men"],
        ['麼'] = ["me"],
        ['別'] = ["bie"],
        ['實'] = ["shi"],
        ['虛'] = ["xu"],
        ['擬'] = ["ni"],
        ['創'] = ["chuang"],
        ['設'] = ["she"],
        ['築'] = ["zhu"],
        ['經'] = ["jing"],
        ['農'] = ["nong"],
        ['莊'] = ["zhuang"],
        ['漁'] = ["yu"],
        ['礦'] = ["kuang"],
        ['業'] = ["ye"],
        ['貿'] = ["mao"],
        ['輸'] = ["shu"],
        ['軌'] = ["gui"],
        ['輪'] = ["lun"],
        ['轉'] = ["zhuan"],
        ['變'] = ["bian"],
        ['統'] = ["tong"],
        ['權'] = ["quan"],
        ['勢'] = ["shi"],
        ['凱'] = ["kai"],
        ['榮'] = ["rong"],
        ['譽'] = ["yu"],
        ['遊'] = ["you"],
        ['戲'] = ["xi"],
        ['製'] = ["zhi"],
        ['強'] = ["qiang"],
        ['擴'] = ["kuo"],
        ['資'] = ["zi"],
        ['組'] = ["zu"],
        ['選'] = ["xuan"],
        ['擇'] = ["ze"],
        ['週'] = ["zhou"],
        ['獨'] = ["du"],
        ['單'] = ["dan"],
        ['聯'] = ["lian"],
        ['網'] = ["wang"],
        ['連'] = ["lian"],
        ['離'] = ["li"],
        ['備'] = ["bei"],
        ['檔'] = ["dang"],
        ['壓'] = ["ya"],
        ['縮'] = ["suo"],
        ['載'] = ["zai"],
        ['驅'] = ["qu"],
        ['總'] = ["zong"],
        ['領'] = ["ling"],
        ['賭'] = ["du"],
        ['飆'] = ["biao"],
        ['況'] = ["kuang"],
        ['籃'] = ["lan"],
        ['裝'] = ["zhuang"],
        ['薩'] = ["sa"],
        ['爾'] = ["er"],
        ['瑪'] = ["ma"],
        ['歐'] = ["ou"],
        ['貝'] = ["bei"],
        ['軒'] = ["xuan"],
        ['轅'] = ["yuan"],
        ['譚'] = ["tan"],
        ['繪'] = ["hui"],
        ['亞'] = ["ya"],
        ['臥'] = ["wo"],
        ['隕'] = ["yun"],
        ['隻'] = ["zhi"],
        ['軸'] = ["zhou"],
        ['輻'] = ["fu"],
        ['鏢'] = ["biao"],
        ['條'] = ["tiao"],
        ['頭'] = ["tou"],
        ['絲'] = ["si"],
        ['倖'] = ["xing"],
        ['細'] = ["xi"],
        ['結'] = ["jie"],
        ['饑'] = ["ji"],
        ['維'] = ["wei"],
        ['喚'] = ["huan"],
        ['勳'] = ["xun"],
        ['毀'] = ["hui"],
        ['恥'] = ["chi"],
        ['潛'] = ["qian"],
        ['擱'] = ["ge"],
        ['淺'] = ["qian"],
        ['靜'] = ["jing"],
        ['羅'] = ["luo"],
        ['紋'] = ["wen"],
        ['論'] = ["lun"],
        ['辯'] = ["bian"],
        ['駁'] = ["bo"],
    };

    private static readonly ConcurrentDictionary<string, string[]> FuzzySyllableCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Pre-parsed query representation reused across all candidate items in a search pass.
    /// </summary>
    public sealed class PreparedQuery
    {
        internal PreparedQuery(
            string rawQuery,
            TokenizedText tokenized,
            TokenizedText tokenizedWithoutLeadingThe,
            TokenizedText[] whitespaceSegments,
            bool isAsciiOnly,
            bool containsCjk)
        {
            RawQuery = rawQuery;
            Tokenized = tokenized;
            TokenizedWithoutLeadingThe = tokenizedWithoutLeadingThe;
            WhitespaceSegments = whitespaceSegments;
            IsAsciiOnly = isAsciiOnly;
            ContainsCjk = containsCjk;
        }

        public string RawQuery { get; }
        public bool IsEmpty => Tokenized.RawCompact.Length == 0;
        public string NormalizedCompact => Tokenized.RawCompact;
        internal TokenizedText Tokenized { get; }
        internal TokenizedText TokenizedWithoutLeadingThe { get; }
        internal TokenizedText[] WhitespaceSegments { get; }
        internal bool IsAsciiOnly { get; }
        internal bool ContainsCjk { get; }
    }

    /// <summary>
    /// Pre-indexed candidate text containing normalized forms, numeral forms, acronyms, and Pinyin units.
    /// </summary>
    public sealed class IndexedText
    {
        internal IndexedText(
            TokenizedText tokenized,
            SearchUnit[] rawUnits,
            SearchUnit[] numeralUnits,
            HashSet<string> primaryAcronyms,
            HashSet<string> secondaryAcronyms,
            HashSet<string> exactOnlyAcronyms,
            bool hasCjkUnits,
            bool hasLatinTokens)
        {
            Tokenized = tokenized;
            RawUnits = rawUnits;
            NumeralUnits = numeralUnits;
            PrimaryAcronyms = primaryAcronyms;
            SecondaryAcronyms = secondaryAcronyms;
            ExactOnlyAcronyms = exactOnlyAcronyms;
            HasCjkUnits = hasCjkUnits;
            HasLatinTokens = hasLatinTokens;
        }

        public bool IsEmpty => Tokenized.RawCompact.Length == 0;
        internal TokenizedText Tokenized { get; }
        internal SearchUnit[] RawUnits { get; }
        internal SearchUnit[] NumeralUnits { get; }
        internal HashSet<string> PrimaryAcronyms { get; }
        internal HashSet<string> SecondaryAcronyms { get; }
        internal HashSet<string> ExactOnlyAcronyms { get; }
        internal bool HasCjkUnits { get; }
        internal bool HasLatinTokens { get; }
    }

    /// <summary>
    /// Weighted multi-field document (e.g., Chinese title, canonical English title, Steam AppId, bound trainers)
    /// pre-indexed for fast sidebar filtering.
    /// </summary>
    public sealed class IndexedDocument
    {
        internal IndexedDocument(IndexedField[] fields)
        {
            Fields = fields;
        }

        internal IndexedField[] Fields { get; }
    }

    internal readonly record struct IndexedField(IndexedText Text, double Weight, bool AllowFuzzyAndAcronym);

    internal sealed class TokenizedText
    {
        public required string[] RawTokens { get; init; }
        public required string[] RawPrimarySegmentTokens { get; init; }
        public required string[] NumeralTokens { get; init; }
        public required string[] PrimarySegmentTokens { get; init; }
        public required string[] CamelSplitTokens { get; init; }
        public required string RawNormalized { get; init; }
        public required string RawCompact { get; init; }
        public required string NumeralNormalized { get; init; }
        public required string NumeralCompact { get; init; }
        public required HashSet<string> SequelNumerals { get; init; }
    }

    internal readonly record struct SearchUnit(
        bool IsCjk,
        bool IsDigit,
        bool StartsNewToken,
        string Text,
        string[] Readings,
        string[] FuzzyReadings);

    /// <summary>
    /// Prepares a user search query once for fast repeated matching across many titles.
    /// </summary>
    public static PreparedQuery PrepareQuery(string? query, bool stripTrainerNoise = false)
    {
        string trimmed = query?.Trim() ?? string.Empty;
        TokenizedText tokenized = Tokenize(trimmed, stripTrainerNoise, stripLeadingThe: false);
        TokenizedText withoutLeadingThe = tokenized.RawTokens.Length >= 2
            && string.Equals(tokenized.RawTokens[0], "the", StringComparison.Ordinal)
            ? Tokenize(trimmed, stripTrainerNoise, stripLeadingThe: true)
            : tokenized;

        string[] rawWsParts = string.IsNullOrEmpty(trimmed)
            ? []
            : trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var segments = new List<TokenizedText>(rawWsParts.Length);
        for (int i = 0; i < rawWsParts.Length; i++)
        {
            string part = rawWsParts[i];
            string? prevPart = i > 0 ? rawWsParts[i - 1].ToLowerInvariant() : null;
            TokenizedText seg = Tokenize(part, stripTrainerNoise, stripLeadingThe: false, initialTokenIndex: i, initialPrevRawToken: prevPart);
            if (seg.RawCompact.Length > 0)
            {
                segments.Add(seg);
            }
        }

        bool hasCjk = false;
        bool isAsciiOnly = true;
        foreach (char ch in tokenized.RawCompact)
        {
            if (IsCjkIdeograph(ch))
            {
                hasCjk = true;
                isAsciiOnly = false;
            }
            else if (ch > 127)
            {
                isAsciiOnly = false;
            }
        }

        return new PreparedQuery(trimmed, tokenized, withoutLeadingThe, [.. segments], isAsciiOnly, hasCjk);
    }

    /// <summary>
    /// Pre-indexes a single searchable text field (game title, canonical English title, or trainer title).
    /// </summary>
    public static IndexedText IndexText(string? text, bool stripTrainerNoise = false, bool stripLeadingThe = false)
    {
        TokenizedText tokenized = Tokenize(text ?? string.Empty, stripTrainerNoise, stripLeadingThe);
        SearchUnit[] rawUnits = BuildUnits(tokenized.RawTokens, out bool hasCjkRaw);
        SearchUnit[] numeralUnits = tokenized.NumeralNormalized == tokenized.RawNormalized
            ? rawUnits
            : BuildUnits(tokenized.NumeralTokens, out _);

        bool hasLatin = false;
        foreach (string token in tokenized.NumeralTokens)
        {
            if (token.Length > 0 && IsAsciiLetter(token[0]))
            {
                hasLatin = true;
                break;
            }
        }

        (HashSet<string> primary, HashSet<string> secondary, HashSet<string> exactOnly) = hasLatin
            ? BuildAcronyms(tokenized)
            : (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

        return new IndexedText(tokenized, rawUnits, numeralUnits, primary, secondary, exactOnly, hasCjkRaw, hasLatin);
    }

    /// <summary>
    /// Pre-indexes multiple weighted fields for a game row in the trainer sidebar.
    /// </summary>
    public static IndexedDocument IndexDocument(params (string? Text, double Weight, bool AllowFuzzyAndAcronym)[] fields)
    {
        if (fields is null || fields.Length == 0)
        {
            return new IndexedDocument([]);
        }

        var indexed = new List<IndexedField>(fields.Length);
        foreach (var (text, weight, allowFuzzy) in fields)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            IndexedText idx = IndexText(text);
            if (!idx.IsEmpty)
            {
                indexed.Add(new IndexedField(idx, weight, allowFuzzy));
            }
        }

        return new IndexedDocument([.. indexed]);
    }

    /// <summary>
    /// Returns the normalized search form of <paramref name="text"/> (fullwidth/diacritic/punctuation
    /// normalized, with optional trainer suffix stripping and Roman/Chinese numeral normalization).
    /// </summary>
    public static string NormalizeForSearch(string? text, bool stripTrainerNoise = false, bool normalizeNumerals = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        TokenizedText tokenized = Tokenize(text, stripTrainerNoise, stripLeadingThe: stripTrainerNoise);
        return normalizeNumerals ? tokenized.NumeralNormalized : tokenized.RawNormalized;
    }

    /// <summary>
    /// Returns the Mandarin Pinyin readings (primary first) for a single Chinese character.
    /// Uses the clean-room supplement/polyphone table first, then GB 2312-80 Level-1 binary search.
    /// </summary>
    public static IReadOnlyList<string> GetPinyinReadings(char ch)
    {
        if (SupplementAndPolyphoneReadings.TryGetValue(ch, out string[]? custom))
        {
            return custom;
        }

        if (!IsCjkIdeograph(ch))
        {
            return [];
        }

        ReadOnlySpan<char> chars = [ch];
        Span<byte> bytes = stackalloc byte[4];
        int written = Gb2312Encoding.GetBytes(chars, bytes);
        if (written != 2)
        {
            return [];
        }

        // Code page 936 is GBK (superset of GB 2312-80): GBK Level-4 characters share lead bytes 0xB0..0xD7
        // with trail bytes 0x40..0xA0. Enforce the exact GB 2312-80 Level-1 byte grid (lead 0xB0..0xD7,
        // trail 0xA1..0xFE, code <= 0xD7F9) so non-GB2312 characters never leak into the Level-1 table.
        byte lead = bytes[0];
        byte trail = bytes[1];
        if (lead is < 0xB0 or > 0xD7 || trail is < 0xA1 or > 0xFE)
        {
            return [];
        }

        ushort code = (ushort)((lead << 8) | trail);
        if (code > 0xD7F9)
        {
            return [];
        }

        int lo = 0;
        int hi = Gb2312Level1Boundaries.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Gb2312Level1Boundaries[mid].StartCode <= code)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return hi >= 0 ? Gb2312SingleReadingArrays[hi] : [];
    }

    /// <summary>
    /// Matches <paramref name="query"/> against a single <paramref name="targetText"/>.
    /// Empty or whitespace queries always pass through as a match with score <c>1.0</c>.
    /// </summary>
    public static TrainerQueryMatchResult Match(string? query, string? targetText, bool stripTrainerNoise = false)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new TrainerQueryMatchResult(true, 1.0, TrainerQueryMatchKind.Exact);
        }

        if (string.IsNullOrWhiteSpace(targetText))
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        PreparedQuery prepared = PrepareQuery(query, stripTrainerNoise);
        IndexedText indexed = IndexText(targetText, stripTrainerNoise);
        return Match(prepared, indexed);
    }

    /// <summary>
    /// Matches a pre-prepared query against a pre-indexed text field.
    /// </summary>
    public static TrainerQueryMatchResult Match(PreparedQuery query, IndexedText target, bool allowFuzzyAndAcronym = true)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(target);

        if (query.IsEmpty)
        {
            return new TrainerQueryMatchResult(true, 1.0, TrainerQueryMatchKind.Exact);
        }

        if (target.IsEmpty)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        TrainerQueryMatchResult best = MatchSingleQuerySegment(query.Tokenized, query.IsAsciiOnly, target, allowFuzzyAndAcronym, isStandaloneQuery: true);

        // Multi-word queries (e.g. "persona reload", "gta san", "黑神话 悟空", "bo de zhi men 3")
        // may also match when every whitespace-delimited query segment matches the target,
        // unless explicit sequel numerals conflict (e.g. "FF V" must not match "Final Fantasy VII").
        if (query.WhitespaceSegments.Length >= 2
            && !HasSequelNumeralMismatch(query.Tokenized.SequelNumerals, target.Tokenized.SequelNumerals))
        {
            TrainerQueryMatchResult multiResult = MatchAllSegmentsAgainstTarget(query.WhitespaceSegments, target, allowFuzzyAndAcronym);
            if (multiResult.IsMatch && multiResult.Score > best.Score)
            {
                best = multiResult;
            }
        }

        return best;
    }

    /// <summary>
    /// Matches a pre-prepared query across all weighted fields of an <see cref="IndexedDocument"/>,
    /// supporting both best single-field match and cross-field multi-token queries (e.g. <c>"elden 环"</c>).
    /// </summary>
    public static TrainerQueryMatchResult MatchFields(PreparedQuery query, IndexedDocument document)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(document);

        if (query.IsEmpty)
        {
            return new TrainerQueryMatchResult(true, 1.0, TrainerQueryMatchKind.Exact);
        }

        if (document.Fields.Length == 0)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        TrainerQueryMatchResult best = TrainerQueryMatchResult.NoMatch;
        foreach (IndexedField field in document.Fields)
        {
            TrainerQueryMatchResult fieldMatch = Match(query, field.Text, field.AllowFuzzyAndAcronym);
            if (fieldMatch.IsMatch)
            {
                double weighted = fieldMatch.Score * field.Weight;
                if (!best.IsMatch || weighted > best.Score)
                {
                    best = new TrainerQueryMatchResult(true, weighted, fieldMatch.MatchKind);
                }
            }
        }

        // Cross-field multi-token matching (e.g. "elden 环" matching Chinese title "艾尔登法环" + English "Elden Ring",
        // or "黑神话 steam" matching title + platform label).
        if (query.WhitespaceSegments.Length >= 2)
        {
            double scoreSum = 0.0;
            TrainerQueryMatchKind lowestKind = TrainerQueryMatchKind.Exact;
            bool allMatched = true;

            foreach (TokenizedText segment in query.WhitespaceSegments)
            {
                bool segAscii = IsAllAscii(segment.RawCompact);
                TrainerQueryMatchResult bestSeg = TrainerQueryMatchResult.NoMatch;
                foreach (IndexedField field in document.Fields)
                {
                    TrainerQueryMatchResult m = MatchSingleQuerySegment(segment, segAscii, field.Text, field.AllowFuzzyAndAcronym, isStandaloneQuery: false);
                    if (m.IsMatch)
                    {
                        double w = m.Score * field.Weight;
                        if (!bestSeg.IsMatch || w > bestSeg.Score)
                        {
                            bestSeg = new TrainerQueryMatchResult(true, w, m.MatchKind);
                        }
                    }
                }

                if (!bestSeg.IsMatch)
                {
                    allMatched = false;
                    break;
                }

                scoreSum += bestSeg.Score;
                if (bestSeg.MatchKind < lowestKind)
                {
                    lowestKind = bestSeg.MatchKind;
                }
            }

            if (allMatched)
            {
                double combined = Math.Clamp((scoreSum / query.WhitespaceSegments.Length) * 0.92, 0.0, 0.85);
                TrainerQueryMatchKind kind = lowestKind <= TrainerQueryMatchKind.FuzzyPinyin
                    ? TrainerQueryMatchKind.FuzzyPinyin
                    : TrainerQueryMatchKind.TokenMatch;
                if (!best.IsMatch || combined > best.Score)
                {
                    best = new TrainerQueryMatchResult(true, combined, kind);
                }
            }
        }

        return best;
    }

    /// <summary>
    /// Computes a relevance score in <c>[0.0, 1.0]</c> for clean-room FLiNG candidate discovery and ranking.
    /// Strips FLiNG trainer suffixes and leading <c>"the "</c>, supports Arabic ↔ Roman (<c>1..20</c>),
    /// diacritic/punctuation normalization, English acronyms, prefix/token matching, Jaro-Winkler fallback,
    /// short-query noise suppression, and sequel numeral mismatch penalties.
    /// </summary>
    public static double ComputeDiscoveryScore(string? query, string? candidateTitle)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(candidateTitle))
        {
            return 0.0;
        }

        PreparedQuery pq = PrepareQuery(query, stripTrainerNoise: true);
        return ComputeDiscoveryScore(pq, candidateTitle);
    }

    /// <summary>
    /// Overload accepting a pre-parsed <see cref="PreparedQuery"/> (prepared with <c>stripTrainerNoise: true</c>)
    /// to avoid re-parsing the query across large FLiNG index lists.
    /// </summary>
    public static double ComputeDiscoveryScore(PreparedQuery pq, string? candidateTitle)
    {
        ArgumentNullException.ThrowIfNull(pq);
        if (pq.IsEmpty || string.IsNullOrWhiteSpace(candidateTitle))
        {
            return 0.0;
        }

        // Keep leading "the" intact when indexing acronyms so "TW3" / "TES5" / "TLOZ" match alongside "W3" / "ES5" / "LOZ".
        IndexedText candidateWithThe = IndexText(candidateTitle, stripTrainerNoise: true, stripLeadingThe: false);
        TokenizedText ct = candidateWithThe.Tokenized.RawTokens.Length >= 2
            && string.Equals(candidateWithThe.Tokenized.RawTokens[0], "the", StringComparison.Ordinal)
            ? Tokenize(candidateTitle, stripTrainerNoise: true, stripLeadingThe: true)
            : candidateWithThe.Tokenized;
        TokenizedText qt = pq.TokenizedWithoutLeadingThe;

        if (qt.RawCompact.Length == 0 || ct.RawCompact.Length == 0)
        {
            return 0.0;
        }

        // 1. Exact literal normalized equality.
        if (string.Equals(qt.RawNormalized, ct.RawNormalized, StringComparison.Ordinal))
        {
            return 1.0;
        }

        // 2. Exact punctuation/diacritic/whitespace compact equality (e.g., "NieR Automata" vs "NieR:Automata").
        if (string.Equals(qt.RawCompact, ct.RawCompact, StringComparison.Ordinal))
        {
            return 0.97;
        }

        // 3. Exact Roman/Arabic/Chinese numeral-normalized equality (e.g., "Dark Souls 3" vs "Dark Souls III").
        if (string.Equals(qt.NumeralNormalized, ct.NumeralNormalized, StringComparison.Ordinal)
            || string.Equals(qt.NumeralCompact, ct.NumeralCompact, StringComparison.Ordinal))
        {
            return 0.95;
        }

        bool hasSequelMismatch = HasSequelNumeralMismatch(qt.SequelNumerals, ct.SequelNumerals);
        double bestScore = 0.0;

        // 4. Acronym match (e.g., "P3R" -> "Persona 3 Reload", "GTA 3"/"GTA III" -> "Grand Theft Auto III",
        // "GTASA" -> "Grand Theft Auto: San Andreas", "BG3" -> "Baldur's Gate 3", "ER" -> "Elden Ring",
        // "CP2077" -> "Cyberpunk 2077", "FF7R" -> "Final Fantasy VII Remake", "TW3" -> "The Witcher 3: Wild Hunt").
        TrainerQueryMatchResult acronymMatch = MatchAcronym(pq.Tokenized, candidateWithThe);
        if (acronymMatch.IsMatch)
        {
            bestScore = Math.Max(bestScore, acronymMatch.Score);
        }

        // 5. Mixed acronym + word tokens (e.g., "GTA San Andreas" -> "Grand Theft Auto: San Andreas",
        // "FF7 Remake" -> "Final Fantasy VII Remake").
        if (qt.NumeralTokens.Length >= 2 && ct.NumeralTokens.Length > qt.NumeralTokens.Length)
        {
            double mixedAcronymScore = MatchMixedAcronymAndWords(qt.NumeralTokens, ct.NumeralTokens);
            bestScore = Math.Max(bestScore, mixedAcronymScore);
        }

        // Short ASCII queries (<= 2 chars like "er", "ds", "a") MUST NOT match via arbitrary substring or Jaro-Winkler
        // (prevents "er" from falsely matching hundreds of titles like "Witcher" or "Cyberpunk").
        if (qt.NumeralCompact.Length <= 2 && pq.IsAsciiOnly)
        {
            return hasSequelMismatch ? Math.Min(bestScore * 0.5, 0.35) : bestScore;
        }

        // 6. Prefix / word-boundary substring match for queries >= 3 chars (e.g., "shen" -> "Shenmue III").
        double lenRatio = Math.Min(1.0, (double)qt.NumeralCompact.Length / Math.Max(1, ct.NumeralCompact.Length));
        if (ct.RawNormalized.StartsWith(qt.RawNormalized, StringComparison.Ordinal)
            || ct.RawCompact.StartsWith(qt.RawCompact, StringComparison.Ordinal))
        {
            bestScore = Math.Max(bestScore, 0.82 + (0.10 * lenRatio));
        }
        else if (ct.NumeralNormalized.StartsWith(qt.NumeralNormalized, StringComparison.Ordinal)
            || ct.NumeralCompact.StartsWith(qt.NumeralCompact, StringComparison.Ordinal))
        {
            bestScore = Math.Max(bestScore, 0.80 + (0.10 * lenRatio));
        }
        else if (ContainsAtWordBoundary(ct.NumeralNormalized, qt.NumeralNormalized))
        {
            bestScore = Math.Max(bestScore, 0.72 + (0.12 * lenRatio));
        }

        // 7. Token overlap + Jaro-Winkler similarity (backward compatible with original FLiNG matcher,
        // enhanced with full 1..20 numeral normalization and prefix-token support like "civ 6" -> "Civilization VI").
        string[] qTokens = qt.NumeralTokens;
        string[] cTokens = ct.NumeralTokens;
        if (qTokens.Length > 0 && cTokens.Length > 0)
        {
            var cSet = new HashSet<string>(cTokens, StringComparer.Ordinal);
            double matchedWeight = 0.0;
            int exactMatched = 0;

            foreach (string qTok in qTokens)
            {
                if (cSet.Contains(qTok))
                {
                    matchedWeight += 1.0;
                    exactMatched++;
                }
                else if (qTok.Length >= 3 && cTokens.Any(ctok => ctok.StartsWith(qTok, StringComparison.Ordinal)))
                {
                    matchedWeight += 0.85;
                }
            }

            double queryCoverage = matchedWeight / qTokens.Length;
            double unionSize = qTokens.Length + cTokens.Length - matchedWeight;
            double jaccard = unionSize > 0 ? matchedWeight / unionSize : 0.0;
            double jw = ComputeJaroWinkler(qt.NumeralCompact, ct.NumeralCompact);

            double bonus = 0.0;
            if (ct.NumeralNormalized.Contains(qt.NumeralNormalized, StringComparison.Ordinal)
                || qt.NumeralNormalized.Contains(ct.NumeralNormalized, StringComparison.Ordinal))
            {
                bonus = 0.12;
            }
            else if (exactMatched == qTokens.Length && qTokens.Length > 0)
            {
                bonus = 0.08;
            }

            double combined = (queryCoverage * 0.48) + (jaccard * 0.22) + (jw * 0.30) + bonus;
            // Prevent pure Jaro-Winkler noise with zero token/substring overlap from crossing threshold.
            if (matchedWeight <= 0.0 && bonus <= 0.0)
            {
                combined = Math.Min(combined, 0.35);
            }

            bestScore = Math.Max(bestScore, combined);
        }

        // 8. Chinese Pinyin match when candidate title itself contains CJK characters.
        if (candidateWithThe.HasCjkUnits && pq.IsAsciiOnly)
        {
            TrainerQueryMatchResult pyMatch = MatchPinyin(pq.Tokenized, candidateWithThe);
            if (pyMatch.IsMatch)
            {
                bestScore = Math.Max(bestScore, pyMatch.Score);
            }
        }

        if (hasSequelMismatch)
        {
            bestScore = Math.Min(bestScore * 0.52, 0.44);
        }

        return Math.Clamp(bestScore, 0.0, 1.0);
    }

    private static TrainerQueryMatchResult MatchSingleQuerySegment(
        TokenizedText qt,
        bool isAsciiOnly,
        IndexedText target,
        bool allowFuzzyAndAcronym,
        bool isStandaloneQuery)
    {
        TokenizedText ct = target.Tokenized;
        if (qt.RawCompact.Length == 0 || ct.RawCompact.Length == 0)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        // For a single-numeral segment inside a multi-token query (e.g., "V" -> "5" in "FF V", "1" in "FF 1",
        // "3" in "博德之门 3"), require exact numeral-token equality so "5" does not substring-match "vii"
        // and "1" does not prefix-match "10"/"12"/"16".
        if (!isStandaloneQuery && qt.NumeralTokens.Length == 1 && IsAllDigits(qt.NumeralTokens[0]))
        {
            string numeral = qt.NumeralTokens[0];
            foreach (string cTok in ct.NumeralTokens)
            {
                if (string.Equals(cTok, numeral, StringComparison.Ordinal))
                {
                    bool exactRaw = Array.IndexOf(ct.RawTokens, qt.RawCompact) >= 0;
                    return new TrainerQueryMatchResult(
                        true,
                        exactRaw ? 0.92 : 0.90,
                        exactRaw ? TrainerQueryMatchKind.Substring : TrainerQueryMatchKind.NormalizedNumeral);
                }
            }

            return TrainerQueryMatchResult.NoMatch;
        }

        double lenRatio = Math.Min(1.0, (double)qt.RawCompact.Length / Math.Max(1, ct.RawCompact.Length));

        // 1. Exact literal normalized match.
        if (string.Equals(qt.RawNormalized, ct.RawNormalized, StringComparison.Ordinal))
        {
            return new TrainerQueryMatchResult(true, 1.0, TrainerQueryMatchKind.Exact);
        }

        // 2. Exact punctuation/diacritic/whitespace compact match.
        if (string.Equals(qt.RawCompact, ct.RawCompact, StringComparison.Ordinal))
        {
            return new TrainerQueryMatchResult(true, 0.97, TrainerQueryMatchKind.ExactNormalized);
        }

        // 3. Exact numeral-normalized match (3 <-> III <-> 三).
        if (string.Equals(qt.NumeralNormalized, ct.NumeralNormalized, StringComparison.Ordinal)
            || string.Equals(qt.NumeralCompact, ct.NumeralCompact, StringComparison.Ordinal))
        {
            return new TrainerQueryMatchResult(true, 0.95, TrainerQueryMatchKind.NormalizedNumeral);
        }

        TrainerQueryMatchResult best = TrainerQueryMatchResult.NoMatch;

        // 4. Literal prefix match.
        if (ct.RawNormalized.StartsWith(qt.RawNormalized, StringComparison.Ordinal)
            || ct.RawCompact.StartsWith(qt.RawCompact, StringComparison.Ordinal))
        {
            best = PickBetter(best, new TrainerQueryMatchResult(true, 0.92 + (0.02 * lenRatio), TrainerQueryMatchKind.Prefix));
        }

        // 5. Numeral-normalized prefix match.
        if (ct.NumeralNormalized.StartsWith(qt.NumeralNormalized, StringComparison.Ordinal)
            || ct.NumeralCompact.StartsWith(qt.NumeralCompact, StringComparison.Ordinal))
        {
            best = PickBetter(best, new TrainerQueryMatchResult(true, 0.90 + (0.02 * lenRatio), TrainerQueryMatchKind.NormalizedNumeral));
        }

        // 6. Literal substring match (word-boundary ranked above mid-word).
        if (ContainsAtWordBoundary(ct.RawNormalized, qt.RawNormalized))
        {
            best = PickBetter(best, new TrainerQueryMatchResult(true, 0.88 + (0.01 * lenRatio), TrainerQueryMatchKind.Substring));
        }
        else if (ct.RawNormalized.Contains(qt.RawNormalized, StringComparison.Ordinal)
            || ct.RawCompact.Contains(qt.RawCompact, StringComparison.Ordinal))
        {
            // For standalone 1-2 char ASCII queries, allow literal substring on Latin targets at a modest score
            // so acronyms (like "er" on "Elden Ring") rank ahead of mid-word substrings (like "er" in "Witcher").
            double subScore = (isStandaloneQuery && isAsciiOnly && qt.RawCompact.Length <= 2)
                ? 0.62 + (0.02 * lenRatio)
                : 0.86 + (0.01 * lenRatio);
            best = PickBetter(best, new TrainerQueryMatchResult(true, subScore, TrainerQueryMatchKind.Substring));
        }

        // 7. Numeral-normalized substring match.
        if (ct.NumeralNormalized.Contains(qt.NumeralNormalized, StringComparison.Ordinal)
            || ct.NumeralCompact.Contains(qt.NumeralCompact, StringComparison.Ordinal))
        {
            double numSubScore = (isStandaloneQuery && isAsciiOnly && qt.NumeralCompact.Length <= 2)
                ? 0.60
                : 0.85;
            best = PickBetter(best, new TrainerQueryMatchResult(true, numSubScore, TrainerQueryMatchKind.NormalizedNumeral));
        }

        if (!allowFuzzyAndAcronym)
        {
            return best;
        }

        // 8. English acronym match (for ASCII queries against targets with Latin words).
        if (isAsciiOnly && target.HasLatinTokens)
        {
            TrainerQueryMatchResult acronym = MatchAcronym(qt, target);
            best = PickBetter(best, acronym);

            if (qt.NumeralTokens.Length >= 2 && ct.NumeralTokens.Length > qt.NumeralTokens.Length)
            {
                double mixed = MatchMixedAcronymAndWords(qt.NumeralTokens, ct.NumeralTokens);
                if (mixed >= 0.70)
                {
                    best = PickBetter(best, new TrainerQueryMatchResult(true, mixed, TrainerQueryMatchKind.Acronym));
                }
            }
        }

        // 9. Chinese Pinyin match (Full Pinyin > Pinyin Initials > Fuzzy Pinyin).
        if (isAsciiOnly && target.HasCjkUnits)
        {
            TrainerQueryMatchResult py = MatchPinyin(qt, target);
            best = PickBetter(best, py);
        }

        return best;
    }

    private static TrainerQueryMatchResult MatchAllSegmentsAgainstTarget(
        TokenizedText[] segments,
        IndexedText target,
        bool allowFuzzyAndAcronym)
    {
        double sum = 0.0;
        TrainerQueryMatchKind lowest = TrainerQueryMatchKind.Exact;

        foreach (TokenizedText seg in segments)
        {
            bool segAscii = IsAllAscii(seg.RawCompact);
            TrainerQueryMatchResult m = MatchSingleQuerySegment(seg, segAscii, target, allowFuzzyAndAcronym, isStandaloneQuery: false);
            if (!m.IsMatch)
            {
                return TrainerQueryMatchResult.NoMatch;
            }

            sum += m.Score;
            if (m.MatchKind < lowest)
            {
                lowest = m.MatchKind;
            }
        }

        double avg = sum / segments.Length;
        double score = Math.Clamp(avg * 0.90, 0.0, 0.84);
        TrainerQueryMatchKind kind = lowest <= TrainerQueryMatchKind.FuzzyPinyin
            ? TrainerQueryMatchKind.FuzzyPinyin
            : TrainerQueryMatchKind.TokenMatch;
        return new TrainerQueryMatchResult(true, score, kind);
    }

    private static TrainerQueryMatchResult MatchAcronym(TokenizedText qt, IndexedText target)
    {
        if (!target.HasLatinTokens)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        string qNum = qt.NumeralCompact;
        string qRaw = qt.RawCompact;
        if (qNum.Length < 2 && qRaw.Length < 2)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        // Check exact PrimaryAcronyms first (allows 2-char exact acronyms like "er" -> "Elden Ring",
        // "bg" -> "Baldur's Gate 3", "ds" -> "Dark Souls III", "ff" -> "Final Fantasy VII").
        if (target.PrimaryAcronyms.Contains(qNum) || target.PrimaryAcronyms.Contains(qRaw))
        {
            double score = qNum.Length == 2 ? 0.75 : 0.78;
            return new TrainerQueryMatchResult(true, score, TrainerQueryMatchKind.Acronym);
        }

        // Guard: 2-character queries NEVER match secondary/compound acronyms or acronym prefixes.
        if (qNum.Length < 3 && qRaw.Length < 3)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        if (target.SecondaryAcronyms.Contains(qNum)
            || target.SecondaryAcronyms.Contains(qRaw)
            || target.ExactOnlyAcronyms.Contains(qNum)
            || target.ExactOnlyAcronyms.Contains(qRaw))
        {
            return new TrainerQueryMatchResult(true, 0.76, TrainerQueryMatchKind.Acronym);
        }

        // Prefix of a longer primary/secondary acronym for queries >= 3 chars (e.g., "gta" -> "gtasa", "ff7r" -> "ff7ri").
        // ExactOnlyAcronyms (raw-Roman forms like "ffvii"/"ffxvi"/"gtaiii") are intentionally excluded from prefix matching
        // so "ffv"/"ffx"/"gtai"/"dsi" never cross-match higher Roman sequels.
        foreach (string ac in target.PrimaryAcronyms)
        {
            if (IsSafeAcronymPrefix(ac, qNum))
            {
                return new TrainerQueryMatchResult(true, 0.74, TrainerQueryMatchKind.Acronym);
            }
        }

        foreach (string ac in target.SecondaryAcronyms)
        {
            if (IsSafeAcronymPrefix(ac, qNum))
            {
                return new TrainerQueryMatchResult(true, 0.73, TrainerQueryMatchKind.Acronym);
            }
        }

        return TrainerQueryMatchResult.NoMatch;
    }

    private static bool IsSafeAcronymPrefix(string acronym, string query)
    {
        if (query.Length < 3 || acronym.Length <= query.Length)
        {
            return false;
        }

        if (!acronym.StartsWith(query, StringComparison.Ordinal))
        {
            return false;
        }

        // Never let a trailing digit in the query match a partial prefix of a multi-digit number
        // (e.g., "ff1" must NOT prefix-match "ff10", "ff12", or "ff16", while "ff7" MAY match "ff7r").
        if (char.IsAsciiDigit(query[^1]) && char.IsAsciiDigit(acronym[query.Length]))
        {
            return false;
        }

        return true;
    }

    private static double MatchMixedAcronymAndWords(string[] qTokens, string[] cTokens)
    {
        // Try matching qTokens[0] as an acronym of the leading k tokens of cTokens (k >= 2),
        // then verifying that all remaining qTokens[1..] match remaining cTokens[k..].
        string head = qTokens[0];
        if (head.Length < 2 || !IsAllAscii(head))
        {
            return 0.0;
        }

        var prefixAcronym = new StringBuilder(16);
        int maxPrefixTokens = Math.Min(cTokens.Length - 1, 6);
        for (int k = 1; k <= maxPrefixTokens; k++)
        {
            string cTok = cTokens[k - 1];
            if (IsAllDigits(cTok))
            {
                prefixAcronym.Append(cTok);
            }
            else if (cTok.Length > 0 && IsAsciiLetter(cTok[0]))
            {
                prefixAcronym.Append(cTok[0]);
            }

            if (k < 2)
            {
                continue;
            }

            if (!string.Equals(prefixAcronym.ToString(), head, StringComparison.Ordinal))
            {
                continue;
            }

            int remainingMatched = 0;
            for (int qi = 1; qi < qTokens.Length; qi++)
            {
                string qt = qTokens[qi];
                for (int ci = k; ci < cTokens.Length; ci++)
                {
                    if (string.Equals(cTokens[ci], qt, StringComparison.Ordinal)
                        || (qt.Length >= 3 && cTokens[ci].StartsWith(qt, StringComparison.Ordinal)))
                    {
                        remainingMatched++;
                        break;
                    }
                }
            }

            if (remainingMatched == qTokens.Length - 1)
            {
                return 0.77;
            }
        }

        return 0.0;
    }

    private static TrainerQueryMatchResult MatchPinyin(TokenizedText qt, IndexedText target)
    {
        string qNum = qt.NumeralCompact;
        string qRaw = qt.RawCompact;
        if (qNum.Length < 2)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        // Try matching against both NumeralUnits (so "bdzm3"/"bdzmIII"/"ws3" match "博德之门 3" and "巫师三")
        // and RawUnits (so "wushisan" still matches "巫师三").
        TrainerQueryMatchResult best = MatchPinyinAgainstUnits(qNum, target.NumeralUnits);
        if (!ReferenceEquals(target.RawUnits, target.NumeralUnits))
        {
            best = PickBetter(best, MatchPinyinAgainstUnits(qRaw, target.RawUnits));
        }

        if (!string.Equals(qRaw, qNum, StringComparison.Ordinal))
        {
            best = PickBetter(best, MatchPinyinAgainstUnits(qRaw, target.NumeralUnits));
        }

        return best;
    }

    private static TrainerQueryMatchResult MatchPinyinAgainstUnits(string q, SearchUnit[] units)
    {
        if (q.Length < 2 || units.Length == 0)
        {
            return TrainerQueryMatchResult.NoMatch;
        }

        // 1. Exact full Pinyin (strictly highest Pinyin tier).
        if (TryMatchUnitsSyllables(q, units, useFuzzy: false, out int fullStart, out int fullEnd, out bool fullPartialTail))
        {
            double coverage = (double)(fullEnd - fullStart) / units.Length;
            double score = fullStart == 0
                ? (fullPartialTail ? 0.70 : 0.72) + (0.01 * coverage)
                : (fullPartialTail ? 0.67 : 0.68) + (0.01 * coverage);
            return new TrainerQueryMatchResult(true, score, TrainerQueryMatchKind.FullPinyin);
        }

        // 2. Pinyin initials (e.g., "nsywl", "nsywl3", "hsh", "hshwk", "aedfh", "bdzm3", "xxgxcz", "ws3").
        if (TryMatchUnitsInitials(q, units, out int initStart, out int initEnd))
        {
            double coverage = (double)(initEnd - initStart) / units.Length;
            double score = initStart == 0
                ? 0.63 + (0.02 * coverage)
                : 0.60 + (0.01 * coverage);
            return new TrainerQueryMatchResult(true, score, TrainerQueryMatchKind.PinyinInitials);
        }

        // 3. Fuzzy Mandarin Pinyin (zh/z, ch/c, sh/s, n/l, r/l, f/h, an/ang, en/eng, in/ing).
        if (TryMatchUnitsSyllables(q, units, useFuzzy: true, out int fuzzyStart, out int fuzzyEnd, out bool fuzzyPartialTail))
        {
            double coverage = (double)(fuzzyEnd - fuzzyStart) / units.Length;
            double score = fuzzyStart == 0
                ? (fuzzyPartialTail ? 0.55 : 0.57) + (0.01 * coverage)
                : (fuzzyPartialTail ? 0.51 : 0.52) + (0.01 * coverage);
            return new TrainerQueryMatchResult(true, score, TrainerQueryMatchKind.FuzzyPinyin);
        }

        return TrainerQueryMatchResult.NoMatch;
    }

    private static bool TryMatchUnitsSyllables(
        string q,
        SearchUnit[] units,
        bool useFuzzy,
        out int bestStart,
        out int bestEnd,
        out bool bestPartialTail)
    {
        bestStart = -1;
        bestEnd = -1;
        bestPartialTail = false;

        int unitCount = Math.Min(units.Length, MaxMemoUnits);
        int qLen = Math.Min(q.Length, MaxMemoQueryLength);
        if (q.Length > MaxMemoQueryLength)
        {
            return false;
        }

        // Partial tail matching requires >= 3 chars for exact Pinyin and >= 4 chars for fuzzy Pinyin
        // so short fuzzy queries (like 2-3 chars) must match complete syllables cleanly.
        bool allowPartialTail = useFuzzy ? qLen >= 4 : qLen >= 3;
        Span<byte> failedMemo = stackalloc byte[(unitCount + 1) * (qLen + 1)];

        // Prefer complete-syllable matches starting at unit 0, then complete mid-title, then partial-tail matches.
        for (int pass = 0; pass < (allowPartialTail ? 2 : 1); pass++)
        {
            bool permitPartialThisPass = pass == 1;
            for (int start = 0; start < unitCount; start++)
            {
                failedMemo.Clear();
                if (DfsSyllables(
                    q.AsSpan(),
                    units,
                    unitCount,
                    start,
                    0,
                    matchedCjk: false,
                    matchedUnits: 0,
                    useFuzzy,
                    permitPartialThisPass,
                    failedMemo,
                    qLen + 1,
                    out int endUnit,
                    out bool usedPartial))
                {
                    bestStart = start;
                    bestEnd = endUnit;
                    bestPartialTail = usedPartial;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DfsSyllables(
        ReadOnlySpan<char> q,
        SearchUnit[] units,
        int unitCount,
        int uIdx,
        int qPos,
        bool matchedCjk,
        int matchedUnits,
        bool useFuzzy,
        bool allowPartialTail,
        Span<byte> failedMemo,
        int stride,
        out int endUnit,
        out bool usedPartial)
    {
        if (qPos == q.Length)
        {
            if (matchedCjk)
            {
                endUnit = uIdx;
                usedPartial = false;
                return true;
            }

            endUnit = -1;
            usedPartial = false;
            return false;
        }

        if (uIdx >= unitCount)
        {
            endUnit = -1;
            usedPartial = false;
            return false;
        }

        int memoKey = (uIdx * stride) + qPos;
        byte memoMask = matchedCjk ? (byte)2 : (byte)1;
        if ((failedMemo[memoKey] & memoMask) != 0)
        {
            endUnit = -1;
            usedPartial = false;
            return false;
        }

        ReadOnlySpan<char> rem = q[qPos..];
        SearchUnit unit = units[uIdx];

        if (unit.IsCjk)
        {
            string[] candidates = useFuzzy ? unit.FuzzyReadings : unit.Readings;
            for (int i = 0; i < candidates.Length; i++)
            {
                string reading = candidates[i];
                if (rem.StartsWith(reading.AsSpan(), StringComparison.Ordinal))
                {
                    if (DfsSyllables(
                        q,
                        units,
                        unitCount,
                        uIdx + 1,
                        qPos + reading.Length,
                        matchedCjk: true,
                        matchedUnits + 1,
                        useFuzzy,
                        allowPartialTail,
                        failedMemo,
                        stride,
                        out endUnit,
                        out usedPartial))
                    {
                        return true;
                    }
                }
                else if (allowPartialTail
                    && matchedUnits >= 1
                    && rem.Length < reading.Length
                    && reading.AsSpan().StartsWith(rem, StringComparison.Ordinal))
                {
                    endUnit = uIdx + 1;
                    usedPartial = true;
                    return true;
                }
            }
        }
        else if (unit.IsDigit)
        {
            if (rem.StartsWith(unit.Text.AsSpan(), StringComparison.Ordinal))
            {
                if (DfsSyllables(
                    q,
                    units,
                    unitCount,
                    uIdx + 1,
                    qPos + unit.Text.Length,
                    matchedCjk,
                    matchedUnits + 1,
                    useFuzzy,
                    allowPartialTail,
                    failedMemo,
                    stride,
                    out endUnit,
                    out usedPartial))
                {
                    return true;
                }
            }
        }
        else
        {
            if (rem.StartsWith(unit.Text.AsSpan(), StringComparison.Ordinal))
            {
                if (DfsSyllables(
                    q,
                    units,
                    unitCount,
                    uIdx + 1,
                    qPos + unit.Text.Length,
                    matchedCjk,
                    matchedUnits + 1,
                    useFuzzy,
                    allowPartialTail,
                    failedMemo,
                    stride,
                    out endUnit,
                    out usedPartial))
                {
                    return true;
                }
            }
            else if (allowPartialTail
                && matchedCjk
                && rem.Length < unit.Text.Length
                && unit.Text.AsSpan().StartsWith(rem, StringComparison.Ordinal))
            {
                endUnit = uIdx + 1;
                usedPartial = true;
                return true;
            }
        }

        failedMemo[memoKey] |= memoMask;
        endUnit = -1;
        usedPartial = false;
        return false;
    }

    private static bool TryMatchUnitsInitials(string q, SearchUnit[] units, out int bestStart, out int bestEnd)
    {
        bestStart = -1;
        bestEnd = -1;

        if (q.Length < 2 || q.Length > MaxMemoQueryLength)
        {
            return false;
        }

        int unitCount = Math.Min(units.Length, MaxMemoUnits);
        bool isTwoLetterAlphaOnly = q.Length == 2 && IsAsciiLetter(q[0]) && IsAsciiLetter(q[1]);
        Span<byte> failedMemo = stackalloc byte[(unitCount + 1) * (q.Length + 1)];

        // For 2-letter alphabetic initial queries (e.g., "ws", "rw", "zl", "gq"), require starting at unit 0
        // and reaching the end of the CJK head segment so mid-title 2-letter noise is suppressed.
        int maxStart = isTwoLetterAlphaOnly ? 1 : unitCount;

        for (int start = 0; start < maxStart; start++)
        {
            failedMemo.Clear();
            if (DfsInitials(
                q.AsSpan(),
                units,
                unitCount,
                start,
                0,
                matchedCjk: false,
                failedMemo,
                q.Length + 1,
                out int endUnit))
            {
                if (isTwoLetterAlphaOnly && endUnit < unitCount && units[endUnit].IsCjk && !units[endUnit].StartsNewToken)
                {
                    continue;
                }

                bestStart = start;
                bestEnd = endUnit;
                return true;
            }
        }

        return false;
    }

    private static bool DfsInitials(
        ReadOnlySpan<char> q,
        SearchUnit[] units,
        int unitCount,
        int uIdx,
        int qPos,
        bool matchedCjk,
        Span<byte> failedMemo,
        int stride,
        out int endUnit)
    {
        if (qPos == q.Length)
        {
            if (matchedCjk)
            {
                endUnit = uIdx;
                return true;
            }

            endUnit = -1;
            return false;
        }

        if (uIdx >= unitCount)
        {
            endUnit = -1;
            return false;
        }

        int memoKey = (uIdx * stride) + qPos;
        byte memoMask = matchedCjk ? (byte)2 : (byte)1;
        if ((failedMemo[memoKey] & memoMask) != 0)
        {
            endUnit = -1;
            return false;
        }

        ReadOnlySpan<char> rem = q[qPos..];
        SearchUnit unit = units[uIdx];

        if (unit.IsCjk)
        {
            // Match single first letter of any reading (e.g., 's' for "shen"), or digraph initial ("zh"/"ch"/"sh").
            for (int i = 0; i < unit.Readings.Length; i++)
            {
                string reading = unit.Readings[i];
                if (reading.Length == 0)
                {
                    continue;
                }

                if (rem[0] == reading[0])
                {
                    if (DfsInitials(q, units, unitCount, uIdx + 1, qPos + 1, matchedCjk: true, failedMemo, stride, out endUnit))
                    {
                        return true;
                    }
                }

                if (reading.Length >= 2
                    && reading[1] == 'h'
                    && reading[0] is 'z' or 'c' or 's'
                    && rem.Length >= 2
                    && rem[0] == reading[0]
                    && rem[1] == 'h')
                {
                    if (DfsInitials(q, units, unitCount, uIdx + 1, qPos + 2, matchedCjk: true, failedMemo, stride, out endUnit))
                    {
                        return true;
                    }
                }
            }
        }
        else if (unit.IsDigit)
        {
            if (rem.StartsWith(unit.Text.AsSpan(), StringComparison.Ordinal))
            {
                if (DfsInitials(q, units, unitCount, uIdx + 1, qPos + unit.Text.Length, matchedCjk, failedMemo, stride, out endUnit))
                {
                    return true;
                }
            }
        }
        else
        {
            if (rem[0] == unit.Text[0])
            {
                if (DfsInitials(q, units, unitCount, uIdx + 1, qPos + 1, matchedCjk, failedMemo, stride, out endUnit))
                {
                    return true;
                }
            }

            if (rem.StartsWith(unit.Text.AsSpan(), StringComparison.Ordinal))
            {
                if (DfsInitials(q, units, unitCount, uIdx + 1, qPos + unit.Text.Length, matchedCjk, failedMemo, stride, out endUnit))
                {
                    return true;
                }
            }
        }

        failedMemo[memoKey] |= memoMask;
        endUnit = -1;
        return false;
    }

    private static TokenizedText Tokenize(
        string raw,
        bool stripTrainerNoise,
        bool stripLeadingThe,
        int initialTokenIndex = 0,
        string? initialPrevRawToken = null)
    {
        string working = raw;
        if (stripTrainerNoise && working.Length > 0)
        {
            working = TrainerSuffixNoiseRegex().Replace(working, " ");
        }

        // Strip trademark/copyright glyphs BEFORE FormKD so "™" does not expand to "tm".
        if (working.IndexOfAny(['™', '®', '©', '℠']) >= 0)
        {
            var sbClean = new StringBuilder(working.Length);
            foreach (char ch in working)
            {
                if (ch is not ('™' or '®' or '©' or '℠'))
                {
                    sbClean.Append(ch);
                }
            }

            working = sbClean.ToString();
        }

        // FormKD folds fullwidth ASCII/digits/punctuation (e.g., '３' -> '3', '：' -> ':'),
        // decomposes Latin diacritics (e.g., 'é' -> 'e' + combining accent),
        // and decomposes Unicode Roman numerals ('Ⅰ'..'Ⅻ' -> "I".."XII").
        string decomposed = working.Normalize(NormalizationForm.FormKD);

        // Preserve original ASCII casing during tokenization for CamelCase & trailing uppercase Roman detection,
        // while tracking the first subtitle separator (':' or " - ") for primary-segment acronyms.
        var casedTokens = new List<string>(8);
        var current = new StringBuilder(24);
        int primarySegmentTokenLimit = -1;
        int currentKind = 0; // 0=none, 1=asciiLetter, 2=digit, 3=cjk

        void FlushCurrent()
        {
            if (current.Length > 0)
            {
                casedTokens.Add(current.ToString());
                current.Clear();
                currentKind = 0;
            }
        }

        for (int i = 0; i < decomposed.Length; i++)
        {
            char ch = decomposed[i];
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            // Elide apostrophes embedded inside Latin words (e.g., Baldur's -> Baldurs, hei'shen'hua -> heishenhua).
            if (ch is '\'' or '’' or '‘' or '`')
            {
                bool prevIsAsciiLetter = currentKind == 1 && current.Length > 0;
                bool nextIsAsciiLetter = i + 1 < decomposed.Length && IsAsciiLetter(decomposed[i + 1]);
                if (prevIsAsciiLetter && nextIsAsciiLetter)
                {
                    continue;
                }

                FlushCurrent();
                continue;
            }

            // Detect subtitle boundary (':' or spaced dash " - " / " – " / " — ").
            if (primarySegmentTokenLimit < 0
                && (ch == ':'
                    || (ch is '-' or '–' or '—'
                        && i > 0 && char.IsWhiteSpace(decomposed[i - 1])
                        && i + 1 < decomposed.Length && char.IsWhiteSpace(decomposed[i + 1]))))
            {
                FlushCurrent();
                if (casedTokens.Count > 0)
                {
                    primarySegmentTokenLimit = casedTokens.Count;
                }

                continue;
            }

            // Fold non-decomposing Latin ligatures/letters.
            string? mappedLatin = ch switch
            {
                'ß' => "ss",
                'æ' or 'Æ' => "ae",
                'œ' or 'Œ' => "oe",
                'ø' or 'Ø' => "o",
                'đ' or 'Đ' => "d",
                'ł' or 'Ł' => "l",
                _ => null,
            };

            if (mappedLatin is not null)
            {
                if (currentKind != 1)
                {
                    FlushCurrent();
                    currentKind = 1;
                }

                current.Append(mappedLatin);
                continue;
            }

            if (IsAsciiLetter(ch))
            {
                if (currentKind != 1)
                {
                    FlushCurrent();
                    currentKind = 1;
                }

                current.Append(ch);
            }
            else if (ch is >= '0' and <= '9')
            {
                if (currentKind != 2)
                {
                    FlushCurrent();
                    currentKind = 2;
                }

                current.Append(ch);
            }
            else if (IsCjkIdeograph(ch))
            {
                if (currentKind != 3)
                {
                    FlushCurrent();
                    currentKind = 3;
                }

                current.Append(ch);
            }
            else
            {
                FlushCurrent();
            }
        }

        FlushCurrent();

        // Build raw tokens (lowercased), CamelCase-expanded tokens, and numeral-normalized tokens.
        var rawTokens = new List<string>(casedTokens.Count);
        var rawPrimarySegmentTokens = new List<string>(casedTokens.Count);
        var camelTokens = new List<string>(casedTokens.Count + 2);
        var numeralTokens = new List<string>(casedTokens.Count + 2);
        var primarySegmentTokens = new List<string>(casedTokens.Count);

        int effectivePrimaryLimit = primarySegmentTokenLimit > 0 ? primarySegmentTokenLimit : casedTokens.Count;
        int startIndex = 0;
        if (stripLeadingThe
            && casedTokens.Count >= 2
            && string.Equals(casedTokens[0], "the", StringComparison.OrdinalIgnoreCase))
        {
            startIndex = 1;
        }

        for (int i = startIndex; i < casedTokens.Count; i++)
        {
            string originalTok = casedTokens[i];
            string lowerTok = originalTok.ToLowerInvariant();
            rawTokens.Add(lowerTok);
            if (i < effectivePrimaryLimit)
            {
                rawPrimarySegmentTokens.Add(lowerTok);
            }

            // Expand CamelCase tokens for acronym generation (e.g., "BioShock" -> ["bio", "shock"]).
            AppendCamelCaseSplit(originalTok, camelTokens);

            int logicalIndex = (i - startIndex) + initialTokenIndex;
            string? prevRaw = rawTokens.Count >= 2 ? rawTokens[^2] : initialPrevRawToken;
            int numStartBefore = numeralTokens.Count;

            AppendNumeralNormalizedToken(originalTok, lowerTok, logicalIndex, prevRaw, numeralTokens);

            if (i < effectivePrimaryLimit)
            {
                for (int k = numStartBefore; k < numeralTokens.Count; k++)
                {
                    primarySegmentTokens.Add(numeralTokens[k]);
                }
            }
        }

        var sequelNumerals = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tok in numeralTokens)
        {
            if (IsAllDigits(tok) && int.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out int num) && num is >= 1 and <= 20)
            {
                sequelNumerals.Add(tok);
            }
        }

        string rawNorm = string.Join(' ', rawTokens);
        string rawCompact = string.Concat(rawTokens);
        string numNorm = string.Join(' ', numeralTokens);
        string numCompact = string.Concat(numeralTokens);

        return new TokenizedText
        {
            RawTokens = [.. rawTokens],
            RawPrimarySegmentTokens = [.. rawPrimarySegmentTokens],
            NumeralTokens = [.. numeralTokens],
            PrimarySegmentTokens = [.. primarySegmentTokens],
            CamelSplitTokens = [.. camelTokens],
            RawNormalized = rawNorm,
            RawCompact = rawCompact,
            NumeralNormalized = numNorm,
            NumeralCompact = numCompact,
            SequelNumerals = sequelNumerals,
        };
    }

    private static void AppendNumeralNormalizedToken(
        string originalTok,
        string lowerTok,
        int tokenIndex,
        string? prevLowerToken,
        List<string> sink)
    {
        if (lowerTok.Length == 0)
        {
            return;
        }

        // 1. Standalone Roman numeral token (1..20).
        if (RomanToArabicMap.TryGetValue(lowerTok, out string? arabicFromRoman))
        {
            if (lowerTok.Length >= 2)
            {
                sink.Add(arabicFromRoman);
                return;
            }

            // Single-letter Roman numerals ('i', 'v', 'x'): ONLY normalize when NOT the first token,
            // and for 'i' avoid pronoun contexts ("and i", "that i", etc.).
            if (tokenIndex > 0 && (lowerTok != "i" || prevLowerToken is null || !PronounTriggerWordsBeforeI.Contains(prevLowerToken)))
            {
                sink.Add(arabicFromRoman);
                return;
            }

            sink.Add(lowerTok);
            return;
        }

        // 2. Trailing attached Roman numeral inside a Latin token (e.g., "bdzmIII", "gtaV", "ffVII", "GTAIII", "FFXVI").
        if (IsAsciiLetter(originalTok[0]) && originalTok.Length >= 3)
        {
            if (TrySplitTrailingRomanFromLatin(originalTok, lowerTok, out string prefix, out string trailingArabic))
            {
                sink.Add(prefix);
                sink.Add(trailingArabic);
                return;
            }
        }

        // 3. Chinese sequel numerals (standalone non-leading or trailing inside a CJK token).
        if (IsCjkIdeograph(lowerTok[0]))
        {
            foreach (var (suffix, arabic) in TrailingChineseNumerals)
            {
                if (lowerTok.Length == suffix.Length)
                {
                    if (tokenIndex > 0 && string.Equals(lowerTok, suffix, StringComparison.Ordinal))
                    {
                        sink.Add(arabic);
                        return;
                    }
                }
                else if (lowerTok.Length > suffix.Length && lowerTok.EndsWith(suffix, StringComparison.Ordinal))
                {
                    string prefix = lowerTok[..^suffix.Length];
                    sink.Add(prefix);
                    sink.Add(arabic);
                    return;
                }
            }
        }

        sink.Add(lowerTok);
    }

    private static bool TrySplitTrailingRomanFromLatin(
        string originalTok,
        string lowerTok,
        out string prefix,
        out string arabic)
    {
        // Rule A: Mixed-case transition from lowercase to ALL-UPPERCASE Roman suffix (e.g., "bdzmIII", "gtaV", "dsIII", "ffVII").
        int upperStart = originalTok.Length;
        while (upperStart > 0 && char.IsAsciiLetterUpper(originalTok[upperStart - 1]))
        {
            upperStart--;
        }

        if (upperStart >= 2 && upperStart < originalTok.Length && char.IsAsciiLetterLower(originalTok[upperStart - 1]))
        {
            string suffixLower = lowerTok[upperStart..];
            if (RomanToArabicMap.TryGetValue(suffixLower, out string? mapped))
            {
                prefix = lowerTok[..upperStart];
                arabic = mapped;
                return true;
            }
        }

        // Rule B: Unmistakable multi-char Roman suffix even in uniform case (e.g., "bdzmiii", "GTAIII", "FFVII", "FFXVI").
        foreach (var (suffix, mapped) in UnmistakableTrailingRomans)
        {
            if (lowerTok.Length >= suffix.Length + 2 && lowerTok.EndsWith(suffix, StringComparison.Ordinal))
            {
                prefix = lowerTok[..^suffix.Length];
                arabic = mapped;
                return true;
            }
        }

        prefix = string.Empty;
        arabic = string.Empty;
        return false;
    }

    private static void AppendCamelCaseSplit(string originalTok, List<string> sink)
    {
        if (originalTok.Length == 0 || !IsAsciiLetter(originalTok[0]))
        {
            sink.Add(originalTok.ToLowerInvariant());
            return;
        }

        int start = 0;
        for (int i = 1; i < originalTok.Length; i++)
        {
            bool split = char.IsAsciiLetterUpper(originalTok[i]) && char.IsAsciiLetterLower(originalTok[i - 1]);
            if (split)
            {
                sink.Add(originalTok[start..i].ToLowerInvariant());
                start = i;
            }
        }

        sink.Add(originalTok[start..].ToLowerInvariant());
    }

    private static (HashSet<string> Primary, HashSet<string> Secondary, HashSet<string> ExactOnly) BuildAcronyms(TokenizedText tokenized)
    {
        var primary = new HashSet<string>(StringComparer.Ordinal);
        var secondary = new HashSet<string>(StringComparer.Ordinal);
        var exactOnly = new HashSet<string>(StringComparer.Ordinal);

        void AddIfValid(HashSet<string> target, string candidate, int minLen)
        {
            if (candidate.Length >= minLen && candidate.Length <= 16)
            {
                target.Add(candidate);
            }
        }

        string fullNumAcronym = BuildAcronymString(tokenized.NumeralTokens, skipStopWords: false);
        AddIfValid(primary, fullNumAcronym, 2);

        // Leading alphabetic head before the first digit (e.g., "bg" from "bg3", "ff" from "ff7r", "gta" from "gta5").
        string alphaHead = ExtractLeadingAlphaHeadBeforeDigit(tokenized.NumeralTokens);
        AddIfValid(primary, alphaHead, 2);

        // Primary segment before ':' or " - " (e.g., "gta" for "Grand Theft Auto: San Andreas", "er" for "Elden Ring: ...").
        if (tokenized.PrimarySegmentTokens.Length > 0 && tokenized.PrimarySegmentTokens.Length < tokenized.NumeralTokens.Length)
        {
            AddIfValid(primary, BuildAcronymString(tokenized.PrimarySegmentTokens, skipStopWords: false), 2);
            AddIfValid(secondary, BuildAcronymString(tokenized.PrimarySegmentTokens, skipStopWords: true), 3);
        }

        // Leading "the" stripped variant (e.g., "The Witcher 3: Wild Hunt" -> "w3wh", "w3").
        if (tokenized.NumeralTokens.Length >= 3 && string.Equals(tokenized.NumeralTokens[0], "the", StringComparison.Ordinal))
        {
            string[] withoutThe = tokenized.NumeralTokens[1..];
            AddIfValid(primary, BuildAcronymString(withoutThe, skipStopWords: false), 2);
            AddIfValid(secondary, BuildAcronymString(withoutThe, skipStopWords: true), 3);

            if (tokenized.PrimarySegmentTokens.Length >= 3 && string.Equals(tokenized.PrimarySegmentTokens[0], "the", StringComparison.Ordinal))
            {
                AddIfValid(primary, BuildAcronymString(tokenized.PrimarySegmentTokens[1..], skipStopWords: false), 2);
            }
        }

        // Content acronym skipping stop words ("the", "of", "and", ...), e.g., "Legend of Zelda" -> "lz" skipped, "Lord of the Rings" -> "lotr" in primary.
        AddIfValid(secondary, BuildAcronymString(tokenized.NumeralTokens, skipStopWords: true), 3);

        // Raw-Roman acronyms preserving full Roman sequel tokens (e.g., "ffvii", "ffxvi", "gtaiv", "gtaiii",
        // "gtav", "dsiii", "mgsv", "dmcv", "ffx") stored as exact-only so "ffv"/"ffx"/"gtai"/"dsi" never
        // truncate or prefix-match across different Roman sequels.
        string rawRomanAcronym = BuildAcronymString(tokenized.RawTokens, skipStopWords: false, preserveRomanNumerals: true);
        if (!string.Equals(rawRomanAcronym, fullNumAcronym, StringComparison.Ordinal))
        {
            AddIfValid(exactOnly, rawRomanAcronym, 3);
        }

        if (tokenized.RawPrimarySegmentTokens.Length > 0 && tokenized.RawPrimarySegmentTokens.Length < tokenized.RawTokens.Length)
        {
            string rawPrimaryRoman = BuildAcronymString(tokenized.RawPrimarySegmentTokens, skipStopWords: false, preserveRomanNumerals: true);
            if (!primary.Contains(rawPrimaryRoman))
            {
                AddIfValid(exactOnly, rawPrimaryRoman, 3);
            }
        }

        if (tokenized.RawTokens.Length >= 3 && string.Equals(tokenized.RawTokens[0], "the", StringComparison.Ordinal))
        {
            string rawWithoutTheRoman = BuildAcronymString(tokenized.RawTokens[1..], skipStopWords: false, preserveRomanNumerals: true);
            if (!primary.Contains(rawWithoutTheRoman))
            {
                AddIfValid(exactOnly, rawWithoutTheRoman, 3);
            }

            if (tokenized.RawPrimarySegmentTokens.Length >= 3 && string.Equals(tokenized.RawPrimarySegmentTokens[0], "the", StringComparison.Ordinal))
            {
                string rawPrimaryWithoutTheRoman = BuildAcronymString(tokenized.RawPrimarySegmentTokens[1..], skipStopWords: false, preserveRomanNumerals: true);
                if (!primary.Contains(rawPrimaryWithoutTheRoman))
                {
                    AddIfValid(exactOnly, rawPrimaryWithoutTheRoman, 3);
                }
            }
        }

        // CamelCase-expanded acronym (e.g., "BioShock Infinite" -> "bsi", "RimWorld" -> "rw").
        if (tokenized.CamelSplitTokens.Length > tokenized.RawTokens.Length)
        {
            var camelNumTokens = new List<string>(tokenized.CamelSplitTokens.Length);
            for (int i = 0; i < tokenized.CamelSplitTokens.Length; i++)
            {
                string tok = tokenized.CamelSplitTokens[i];
                string? prev = i > 0 ? tokenized.CamelSplitTokens[i - 1] : null;
                AppendNumeralNormalizedToken(tok, tok, i, prev, camelNumTokens);
            }

            AddIfValid(primary, BuildAcronymString(camelNumTokens, skipStopWords: false), 2);
        }

        // Common English compound-word split acronym (e.g., "Cyberpunk 2077" -> "cp2077", "Battlefield 4" -> "bf4").
        List<string>? compoundExpanded = TryExpandCommonCompounds(tokenized.NumeralTokens);
        if (compoundExpanded is not null)
        {
            AddIfValid(secondary, BuildAcronymString(compoundExpanded, skipStopWords: false), 3);
        }

        return (primary, secondary, exactOnly);
    }

    private static string BuildAcronymString(IReadOnlyList<string> tokens, bool skipStopWords, bool preserveRomanNumerals = false)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(tokens.Count + 4);
        int letterWords = 0;
        bool hasNumeralToken = false;

        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token.Length == 0)
            {
                continue;
            }

            if (IsAllDigits(token))
            {
                sb.Append(token);
                hasNumeralToken = true;
            }
            else if (preserveRomanNumerals && IsRomanSequelToken(token, i, i > 0 ? tokens[i - 1] : null))
            {
                sb.Append(token);
                hasNumeralToken = true;
            }
            else if (IsAsciiLetter(token[0]))
            {
                if (skipStopWords && AcronymStopWords.Contains(token))
                {
                    continue;
                }

                sb.Append(token[0]);
                letterWords++;
            }
        }

        // Require at least 2 letter words, or 1 letter word plus a numeral token (e.g., "p3", "cp2077").
        if (letterWords == 0 || (letterWords == 1 && !hasNumeralToken))
        {
            return string.Empty;
        }

        return sb.ToString();
    }

    private static bool IsRomanSequelToken(string lowerTok, int tokenIndex, string? prevLowerToken)
    {
        if (!RomanToArabicMap.ContainsKey(lowerTok))
        {
            return false;
        }

        if (lowerTok.Length >= 2)
        {
            return true;
        }

        return tokenIndex > 0
            && (lowerTok != "i" || prevLowerToken is null || !PronounTriggerWordsBeforeI.Contains(prevLowerToken));
    }

    private static string ExtractLeadingAlphaHeadBeforeDigit(IReadOnlyList<string> tokens)
    {
        var sb = new StringBuilder(8);
        bool sawDigitAfterAlpha = false;

        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (IsAllDigits(token))
            {
                if (sb.Length >= 2)
                {
                    sawDigitAfterAlpha = true;
                }

                break;
            }

            if (IsAsciiLetter(token[0]))
            {
                sb.Append(token[0]);
            }
            else
            {
                break;
            }
        }

        return sawDigitAfterAlpha ? sb.ToString() : string.Empty;
    }

    private static List<string>? TryExpandCommonCompounds(string[] tokens)
    {
        List<string>? expanded = null;

        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (tok.Length >= 6 && IsAsciiLetter(tok[0]))
            {
                string? matchedPrefix = null;
                foreach (string p in CommonEnglishCompoundPrefixes)
                {
                    if (tok.Length >= p.Length + 3 && tok.StartsWith(p, StringComparison.Ordinal))
                    {
                        matchedPrefix = p;
                        break;
                    }
                }

                if (matchedPrefix is not null)
                {
                    if (expanded is null)
                    {
                        expanded = new List<string>(tokens.Length + 2);
                        for (int k = 0; k < i; k++)
                        {
                            expanded.Add(tokens[k]);
                        }
                    }

                    expanded.Add(matchedPrefix);
                    expanded.Add(tok[matchedPrefix.Length..]);
                    continue;
                }
            }

            expanded?.Add(tok);
        }

        return expanded;
    }

    private static SearchUnit[] BuildUnits(string[] tokens, out bool hasCjk)
    {
        hasCjk = false;
        if (tokens.Length == 0)
        {
            return [];
        }

        var units = new List<SearchUnit>(tokens.Length * 2);
        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (IsCjkIdeograph(token[0]))
            {
                bool startsNewToken = true;
                foreach (char ch in token)
                {
                    IReadOnlyList<string> readings = GetPinyinReadings(ch);
                    if (readings.Count > 0)
                    {
                        hasCjk = true;
                        string[] readingArray = readings as string[] ?? [.. readings];
                        units.Add(new SearchUnit(
                            IsCjk: true,
                            IsDigit: false,
                            StartsNewToken: startsNewToken,
                            Text: ch.ToString(),
                            Readings: readingArray,
                            FuzzyReadings: GetFuzzyReadingsForAll(readingArray)));
                        startsNewToken = false;
                    }
                }
            }
            else if (IsAllDigits(token))
            {
                units.Add(new SearchUnit(false, true, true, token, [], []));
            }
            else
            {
                units.Add(new SearchUnit(false, false, true, token, [], []));
            }
        }

        return [.. units];
    }

    private static string[] GetFuzzyReadingsForAll(string[] readings)
    {
        if (readings.Length == 1)
        {
            return GetFuzzySyllables(readings[0]);
        }

        var merged = new HashSet<string>(StringComparer.Ordinal);
        foreach (string reading in readings)
        {
            foreach (string fuzzy in GetFuzzySyllables(reading))
            {
                merged.Add(fuzzy);
            }
        }

        return [.. merged];
    }

    private static string[] GetFuzzySyllables(string syllable) =>
        FuzzySyllableCache.GetOrAdd(syllable, static s => ComputeFuzzySyllables(s));

    private static string[] ComputeFuzzySyllables(string syllable)
    {
        if (string.IsNullOrEmpty(syllable))
        {
            return [];
        }

        SplitInitialAndFinal(syllable, out string initial, out string final);

        string[] fuzzyInitials = initial switch
        {
            "z" => ["z", "zh"],
            "zh" => ["zh", "z"],
            "c" => ["c", "ch"],
            "ch" => ["ch", "c"],
            "s" => ["s", "sh"],
            "sh" => ["sh", "s"],
            "n" => ["n", "l"],
            "r" => ["r", "l"],
            "l" => ["l", "n", "r"],
            "f" => ["f", "h"],
            "h" => ["h", "f"],
            _ => [initial],
        };

        List<string> fuzzyFinals = [final];
        if (final.EndsWith("ang", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final[..^1]); // ang -> an (covers an/ang, ian/iang, uan/uang)
        }
        else if (final.EndsWith("an", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final + "g");
        }
        else if (final.EndsWith("eng", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final[..^1]); // eng -> en
        }
        else if (final.EndsWith("en", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final + "g");
        }
        else if (final.EndsWith("ing", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final[..^1]); // ing -> in
        }
        else if (final.EndsWith("in", StringComparison.Ordinal))
        {
            fuzzyFinals.Add(final + "g");
        }

        if (final is "v" or "ve")
        {
            fuzzyFinals.Add(final == "v" ? "u" : "ue");
        }

        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (string fi in fuzzyInitials)
        {
            foreach (string ff in fuzzyFinals)
            {
                variants.Add(fi + ff);
            }
        }

        return [.. variants];
    }

    private static void SplitInitialAndFinal(string syllable, out string initial, out string final)
    {
        if (syllable.Length >= 2 && syllable[1] == 'h' && syllable[0] is 'z' or 'c' or 's')
        {
            initial = syllable[..2];
            final = syllable[2..];
            return;
        }

        if (syllable.Length >= 1 && syllable[0] is 'b' or 'p' or 'm' or 'f' or 'd' or 't' or 'n' or 'l' or 'g' or 'k' or 'h' or 'j' or 'q' or 'x' or 'r' or 'z' or 'c' or 's' or 'y' or 'w')
        {
            initial = syllable[..1];
            final = syllable[1..];
            return;
        }

        initial = string.Empty;
        final = syllable;
    }

    private static bool HasSequelNumeralMismatch(HashSet<string> queryNumerals, HashSet<string> candidateNumerals)
    {
        if (queryNumerals.Count == 0 || candidateNumerals.Count == 0)
        {
            return false;
        }

        foreach (string num in queryNumerals)
        {
            if (candidateNumerals.Contains(num))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsAtWordBoundary(string haystack, string needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            if (idx == 0 || haystack[idx - 1] == ' ')
            {
                return true;
            }

            idx++;
        }

        return false;
    }

    private static TrainerQueryMatchResult PickBetter(TrainerQueryMatchResult current, TrainerQueryMatchResult incoming)
    {
        if (!incoming.IsMatch)
        {
            return current;
        }

        if (!current.IsMatch)
        {
            return incoming;
        }

        return incoming.Score > current.Score ? incoming : current;
    }

    private static double ComputeJaroWinkler(string s1, string s2)
    {
        if (s1.Length == 0 && s2.Length == 0)
        {
            return 1.0;
        }

        if (s1.Length == 0 || s2.Length == 0)
        {
            return 0.0;
        }

        if (string.Equals(s1, s2, StringComparison.Ordinal))
        {
            return 1.0;
        }

        int matchDist = Math.Max((Math.Max(s1.Length, s2.Length) / 2) - 1, 0);
        bool[] m1 = new bool[s1.Length];
        bool[] m2 = new bool[s2.Length];

        int matches = 0;
        for (int i = 0; i < s1.Length; i++)
        {
            int start = Math.Max(0, i - matchDist);
            int end = Math.Min(i + matchDist + 1, s2.Length);
            for (int j = start; j < end; j++)
            {
                if (!m2[j] && s1[i] == s2[j])
                {
                    m1[i] = true;
                    m2[j] = true;
                    matches++;
                    break;
                }
            }
        }

        if (matches == 0)
        {
            return 0.0;
        }

        double transpositions = 0;
        int k = 0;
        for (int i = 0; i < s1.Length; i++)
        {
            if (!m1[i])
            {
                continue;
            }

            while (!m2[k])
            {
                k++;
            }

            if (s1[i] != s2[k])
            {
                transpositions++;
            }

            k++;
        }

        double m = matches;
        double jaro = ((m / s1.Length) + (m / s2.Length) + ((m - (transpositions / 2.0)) / m)) / 3.0;
        int prefix = 0;
        int maxPrefix = Math.Min(4, Math.Min(s1.Length, s2.Length));
        while (prefix < maxPrefix && s1[prefix] == s2[prefix])
        {
            prefix++;
        }

        return jaro + (prefix * 0.1 * (1.0 - jaro));
    }

    private static Encoding CreateGb2312Encoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
    }

    private static string[][] BuildSingleReadingArrays()
    {
        var arrays = new string[Gb2312Level1Boundaries.Length][];
        for (int i = 0; i < Gb2312Level1Boundaries.Length; i++)
        {
            arrays[i] = [Gb2312Level1Boundaries[i].Pinyin];
        }

        return arrays;
    }

    private static bool IsAsciiLetter(char ch) => char.IsAsciiLetter(ch);

    private static bool IsAllDigits(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllAscii(string text)
    {
        foreach (char ch in text)
        {
            if (ch > 127)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCjkIdeograph(char ch) =>
        (ch is >= '\u4E00' and <= '\u9FFF')
        || (ch is >= '\u3400' and <= '\u4DBF')
        || (ch is >= '\uF900' and <= '\uFAFF')
        || ch == '\u3007';
}
