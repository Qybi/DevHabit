using System.Security.Cryptography;
using System.Text;
using DevHabit.Api.Services;

namespace DevHabit.Api.Middleware;

public sealed class ETagMiddleware(RequestDelegate next)
{
    // comments written by me, code is copied and kept for reference
    // This is a computed on-the-fly and body-based ETag: the response is buffered and hashed on every request.
    // The last computed ETag per path is cached in InMemoryETagStore (process memory only: lost on restart, not shared across instances).
    // GET + If-None-Match compares with the freshly computed hash (-> 304), PUT/PATCH + If-Match compares with the cached one (-> 412).
    // Trade-off: the action, DB query and serialization still run in full, so a 304 saves bandwidth only, not server work.
    // other approaches would be simply compose the etag with something like the hash of record Id + updatedAt/sql server rowversion/psql xmin/custom version column, or directly save the hash in a separate column
    // probably best generalist approach would be to have etag = $"{id}-{rowversion}" imho
    // (rowversion is SQL Server only, on Postgres the equivalent is xmin; both are bumped by the DB itself on every update,
    // so unlike updatedAt they can't be forgotten or collide within the same tick. Collections need an aggregate, e.g. max version + count)

    // methods that modify an existing resource: only these are checked against If-Match (optimistic concurrency).
    // DELETE could qualify too, but CanSkipETag bypasses it before the check is reached
    private static readonly string[] ConcurrencyCheckMethods =
    [
        HttpMethods.Put,
        HttpMethods.Patch
    ];

    public async Task InvokeAsync(HttpContext context, InMemoryETagStore etagStore)
    {
        // POST (creates, nothing to compare yet) and DELETE (no body to tag) bypass the middleware.
        // GET, PUT, PATCH go through: GET for tagging/304, PUT/PATCH for the If-Match check.
        // Only 200 + JSON responses get tagged, and PUT/PATCH here return 204, so they're never tagged (see the If-Match notes below)
        if (CanSkipETag(context))
        {
            await next(context);

            return;
        }

        // resource path, used as the store key
        // note: Path excludes the query string, so /habits?page=1 and /habits?page=2 share the same key
        string resourceUri = context.Request.Path.Value!;
        // ETag the client already has from a previous response, if any
        // quotes are stripped to compare with the raw hash. Only the first header value is read and W/ (weak) ETags aren't handled,
        // so a list like "a", "b" or a weak W/"a" will never match
        string? ifNoneMatch = context.Request.Headers.IfNoneMatch.FirstOrDefault()?.Replace("\"", "");

        // ETag of the version the client based its edit on ("update this only if it's still the version I saw").
        // Same parsing limits as If-None-Match; also If-Match: * (RFC: "any current version") becomes "*" and never matches -> wrong 412
        string? ifMatch = context.Request.Headers.IfMatch.FirstOrDefault()?.Replace("\"", "");

        // Optimistic concurrency check, done BEFORE the action runs.
        // Why before: once the controller executes, the DB is already updated; a 412 afterwards would be too late to prevent the lost update.
        // Opt-in: no If-Match header -> no check, the update goes through (to enforce it you'd return 428 Precondition Required instead)
        if (ConcurrencyCheckMethods.Contains(context.Request.Method) && !string.IsNullOrEmpty(ifMatch))
        {
            // last ETag served by a GET on this path.
            // note: GetETag uses GetOrAdd, so this read also inserts an empty entry for unknown paths (store grows on every PUT to an unseen path)
            string currentETag = etagStore.GetETag(resourceUri);

            // empty -> nothing known about this resource (never GET'd, or app restarted): the check is skipped and the update is allowed.
            // Lenient by design: the server can't prove the client is stale, so it doesn't block it.
            // note: check-then-act is not atomic; two concurrent PUTs carrying the same ETag can both pass before either one writes.
            // A DB version column (xmin/rowversion) used in the UPDATE's WHERE clause closes that gap.
            // a successful PUT/PATCH returns 204 (never tagged), so after the write the cached ETag is replaced with a sentinel,
            // see the invalidation block in the try below. Otherwise a second PUT with the same, now stale, ETag would still match and pass
            // note: the key is the path only, but the body (and so the hash) also depends on Accept (HATEOAS vs plain JSON) and ?fields=,
            // so the last GET wins, so a client holding an ETag from a differently-shaped GET gets a false 412
            if (!string.IsNullOrWhiteSpace(currentETag) && ifMatch != currentETag)
            {
                // client edited an outdated version -> 412 Precondition Failed; the action never runs.
                // The client should GET again (new ETag), merge its changes and retry
                context.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
                context.Response.ContentLength = 0;
                return;
            }
        }

        // Save a reference (not a copy) to the original response stream, the one Kestrel sends to the client.
        // Why: that stream is write-only and forward-only, and once bytes are written the headers are committed,
        // so we could no longer hash the body, add the ETag header or switch to 304. We need it back later to restore it and flush into it
        Stream originalStream = context.Response.Body;
        // swap Response.Body for a MemoryStream so downstream writes (controller, serializer) are buffered instead of sent
        using var memoryStream = new MemoryStream();
        context.Response.Body = memoryStream;

        try
        {
            // execute the downstream chain logic: the controller writes the whole response into memoryStream
            await next(context);

            // successful write: invalidate the cached ETag so any ETag a client holds is now stale.
            // Why a sentinel and not RemoveETag: an empty entry skips the If-Match check, so stale PUTs would pass again.
            // Why here and not in controllers: one place covers every PUT/PATCH endpoint (Habits, Tags, Entries...).
            // The client must GET again to receive a fresh ETag before its next write
            if (ConcurrencyCheckMethods.Contains(context.Request.Method) &&
                context.Response.StatusCode is >= 200 and < 300)
            {
                etagStore.SetETag(resourceUri, Guid.NewGuid().ToString("N"));
            }

            // checks for 200 status and json responses (errors, 204, files, etc. pass through untouched)
            if (IsETaggableResponse(context))
            {
                // rewind to the start: after the controller wrote, the position is at the end, so reading would return nothing
                memoryStream.Position = 0;
                // read the buffered response body
                byte[] responseBody = await GetResponseBody(memoryStream);
                // hash the response body and use it as an ETag: same content -> same hash, so the hash acts as the resource version
                string etag = GenerateETag(responseBody);

                // cache the ETag per resource path, read by the If-Match check on later PUT/PATCH requests
                etagStore.SetETag(resourceUri, etag);
                // ETags must be quoted strings (RFC 9110)
                context.Response.Headers.ETag = $"\"{etag}\"";
                // restore the real stream so what is written from now on reaches the client
                context.Response.Body = originalStream;

                // client copy is still current -> 304 Not Modified with no body, the client reuses its cached copy
                // (headers like ETag are still sent, the buffered body is simply discarded)
                if (context.Request.Method == HttpMethods.Get && ifNoneMatch == etag)
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                    context.Response.ContentLength = 0;
                    return;
                }
            }

            // flush the buffered body to the real stream (both tagged 200s and untagged responses)
            memoryStream.Position = 0;
            await memoryStream.CopyToAsync(originalStream, CancellationToken.None);
        }
        finally
        {
            // always put the real stream back, on every path (return, untagged response, exception).
            // Why: memoryStream is disposed when the method exits; if Response.Body still pointed at it, any outer middleware
            // writing afterwards (e.g. UseExceptionHandler writing problem details after a throw) would hit a disposed stream.
            // On a throw the partial body in memoryStream is discarded, so the error response starts clean.
            // Runs before the `using` disposal, because the using scope is the whole method and the finally is nested inside it
            context.Response.Body = originalStream;
        }
    }

    private static bool IsETaggableResponse(HttpContext context)
    {
        // 200 only: 304/4xx/5xx shouldn't change the stored version, 204 has no body to hash.
        // "json" match covers both application/json and vendor types like application/vnd.dev-habit.hateoas+json
        return context.Response.StatusCode == StatusCodes.Status200OK &&
               (context.Response.Headers.ContentType
                   .FirstOrDefault()?
                   .Contains("json", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static async Task<byte[]> GetResponseBody(MemoryStream memoryStream)
    {
        // leaveOpen: disposing the reader must not dispose memoryStream, it's still needed to copy the body to the client
        using var reader = new StreamReader(memoryStream, leaveOpen: true);
        memoryStream.Position = 0;

        // note: the bytes -> string -> bytes round trip is unnecessary, memoryStream.ToArray() returns the same bytes
        string content = await reader.ReadToEndAsync();

        return Encoding.UTF8.GetBytes(content);
    }

    private static string GenerateETag(byte[] content)
    {
        // SHA512 is overkill (no security need, just change detection): MD5/xxHash would be cheaper and give a shorter header
        byte[] hash = SHA512.HashData(content);

        return Convert.ToHexString(hash);
    }

    private static bool CanSkipETag(HttpContext context)
    {
        return context.Request.Method == HttpMethods.Post ||
               context.Request.Method == HttpMethods.Delete;
    }
}
