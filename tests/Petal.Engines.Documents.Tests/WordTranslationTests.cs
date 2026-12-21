using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Petal.Engines.Documents.Translate;

namespace Petal.Engines.Documents.Tests;

/// <summary>Translating a Word document in place, with a stand-in translator.</summary>
public sealed class WordTranslationTests
{
    private static Task<IReadOnlyList<string>> Upper(IReadOnlyList<string> texts, IProgress<double>? progress, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(texts.Select(t => t.ToUpperInvariant()).ToList());

    [Theory]
    [InlineData("smart tag")]
    [InlineData("right to left")]
    [InlineData("override")]
    public async Task Words_in_a_smart_tag_or_a_direction_stretch_are_part_of_their_sentence(string kind)
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("word-translate-" + kind.Replace(' ', '-')), "in.docx");
        using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            const string Paris = "<w:r><w:t>Paris</w:t></w:r>";
            var wrapped = kind switch
            {
                "smart tag" => $"<w:smartTag w:uri=\"urn:schemas-microsoft-com:office:smarttags\" w:element=\"City\"><w:smartTagPr/>{Paris}</w:smartTag>",
                "right to left" => $"<w:dir w:val=\"ltr\">{Paris}</w:dir>",
                _ => $"<w:bdo w:val=\"ltr\">{Paris}</w:bdo>",
            };
            main.Document = new Document("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p>"
                + "<w:r><w:t xml:space=\"preserve\">The office in </w:t></w:r>" + wrapped + "<w:r><w:t xml:space=\"preserve\"> opened today.</w:t></w:r>"
                + "</w:p></w:body></w:document>");
        }
        await WordTranslation.RunAsync(path, "en", "fr", Upper, null, CancellationToken.None);
        using var result = WordprocessingDocument.Open(path, false);
        Assert.Equal("THE OFFICE IN PARIS OPENED TODAY.", result.MainDocumentPart!.Document.Body!.InnerText);
    }
}
