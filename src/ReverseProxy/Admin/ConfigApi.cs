using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ReverseProxy.Config;

namespace ReverseProxy.Admin;

internal sealed class ConfigApi(ConfigStore store)
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/config", () => Response(store.Current));
        routes.MapPut("/api/config", (SaveRequest request) => Change(() => store.Save(request.Config, request.BasedOn)));
        routes.MapGet("/api/config/history", () => store.History());
        routes.MapGet("/api/config/export", () => Results.File(store.Export(), "application/json", "config.json"));
        routes.MapPost("/api/config/import", (ImportRequest request) => Change(() => store.Import(request.Json, request.BasedOn)));
        routes.MapPost("/api/config/restore", (RestoreRequest request) => Change(() => store.Restore(request.Id, request.BasedOn)));
    }

    private static IResult Response(ConfigSnapshot snapshot) =>
        Results.Json(new { snapshot.Config, snapshot.Version }, ConfigJson.Options);

    private static IResult Change(Func<SaveResult> save)
    {
        SaveResult result;
        try
        {
            result = save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { Message = $"The change could not be saved, so nothing has changed. {ex.Message}" },
                ConfigJson.Options, statusCode: StatusCodes.Status500InternalServerError);
        }

        if (result.Outdated)
        {
            return Results.Conflict(new { Message = "The settings were changed somewhere else in the meantime. Reload the page and make your change again." });
        }

        return result.Problems.Count > 0
            ? Results.BadRequest(new { Message = "Some settings need attention.", result.Problems })
            : Response(result.Current);
    }

    private sealed record SaveRequest(ProxyConfig Config, string BasedOn);
    private sealed record ImportRequest(string Json, string BasedOn);
    private sealed record RestoreRequest(string Id, string BasedOn);
}
