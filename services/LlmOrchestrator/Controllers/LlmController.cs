using System.Net;
using System.Security.Cryptography;
using System.Text;
using LlmOrchestrator.Models.Dtos;
using LlmOrchestrator.Services;
using Microsoft.AspNetCore.Mvc;

namespace LlmOrchestrator.Controllers;

[ApiController]
public sealed class LlmController(LlmClient client, IConfiguration config) : ControllerBase
{
    // Diagnostic endpoint only. Disabled without an explicit local access key.
    [HttpPost("/api/internal/llm/classify")]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> Classify([FromBody] LlmRequestDto request, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        var key = config["LlmInternal:Key"];
        if (ip is null || !IPAddress.IsLoopback(ip) || string.IsNullOrWhiteSpace(key) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key),
                Encoding.UTF8.GetBytes(Request.Headers["X-Internal-Key"].ToString())))
            return StatusCode(403);
        try { return Ok(await client.ClassifyAsync(request.Text, ct)); }
        catch (ClassificationException e) { return StatusCode(e.Status, new { code = e.Code }); }
    }
}
