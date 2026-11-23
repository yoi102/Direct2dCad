using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Avalonia OLE editing must fall back through OPEN, PRIMARY and SHOW like the WPF host
/// (DrawableOleObject.OpenEditor), and fail visibly when the object supports none of them.
/// </summary>
public sealed class OleVerbFallbackReviewTests
{
    private const int InvalidVerb = 0x00040180; // OLEOBJ_S_INVALIDVERB: a success code that opens nothing
    private const int NotImplemented = unchecked((int)0x80004001);

    [Fact]
    public void OpenVerbIsUsedWhenSupported()
    {
        var tried = new List<int>();
        Assert.Equal(OleSession.OleIverbOpen, OleSession.InvokeEditVerb(verb => { tried.Add(verb); return 0; }));
        Assert.Equal([OleSession.OleIverbOpen], tried);
    }

    [Fact]
    public void UnsupportedVerbsFallBackToPrimaryThenShow()
    {
        var tried = new List<int>();
        Assert.Equal(OleSession.OleIverbShow, OleSession.InvokeEditVerb(verb =>
        {
            tried.Add(verb);
            return verb == OleSession.OleIverbOpen ? InvalidVerb : verb == OleSession.OleIverbPrimary ? NotImplemented : 0;
        }));
        Assert.Equal([OleSession.OleIverbOpen, OleSession.OleIverbPrimary, OleSession.OleIverbShow], tried);
    }

    [Fact]
    public void ObjectSupportingNoVerbReportsAFailure()
    {
        var error = Assert.Throws<InvalidOperationException>(() => OleSession.InvokeEditVerb(_ => InvalidVerb));
        Assert.Contains("could not be opened", error.Message);
    }
}
