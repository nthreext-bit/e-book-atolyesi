using System.Xml.Linq;
using KitaplikEditoru.Core;
using Xunit;

namespace EpubStudio.Tests;

public sealed class BookRepairServiceTests
{
    [Fact]
    public async Task TextChangingRepairsAreUnselectedAndXhtmlRepairCanBeUndone()
    {
        var fixture = CreateFixture(
            "<html><head><title>Test</title></head><body><h1>Chapter</h1><p>func-\ntion</p><p>continues here</body></html>",
            hasToc: true);
        using var book = fixture.Book;
        var service = new BookRepairService(new EpubPackageService());

        try
        {
            var plan = await service.BuildPlanAsync(book, []);
            var repair = Assert.Single(plan.Proposals, proposal =>
                proposal.Description.Contains("XHTML", StringComparison.OrdinalIgnoreCase));
            var wordJoin = Assert.Single(plan.Proposals, proposal =>
                proposal.Before.Contains("func-", StringComparison.Ordinal) &&
                proposal.After.Contains("function", StringComparison.Ordinal));
            var paragraphJoin = Assert.Single(plan.Proposals, proposal =>
                proposal.Before.Contains("continues here", StringComparison.Ordinal) &&
                proposal.After.Contains("func-\ntion continues here", StringComparison.Ordinal));

            Assert.True(repair.IsSelected);
            Assert.False(wordJoin.IsSelected);
            Assert.False(paragraphJoin.IsSelected);

            var original = await File.ReadAllBytesAsync(fixture.SectionPath);
            await book.EditHistory.ExecuteBatchAsync(book, "join word", [wordJoin.Operation]);
            var wordOnly = await File.ReadAllTextAsync(fixture.SectionPath);
            Assert.Contains("function", wordOnly, StringComparison.Ordinal);
            Assert.Contains("</p><p>continues here", wordOnly, StringComparison.Ordinal);
            Assert.True(await book.EditHistory.UndoAsync(book));

            await book.EditHistory.ExecuteBatchAsync(book, "join paragraphs", [paragraphJoin.Operation]);
            var paragraphOnly = await File.ReadAllTextAsync(fixture.SectionPath);
            Assert.Contains("func-\ntion continues here", paragraphOnly, StringComparison.Ordinal);
            Assert.True(await book.EditHistory.UndoAsync(book));
            Assert.Equal(original, await File.ReadAllBytesAsync(fixture.SectionPath));

            await book.EditHistory.ExecuteBatchAsync(
                book,
                "repair",
                [repair.Operation, wordJoin.Operation, paragraphJoin.Operation]);
            var repaired = XDocument.Load(fixture.SectionPath);
            Assert.Contains("function continues here", repaired.Root?.Value, StringComparison.Ordinal);
            Assert.True(await book.EditHistory.UndoAsync(book));
            Assert.Equal(original, await File.ReadAllBytesAsync(fixture.SectionPath));
            Assert.True(await book.EditHistory.RedoAsync(book));
            Assert.Contains("function continues here", XDocument.Load(fixture.SectionPath).Root?.Value, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task PlanOffersManifestAndTocRepairsWithConcretePreviews()
    {
        var fixture = CreateFixture(
            "<html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>Test</title></head><body><h1>Chapter One</h1><p>Text</p></body></html>",
            hasToc: false,
            addUnlistedImage: true);
        using var book = fixture.Book;
        var service = new BookRepairService(new EpubPackageService());

        try
        {
            var plan = await service.BuildPlanAsync(book, []);

            var manifestChange = Assert.Single(plan.Proposals, proposal =>
                proposal.Description.Contains("extra.png", StringComparison.Ordinal));
            var tocChange = Assert.Single(plan.Proposals, proposal =>
                proposal.After.Contains("<nav", StringComparison.Ordinal));
            Assert.True(manifestChange.IsSelected);
            Assert.Contains("extra.png", manifestChange.File, StringComparison.Ordinal);
            Assert.Contains("extra.png", manifestChange.After, StringComparison.Ordinal);
            Assert.Contains("Chapter One", tocChange.After, StringComparison.Ordinal);
            Assert.Contains("href=", tocChange.After, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    private static RepairFixture CreateFixture(string sectionContents, bool hasToc, bool addUnlistedImage = false)
    {
        var root = Path.Combine(Path.GetTempPath(), $"repair-test-{Guid.NewGuid():N}");
        var textDirectory = Path.Combine(root, "OEBPS", "Text");
        Directory.CreateDirectory(textDirectory);
        var sectionPath = Path.Combine(textDirectory, "chapter.xhtml");
        var navPath = Path.Combine(root, "OEBPS", "nav.xhtml");
        var packagePath = Path.Combine(root, "OEBPS", "content.opf");
        File.WriteAllText(sectionPath, sectionContents);
        File.WriteAllText(navPath, hasToc
            ? "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body><nav xmlns:epub=\"http://www.idpf.org/2007/ops\" epub:type=\"toc\"><ol><li><a href=\"Text/chapter.xhtml\">Old</a></li></ol></nav></body></html>"
            : "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body><nav xmlns:epub=\"http://www.idpf.org/2007/ops\" epub:type=\"toc\"><ol></ol></nav></body></html>");

        var manifestItems = """
            <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
            <item id="chapter" href="Text/chapter.xhtml" media-type="application/xhtml+xml"/>
            """;
        if (addUnlistedImage)
        {
            var imagePath = Path.Combine(root, "OEBPS", "Images", "extra.png");
            Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
            File.WriteAllBytes(imagePath, [1, 2, 3]);
        }
        File.WriteAllText(packagePath,
            $"""<package xmlns="http://www.idpf.org/2007/opf" version="3.0"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>Test</dc:title><dc:identifier>urn:test</dc:identifier><dc:language>en</dc:language></metadata><manifest>{manifestItems}</manifest><spine><itemref idref="chapter"/></spine></package>""");

        var book = new EpubBook
        {
            PackageFile = string.Empty,
            WorkingDirectory = root,
            PackageRelativePath = "OEBPS/content.opf",
            Title = "Test",
            Metadata = new EpubMetadata { Title = "Test", Identifier = "urn:test", Language = "en" }
        };
        book.Resources.Add(new EpubResource("nav", "nav.xhtml", "application/xhtml+xml", navPath, IsNavigation: true));
        book.Resources.Add(new EpubResource("chapter", "Text/chapter.xhtml", "application/xhtml+xml", sectionPath));
        book.Sections.Add(new EpubSection
        {
            Id = "chapter",
            RelativePath = "OEBPS/Text/chapter.xhtml",
            FilePath = sectionPath,
            Title = "Chapter One"
        });
        return new RepairFixture(root, sectionPath, book);
    }

    private sealed record RepairFixture(string Root, string SectionPath, EpubBook Book);
}
