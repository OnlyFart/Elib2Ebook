using System.Net;
using System.Text.RegularExpressions;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.Domain.Common;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Extensions;
using Elib2Ebook.DomainServices.Getters;
using Elib2Ebook.ExternalServices.RanobeHub.Types;
using HtmlAgilityPack;
using HtmlAgilityPack.CssSelectors.NetCore;
using Microsoft.Extensions.Logging;

namespace Elib2Ebook.ExternalServices.RanobeHub;

public class RanobeHubGetter(BookGetterConfig config) : GetterBase(config)
{
    private const int ChaptersPageLimit = 250;

    protected override Uri SystemUrl => new("https://ranobehub.org/");

    protected override string GetId(Uri url)
    {
        return url.GetSegment(2);
    }

    protected override HttpRequestMessage GetImageRequestMessage(Uri uri)
    {
        var message = base.GetImageRequestMessage(ToJpegImageUri(uri));
        message.Headers.Remove("Accept");
        message.Headers.TryAddWithoutValidation("Accept", "image/jpeg,image/png,*/*;q=0.8");
        return message;
    }

    private Uri ToJpegImageUri(Uri uri)
    {
        if (SystemUrl.IsSameHost(uri) && uri.AbsolutePath.StartsWith("/api/media/", StringComparison.OrdinalIgnoreCase))
        {
            return SystemUrl.MakeRelativeUri($"/_next/image?url={Uri.EscapeDataString(uri.PathAndQuery)}&w=3840&q=75");
        }

        return uri;
    }

    public override async Task<Book> Get(Uri url)
    {
        url = SystemUrl.MakeRelativeUri($"/ranobe/{GetId(url)}");
        var doc = await Config.Client.GetHtmlDocWithTriesAsync(url);
        var authors = GetAuthors(doc).ToList();

        var book = new Book(url)
        {
            Cover = await GetCover(doc, url),
            Chapters = await FillChapters(doc, url),
            Title = GetTitle(doc),
            Author = authors.First(),
            CoAuthors = authors.Skip(1).ToList(),
            Annotation = GetAnnotation(doc)
        };

        return book;
    }

    private async Task<IEnumerable<Chapter>> FillChapters(HtmlDocument doc, Uri url)
    {
        var result = new List<Chapter>();
        if (Config.Options.NoChapters)
        {
            return result;
        }

        foreach (var ranobeChapter in await GetToc(doc, url))
        {
            var chapterTitle = GetChapterTitle(ranobeChapter);
            Config.Logger.LogInformation($"Загружаю главу {chapterTitle.CoverQuotes()}");
            var chapter = new Chapter();

            var chapterDoc = await GetChapter(ranobeChapter.Id);
            chapter.Images = await GetImages(chapterDoc, url);
            chapter.Content = chapterDoc.DocumentNode.InnerHtml;
            chapter.Title = chapterTitle;

            result.Add(chapter);
        }

        return result;
    }

    private async Task<HtmlDocument> GetChapter(long chapterId)
    {
        var response = await Config.Client.GetFromJsonWithTriesAsync<RanobeHubChapterResponse>(
            SystemUrl.MakeRelativeUri($"/api/chapters/{chapterId}"));

        var result = (response?.Chapter?.Html ?? string.Empty).AsHtmlDoc();

        foreach (var figcaption in result.QuerySelectorAll("figcaption").Where(n => string.IsNullOrWhiteSpace(n.InnerText)).ToList())
        {
            figcaption.Remove();
        }

        foreach (var figure in result.QuerySelectorAll("figure").ToList())
        {
            if (figure.ParentNode == null || !string.IsNullOrWhiteSpace(figure.InnerText))
            {
                continue;
            }

            foreach (var child in figure.ChildNodes.ToList())
            {
                figure.ParentNode.InsertBefore(child, figure);
            }

            figure.Remove();
        }

        foreach (var img in result.QuerySelectorAll("img"))
        {
            var id = img.Attributes["data-media-id"]?.Value;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            if (img.Attributes.Contains("src"))
            {
                img.Attributes["src"].Value = $"/api/media/{id}";
            }
            else
            {
                img.Attributes.Add("src", $"/api/media/{id}");
            }
        }

        return result;
    }

    private async Task<IEnumerable<RanobeHubChapter>> GetToc(HtmlDocument doc, Uri url)
    {
        var internalId = GetBookId(doc, url);
        var chapters = new List<RanobeHubChapter>();
        int? offset = 0;

        while (offset.HasValue)
        {
            var response = await Config.Client.GetFromJsonWithTriesAsync<RanobeHubChaptersResponse>(
                SystemUrl.MakeRelativeUri($"/api/books/{internalId}/chapters?sort=asc&offset={offset.Value}&limit={ChaptersPageLimit}"));

            if (response?.Items == null || response.Items.Length == 0)
            {
                break;
            }

            chapters.AddRange(response.Items.Where(c => !c.IsDraft));

            if (!response.NextOffset.HasValue || response.NextOffset.Value <= offset.Value)
            {
                break;
            }

            offset = response.NextOffset;
        }

        return SliceToc(chapters, GetChapterTitle);
    }

    private string GetBookId(HtmlDocument doc, Uri url)
    {
        var id = doc.QuerySelector("section.book-detail [data-book-transition-id]")?.Attributes["data-book-transition-id"]?.Value
                 ?? doc.QuerySelector("html[data-id]")?.Attributes["data-id"]?.Value;
        if (!string.IsNullOrWhiteSpace(id))
        {
            return id.Trim();
        }

        var rscMatch = Regex.Match(doc.DocumentNode.InnerHtml, @"\\?""bookId\\?"":(\d+)");
        if (rscMatch.Success)
        {
            return rscMatch.Groups[1].Value;
        }

        var slugMatch = Regex.Match(GetId(url), @"^(\d+)(?:-|$)");
        if (slugMatch.Success)
        {
            return slugMatch.Groups[1].Value;
        }

        throw new Exception($"Не удалось определить идентификатор книги на странице {url}");
    }

    private static string GetChapterTitle(RanobeHubChapter chapter)
    {
        if (!string.IsNullOrWhiteSpace(chapter.Title))
        {
            return chapter.Title.Trim();
        }

        return chapter.Volume.HasValue && chapter.Number.HasValue
            ? $"Том {chapter.Volume} Глава {chapter.Number}"
            : $"Глава {chapter.Id}";
    }

    private static string GetTitle(HtmlDocument doc)
    {
        return doc.GetTextBySelector("section.book-detail h1")
               ?? doc.GetTextBySelector("h1.header")
               ?? doc.GetTextBySelector("h1")
               ?? doc.GetTextBySelector("title");
    }

    private static string GetAnnotation(HtmlDocument doc)
    {
        return doc.QuerySelector("div.book-description-copy")?.InnerHtml
               ?? doc.GetTextBySelector("p.book-hero-summary");
    }

    private IEnumerable<Author> GetAuthors(HtmlDocument doc)
    {
        var authors = new List<Author>();
        foreach (var node in doc.QuerySelectorAll("a.book-credit-chip.is-author"))
        {
            var name = node.GetTextBySelector("strong");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var href = node.Attributes["href"]?.Value;
            authors.Add(string.IsNullOrWhiteSpace(href) ? new Author(name) : new Author(name, SystemUrl.MakeRelativeUri(href)));
        }

        if (authors.Count == 0)
        {
            authors.Add(new Author("RanobeHub"));
        }

        return authors;
    }

    private Task<TempFile> GetCover(HtmlDocument doc, Uri bookUri)
    {
        var imagePath = doc.QuerySelector("img.book-poster-gallery-image")?.Attributes["src"]?.Value
                        ?? doc.QuerySelector("div.poster-slider img")?.Attributes["data-src"]?.Value;
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return Task.FromResult(default(TempFile));
        }

        var imageUri = bookUri.MakeRelativeUri(WebUtility.HtmlDecode(imagePath));
        if (imageUri.AbsolutePath.Equals("/_next/image", StringComparison.OrdinalIgnoreCase))
        {
            var originalUrl = imageUri.GetQueryParameter("url");
            if (!string.IsNullOrWhiteSpace(originalUrl))
            {
                imageUri = bookUri.MakeRelativeUri(originalUrl);
            }
        }

        return SaveImage(imageUri);
    }
}
