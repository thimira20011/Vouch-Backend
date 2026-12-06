using System.Security.Claims;
using Vouch.Application.Features.Matching;

namespace Vouch.Api.Endpoints;

public static class MatchEndpoints
{
    public static IEndpointRouteBuilder MapMatchEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/matches").WithTags("Matchmaking & Reflections").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapGet("/today", async (ClaimsPrincipal principal, IMatchService matchService, CancellationToken ct) =>
        {
            var userIdStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(userIdStr, out var userId)) return Results.Unauthorized();

            var response = await matchService.GetTodayConnectionAsync(userId, ct);
            return Results.Ok(response);
        })
        .WithName("GetTodayConnection")
        .WithSummary("Get 1 daily match OR No Match Today with Daily Reflection");

        group.MapPost("/{matchId:guid}/respond", async (Guid matchId, RespondMatchRequest request, ClaimsPrincipal principal, IMatchService matchService, CancellationToken ct) =>
        {
            var userIdStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(userIdStr, out var userId)) return Results.Unauthorized();

            var response = await matchService.RespondToMatchAsync(userId, matchId, request.Accept, ct);
            return Results.Ok(response);
        })
        .RequireRateLimiting("auth_standard")
        .WithName("RespondToMatch")
        .WithSummary("Accept or decline today's connection (returns explicit pending/mutual/rejected state and conversation ID)");

        group.MapPost("/campus/{campusId:guid}/generate-daily", async (Guid campusId, ClaimsPrincipal principal,
            Vouch.Application.Common.Interfaces.IApplicationDbContext db, IMatchService matchService, CancellationToken ct) =>
        {
            await Vouch.Infrastructure.Security.ResourceAccess.RequireArchitectAsync(db,
                Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!), campusId, ct);
            await matchService.GenerateDailyMatchesForCampusAsync(campusId, ct);
            return Results.Ok(new { message = "Daily matches generated successfully for campus." });
        })
        .RequireRole("Architect")
        .WithName("GenerateDailyMatches")
        .WithSummary("Architect trigger to compute 24-hour cycle matches");

        return app;
    }

    private static RouteHandlerBuilder RequireRole(this RouteHandlerBuilder builder, string role)
    {
        return builder.RequireAuthorization(policy => policy.RequireRole(role));
    }
}
