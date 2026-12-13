using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.RanobeHub.Types;

internal class RanobeHubChapterResponse
{
    [JsonPropertyName("chapter")]
    public RanobeHubChapterContent Chapter { get; set; }
}
