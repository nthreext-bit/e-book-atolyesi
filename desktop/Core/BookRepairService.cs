using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using KitaplikEditoru.Localization;

namespace KitaplikEditoru.Core;

public sealed class BookRepairProposal(
    string description,
    string file,
    string before,
    string after,
    bool isSelected,
    IBookEditOperation operation)
{
    public string Description { get; } = description;
    public string File { get; } = file;
    public string Before { get; } = before;
    public string After { get; } = after;
    public bool IsSelected { get; set; } = isSelected;
    public IBookEditOperation Operation { get; } = operation;
}

public sealed record BookRepairPlan(
    IReadOnlyList<Issue> Findings,
    IReadOnlyList<EpubValidationIssue> ValidationIssues,
    IReadOnlyList<BookRepairProposal> Proposals);

public sealed class BookRepairService
{
    private static readonly XNamespace DcNamespace = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace EpubNamespace = "http://www.idpf.org/2007/ops";
    private static readonly XNamespace XhtmlNamespace = "http://www.w3.org/1999/xhtml";
    private static readonly Regex BareAmpersandPattern = new(
        @"&(?!#(?:\d+|x[\da-fA-F]+);|amp;|lt;|gt;|quot;|apos;)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TagPattern = new(
        @"<(?<close>/)?(?<name>[A-Za-z][\w:.-]*)\b(?<tail>[^<>]*?)>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };

    private readonly EpubPackageService _packageService;

    public BookRepairService(EpubPackageService packageService)
    {
        ArgumentNullException.ThrowIfNull(packageService);
        _packageService = packageService;
    }

    public async Task<BookRepairPlan> BuildPlanAsync(
        EpubBook book,
        IReadOnlyList<EpubValidationIssue> validationIssues,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(validationIssues);

        var runner = new BookCheckRunner([new PackageStructureCheck(), new ContentReferenceCheck()]);
        var findings = await runner.RunAsync(book, cancellationToken: cancellationToken).ConfigureAwait(false);
        var proposals = new List<BookRepairProposal>();
        var packagePath = Path.Combine(book.WorkingDirectory, book.PackageRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(packagePath))
        {
            return new BookRepairPlan(findings, validationIssues, proposals);
        }

        XDocument package;
        try
        {
            package = XDocument.Load(packagePath, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return new BookRepairPlan(findings, validationIssues, proposals);
        }
        var manifest = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "manifest");
        if (manifest is null)
        {
            return new BookRepairPlan(findings, validationIssues, proposals);
        }

        AddMissingManifestProposals(book, packagePath, package, proposals);
        AddSpineOrderProposal(book, packagePath, package, proposals);
        AddMetadataProposals(book, packagePath, package, proposals);
        AddCoverProposal(book, packagePath, proposals);
        AddXhtmlProposals(book, proposals, cancellationToken);
        AddUnusedCssProposals(book, packagePath, proposals);
        await AddTocProposalAsync(book, proposals, cancellationToken).ConfigureAwait(false);
        return new BookRepairPlan(findings, validationIssues, proposals);
    }

    private static void AddMissingManifestProposals(
        EpubBook book,
        string packagePath,
        XDocument package,
        ICollection<BookRepairProposal> proposals)
    {
        var manifest = package.Descendants().First(element => element.Name.LocalName == "manifest");
        var packageDirectory = Path.GetDirectoryName(packagePath)!;
        var existingPaths = book.Resources.Select(resource => Path.GetFullPath(resource.FullPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownIds = manifest.Elements().Where(element => element.Name.LocalName == "item")
            .Select(element => (string?)element.Attribute("id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(book.WorkingDirectory, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(file, packagePath, StringComparison.OrdinalIgnoreCase) ||
                existingPaths.Contains(Path.GetFullPath(file)) ||
                Path.GetFileName(file).Equals("mimetype", StringComparison.OrdinalIgnoreCase) ||
                Path.GetRelativePath(book.WorkingDirectory, file).StartsWith($"META-INF{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relativeHref = string.Join('/',
                Path.GetRelativePath(packageDirectory, file)
                    .Replace('\\', '/')
                    .Split('/')
                    .Select(Uri.EscapeDataString));
            var fileName = Path.GetFileName(file);
            var idBase = Regex.Replace(Path.GetFileNameWithoutExtension(fileName), @"[^A-Za-z0-9_-]", "-");
            if (idBase.Length == 0 || !char.IsLetter(idBase[0]))
            {
                idBase = $"resource-{idBase}";
            }
            var id = idBase;
            for (var suffix = 2; !knownIds.Add(id); suffix++)
            {
                id = $"{idBase}-{suffix}";
            }

            var mediaType = GetMediaType(file);
            var item = new XElement(manifest.Name.Namespace + "item",
                new XAttribute("id", id),
                new XAttribute("href", relativeHref),
                new XAttribute("media-type", mediaType));
            var after = item.ToString(SaveOptions.DisableFormatting);
            var resource = new EpubResource(id, relativeHref, mediaType, file);
            var mutation = new BookFileMutation(packagePath, bytes =>
            {
                var document = ParseXml(bytes);
                var currentManifest = document.Descendants().First(element => element.Name.LocalName == "manifest");
                if (!currentManifest.Elements().Any(element => (string?)element.Attribute("href") == relativeHref))
                {
                    currentManifest.Add(new XElement(currentManifest.Name.Namespace + "item",
                        new XAttribute("id", id),
                        new XAttribute("href", relativeHref),
                        new XAttribute("media-type", mediaType)));
                }
                return SerializeXml(document);
            });
            proposals.Add(CreateProposal(
                Strings.Format("Repair.ManifestAdd", relativeHref),
                relativeHref,
                Strings.Get("Repair.MissingManifestEntry"),
                after,
                true,
                [mutation],
                targetBook => targetBook.Resources.Add(resource)));
        }
    }

    private static void AddSpineOrderProposal(
        EpubBook book,
        string packagePath,
        XDocument package,
        ICollection<BookRepairProposal> proposals)
    {
        var spine = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "spine");
        if (spine is null || book.Sections.Count < 2)
        {
            return;
        }

        var itemRefs = spine.Elements().Where(element => element.Name.LocalName == "itemref").ToArray();
        var sectionIds = book.Sections.Select(section => section.Id).ToArray();
        if (sectionIds.Distinct(StringComparer.Ordinal).Count() != sectionIds.Length)
        {
            return;
        }
        var currentSectionIds = itemRefs.Select(item => (string?)item.Attribute("idref"))
            .Where(id => id is not null && sectionIds.Contains(id, StringComparer.Ordinal))
            .Cast<string>()
            .ToArray();
        if (sectionIds.SequenceEqual(currentSectionIds, StringComparer.Ordinal))
        {
            return;
        }

        var refsById = itemRefs
            .Where(item => (string?)item.Attribute("idref") is not null)
            .GroupBy(item => (string)item.Attribute("idref")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (sectionIds.Any(id => !refsById.ContainsKey(id)))
        {
            return;
        }

        var positions = itemRefs.Select((item, index) => (item, index))
            .Where(entry => sectionIds.Contains((string?)entry.item.Attribute("idref"), StringComparer.Ordinal))
            .Select(entry => entry.index)
            .ToArray();
        if (positions.Length != sectionIds.Length)
        {
            return;
        }
        var mutations = new[]
        {
            new BookFileMutation(packagePath, bytes =>
            {
                var document = ParseXml(bytes);
                var currentSpine = document.Descendants().First(element => element.Name.LocalName == "spine");
                var currentRefs = currentSpine.Elements().Where(element => element.Name.LocalName == "itemref").ToArray();
                var currentById = currentRefs
                    .Where(item => (string?)item.Attribute("idref") is not null)
                    .GroupBy(item => (string)item.Attribute("idref")!, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                var currentPositions = currentRefs.Select((item, index) => (item, index))
                    .Where(entry => sectionIds.Contains((string?)entry.item.Attribute("idref"), StringComparer.Ordinal))
                    .Select(entry => entry.index)
                    .ToArray();
                if (currentPositions.Length != positions.Length || sectionIds.Any(id => !currentById.ContainsKey(id)))
                {
                    throw new InvalidDataException("Spine order changed after the repair preview was created.");
                }
                var replacementRefs = sectionIds.Select(id => currentById[id]).ToArray();
                for (var index = 0; index < currentPositions.Length; index++)
                {
                    currentRefs[currentPositions[index]].ReplaceWith(new XElement(replacementRefs[index]));
                }
                return SerializeXml(document);
            })
        };
        var before = string.Join(Environment.NewLine, currentSectionIds);
        var after = string.Join(Environment.NewLine, sectionIds);
        proposals.Add(CreateProposal(
            Strings.Get("Repair.SpineOrder"),
            book.PackageRelativePath,
            before,
            after,
            true,
            mutations,
            _ => { }));
    }

    private static void AddMetadataProposals(
        EpubBook book,
        string packagePath,
        XDocument package,
        ICollection<BookRepairProposal> proposals)
    {
        var metadata = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "metadata");
        if (metadata is null)
        {
            return;
        }

        var fallbackTitle = !string.IsNullOrWhiteSpace(book.Title)
            ? book.Title
            : Path.GetFileNameWithoutExtension(book.PackageFile);
        if (string.IsNullOrWhiteSpace(fallbackTitle))
        {
            fallbackTitle = Strings.Get("Repair.DefaultTitle");
        }
        AddMetadata("title", book.Metadata.Title, book.Title, fallbackTitle);
        AddMetadata("identifier", book.Metadata.Identifier, string.Empty, $"urn:uuid:{Guid.NewGuid()}");
        AddMetadata("language", book.Metadata.Language, string.Empty, "und");

        void AddMetadata(string field, string currentValue, string packageValue, string replacement)
        {
            if (!string.IsNullOrWhiteSpace(currentValue) || !string.IsNullOrWhiteSpace(packageValue))
            {
                return;
            }

            var elementName = metadata.Elements().FirstOrDefault(element => element.Name.LocalName == field)?.Name
                ?? DcNamespace + field;
            var mutation = new BookFileMutation(packagePath, bytes =>
            {
                var document = ParseXml(bytes);
                var currentMetadata = document.Descendants().First(element => element.Name.LocalName == "metadata");
                var target = currentMetadata.Elements().FirstOrDefault(element => element.Name.LocalName == field);
                if (target is null)
                {
                    target = new XElement(elementName);
                    currentMetadata.AddFirst(target);
                }
                target.Value = replacement;
                return SerializeXml(document);
            });
            proposals.Add(CreateProposal(
                Strings.Format("Repair.MetadataFill", field),
                book.PackageRelativePath,
                Strings.Get("Repair.EmptyValue"),
                replacement,
                true,
                [mutation],
                targetBook =>
                {
                    SetMetadataValue(targetBook.Metadata, field, replacement);
                    if (field == "title")
                    {
                        targetBook.Title = replacement;
                        targetBook.Metadata.Title = replacement;
                    }
                }));
        }
    }

    private void AddCoverProposal(
        EpubBook book,
        string packagePath,
        ICollection<BookRepairProposal> proposals)
    {
        if (book.Resources.Any(resource => resource.IsCover))
        {
            return;
        }

        var image = book.Resources.FirstOrDefault(resource => resource.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
        if (image is null)
        {
            return;
        }

        var operation = new BookRepairEditOperation(
            Strings.Format("Repair.CoverSelect", image.Href),
            [packagePath],
            [],
            (targetBook, _) =>
        {
            var selected = targetBook.Resources.First(resource => resource.Id == image.Id);
            _packageService.SetCoverImage(targetBook, selected);
            return Task.CompletedTask;
        });
        proposals.Add(new BookRepairProposal(
            Strings.Format("Repair.CoverSelect", image.Href),
            book.PackageRelativePath,
            Strings.Get("Repair.NoCover"),
            image.Href,
            true,
            operation));
    }

    private static void AddXhtmlProposals(
        EpubBook book,
        ICollection<BookRepairProposal> proposals,
        CancellationToken cancellationToken)
    {
        var cssClasses = CollectCssClasses(book);
        foreach (var section in book.Sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(section.FilePath))
            {
                continue;
            }

            var diskSource = File.ReadAllText(section.FilePath);
            var source = GetCurrentSectionSource(section);
            var repaired = TryRepairXhtml(source);
            if (repaired is not null && !string.Equals(source, repaired, StringComparison.Ordinal))
            {
                string repairedAndCleaned;
                var canClean = true;
                try
                {
                    repairedAndCleaned = CleanXhtml(repaired, cssClasses);
                }
                catch (XmlException)
                {
                    repairedAndCleaned = repaired;
                    canClean = false;
                }
                var mutation = TextMutation(section.FilePath, current =>
                {
                    var sourceText = current
                        ?? throw new InvalidDataException("The selected XHTML file is no longer available.");
                    var fixedSource = TryRepairXhtml(sourceText) ?? sourceText;
                    return canClean ? CleanXhtml(fixedSource, cssClasses) : fixedSource;
                }, source, diskSource);
                proposals.Add(CreateProposal(
                    Strings.Format("Repair.XhtmlRepair", section.Title),
                    section.RelativePath,
                    source,
                    repairedAndCleaned,
                    true,
                    [mutation],
                    targetBook => MarkSectionForReload(targetBook, section.Id)));
            }
            else
            {
                string? cleaned = null;
                try
                {
                    cleaned = CleanXhtml(source, cssClasses);
                }
                catch (XmlException)
                {
                    // This document could not be cleaned safely; leave it for the report.
                }
                if (cleaned is not null && !string.Equals(source, cleaned, StringComparison.Ordinal))
                {
                    var mutation = TextMutation(section.FilePath, current =>
                    {
                        if (current is null)
                        {
                            throw new FileNotFoundException("The XHTML file disappeared while applying a repair.", section.FilePath);
                        }
                        return CleanXhtml(current, cssClasses);
                    }, source, diskSource);
                    proposals.Add(CreateProposal(
                        Strings.Format("Repair.XhtmlClean", section.Title),
                        section.RelativePath,
                        source,
                        cleaned,
                        true,
                        [mutation],
                        targetBook => MarkSectionForReload(targetBook, section.Id)));
                }
            }

            var joinedWords = JoinLineWrappedWords(source);
            if (!string.Equals(source, joinedWords, StringComparison.Ordinal))
            {
                proposals.Add(CreateProposal(
                    Strings.Format("Repair.JoinWords", section.Title),
                    section.RelativePath,
                    source,
                    joinedWords,
                    false,
                    [TextMutation(section.FilePath, JoinLineWrappedWords, source, diskSource)],
                    targetBook => MarkSectionForReload(targetBook, section.Id)));
            }

            var joinedParagraphs = JoinBrokenParagraphs(source);
            if (!string.Equals(source, joinedParagraphs, StringComparison.Ordinal))
            {
                proposals.Add(CreateProposal(
                    Strings.Format("Repair.JoinParagraphs", section.Title),
                    section.RelativePath,
                    source,
                    joinedParagraphs,
                    false,
                    [TextMutation(section.FilePath, JoinBrokenParagraphs, source, diskSource)],
                    targetBook => MarkSectionForReload(targetBook, section.Id)));
            }
        }
    }

    private void AddUnusedCssProposals(EpubBook book, string packagePath, ICollection<BookRepairProposal> proposals)
    {
        if (book.Sections.Any(section => section.RawDocumentXhtml is not null))
        {
            return;
        }
        HashSet<string> unusedIds;
        try
        {
            unusedIds = _packageService.FindUnusedResourceIds(book);
        }
        catch (XmlException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        foreach (var resource in book.Resources.Where(resource =>
                     unusedIds.Contains(resource.Id) &&
                     resource.MediaType.Equals("text/css", StringComparison.OrdinalIgnoreCase)))
        {
            var cssBefore = File.Exists(resource.FullPath) ? File.ReadAllText(resource.FullPath) : string.Empty;
            var mutations = new[]
            {
                new BookFileMutation(resource.FullPath, _ => null),
                new BookFileMutation(packagePath, bytes =>
                {
                    var document = ParseXml(bytes);
                    document.Descendants().First(element => element.Name.LocalName == "manifest")
                        .Elements().FirstOrDefault(element => (string?)element.Attribute("id") == resource.Id)?.Remove();
                    return SerializeXml(document);
                })
            };
            proposals.Add(CreateProposal(
                Strings.Format("Repair.RemoveUnusedCss", resource.Href),
                resource.Href,
                cssBefore,
                Strings.Get("Repair.Removed"),
                true,
                mutations,
                targetBook => targetBook.Resources.RemoveAll(candidate => candidate.Id == resource.Id)));
        }
    }

    private async Task AddTocProposalAsync(
        EpubBook book,
        ICollection<BookRepairProposal> proposals,
        CancellationToken cancellationToken)
    {
        if (!book.Sections.Any(section => File.Exists(section.FilePath)) ||
            HasNavigationToc(book) ||
            book.Sections.Any(section => !IsWellFormedXhtml(section)) ||
            !book.Sections.Any(section => HasHeading(section)))
        {
            return;
        }

        var navigation = book.Resources.FirstOrDefault(resource =>
            resource.IsNavigation &&
            resource.MediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            ?? book.Resources.FirstOrDefault(resource =>
                resource.IsNavigation &&
                resource.MediaType.Equals("application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase));
        if (navigation is null || !File.Exists(navigation.FullPath))
        {
            return;
        }

        var affectedPaths = book.Sections.Select(section => section.FilePath)
            .Append(navigation.FullPath)
            .Concat(book.Resources.Where(resource =>
                resource.IsNavigation &&
                resource.MediaType.Equals("application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase))
                .Select(resource => resource.FullPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var previewBook = CreatePreviewBook(book, affectedPaths);
        string tocPreview;
        try
        {
            _packageService.GenerateTableOfContents(previewBook);
            var previewNavigation = previewBook.Resources.First(resource => resource.Id == navigation.Id);
            tocPreview = await File.ReadAllTextAsync(previewNavigation.FullPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            previewBook.Dispose();
        }

        var operation = new BookRepairEditOperation(
            Strings.Get("Repair.GenerateToc"),
            affectedPaths,
            [],
            (targetBook, _) =>
            {
                _packageService.GenerateTableOfContents(targetBook);
                return Task.CompletedTask;
            });
        var before = File.ReadAllText(navigation.FullPath);
        proposals.Add(new BookRepairProposal(
            Strings.Get("Repair.GenerateToc"),
            navigation.Href,
            before,
            tocPreview,
            true,
            operation));
    }

    private static EpubBook CreatePreviewBook(EpubBook source, IEnumerable<string> copiedPaths)
    {
        var previewRoot = Path.Combine(Path.GetTempPath(), "EpubAtolyesi", $"repair-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(previewRoot);
        EpubBook? preview = null;
        try
        {
            var files = copiedPaths.Append(Path.Combine(source.WorkingDirectory,
                    source.PackageRelativePath.Replace('/', Path.DirectorySeparatorChar)))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var sourcePath in files)
            {
                if (!File.Exists(sourcePath))
                {
                    continue;
                }
                var relativePath = Path.GetRelativePath(source.WorkingDirectory, sourcePath);
                var targetPath = Path.Combine(previewRoot, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.Copy(sourcePath, targetPath);
            }

            preview = new EpubBook
            {
                PackageFile = string.Empty,
                WorkingDirectory = previewRoot,
                PackageRelativePath = source.PackageRelativePath,
                Title = source.Title,
                Metadata = source.Metadata
            };
            preview.Resources.AddRange(source.Resources.Select(resource => resource with
            {
                FullPath = Path.Combine(previewRoot, Path.GetRelativePath(source.WorkingDirectory, resource.FullPath))
            }));
            foreach (var section in source.Sections)
            {
                var previewSection = new EpubSection
                {
                    Id = section.Id,
                    RelativePath = section.RelativePath,
                    FilePath = Path.Combine(previewRoot, Path.GetRelativePath(source.WorkingDirectory, section.FilePath)),
                    Title = section.Title,
                    ContentXhtml = section.ContentXhtml,
                    RawDocumentXhtml = null,
                    WordCount = section.WordCount,
                    WordCountKnown = section.WordCountKnown,
                    IsLoaded = section.RawDocumentXhtml is null && section.IsLoaded,
                    IsDirty = section.IsDirty
                };
                if (section.RawDocumentXhtml is not null)
                {
                    File.WriteAllText(previewSection.FilePath, section.RawDocumentXhtml, new UTF8Encoding(false));
                }
                preview.Sections.Add(previewSection);
            }
            preview.TableOfContents.AddRange(source.TableOfContents.Select(entry => new EpubTocEntry
            {
                SectionId = entry.SectionId,
                Href = entry.Href,
                Title = entry.Title,
                Level = entry.Level
            }));
            return preview;
        }
        finally
        {
            if (preview is null && Directory.Exists(previewRoot))
            {
                Directory.Delete(previewRoot, recursive: true);
            }
        }
    }

    private static bool IsWellFormedXhtml(EpubSection section)
    {
        if (!File.Exists(section.FilePath) && section.RawDocumentXhtml is null)
        {
            return false;
        }
        try
        {
            _ = XDocument.Parse(GetCurrentSectionSource(section), LoadOptions.PreserveWhitespace);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string GetCurrentSectionSource(EpubSection section)
    {
        if (section.RawDocumentXhtml is not null)
        {
            return section.RawDocumentXhtml;
        }

        var source = File.ReadAllText(section.FilePath);
        if (!section.IsLoaded)
        {
            return source;
        }

        try
        {
            var document = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
            var body = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "body");
            if (body is null)
            {
                return source;
            }
            var fragment = XElement.Parse($"<fragment xmlns=\"{XhtmlNamespace}\">{section.ContentXhtml}</fragment>",
                LoadOptions.PreserveWhitespace);
            body.ReplaceNodes(fragment.Nodes());
            return document.ToString(SaveOptions.DisableFormatting);
        }
        catch (XmlException)
        {
            return source;
        }
    }

    private static string? TryRepairXhtml(string? source)
    {
        if (source is null || !Regex.IsMatch(source, @"<html\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return null;
        }
        try
        {
            if (XDocument.Parse(source, LoadOptions.PreserveWhitespace).Root?.Name.LocalName == "html")
            {
                return null;
            }
        }
        catch (XmlException)
        {
        }

        var repaired = BareAmpersandPattern.Replace(source, "&amp;");
        repaired = Regex.Replace(repaired,
            @"<(area|base|br|col|embed|hr|img|input|link|meta|param|source|track|wbr)\b([^<>]*?)(?<!/)>",
            "<$1$2 />",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var stack = new List<string>();
        var output = new StringBuilder(repaired.Length + 128);
        var position = 0;
        foreach (Match match in TagPattern.Matches(repaired))
        {
            output.Append(repaired, position, match.Index - position);
            var name = match.Groups["name"].Value;
            var tail = match.Groups["tail"].Value;
            var isClosing = match.Groups["close"].Success;
            var selfClosing = tail.TrimEnd().EndsWith("/", StringComparison.Ordinal) || VoidElements.Contains(name);
            if (isClosing)
            {
                var openIndex = stack.FindLastIndex(open => open.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (openIndex >= 0)
                {
                    for (var index = stack.Count - 1; index > openIndex; index--)
                    {
                        output.Append("</").Append(stack[index]).Append('>');
                    }
                    stack.RemoveRange(openIndex, stack.Count - openIndex);
                    output.Append(match.Value);
                }
            }
            else
            {
                output.Append(match.Value);
                if (!selfClosing)
                {
                    stack.Add(name);
                }
            }
            position = match.Index + match.Length;
        }
        output.Append(repaired, position, repaired.Length - position);
        for (var index = stack.Count - 1; index >= 0; index--)
        {
            output.Append("</").Append(stack[index]).Append('>');
        }

        try
        {
            var document = XDocument.Parse(output.ToString(), LoadOptions.PreserveWhitespace);
            var root = document.Root;
            if (root is null || root.Name.LocalName != "html")
            {
                return null;
            }
            if (root.Name.NamespaceName.Length == 0)
            {
                foreach (var element in root.DescendantsAndSelf())
                {
                    if (element.Name.NamespaceName.Length == 0)
                    {
                        element.Name = XhtmlNamespace + element.Name.LocalName;
                    }
                }
            }
            return document.ToString(SaveOptions.None);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string CleanXhtml(string source, IReadOnlySet<string> cssClasses)
    {
        var document = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        var emptyInlineTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "b", "em", "font", "i", "s", "small", "span", "strong", "sub", "sup", "u"
        };
        foreach (var element in document.Descendants().ToArray())
        {
            var classAttribute = element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "class");
            if (classAttribute is null)
            {
                continue;
            }
            var classes = classAttribute.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Where(cssClasses.Contains)
                .ToArray();
            if (classes.Length == 0)
            {
                classAttribute.Remove();
            }
            else
            {
                classAttribute.Value = string.Join(' ', classes);
            }
        }
        foreach (var element in document.Descendants()
                     .Where(element => emptyInlineTags.Contains(element.Name.LocalName))
                     .ToArray())
        {
            if (element.Attributes().Any(attribute =>
                    !attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName != "class"))
            {
                continue;
            }
            if (element.Value.Trim().Length == 0 && !element.Descendants().Any())
            {
                element.Remove();
            }
            else if (element.Name.LocalName == "span" &&
                     !element.Attributes().Any(attribute =>
                         !attribute.IsNamespaceDeclaration &&
                         attribute.Name.LocalName == "class"))
            {
                element.ReplaceWith(element.Nodes());
            }
        }
        return document.ToString(SaveOptions.None);
    }

    private static string JoinLineWrappedWords(string? source)
    {
        if (source is null)
        {
            return string.Empty;
        }
        return Regex.Replace(source, @"(?<=[\p{L}])-(?:\r?\n)[ \t]*(?=[\p{L}])", string.Empty,
            RegexOptions.CultureInvariant);
    }

    private static string JoinBrokenParagraphs(string? source)
    {
        if (source is null)
        {
            return string.Empty;
        }
        return Regex.Replace(source,
            @"<p>(?<first>[^<>]+)</p>\s*<p>(?<second>[\p{Ll}][^<>]*?)(?:</p>|(?=</body>))",
            match =>
            {
                var first = match.Groups["first"].Value.TrimEnd();
                var second = match.Groups["second"].Value.TrimStart();
                if (Regex.IsMatch(first, @"[.!?:;][\s""')\]]*$", RegexOptions.CultureInvariant))
                {
                    return match.Value;
                }
                return $"<p>{first} {second}</p>";
            },
            RegexOptions.CultureInvariant);
    }

    private static IReadOnlySet<string> CollectCssClasses(EpubBook book)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in book.Resources.Where(resource =>
                     resource.MediaType.Equals("text/css", StringComparison.OrdinalIgnoreCase) &&
                     File.Exists(resource.FullPath)))
        {
            var source = File.ReadAllText(resource.FullPath);
            foreach (Match match in Regex.Matches(source, @"\.([_a-zA-Z][\w-]*)", RegexOptions.CultureInvariant))
            {
                classes.Add(match.Groups[1].Value);
            }
        }
        return classes;
    }

    private static bool HasHeading(EpubSection section)
    {
        if (!File.Exists(section.FilePath) && section.RawDocumentXhtml is null)
        {
            return false;
        }
        try
        {
            return GetHeadings(section).Any();
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static IEnumerable<string> GetHeadings(EpubSection section)
    {
        var source = GetCurrentSectionSource(section);
        var document = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        return document.Descendants()
            .Where(element => element.Name.LocalName is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            .Select(element => element.Value.Trim())
            .Where(value => value.Length > 0)
            .ToArray();
    }

    private static bool HasNavigationToc(EpubBook book)
    {
        foreach (var resource in book.Resources.Where(resource => resource.IsNavigation && File.Exists(resource.FullPath)))
        {
            try
            {
                var document = XDocument.Load(resource.FullPath);
                if (resource.MediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase) &&
                    document.Descendants().Any(element =>
                        element.Name.LocalName == "nav" &&
                        ((string?)element.Attribute(EpubNamespace + "type") == "toc" ||
                         (string?)element.Attribute("type") == "toc") &&
                        element.Descendants().Any(child => child.Name.LocalName == "a")))
                {
                    return true;
                }
                if (resource.MediaType.Equals("application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase) &&
                    document.Descendants().Any(element => element.Name.LocalName == "navPoint"))
                {
                    return true;
                }
            }
            catch (XmlException)
            {
                continue;
            }
        }
        return false;
    }

    private static BookRepairProposal CreateProposal(
        string description,
        string file,
        string before,
        string after,
        bool selected,
        IReadOnlyList<BookFileMutation> mutations,
        Action<EpubBook> update)
    {
        var operation = new BookRepairEditOperation(
            description,
            mutations.Select(mutation => mutation.Path),
            mutations,
            (book, _) =>
            {
                update(book);
                return Task.CompletedTask;
            });
        return new BookRepairProposal(description, file, before, after, selected, operation);
    }

    private static BookFileMutation TextMutation(
        string path,
        Func<string?, string?> transform,
        string? sourceOverride,
        string diskSource) =>
        new(path, bytes =>
        {
            if (bytes is null)
            {
                throw new FileNotFoundException("The XHTML file disappeared while applying a repair.", path);
            }
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var currentFile = reader.ReadToEnd();
            var source = sourceOverride is not null &&
                         string.Equals(currentFile, diskSource, StringComparison.Ordinal)
                ? sourceOverride
                : currentFile;
            var transformed = transform(source);
            if (transformed is null)
            {
                throw new InvalidDataException("The XHTML repair no longer applies to the selected content.");
            }
            transformed = Regex.Replace(transformed,
                @"(<\?xml\b[^?]*\bencoding\s*=\s*['""])[^'""]+(['""])",
                "$1UTF-8$2",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return new UTF8Encoding(false).GetBytes(transformed);
        });

    private static void MarkSectionForReload(EpubBook book, string id)
    {
        var section = book.Sections.FirstOrDefault(candidate => candidate.Id == id);
        if (section is null)
        {
            return;
        }
        section.ContentXhtml = string.Empty;
        section.RawDocumentXhtml = null;
        section.IsLoaded = false;
        section.IsDirty = false;
    }

    private static XDocument ParseXml(byte[]? bytes)
    {
        if (bytes is null)
        {
            throw new FileNotFoundException("The EPUB package file disappeared while applying a repair.");
        }
        using var stream = new MemoryStream(bytes, writable: false);
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static byte[] SerializeXml(XDocument document)
    {
        using var stream = new MemoryStream();
        if (document.Declaration is not null)
        {
            document.Declaration.Encoding = "utf-8";
        }
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = document.Declaration is null,
            Indent = false
        }))
        {
            document.Save(writer);
        }
        return stream.ToArray();
    }

    private static string GetMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".xhtml" or ".html" or ".htm" => "application/xhtml+xml",
        ".css" => "text/css",
        ".svg" => "image/svg+xml",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".ncx" => "application/x-dtbncx+xml",
        ".opf" => "application/oebps-package+xml",
        _ => "application/octet-stream"
    };

    private static void SetMetadataValue(EpubMetadata metadata, string field, string value)
    {
        switch (field)
        {
            case "title": metadata.Title = value; break;
            case "identifier": metadata.Identifier = value; break;
            case "language": metadata.Language = value; break;
        }
    }

    private static bool IsInside(string root, string path) =>
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed record BookFileMutation(string Path, Func<byte[]?, byte[]?> Transform);

    private sealed class BookState
    {
        public required EpubBook Book { get; init; }
        public required string Title { get; init; }
        public required bool IsPackageDirty { get; init; }
        public required EpubMetadata Metadata { get; init; }
        public required List<EpubResource> Resources { get; init; }
        public required List<EpubTocEntry> TableOfContents { get; init; }
        public required List<SectionState> Sections { get; init; }

        public static BookState Capture(EpubBook book) => new()
        {
            Book = book,
            Title = book.Title,
            IsPackageDirty = book.IsPackageDirty,
            Metadata = CloneMetadata(book.Metadata),
            Resources = [.. book.Resources],
            TableOfContents = book.TableOfContents.Select(CloneTocEntry).ToList(),
            Sections = book.Sections.Select(section => new SectionState(
                section,
                section.Title,
                section.ContentXhtml,
                section.RawDocumentXhtml,
                section.WordCount,
                section.WordCountKnown,
                section.IsLoaded,
                section.IsDirty)).ToList()
        };

        public void Restore()
        {
            Book.Title = Title;
            Book.IsPackageDirty = IsPackageDirty;
            Book.Metadata = CloneMetadata(Metadata);
            Book.Resources.Clear();
            Book.Resources.AddRange(Resources);
            Book.TableOfContents.Clear();
            Book.TableOfContents.AddRange(TableOfContents.Select(CloneTocEntry));
            foreach (var sectionState in Sections)
            {
                sectionState.Restore();
            }
        }

        private static EpubMetadata CloneMetadata(EpubMetadata metadata) => new()
        {
            Title = metadata.Title,
            Creators = metadata.Creators,
            Publisher = metadata.Publisher,
            Language = metadata.Language,
            Description = metadata.Description,
            Identifier = metadata.Identifier,
            Date = metadata.Date,
            Subjects = metadata.Subjects,
            Rights = metadata.Rights,
            Series = metadata.Series,
            SeriesIndex = metadata.SeriesIndex
        };

        private static EpubTocEntry CloneTocEntry(EpubTocEntry entry) => new()
        {
            SectionId = entry.SectionId,
            Href = entry.Href,
            Title = entry.Title,
            Level = entry.Level
        };
    }

    private sealed record SectionState(
        EpubSection Section,
        string Title,
        string ContentXhtml,
        string? RawDocumentXhtml,
        int WordCount,
        bool WordCountKnown,
        bool IsLoaded,
        bool IsDirty)
    {
        public void Restore()
        {
            Section.Title = Title;
            Section.ContentXhtml = ContentXhtml;
            Section.RawDocumentXhtml = RawDocumentXhtml;
            Section.WordCount = WordCount;
            Section.WordCountKnown = WordCountKnown;
            Section.IsLoaded = IsLoaded;
            Section.IsDirty = IsDirty;
        }
    }

    private sealed class PackageStructureCheck : IBookCheck
    {
        public string Id => "repair.package-structure";

        public ValueTask<IReadOnlyList<Issue>> RunAsync(EpubBook book, CancellationToken cancellationToken)
        {
            var issues = new List<Issue>();
            var packagePath = Path.Combine(book.WorkingDirectory, book.PackageRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(packagePath))
            {
                issues.Add(new Issue(Id, IssueSeverity.Error, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.PackageMissing"), null));
                return ValueTask.FromResult<IReadOnlyList<Issue>>(issues);
            }

            XDocument package;
            try
            {
                package = XDocument.Load(packagePath);
            }
            catch (XmlException exception)
            {
                issues.Add(new Issue(Id, IssueSeverity.Error, book.PackageRelativePath, exception.LineNumber, exception.LinePosition,
                    exception.Message, null));
                return ValueTask.FromResult<IReadOnlyList<Issue>>(issues);
            }

            var manifest = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "manifest");
            var spine = package.Descendants().FirstOrDefault(element => element.Name.LocalName == "spine");
            if (manifest is null || spine is null)
            {
                issues.Add(new Issue(Id, IssueSeverity.Error, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.ManifestOrSpineMissing"), null));
                return ValueTask.FromResult<IReadOnlyList<Issue>>(issues);
            }

            var ids = manifest.Elements().Where(element => element.Name.LocalName == "item")
                .Select(element => (string?)element.Attribute("id"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var itemRef in spine.Elements().Where(element => element.Name.LocalName == "itemref"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var idref = (string?)itemRef.Attribute("idref");
                if (idref is null || !ids.Contains(idref))
                {
                    issues.Add(new Issue(Id, IssueSeverity.Error, book.PackageRelativePath, null, null,
                        Strings.Format("Repair.SpineReferenceMissing", idref ?? "(empty)"), null));
                }
            }
            var spineSectionIds = spine.Elements().Where(element => element.Name.LocalName == "itemref")
                .Select(element => (string?)element.Attribute("idref"))
                .Where(id => id is not null && book.Sections.Any(section => section.Id == id))
                .Cast<string>();
            if (!book.Sections.Select(section => section.Id).SequenceEqual(spineSectionIds, StringComparer.Ordinal))
            {
                issues.Add(new Issue(Id, IssueSeverity.Warning, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.SpineOrderMismatch"), null));
            }
            if (!book.Resources.Any(resource => resource.IsCover))
            {
                issues.Add(new Issue(Id, IssueSeverity.Warning, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.CoverMissing"), null));
            }
            if (string.IsNullOrWhiteSpace(book.Metadata.Title) ||
                string.IsNullOrWhiteSpace(book.Metadata.Identifier) ||
                string.IsNullOrWhiteSpace(book.Metadata.Language))
            {
                issues.Add(new Issue(Id, IssueSeverity.Warning, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.MetadataIncomplete"), null));
            }
            if (!HasNavigationToc(book))
            {
                issues.Add(new Issue(Id, IssueSeverity.Warning, book.PackageRelativePath, null, null,
                    Strings.Get("Repair.TocMissing"), null));
            }
            return ValueTask.FromResult<IReadOnlyList<Issue>>(issues);
        }
    }

    private sealed class ContentReferenceCheck : IBookCheck
    {
        public string Id => "repair.content-integrity";

        public ValueTask<IReadOnlyList<Issue>> RunAsync(EpubBook book, CancellationToken cancellationToken)
        {
            var issues = new List<Issue>();
            foreach (var section in book.Sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(section.FilePath))
                {
                    issues.Add(new Issue(Id, IssueSeverity.Error, section.RelativePath, null, null,
                        Strings.Get("Repair.ContentMissing"), null));
                    continue;
                }
                XDocument document;
                try
                {
                    document = XDocument.Parse(GetCurrentSectionSource(section));
                }
                catch (XmlException exception)
                {
                    issues.Add(new Issue(Id, IssueSeverity.Error, section.RelativePath,
                        exception.LineNumber > 0 ? exception.LineNumber : null,
                        exception.LinePosition > 0 ? exception.LinePosition : null,
                        Strings.Format("Repair.MalformedXhtml", exception.Message), null));
                    continue;
                }

                foreach (var attribute in document.Descendants().Attributes()
                             .Where(attribute => attribute.Name.LocalName is "href" or "src" or "data" or "poster"))
                {
                    var reference = attribute.Value.Split('#', '?')[0];
                    if (reference.Length == 0 || Uri.TryCreate(reference, UriKind.Absolute, out _))
                    {
                        continue;
                    }
                    var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(section.FilePath)!,
                        Uri.UnescapeDataString(reference).Replace('/', Path.DirectorySeparatorChar)));
                    if (!IsInside(book.WorkingDirectory, target) || !File.Exists(target))
                    {
                        issues.Add(new Issue(Id, IssueSeverity.Warning, section.RelativePath, null, null,
                            Strings.Format("Repair.BrokenReference", reference), null));
                    }
                }
            }
            return ValueTask.FromResult<IReadOnlyList<Issue>>(issues);
        }
    }

    private sealed class BookRepairEditOperation(
        string description,
        IEnumerable<string> paths,
        IReadOnlyList<BookFileMutation> mutations,
        Func<EpubBook, CancellationToken, Task> update) : IBookEditOperation
    {
        private readonly string[] _paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        private Dictionary<string, byte[]?>? _beforeFiles;
        private BookState? _beforeState;

        public string Description { get; } = description;

        public async Task ApplyAsync(EpubBook book, CancellationToken cancellationToken)
        {
            var beforeFiles = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in _paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                beforeFiles[path] = File.Exists(path)
                    ? await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)
                    : null;
            }
            var beforeState = BookState.Capture(book);
            try
            {
                foreach (var mutation in mutations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = File.Exists(mutation.Path)
                        ? await File.ReadAllBytesAsync(mutation.Path, cancellationToken).ConfigureAwait(false)
                        : null;
                    var result = mutation.Transform(current);
                    if (result is null)
                    {
                        if (File.Exists(mutation.Path))
                        {
                            File.Delete(mutation.Path);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(mutation.Path)!);
                        await File.WriteAllBytesAsync(mutation.Path, result, cancellationToken).ConfigureAwait(false);
                    }
                }

                await update(book, cancellationToken).ConfigureAwait(false);
                book.IsPackageDirty = true;
                _beforeFiles = beforeFiles;
                _beforeState = beforeState;
            }
            catch (Exception applyException)
            {
                try
                {
                    await RestoreAsync(book, beforeFiles, beforeState, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    throw new AggregateException("The repair failed and its changes could not be fully rolled back.",
                        applyException, rollbackException);
                }
                throw;
            }
        }

        public async Task UndoAsync(EpubBook book, CancellationToken cancellationToken)
        {
            if (_beforeFiles is null || _beforeState is null)
            {
                throw new InvalidOperationException("The repair has not been applied.");
            }
            await RestoreAsync(book, _beforeFiles, _beforeState, cancellationToken).ConfigureAwait(false);
        }

        private static async Task RestoreAsync(
            EpubBook book,
            IReadOnlyDictionary<string, byte[]?> files,
            BookState state,
            CancellationToken cancellationToken)
        {
            foreach (var (path, contents) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (contents is null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllBytesAsync(path, contents, cancellationToken).ConfigureAwait(false);
                }
            }
            state.Restore();
        }
    }
}
