using DevHabit.Api.Database;
using DevHabit.Api.DTOs.Common;
using DevHabit.Api.DTOs.Habits;
using DevHabit.Api.DTOs.Tags;
using DevHabit.Api.Entities;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Scrima.Core.Query;
using Scrima.EntityFrameworkCore;
using Scrima.OData.AspNetCore;

namespace DevHabit.Api.Controllers;

[ApiController]
[Route("tags")]
public sealed class TagsController(ApplicationDbContext dbContext) : ControllerBase
{
    /// <summary>
    /// OData-style querying via Scrima.
    /// e.g. GET /tags?$filter=contains(name,'dev')&amp;$orderby=createdAtUtc desc&amp;$top=5&amp;$skip=5&amp;$search=net
    /// Filtering: client-built $filter expression (OData operators/functions) translated to a LINQ Where on the TagDto projection;
    ///     $search matches name/description (case-insensitive ILIKE).
    /// Sorting: $orderby on TagDto properties (nested with '/', asc/desc lowercase), validated by Scrima while binding,
    /// so no sort mapping is needed; defaults to name when $orderby is missing.
    /// Pagination: $skip/$top (default top 10, max 100, see AddODataQuery); the count is always computed.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<ODataPaginationResult<TagDto>>> GetTags(
        [FromQuery] ODataQuery<TagDto> query,
        CancellationToken cancellationToken)
    {
        // Scrima parses any long: negative values would reach Postgres as OFFSET/LIMIT
        if (query.Skip < 0 || query.Top < 1)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                detail: "The provided pagination isn't valid: $skip must be >= 0 and $top must be >= 1");
        }

        IQueryable<TagDto> tagsQuery = dbContext
            .Tags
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

        var paginationResult = new ODataPaginationResult<TagDto>
        {
            Items = tags,
            Skip = query.Skip ?? 0,
            // effective values after DefaultTop/MaxTop; no limit configured => everything was returned
            Top = query.Top ?? tags.Count,
            TotalCount = result.Count ?? tags.Count
        };

        return Ok(paginationResult);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<TagDto>> GetTag(string id)
    {
        TagDto? tag = await dbContext
            .Tags
            .Where(h => h.Id == id)
            .Select(TagQueries.ProjectToDto())
            .FirstOrDefaultAsync();

        if (tag is null)
        {
            return NotFound();
        }

        return Ok(tag);
    }

    [HttpPost]
    public async Task<ActionResult<TagDto>> CreateTag(
        CreateTagDto createTagDto,
        IValidator<CreateTagDto> validator,
        ProblemDetailsFactory problemDetailsFactory)
    {
        ValidationResult validationResult = await validator.ValidateAsync(createTagDto);

        if (!validationResult.IsValid)
        {
            ProblemDetails problem = problemDetailsFactory.CreateProblemDetails(
                HttpContext,
                StatusCodes.Status400BadRequest);
            problem.Extensions.Add("errors", validationResult.ToDictionary());

            return BadRequest(problem);
        }

        Tag tag = createTagDto.ToEntity();

        if (await dbContext.Tags.AnyAsync(t => t.Name == tag.Name))
        {
            return Problem(
                detail: $"The tag '{tag.Name}' already exists",
                statusCode: StatusCodes.Status409Conflict);
        }

        dbContext.Tags.Add(tag);

        await dbContext.SaveChangesAsync();

        TagDto tagDto = tag.ToDto();

        return CreatedAtAction(nameof(GetTag), new { id = tagDto.Id }, tagDto);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult> UpdateTag(string id, UpdateTagDto updateTagDto)
    {
        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(h => h.Id == id);

        if (tag is null)
        {
            return NotFound();
        }

        tag.UpdateFromDto(updateTagDto);

        await dbContext.SaveChangesAsync();

        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<ActionResult> DeleteTag(string id)
    {
        Tag? tag = await dbContext.Tags.FirstOrDefaultAsync(h => h.Id == id);

        if (tag is null)
        {
            return NotFound();
        }

        dbContext.Tags.Remove(tag);

        await dbContext.SaveChangesAsync();

        return NoContent();
    }
}
