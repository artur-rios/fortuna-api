using ArturRios.Fortuna.WebApi.Filters;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     Every layer of the local copy protocol (contract §2) in one place: its middleware and its global MVC filters,
///     the only global filters the API has. OpenApiLayerAuditTests names each one with what it answers.
/// </summary>
public static class SyncProtocolExtensions
{
    public static IServiceCollection AddSyncProtocol(this IServiceCollection services)
    {
        services.Configure<MvcOptions>(mvc =>
        {
            mvc.Filters.Add<SyncRefusalExceptionFilter>();
            mvc.Filters.Add<SyncAssignedIdsFilter>(SyncAssignedIdsFilter.FilterOrder);
            mvc.Filters.Add<SyncPreconditionFilter>(SyncPreconditionFilter.FilterOrder);
            mvc.Filters.Add<SyncSupersededVersionsFilter>();
        });

        return services;
    }

    /// <summary>
    ///     Runs after the subscription gate, before authorization: a write's sync state is set before it runs, then a
    ///     replayed write is answered once (its receipt).
    /// </summary>
    public static WebApplication UseSyncProtocol(this WebApplication app)
    {
        app.UseMiddleware<SyncRequestMiddleware>();
        app.UseMiddleware<SyncReplayMiddleware>();

        return app;
    }
}
