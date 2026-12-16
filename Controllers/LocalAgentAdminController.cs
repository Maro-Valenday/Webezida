using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;
using Webezida.Services;

namespace Webezida.Controllers;

[ApiController]
[Authorize]
[Route("api/admin/agent")]
public sealed class LocalAgentAdminController : ControllerBase
{
    private readonly LocalAgentAdapter _agent;
    private readonly LocalInferenceScheduler _scheduler;

    public LocalAgentAdminController(LocalAgentAdapter agent, LocalInferenceScheduler scheduler) { _agent = agent; _scheduler = scheduler; }

    [HttpGet("queue")]
    public async Task<IActionResult> Queue(CancellationToken ct) => Ok(await _scheduler.SnapshotAsync(ct));

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct) => Ok(await _agent.ProbeAsync(ct));

    public sealed record TestRequest(string? Prompt, string? System, int MaxTokens = 256);

    [HttpPost("test")]
    public async Task<IActionResult> Test([FromBody] TestRequest request, CancellationToken ct)
    {
        var prompt = string.IsNullOrWhiteSpace(request.Prompt)
            ? "Return JSON with keys ok and language. Set ok to true and language to ru."
            : request.Prompt;
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{request.System}\n{prompt}\n{request.MaxTokens}"));
        var key = "admin-test:" + Convert.ToHexString(keyBytes).ToLowerInvariant();
        var result = await _scheduler.ExecuteAsync(key, "admin-test", null,
            token => _agent.CompleteAsync(request.System, prompt, request.MaxTokens, token), ct);
        return result.Ok ? Ok(result) : StatusCode(StatusCodes.Status502BadGateway, result);
    }
}
