# 01 - Add expand to DataShapingService

**Status:** proposed, not started
**Touches:** `DataShapingService`, `HabitsController`, `TagsController`, `HabitsQueryParameters`, `HabitWithTagsDto`, `HabitQueries`

## Current state

- [`DataShapingService`](../src/DevHabit.Api/Services/DataShapingService.cs) keeps or drops **top-level** properties of an
  already loaded DTO, in memory, through reflection. `frequency` returns the whole nested object, `frequency.type` is
  rejected by `Validate<T>`.
- `GET /habits` projects to `HabitDto` (no tags) and shapes it with `fields`.
- `GET /habits/{id}` always projects to `HabitWithTagsDto`, so the tags are **always** joined
  (`Tags = h.Tags.Select(t => t.Name).ToArray()`), then shapes it with `fields`.
- `GET /tags` and `GET /tags/{id}` shape `TagDto` with the OData-style `$select` (Scrima ignores it, the controller
  reads it as a plain query string value).

## Problems

1. The client can't choose whether related data is loaded: tags always come with a single habit and never with the
   list. `fields` can only hide them after the join already ran.
2. Tags are a `string[]` of names: no id, so calling `DELETE /habits/{habitId}/tags/{tagId}` needs a second request
   to resolve the id.
3. No way to shape inside a related resource (e.g. only `id,name` of each tag).
4. `fields` is parsed three times (`ShapeData`, `ShapeCollectionData`, `Validate`) with a plain `Split(',')`, which
   can't handle nested lists such as `tags(id,name)`.

## Goal

Let the client ask for related resources and shape them in the same request:

```http
GET /habits?fields=id,name&expand=tags
GET /habits?fields=id,name&expand=tags(id,name)
GET /habits/{id}?expand=tags(name)
GET /tags?$select=id,name&$expand=habits($select=id,name)   # follow-up, needs a Tag -> Habits navigation
```

`GET /habits/h_0193...?fields=id,name&expand=tags(id,name)`:

```json
{
  "id": "h_0193...",
  "name": "Read 20 pages",
  "tags": [
    { "id": "t_0193...", "name": "learning" }
  ]
}
```

## Rules

Same semantics as OData `$select` / `$expand`:

| Request                                | Result                                                                   |
|----------------------------------------|--------------------------------------------------------------------------|
| no `expand`                            | expandable properties are **not** returned, even when `fields` is empty  |
| `expand=tags`                          | `tags` returned with all their properties                                |
| `fields=id&expand=tags`                | `id` + `tags`: an expanded property is returned even if `fields` skips it |
| `expand=tags(id,name)`                 | each tag shaped to `id,name`                                             |
| `fields=tags`                          | 400, hint: use `expand=tags`                                             |
| `expand=frequency`                     | 400, not expandable                                                      |
| `expand=tags(color)`                   | 400, nested fields validated against the element type (`TagDto`)         |
| `expand=tags(id,name` (unbalanced)     | 400                                                                      |
| `expand=TAGS`                          | ok, names are case-insensitive as today                                  |
| habit without tags + `expand=tags`     | `"tags": []`                                                             |

Max expand depth 1 for now: it avoids cycles once a `Tag -> Habits` navigation exists (`habits(tags(habits(...)))`).

## Design

### 1. Parse once into a tree

```csharp
public sealed record ShapingRequest(
    IReadOnlySet<string> Fields,                          // empty = all non-expandable properties
    IReadOnlyDictionary<string, ShapingRequest> Expand);  // key = expandable property name

public static class ShapingRequestParser
{
    // fields: "id,name"
    // expand: "tags" | "tags(id,name)" | "tags($select=id,name)"
    public static bool TryParse(string? fields, string? expand, out ShapingRequest request, out string? error);
}
```

- The splitter must be **depth-aware**: split on commas only at parenthesis depth 0.
- Accepting both `tags(id,name)` (habits, custom parameters) and `tags($select=id,name)` (tags, OData) lets one parser
  serve both controllers.
- Sets and dictionaries use `StringComparer.OrdinalIgnoreCase`.

### 2. Mark expandable properties

```csharp
[AttributeUsage(AttributeTargets.Property)]
public sealed class ExpandableAttribute : Attribute;

public sealed record HabitWithTagsDto
{
    // ...
    [Expandable]
    public List<TagDto>? Tags { get; init; }   // was: required string[] Tags
}
```

The reflection cache stores `(PropertyInfo Property, bool IsExpandable, Type? ElementType)` per type, so the attribute
and the element type of collections are resolved once, like the current `PropertiesCache`.

### 3. Service API

```csharp
public sealed class DataShapingService
{
    public bool Validate<T>(ShapingRequest request, out string? error);
    public ExpandoObject ShapeData<T>(T entity, ShapingRequest request);
    public List<ExpandoObject> ShapeCollectionData<T>(IEnumerable<T> entities, ShapingRequest request);
}
```

- Shaping recurses into expanded properties through a non-generic internal `Shape(object, Type, ShapingRequest)`:
  a collection is shaped element by element with the nested request, a single object is shaped once, `null` stays `null`.
- Validation recurses the same way: the nested request of `tags` is validated against `TagDto`, not `List<TagDto>`.
- `Validate` returns the failing token so the 400 can say what's wrong, e.g. `Unknown field 'color' in expand 'tags'`.
- Nested `ExpandoObject`s are camelCased by the existing Newtonsoft `CamelCasePropertyNamesContractResolver`
  (it processes dictionary keys too).

### 4. Expand drives loading, not only shaping

Shaping runs in memory on loaded DTOs. If `expand` only filtered the output, the tags would still be joined on every
request, which is problem 1. The controller picks the projection:

```csharp
bool includeTags = shaping.Expand.ContainsKey(nameof(HabitWithTagsDto.Tags));

IQueryable<HabitWithTagsDto> habitsQuery = dbContext
    .Habits
    // ...filters, ApplySort as today
    .Select(includeTags ? HabitQueries.ProjectToDtoWithTags() : HabitQueries.ProjectToDtoWithoutTags());
```

- Both GET endpoints project to `HabitWithTagsDto`, with `Tags = null` when not expanded, so a single DTO type gets
  shaped and validated. `HabitDto` stays for the `POST` response and `PATCH`.
- Prefer two separate expressions over one with a captured `bool` (`includeTags ? h.Tags.Select(...) : null`), so the
  generated SQL plainly has or lacks the join. Check it in the Npgsql traces.
- Paging + one collection projection: EF Core pages the habits in a subquery and joins the tags on the page.
  If more collections become expandable, consider `AsSplitQuery()` to avoid cartesian explosion.

### 5. Controllers

- Habits: `public string? Expand { get; init; }` in `HabitsQueryParameters`, `string? expand` in `GetHabit`.
- Tags: `[FromQuery(Name = "$expand")] string? expand`, read by hand like `$select` because Scrima ignores it.
  `TagDto` has nothing expandable yet, so any `$expand` gives 400 until the follow-up.
- Update the XML summaries of `GetHabits`, `GetTags` and `DataShapingService`.

## Breaking changes

- `GET /habits/{id}` no longer returns tags by default: clients add `expand=tags`.
- `tags` changes from `["learning"]` to `[{ "id": "t_...", "name": "learning", ... }]`.

Acceptable while there are no external clients. Otherwise ship it behind API versioning.

## Alternatives

| Option                                                        | Pros                                                                          | Cons                                                                                     |
|---------------------------------------------------------------|-------------------------------------------------------------------------------|------------------------------------------------------------------------------------------|
| `Microsoft.AspNetCore.OData` with `[EnableQuery]`             | standard; `$select`/`$expand` become a SQL projection (only requested columns are read) | replaces Scrima and the custom envelopes, needs an EDM model, doesn't fit habits' custom parameters |
| Registry like `ISortMappingDefinition` instead of an attribute | consistent with sort mapping, no attributes on DTOs, can also carry the loader | more plumbing for a single expandable property                                           |
| `GET /habits/{id}/tags` sub-resource                          | simple, cacheable                                                             | extra round trip per habit, N+1 for the list                                             |
| Keep always joining, shape only                               | no loading logic                                                              | join on every request: problem 1 stays                                                   |

## Steps (one commit each)

1. Extract parsing into `ShapingRequestParser` with the depth-aware splitter. Service behaviour unchanged.
2. Add `ExpandableAttribute` and the extended cache. `Validate`/`Shape*` accept `ShapingRequest` and recurse into expands.
3. `HabitWithTagsDto.Tags` becomes `[Expandable] List<TagDto>?`. Add the with/without tags projections.
4. Habits endpoints: `expand` parameter, projection choice, validation against `HabitWithTagsDto`.
5. Tags endpoints: `$expand` wired to the same validation.
6. Add the rules table above as requests in `DevHabit.Api.http`. It still holds the template `weatherforecast` call,
   and there's no test project yet.

## Follow-ups (out of scope)

- `Tag -> Habits` navigation (`HasMany(h => h.Tags).WithMany(t => t.Habits)` in `HabitConfiguration`) to support
  `GET /tags?$expand=habits`, with the depth limit enforced.
- Nested selection on owned objects (`fields=frequency(type)`) can reuse `ShapingRequest`. Owned types are in the
  same row, so it's output trimming only, no loading change.
- Reading only the requested columns from the database: needs a dynamic projection instead of in-memory shaping.
