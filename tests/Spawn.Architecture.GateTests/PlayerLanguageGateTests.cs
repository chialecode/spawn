using System.IO;
using System.Text;
using System.Xml.Linq;
using Spawn.Modules.Progress.Catalog;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Player-language gate (issue #83, decision D-37): default-visible desktop text uses the words in
/// <c>docs/design-rules/ui-copy-and-glossary.md</c>. Programmer terms may only appear inside elements marked
/// <c>helpers:TechnicalDetail.Only</c> (or tooltips marked <c>helpers:TechnicalDetail.ToolTipOnly</c>).
/// </summary>
public sealed class PlayerLanguageGateTests
{
    // "默认界面不再使用" column of the glossary plus internal code names.
    private static readonly string[] BannedTerms =
    [
        "快照", "安全点", "分支", "分叉", "回滚", "回溯", "载入到游戏", "主线", "实占", "去重", "增量块", "缺失块",
        "余温", "冷却窗口", "守卫", "围栏", "托管", "会话", "沙箱", "热键代理", "探测", "钉扎", "魔数", "哈希",
        "热备", "防撕裂", "血缘", "祖先", "无损还原", "有效游玩", "双通道",
        "SHA-256", "BLAKE3", "Tier", "gbe_fork", "Goldberg", "GSE", "DLL", "RUNE", "SPPK", "CAS ", "FastCDC", "DPAPI",
        "Ludusavi", "TrainerWorker", "OverlayHost", "spawn.db", "KILL_ON_JOB_CLOSE", "TOCTOU",
    ];

    private static readonly string[] VisibleAttributes = ["Text", "Content", "ToolTip", "Header", "Title"];

    [Fact]
    public void HostXaml_DefaultVisibleText_AvoidsGlossaryBannedJargon()
    {
        string hostRoot = Path.Combine(LocateRepositoryRoot(), "src", "Spawn.Host");
        var offenders = new List<string>();
        foreach (string file in Directory.EnumerateFiles(hostRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            XDocument doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            Walk(doc.Root!, insideTechnicalDetail: false, file, offenders);
        }

        Assert.True(
            offenders.Count == 0,
            "Default-visible text uses programmer jargon; reword per docs/design-rules/ui-copy-and-glossary.md "
            + "or mark the element helpers:TechnicalDetail.Only:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void TrainerFirstUseDisclosure_IsPlainLanguage()
    {
        foreach (string term in new[] { "SHA-256", "TrainerWorker", "KILL_ON_JOB_CLOSE", "TOCTOU", "沙箱", "钉扎", "托管" })
        {
            Assert.DoesNotContain(term, TrainerSourceProvenance.FirstUseDisclosureMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(term, TrainerSourceProvenance.SettingsProvenanceDescription, StringComparison.Ordinal);
        }
    }

    private static void Walk(XElement element, bool insideTechnicalDetail, string file, List<string> offenders)
    {
        bool technical = insideTechnicalDetail || HasMarker(element, "TechnicalDetail.Only");
        bool tooltipTechnical = technical || HasMarker(element, "TechnicalDetail.ToolTipOnly");

        foreach (XAttribute attribute in element.Attributes())
        {
            string name = attribute.Name.LocalName;
            if (!VisibleAttributes.Contains(name))
            {
                continue;
            }

            bool allowed = name == "ToolTip" ? tooltipTechnical : technical;
            if (allowed)
            {
                continue;
            }

            if (attribute.Value.StartsWith('{'))
            {
                // Bindings to "*Technical*" view-model text are programmer language by contract.
                if (attribute.Value.Contains("Technical", StringComparison.Ordinal))
                {
                    int bindingLine = ((System.Xml.IXmlLineInfo)element).LineNumber;
                    offenders.Add($"{Path.GetFileName(file)}:{bindingLine} {name}=\"{attribute.Value}\" binds technical text outside TechnicalDetail.Only / ToolTipOnly");
                }

                continue;
            }

            foreach (string term in BannedTerms)
            {
                if (attribute.Value.Contains(term, StringComparison.Ordinal))
                {
                    int line = ((System.Xml.IXmlLineInfo)element).LineNumber;
                    offenders.Add($"{Path.GetFileName(file)}:{line} {name}=\"{attribute.Value}\" contains \"{term.Trim()}\"");
                    break;
                }
            }
        }

        foreach (XElement child in element.Elements())
        {
            Walk(child, technical, file, offenders);
        }
    }

    private static bool HasMarker(XElement element, string localName) =>
        element.Attributes().Any(a => a.Name.LocalName == localName
            && string.Equals(a.Value, "True", StringComparison.OrdinalIgnoreCase));

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Spawn.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Spawn.sln.");
    }
}
