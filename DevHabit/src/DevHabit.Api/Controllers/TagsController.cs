using System.Dynamic;
using System.Net.Mime;
using DevHabit.Api.Database;
using DevHabit.Api.DTO.Common;
using DevHabit.Api.DTOs.Common;
using DevHabit.Api.DTOs.Habits;
using DevHabit.Api.DTOs.Tags;
using DevHabit.Api.Entities;
using DevHabit.Api.Services;
using DevHabit.Api.Settings;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Scrima.Core.Query;
using Scrima.EntityFrameworkCore;
using Scrima.OData.AspNetCore;

namespace DevHabit.Api.Controllers;

[EnableRateLimiting("default")]
[ApiController]
[Route("tags")]
[Authorize(Roles = $"{Roles.Member}")]
[Produces(
    MediaTypeNames.Application.Json,
    CustomMediaTypeNames.Application.JsonV1,
    CustomMediaTypeNames.Application.HateoasJson,
    CustomMediaTypeNames.Application.HateoasJsonV1)]
public sealed class TagsController(
    ApplicationDbContext dbContext,
    LinkService linkService,
    UserContext userContext) : ControllerBase
{
    // OData options carried over to the collection's page links ($skip/$top are recomputed)
    private static readonly string[] PassThroughQueryOptions = ["$filter", "$orderby", "$search", "$select"];

    /// <summary>
    /// OData-style querying via Scrima.
    /// e.g. GET /tags?$filter=contains(name,'dev')&amp;$orderby=createdAtUtc desc&amp;$top=5&amp;$skip=5&amp;$search=net
    /// Filtering: client-built $filter expression (OData operators/functions) translated to a LINQ Where on the TagDto projection;
    ///     $search matches name/description (case-insensitive ILIKE).
    /// Sorting: $orderby on TagDto properties (nested with '/', asc/desc lowercase), validated by Scrima while binding,
    /// so no sort mapping is needed; defaults to name when $orderby is missing.
    /// Pagination: $skip/$top (default top 10, max 100, see AddODataQuery); the count is always computed.
    /// Data shaping: $select=id,name (OData-style name). Add behaviour to Scrima with $select, handled by the same DataShapingService used by the HabitsController.
    /// </summary>
    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, VaryByHeader = "Accept")]
    public async Task<ActionResult<ODataPaginationResult<ExpandoObject>>> GetTags(
        [FromQuery] ODataQuery<TagDto> query,
        [FromQuery(Name = "$select")] string? select,
        DataShapingService dataShapingService,
        [FromHeader] AcceptHeaderDto acceptHeader,
        IOptions<TagsOptions> options,
        CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        // Scrima parses any long: negative values would reach Postgres as OFFSET/LIMIT
        if (query.Skip < 0 || query.Top < 1)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: "The provided pagination isn't valid: $skip must be >= 0 and $top must be >= 1");
        }

        // Scrima ignores unknown query options, so an invalid $select must be rejected here
        if (!dataShapingService.Validate<TagDto>(select))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"The provided $select fields aren't valid: '{select}'");
        }

        IQueryable<TagDto> tagsQuery = dbContext
            .Tags
            .Where(h => h.UserId == userId)
            .Select(TagQueries.ProjectToDto());

        if (query.OrderBy is null)
        {
            tagsQuery = tagsQuery.OrderBy(t => t.Name);
        }

        QueryResult<TagDto> result = await tagsQuery.ToQueryResultAsync(
            query,
            // $search: Scrima binds the search text as the second lambda argument
            (t, search) => EF.Functions.ILike(t.Name, "%" + search + "%") ||
                           t.Description != null && EF.Functions.ILike(t.Description, "%" + search + "%"),
            cancellationToken);

        var tags = result.Results.ToList();
        bool includeLinks = acceptHeader.IncludeLinks;

        var paginationResult = new ODataPaginationResult<ExpandoObject>
        {
            // links built from the full DTO: $select may have removed the id from the shaped item
            Items = dataShapingService.ShapeCollectionData(
                tags,
                select,
                includeLinks ? t => CreateLinksForTag(t.Id, select) : null),
            Skip = query.Skip ?? 0,
            // effective values after DefaultTop/MaxTop; no limit configured => everything is returned
            Top = query.Top ?? tags.Count,
            TotalCount = result.Count ?? tags.Count
        };

        if (includeLinks)
        {
            // TotalCount is the user's whole tag count (not the page size): the create link depends on it.
            // Only the link is hidden: CreateTag doesn't enforce the limit (same as the course solution)
            paginationResult.Links = CreateLinksForTags(
                paginationResult.Skip,
                paginationResult.Top,
                paginationResult.HasNextPage,
                paginationResult.HasPreviousPage,
                canCreate: paginationResult.TotalCount < options.Value.MaxAllowedTags);
        }

        return Ok(paginationResult);
    }

    [HttpGet("{id}")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, VaryByHeader = "Accept")]
    public async Task<ActionResult<ExpandoObject>> GetTag(
        string id, 
        [FromQuery(Name = "$select")] string? select, 
        DataShapingService dataShapingService, 
        [FromHeader] AcceptHeaderDto acceptHeader, 
        CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        if (!dataShapingService.Validate<TagDto>(select))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: $"The provided $select fields aren't valid: '{select}'");
        }

        TagDto? tag = await dbContext
            .Tags
            .Where(h => h.Id == id && h.UserId == userId)
            .Select(TagQueries.ProjectToDto())
            .FirstOrDefaultAsync(cancellationToken);

        if (tag is null)
        {
            return NotFound();
        }

        ExpandoObject shapedTag = dataShapingService.ShapeData(tag, select);

        if (acceptHeader.IncludeLinks)
        {
            shapedTag.TryAdd("links", CreateLinksForTag(id, select));
        }

        return Ok(shapedTag);
    }

    /// <summary>
    /// Returns the created tag as an ExpandoObject (like GetTag) instead of adding a Links property to TagDto:
    /// TagDto is the Scrima query model and the DataShapingService/$select target, so a Links property there
    /// would become a filterable/selectable field.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<ExpandoObject>> CreateTag(
        CreateTagDto createTagDto,
        [FromHeader] AcceptHeaderDto acceptHeader,
        IValidator<CreateTagDto> validator,
        ProblemDetailsFactory problemDetailsFactory,
        DataShapingService dataShapingService,
        CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        ValidationResult validationResult = await validator.ValidateAsync(createTagDto, cancellationToken);

        if (!validationResult.IsValid)
        {
            ProblemDetails problem = problemDetailsFactory.CreateProblemDetails(
                HttpContext,
                StatusCodes.Status400BadRequest);
            problem.Extensions.Add("errors", validationResult.ToDictionary());

            return BadRequest(problem);
        }

        Tag tag = createTagDto.ToEntity(userId);

        if (await dbContext.Tags.AnyAsync(t => t.UserId == userId && t.Name == tag.Name, cancellationToken))
        {
            return Problem(
                detail: $"The tag '{tag.Name}' already exists",
                statusCode: StatusCodes.Status409Conflict);
        }

        dbContext.Tags.Add(tag);

        await dbContext.SaveChangesAsync(cancellationToken);

        TagDto tagDto = tag.ToDto();

        ExpandoObject shapedTag = dataShapingService.ShapeData(tagDto, null);

        if (acceptHeader.IncludeLinks)
        {
            shapedTag.TryAdd("links", CreateLinksForTag(tagDto.Id, null));
        }

        return CreatedAtAction(nameof(GetTag), new { id = tagDto.Id }, shapedTag);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult> UpdateTag(string id, UpdateTagDto updateTagDto, CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId, cancellationToken);

        if (tag is null)
        {
            return NotFound();
        }

        if (await dbContext.Tags.AnyAsync(
          t => t.UserId == userId && t.Id != id && t.Name == updateTagDto.Name,
          cancellationToken))
        {
            return Problem(
                detail: $"The tag '{updateTagDto.Name}' already exists",
                statusCode: StatusCodes.Status409Conflict);
        }

        tag.UpdateFromDto(updateTagDto);

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<ActionResult> DeleteTag(string id, CancellationToken cancellationToken)
    {
        string? userId = await userContext.GetUserIdAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId, cancellationToken);

        if (tag is null)
        {
            return NotFound();
        }

        dbContext.Tags.Remove(tag);

        await dbContext.SaveChangesAsync(cancellationToken);

        return NoContent();
    }

    private List<LinkDto> CreateLinksForTags(long skip, long top, bool hasNextPage, bool hasPreviousPage, bool canCreate)
    {
        List<LinkDto> links =
        [
            CreatePageLink("self", skip, top)
        ];

        if (canCreate)
        {
            links.Add(linkService.Create(nameof(CreateTag), "create", HttpMethods.Post));
        }

        if (hasNextPage)
        {
            links.Add(CreatePageLink("next-page", skip + top, top));
        }

        if (hasPreviousPage)
        {
            links.Add(CreatePageLink("previous-page", Math.Max(0, skip - top), top));
        }

        return links;
    }

    // OData options aren't bound to a DTO and '$' names can't be anonymous object members:
    // copy the client's options from the query string and override only $skip/$top
    private LinkDto CreatePageLink(string rel, long skip, long top)
    {
        var values = new RouteValueDictionary
        {
            ["$skip"] = skip,
            ["$top"] = top
        };

        foreach (string option in PassThroughQueryOptions)
        {
            if (Request.Query.TryGetValue(option, out StringValues value))
            {
                values[option] = value.ToString();
            }
        }

        return linkService.Create(nameof(GetTags), rel, HttpMethods.Get, values);
    }

    private List<LinkDto> CreateLinksForTag(string id, string? select)
    {
        List<LinkDto> links =
        [
            linkService.Create(nameof(GetTag), "self", HttpMethods.Get, new RouteValueDictionary
            {
                ["id"] = id,
                ["$select"] = select
            }),
            linkService.Create(nameof(UpdateTag), "update", HttpMethods.Put, new { id }),
            linkService.Create(nameof(DeleteTag), "delete", HttpMethods.Delete, new { id })
        ];

        return links;
    }
}
