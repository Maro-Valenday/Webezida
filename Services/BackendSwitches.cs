using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;

namespace Webezida.Services;

/// <summary>Runtime on/off switches for the LLM backends (TASK.md sections 10-12).
///
/// Defaults: OmniRoute/LLM = ON, OpenCode = OFF. A switch set to OFF means the backend
/// is neither started nor used: the lifecycles refuse to spawn/keep a process and the
/// gateway chain refuses to call anything, so the pipeline reports an honest
/// "LLM unavailable" instead of silently producing a fake draft.
///
/// Singleton + in-memory mirror of the AppSettings table: readable from scoped services
/// (pipeline, chain) AND from singleton lifecycle services without leaking a DbContext.
/// Writes go through SetAsync (DB + memory) from an admin request scope.
///
/// NOTE: the image-engine switches that used to live here are gone. Webezida no longer
/// generates images (TASK.md v5) - the image block is search only, so there is nothing
/// to switch off any more.</summary>
public sealed class BackendSwitches
{
    public const string LlmKey = "llm.enabled";
    public const string OpenCodeKey = "opencode.enabled";

    public const string LlmOffMessage =
        "LLM недоступен: бэкенд отключён в админке (OmniRoute/LLM = Disabled)";
    public const string OpenCodeOffMessage =
        "OpenCode недоступен: бэкенд отключён в админке (OpenCode = Disabled)";

    private readonly ConcurrentDictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>(key, default) pairs materialized on first load so the admin always sees a value.</summary>
    private static readonly (string Key, string Value)[] Defaults =
    [
        (LlmKey, "true"),
        (OpenCodeKey, "false")
    ];

    public bool LlmEnabled => GetBool(LlmKey, true);
    public bool OpenCodeEnabled => GetBool(OpenCodeKey, false);

    public string Get(string key) => _values.TryGetValue(key, out var v) ? v : "";
    public string GetString(string key, string fallback) =>
        _values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

    public bool GetBool(string key, bool fallback = false) =>
        _values.TryGetValue(key, out var v) && bool.TryParse(v?.Trim(), out var b) ? b : fallback;

    public void Set(string key, string value) => _values[key] = value;

    /// <summary>Everything the admin page shows under "settings".</summary>
    public object Snapshot() => _values.ToArray().OrderBy(x => x.Key)
        .Select(x => new { key = x.Key, value = x.Value })
        .ToArray();

    /// <summary>Read the persisted settings into memory and materialize the defaults.
    /// Called once at startup from Program.cs.</summary>
    public async Task LoadAsync(IServiceProvider root)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var row in await db.Settings.AsNoTracking().ToListAsync())
            _values[row.Key] = row.Value;
        foreach (var (key, value) in Defaults)
            if (!_values.ContainsKey(key)) _values[key] = value;
    }

    /// <summary>Toggle a backend: persist the value and mirror it in memory.</summary>
    public async Task<bool> SetAsync(AppDbContext db, string key, bool value,
        CancellationToken ct = default)
    {
        var v = value ? "true" : "false";
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
            db.Settings.Add(new Models.AppSetting { Key = key, Value = v, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.Value = v;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        _values[key] = v;
        return value;
    }

    /// <summary>Persist a plain string setting and mirror it in memory.
    /// The same rules as <see cref="SetAsync"/>, only the value type differs.</summary>
    public async Task<string> SetStringAsync(AppDbContext db, string key, string? value,
        CancellationToken ct = default)
    {
        var v = (value ?? "").Trim();
        if (v.Length > 512) v = v[..512];
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null)
            db.Settings.Add(new Models.AppSetting { Key = key, Value = v, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.Value = v;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        _values[key] = v;
        return v;
    }
}
