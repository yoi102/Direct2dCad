using MessagePack;

namespace Direct2dCad.IO.FileFormat.Sections;

[MessagePackObject]
public sealed class CadDocumentSection
{
    [Key(0)] public Guid Id { get; set; }
    [Key(1)] public string Name { get; set; } = "Untitled";

    /// <summary>
    /// Who chose <see cref="Name"/>. Appended without a new section version: the formatters of earlier releases skip
    /// array elements past the keys they know, so they still open the file as before. Files written before this key
    /// read as <see cref="CadDocumentNameSource.Unknown"/>.
    /// </summary>
    [Key(2)] public CadDocumentNameSource NameSource { get; set; }
}
