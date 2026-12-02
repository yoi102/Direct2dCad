using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Direct2dCad.IO.Tests;

/// <summary>
/// Reads back what the PDF exporter wrote, checking the structure a reader relies on: every xref offset points at its
/// object, startxref at the xref table, and every stream's /Length (direct or indirect) ends exactly at "endstream".
/// </summary>
internal sealed partial class PdfTestFile
{
    private readonly Dictionary<int, long> _offsets = [];

    public PdfTestFile(byte[] bytes)
    {
        Bytes = bytes;
        Text = Encoding.Latin1.GetString(bytes);
        Validate();
    }

    public byte[] Bytes { get; }
    public string Text { get; }
    public IReadOnlyCollection<int> ObjectIds => _offsets.Keys;

    public string Body(int id)
    {
        var start = (int)_offsets[id];
        var header = $"{id} 0 obj\n";
        Assert.Equal(header, Text.Substring(start, header.Length));
        var bodyStart = start + header.Length;
        var streamAt = Text.IndexOf("\nstream\n", bodyStart, StringComparison.Ordinal);
        var endAt = Text.IndexOf("\nendobj", bodyStart, StringComparison.Ordinal);
        return streamAt >= 0 && streamAt < endAt
            ? Text[bodyStart..streamAt]
            : Text[bodyStart..endAt];
    }

    public byte[] StreamData(int id)
    {
        var body = Body(id);
        var dataStart = (int)_offsets[id] + $"{id} 0 obj\n".Length + body.Length + "\nstream\n".Length;
        var length = ResolveLength(body);
        Assert.Equal("\nendstream", Text.Substring(dataStart + (int)length, "\nendstream".Length));
        var data = Bytes.AsSpan(dataStart, (int)length).ToArray();
        if (!body.Contains("/FlateDecode", StringComparison.Ordinal))
            return data;
        using var zlib = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
        using var result = new MemoryStream();
        zlib.CopyTo(result);
        return result.ToArray();
    }

    /// <summary>The decoded content stream of each page, in page order.</summary>
    public IReadOnlyList<string> PageContents()
    {
        var pages = ObjectIds.Select(id => (Id: id, Body: Body(id)))
            .Where(o => o.Body.Contains("/Type /Page ", StringComparison.Ordinal))
            .OrderBy(o => o.Id)
            .ToList();
        return pages.Select(p =>
        {
            var contents = int.Parse(ContentsRegex().Match(p.Body).Groups[1].Value, CultureInfo.InvariantCulture);
            return Encoding.Latin1.GetString(StreamData(contents));
        }).ToList();
    }

    public IEnumerable<string> PageDictionaries() =>
        ObjectIds.Select(Body).Where(b => b.Contains("/Type /Page ", StringComparison.Ordinal));

    private long ResolveLength(string body)
    {
        var indirect = IndirectLengthRegex().Match(body);
        if (indirect.Success)
            return long.Parse(Body(int.Parse(indirect.Groups[1].Value, CultureInfo.InvariantCulture)).Trim(), CultureInfo.InvariantCulture);
        return long.Parse(DirectLengthRegex().Match(body).Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private void Validate()
    {
        Assert.StartsWith("%PDF-1.", Text);
        Assert.EndsWith("%%EOF\n", Text);
        var startxref = Text.LastIndexOf("startxref\n", StringComparison.Ordinal);
        Assert.True(startxref > 0);
        var xrefOffset = int.Parse(Text[(startxref + "startxref\n".Length)..].Split('\n')[0], CultureInfo.InvariantCulture);
        Assert.Equal("xref\n", Text.Substring(xrefOffset, 5));

        var lines = Text[xrefOffset..].Split('\n');
        var header = lines[1].Split(' ');
        Assert.Equal("0", header[0]);
        var count = int.Parse(header[1], CultureInfo.InvariantCulture);
        Assert.Contains($"/Size {count}", Text[xrefOffset..], StringComparison.Ordinal);
        Assert.Equal("0000000000 65535 f ", lines[2]);
        for (var id = 1; id < count; id++)
        {
            var entry = lines[2 + id];
            Assert.EndsWith(" 00000 n ", entry);
            var offset = long.Parse(entry[..10], CultureInfo.InvariantCulture);
            Assert.Equal($"{id} 0 obj\n", Text.Substring((int)offset, $"{id} 0 obj\n".Length));
            _offsets[id] = offset;
        }

        // Every stream must end where its length says.
        foreach (var id in _offsets.Keys)
        {
            if (Text.AsSpan((int)_offsets[id]).StartsWith($"{id} 0 obj\n<<") && Body(id).Contains("/Length", StringComparison.Ordinal) &&
                Text.IndexOf("\nstream\n", (int)_offsets[id], StringComparison.Ordinal) is var s && s >= 0 &&
                s < Text.IndexOf("\nendobj", (int)_offsets[id], StringComparison.Ordinal))
            {
                StreamData(id);
            }
        }
    }

    [GeneratedRegex(@"/Contents (\d+) 0 R")]
    private static partial Regex ContentsRegex();

    [GeneratedRegex(@"/Length (\d+) 0 R")]
    private static partial Regex IndirectLengthRegex();

    [GeneratedRegex(@"/Length (\d+)")]
    private static partial Regex DirectLengthRegex();
}
