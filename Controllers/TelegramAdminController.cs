using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

namespace Webezida.Controllers;

[ApiController]
[Authorize]
[Route("api/admin/telegram")]
public sealed class TelegramAdminController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _configuration;
    private readonly TelegramPublisher _publisher;

    public TelegramAdminController(AppDbContext db, IConfiguration configuration, TelegramPublisher publisher)
    { _db = db; _configuration = configuration; _publisher = publisher; }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var options = TelegramOptions.From(_configuration);
        var counts = await _db.TelegramPublications.AsNoTracking()
            .GroupBy(x => x.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync(ct);
        return Ok(new
        {
            enabled = options.Enabled,
            mode = options.Mode,
            configured = options.HasCredentials,
            publicBaseUrl = options.PublicBaseUrl,
            counts,
            automaticReady = options.IsAutomatic && options.HasCredentials,
            warning = options.IsAutomatic && !options.HasCredentials
                ? "Telegram automatic mode requires BotToken and ChatId" : null
        });
    }

    [HttpPost("probe")]
    public async Task<IActionResult> Probe(CancellationToken ct)
    {
        var result = await _publisher.ProbeAsync(TelegramOptions.From(_configuration), ct);
        return Ok(result);
    }

    [HttpGet("queue")]
    public async Task<IActionResult> Queue([FromQuery] int limit = 100, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        var rows = await _db.TelegramPublications.AsNoTracking().OrderByDescending(x => x.UpdatedAt).Take(limit)
            .Select(x => new
            {
                x.Id, x.NewsItemId, x.IdempotencyKey, x.Mode, x.Status, x.AttemptCount,
                x.NextAttemptAt, x.ProviderMessageId, x.LastError, x.PayloadHash, x.CreatedAt, x.UpdatedAt, x.SentAt
            }).ToListAsync(ct);
        return Ok(rows);
    }

    [HttpPost("queue/{id:int}/retry")]
    public async Task<IActionResult> Retry(int id, CancellationToken ct)
    {
        var row = await _db.TelegramPublications.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return NotFound();
        if (row.Status is TelegramPublicationStatuses.Sent or TelegramPublicationStatuses.Test)
            return Conflict(new { ok = false, error = "already delivered; idempotency prevents a duplicate" });
        row.Status = TelegramPublicationStatuses.Pending;
        row.NextAttemptAt = DateTime.UtcNow;
        row.ClaimedUntilUtc = null;
        row.LastError = null;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, row.Id, row.Status });
    }
}
