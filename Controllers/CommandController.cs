using System.Threading.Tasks;
using Coflnet.Sky.ModCommands.Services;
using Microsoft.AspNetCore.Mvc;

namespace Coflnet.Sky.ModCommands.Controllers;

[ApiController]
public class CommandController(CommandSyncService commandSyncService) : ControllerBase
{
    // Discord's /run command uses this existing route for ordinary mod sessions.
    [HttpPost("vps/execute")]
    public Task ExecuteCommand([FromBody] CommandSyncService.ExecuteRequest request)
    {
        return commandSyncService.Publish(request);
    }
}
