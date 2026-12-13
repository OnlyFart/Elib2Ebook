using System.Text.Json.Serialization;

namespace Elib2Ebook.ExternalServices.RanobeHub.Types;

internal class RanobeHubChaptersResponse
{
    [JsonPropertyName("items")]
    public RanobeHubChapter[] Items { get; set; }

    [JsonPropertyName("nextOffset")]
    public int? NextOffset { get; set; }
}
