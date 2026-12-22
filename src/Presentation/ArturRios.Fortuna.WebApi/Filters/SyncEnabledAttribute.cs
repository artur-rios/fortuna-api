using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     The local copy routes exist only while the server offers local copies (<c>FORTUNA_SYNC_ENABLED</c>, FR-SY-19):
///     otherwise they answer 404 with <see cref="SyncMessages.LocalCopiesDisabled" />. A resource filter, so the 404 comes
///     before model binding and every action filter (<c>[AllowedQuery]</c>, the model-state 400): a route that does not
///     exist has no query to refuse. The subscription gate is middleware and answers before it. The OpenAPI document
///     lists the 404 (<c>ErrorSource.LocalCopies</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SyncEnabledAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (context.HttpContext.RequestServices.GetRequiredService<SyncOptions>().Enabled)
        {
            return;
        }

        context.Result = new NotFoundObjectResult(DataOutput<object?>.New.WithError(SyncMessages.LocalCopiesDisabled));
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
