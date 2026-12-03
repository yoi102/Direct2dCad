using System.Globalization;
using Direct2dCad.IO.Dxf;
using Direct2dCad.ViewModels.Localization;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The DXF import report's gradient approximation and MTEXT height lines are shown in the UI language, not as the
/// storage's English keys (the TEXT height line already was).
/// </summary>
public sealed class DxfGradientReportTextTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("ja-JP")]
    public async Task GradientAndMTextImportKeysAreTranslated(string culture)
    {
        // An MTEXT of height 0, and a CURVED gradient, whose bent lines of equal colour the import draws straight.
        const string entities =
            "0\nMTEXT\n8\n0\n10\n0\n20\n0\n30\n0\n40\n0\n1\nflat\n" +
            "0\nHATCH\n8\n0\n100\nAcDbHatch\n10\n0\n20\n0\n30\n0\n210\n0\n220\n0\n230\n1\n2\nSOLID\n70\n1\n71\n0\n91\n1\n92\n2\n72\n0\n73\n1\n93\n4\n" +
            "10\n0\n20\n0\n10\n100\n20\n0\n10\n100\n20\n100\n10\n0\n20\n100\n97\n0\n75\n0\n76\n1\n98\n1\n10\n0\n20\n0\n" +
            "450\n1\n451\n0\n460\n0\n461\n0\n452\n0\n462\n1\n453\n2\n463\n0\n63\n1\n421\n16711680\n463\n1\n63\n5\n421\n255\n470\nCURVED\n";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path,
            "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n" + entities + "0\nENDSEC\n0\nEOF\n");
        IReadOnlyDictionary<string, int> import;
        try { import = (await new CadDxfStorage().ImportAsync(path)).Unsupported; }
        finally { File.Delete(path); }

        string[] keys = ["MTEXT with zero or negative height", "Gradient approximated"];
        Assert.Subset(import.Keys.ToHashSet(), keys.ToHashSet());
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.All(import.Keys, key => Assert.NotEqual(key, CadDxfReportText.Describe(key)));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
