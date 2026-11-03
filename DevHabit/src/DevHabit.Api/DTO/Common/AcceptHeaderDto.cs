using DevHabit.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace DevHabit.Api.DTOs.Common;

public record AcceptHeaderDto
{
    [FromHeader(Name = "Accept")]
    public string? Accept { get; init; }

    // Accept can list several media types ("application/vnd.dev-habit.hateoas+json, application/json;q=0.9"):
    // links are included when any of them is a hateoas one, e.g. vnd.dev-habit.hateoas(.2)+json
    public bool IncludeLinks =>
        !string.IsNullOrWhiteSpace(Accept) &&
        MediaTypeHeaderValue.TryParseList([Accept], out IList<MediaTypeHeaderValue>? mediaTypes) &&
        mediaTypes.Any(m =>
            m.SubTypeWithoutSuffix.HasValue &&
            m.SubTypeWithoutSuffix.Value.Contains(CustomMediaTypeNames.Application.HateoasSubType));
}
