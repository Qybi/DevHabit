using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace DevHabit.Api.Services;

public static partial class CustomMediaTypeNames
{
    public static class Application
    {
        public const string JsonV1 = "application/json;v=1";
        public const string JsonV2 = "application/json;v=2";
        public const string HateoasJson = "application/vnd.dev-habit.hateoas+json";
        public const string HateoasJsonV1 = "application/vnd.dev-habit.hateoas.1+json";
        public const string HateoasJsonV2 = "application/vnd.dev-habit.hateoas.2+json";
    }

    // Matches:
    //   application/vnd.dev-habit.hateoas+json
    //   application/vnd.dev-habit.hateoas.2+json
    [GeneratedRegex(@"^application/vnd\.dev-habit\.hateoas(\.\d+)?\+json$", RegexOptions.IgnoreCase)]
    private static partial Regex HateoasMediaTypeRegex();
    public static bool IsHateoas(string? accept)
    {
        if (string.IsNullOrWhiteSpace(accept) ||
            !MediaTypeHeaderValue.TryParseList([accept], out IList<MediaTypeHeaderValue>? mediaTypes))
        {
            return false;
        }

        return mediaTypes.Any(m => HateoasMediaTypeRegex().IsMatch(m.MediaType.AsSpan()));
    }
}
