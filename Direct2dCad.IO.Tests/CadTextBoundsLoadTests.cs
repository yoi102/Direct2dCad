using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Tests;

public sealed class CadTextBoundsLoadTests
{
    [Fact]
    public void TextInAStyleWithWidthOrObliqueIsMeasuredAgainOnLoad()
    {
        // Earlier versions saved TrueType text bounds without the style's width factor and oblique angle, which
        // drawing now applies and clips to; such text is measured again instead of trusting the saved bounds.
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.d2cad");
        try
        {
            var document = CadDocument.Create("Text bounds");
            var plainStyle = document.CreateTextStyle("plain", "Arial", 5);
            var wideStyle = document.CreateTextStyle("wide", "Arial", 5, widthFactor: 1.5);
            var slantedStyle = document.CreateTextStyle("slanted", "Arial", 5, obliqueAngle: 0.3);
            var bounds = CadRectD.FromLTRB(0, -1, 25, 6);
            CadText Text(Db.StyleId? style)
            {
                var text = document.AddText("ABC", new CadPointD(0, 0), 5, textStyleId: style);
                text.SetLocalBounds(bounds);
                return text;
            }
            var unstyled = Text(null);
            var plain = Text(plainStyle);
            var wide = Text(wideStyle);
            var slanted = Text(slantedStyle);

            var storage = new CadDocumentStorage();
            storage.Save(document, path);
            var loaded = storage.Load(path);

            foreach (var kept in new[] { unstyled, plain })
            {
                var text = Assert.IsType<CadText>(loaded.GetEntity(kept.Id));
                Assert.False(text.RequiresBoundsMeasurement);
                Assert.Equal(bounds, text.LocalBounds);
            }
            foreach (var measured in new[] { wide, slanted })
                Assert.True(Assert.IsType<CadText>(loaded.GetEntity(measured.Id)).RequiresBoundsMeasurement);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
