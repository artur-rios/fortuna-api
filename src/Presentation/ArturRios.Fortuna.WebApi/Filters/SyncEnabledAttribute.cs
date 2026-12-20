using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Output;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace ArturRios.Fortuna.WebApi.Filters;

/// <summary>
///     The local copy routes exist only while the server offers local copies (<c>FORTUNA_SYNC_ENABLED</c>, FR-SY-19):
///     otherwise they answer 404 with <see cref="SyncMessages.LocalCopiesDisabled" />, before anything else of the action
///     runs. The OpenAPI document lists that 404 (<c>ErrorSource.LocalCopies</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SyncEnabledAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.HttpContext.RequestServices.GetRequiredService<SyncOptions>().Enabled)
        {
            return;
        }

        context.Result = new NotFoundObjectResult(DataOutput<object?>.New.WithError(SyncMessages.LocalCopiesDisabled));
    }
}
