using System.Collections.Concurrent;
using System.Dynamic;
using System.Reflection;
using DevHabit.Api.DTO.Common;

namespace DevHabit.Api.Services;

/// <summary>
/// Data shaping: lets the client choose which properties of a DTO end up in the response
/// (e.g. GET /habits?fields=id,name).
/// Works in memory on already loaded objects: the DB query still reads every column of the DTO projection,
/// only the response payload gets smaller.
/// Only top-level properties: "frequency" returns the whole nested object, "frequency.type" is rejected by <see cref="Validate{T}"/>.
/// </summary>
public sealed class DataShapingService
{
    // Reflection is slow: the public instance properties of each type are read once and cached.
    // Static, so the cache is shared by every instance (the service is registered as transient).
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertiesCache = new();

    /// <summary>
    /// Shapes a single object (used by GET /habits/{id}).
    /// </summary>
    /// <param name="entity">The object to shape, usually a DTO.</param>
    /// <param name="fields">Comma-separated property names, case-insensitive; null/empty means all properties.</param>
    /// <returns>An ExpandoObject holding only the requested properties; it serializes like a normal object.</returns>
    /// <remarks>Unknown field names are silently skipped: call <see cref="Validate{T}"/> first to answer with a 400.</remarks>
    public ExpandoObject ShapeData<T>(T entity, string? fields)
    {
        // "id, Name,,name" -> { "id", "Name" }: trimmed, empty entries removed, case-insensitive duplicates ignored
        HashSet<string> fieldsSet = fields?
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        // All public instance properties of T (from the cache after the first call)
        PropertyInfo[] propertyInfos = PropertiesCache.GetOrAdd(
            typeof(T),
            t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

        // Fields requested: keep only the matching properties.
        // Output order follows the reflection order (usually declaration order), not the order in "fields".
        if (fieldsSet.Any())
        {
            propertyInfos = propertyInfos
                .Where(p => fieldsSet.Contains(p.Name))
                .ToArray();
        }

        // ExpandoObject is a dynamic object, which lets you add properties to itself at runtime (part of System.Dynamic), that implements an IDictionary<string, object?>:
        // each key added becomes a property in the JSON (casing decided by the serializer's camelCase resolver)
        IDictionary<string, object?> shapedObject = new ExpandoObject();

        foreach (PropertyInfo propertyInfo in propertyInfos)
        {
            // Reads the property value through reflection, e.g. shapedObject["Name"] = entity.Name
            shapedObject[propertyInfo.Name] = propertyInfo.GetValue(entity);
        }

        return (ExpandoObject)shapedObject;
    }

    /// <summary>
    /// Shapes a list of objects (used by GET /habits). Same rules as <see cref="ShapeData{T}"/>.
    /// </summary>
    /// <param name="entities">The objects to shape, usually the current page of DTOs.</param>
    /// <param name="fields">Comma-separated property names, case-insensitive; null/empty means all properties.</param>
    /// <returns>One ExpandoObject per item, in the same order as <paramref name="entities"/>.</returns>
    /// <remarks>Unknown field names are silently skipped: call <see cref="Validate{T}"/> first to answer with a 400.</remarks>
    /// <remarks>
    ///     Links factory was added to support HATEOAS in GetCollection API, since we do not have a reliable way to pass the Id to the link factory otherwise, 
    ///     due to data shaping possible removal of the Id property.
    /// </remarks>
    public List<ExpandoObject> ShapeCollectionData<T>(IEnumerable<T> entities, string? fields, Func<T, List<LinkDto>>? linksFactory = null)
    {
        // Same parsing as ShapeData
        HashSet<string> fieldsSet = fields?
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        // Links aren't shaped: linksFactory adds them under "links", copying the DTO's Links property too
        // would serialize a duplicate "links" key (the camelCase resolver maps both "Links" and "links" to it).
        // Filtered after the cache, which ShapeData and Validate share.
        PropertyInfo[] propertyInfos = PropertiesCache
            .GetOrAdd(
                typeof(T),
                t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(p => p.PropertyType != typeof(List<LinkDto>))
            .ToArray();

        // The property filter is computed once and reused for every item of the list
        if (fieldsSet.Any())
        {
            propertyInfos = propertyInfos
                .Where(p => fieldsSet.Contains(p.Name))
                .ToArray();
        }

        List<ExpandoObject> shapedObjects = [];
        foreach (T entity in entities)
        {
            // One ExpandoObject per item, filled with the selected properties only
            IDictionary<string, object?> shapedObject = new ExpandoObject();

            foreach (PropertyInfo propertyInfo in propertyInfos)
            {
                shapedObject[propertyInfo.Name] = propertyInfo.GetValue(entity);
            }

            if (linksFactory is not null)
            {
                List<LinkDto> links = linksFactory(entity);
                if (links != null)
                {
                    shapedObject["links"] = links;
                }
            }

            shapedObjects.Add((ExpandoObject)shapedObject);
        }

        return shapedObjects;
    }

    /// <summary>
    /// Checks that every requested field exists as a public property of <typeparamref name="T"/> (case-insensitive).
    /// Call it before shaping, with the same DTO type that will be shaped
    /// (HabitDto for GET /habits, HabitWithTagsDto for GET /habits/{id}), so a typo becomes a 400 instead of a missing field.
    /// </summary>
    /// <param name="fields">Comma-separated property names; null/blank is valid (no shaping requested).</param>
    /// <returns>true when all fields are known, false as soon as one is not.</returns>
    public bool Validate<T>(string? fields)
    {
        // No shaping requested: nothing to validate
        if (string.IsNullOrWhiteSpace(fields))
        {
            return true;
        }

        // Same parsing as ShapeData/ShapeCollectionData
        var fieldsSet = fields
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        PropertyInfo[] propertyInfos = PropertiesCache.GetOrAdd(
            typeof(T),
            t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

        // Valid only if every requested field matches a property name; nested paths like "frequency.type" never match
        return fieldsSet.All(f => propertyInfos.Any(p => p.Name.Equals(f, StringComparison.OrdinalIgnoreCase)));
    }
}
