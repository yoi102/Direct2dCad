using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.IO.Dxf;
using Direct2dCad.ViewModels.Localization;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>The DXF line type report lines are shown in the UI language, not as the storage's English keys.</summary>
public sealed class DxfLineTypeReportTextTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("ja-JP")]
    public async Task LineTypeReportKeysAreTranslated(string culture)
    {
        var doc = CadDocument.Create("report");
        var lineType = doc.CreateLineType("Seven|dashes", [4, -1, 1, -1, 1, -1, 2]);
        doc.AddLine(default, new(10, 0)).SetGraphicStyleId(doc.CreateGraphicStyle("Seven", CadColor.White, CadLineWeight.Default, lineType));
        var export = new CadDxfStorage().AnalyzeExport(doc);

        const string tables =
            "0\nSECTION\n2\nTABLES\n0\nTABLE\n2\nLTYPE\n70\n2\n" +
            "0\nLTYPE\n2\nGAS\n70\n0\n72\n65\n73\n2\n49\n1\n74\n0\n49\n-1\n74\n2\n75\n0\n9\nGAS\n" +
            "0\nLTYPE\n2\nBAD\n70\n0\n72\n65\n73\n2\n49\nx\n49\n-1\n0\nENDTAB\n0\nENDSEC\n";
        const string blocks =
            "0\nSECTION\n2\nBLOCKS\n0\nBLOCK\n8\n0\n2\nB\n70\n0\n10\n0\n20\n0\n30\n0\n" +
            "0\nLINE\n8\nA\n6\nBYBLOCK\n10\n0\n20\n0\n30\n0\n11\n1\n21\n0\n31\n0\n0\nENDBLK\n8\n0\n0\nENDSEC\n";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dxf");
        await File.WriteAllTextAsync(path,
            "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1018\n9\n$INSUNITS\n70\n4\n9\n$CELTSCALE\n40\n2\n0\nENDSEC\n" + tables + blocks +
            "0\nSECTION\n2\nENTITIES\n0\nLINE\n8\n0\n6\nGAS\n10\n0\n20\n0\n30\n0\n11\n1\n21\n0\n31\n0\n0\nENDSEC\n0\nEOF\n");
        IReadOnlyDictionary<string, int> import;
        try { import = (await new CadDxfStorage().ImportAsync(path)).Unsupported; }
        finally { File.Delete(path); }

        string[] keys =
        [
            "Line type name changed to a valid DXF name", "Line type shortened to 12 dashes and gaps",
            "Complex line type simplified", "Invalid line type replaced by Continuous", "Line type scale omitted", "ByBlock line type approximated"
        ];
        Assert.Subset(export.Keys.Concat(import.Keys).ToHashSet(), keys.ToHashSet());
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.All(export.Keys.Concat(import.Keys), key => Assert.NotEqual(key, CadDxfReportText.Describe(key)));
            Assert.Equal(keys.Length, keys.Select(CadDxfReportText.Describe).Distinct().Count());
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
