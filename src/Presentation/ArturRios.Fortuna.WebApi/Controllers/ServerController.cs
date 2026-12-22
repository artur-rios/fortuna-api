using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Output;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/server")]
public sealed class ServerController : FortunaController
{
    /// <summary>Whether payments are on and the plans with their prices (UC-83); a client may keep it five minutes.</summary>
    [AllowAnonymous]
    [HttpGet]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any)]
    public async Task<ActionResult<DataOutput<ServerQueryOutput?>>> Get() =>
        await QueryAsync<GetServerQuery, ServerQueryOutput>(new GetServerQuery());
}
