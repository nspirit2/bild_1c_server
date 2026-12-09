using System.Security.Claims;
using System.Text.Json;
using BuildSystem.Application;
using BuildSystem.Infrastructure;
using Microsoft.AspNetCore.Identity;

internal static class ObservationClosureEndpoints
{
    private const int MaxBodyBytes = 1024;
    private const string Gate = "ObservationClosure:Enabled";

    internal static void MapObservationClosure(this WebApplication app)
    {
        app.MapPost("/api/test-environments/{id:guid}/observation-closures", CloseAsync)
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(IdentityConstants.ApplicationScheme)
                .RequireAuthenticatedUser());
    }

    private static async Task<IResult> CloseAsync(Guid id, HttpContext context, CancellationToken ct)
    {
        if (!context.Request.IsHttps || id == Guid.Empty) return Error(400, "InvalidObservationClosure");
        if (!context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(Gate))
            return Error(409, "ObservationClosureDisabled");
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId == Guid.Empty)
            return Error(404, "ObservationClosureNotFound");
        try
        {
            var (intent, evidence) = await ReadAsync(context.Request, ct);
            var service = new SqlObservationClosures(context.RequestServices.GetRequiredService<BuildSystemDbContext>(), true);
            var result = await service.CloseAsync(new Actor(userId, context.User.IsInRole("Administrator")), id, intent, evidence, ct);
            return Results.Ok(result);
        }
        catch (RequestRejectedException ex) when ((ex.StatusCode, ex.Code) is
            (400, "InvalidObservationClosure") or (413, "ObservationClosureBodyTooLarge") or
            (404, "ObservationClosureNotFound") or (409, "ObservationClosureMismatch"))
        { return Error(ex.StatusCode, ex.Code); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Error(503, "ObservationClosureUnavailable"); }
    }

    private static async Task<(Guid Intent, Guid Evidence)> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes) throw TooLarge();
        if (!request.HasJsonContentType() || request.Headers.ContentEncoding.Count != 0) throw Invalid();
        try
        {
            var buffer = new byte[MaxBodyBytes + 1];
            var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            if (count > MaxBodyBytes) throw TooLarge();
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            Guid intent = Guid.Empty, evidence = Guid.Empty;
            foreach (var field in json.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is not { Length: 36 } value ||
                    !Guid.TryParseExact(value, "D", out var pin) || pin == Guid.Empty) throw Invalid();
                if (field.NameEquals("expectedRestoreIntentId") && intent == Guid.Empty) intent = pin;
                else if (field.NameEquals("evidenceReceiptId") && evidence == Guid.Empty) evidence = pin;
                else throw Invalid();
            }
            return intent != Guid.Empty && evidence != Guid.Empty ? (intent, evidence) : throw Invalid();
        }
        catch (BadHttpRequestException ex) { throw ex.StatusCode == 413 ? TooLarge() : Invalid(); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { throw Invalid(); }
    }

    private static IResult Error(int status, string code) => Results.Json(new { code }, statusCode: status);
    private static RequestRejectedException Invalid() => new(400, "InvalidObservationClosure");
    private static RequestRejectedException TooLarge() => new(413, "ObservationClosureBodyTooLarge");
}
