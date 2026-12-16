using System.ComponentModel.DataAnnotations;

namespace Webezida.Models;

/// <summary>Runtime-editable setting persisted in SQLite (TASK.md sections 10-12: LLM backend switches).
/// Secrets never live here — only non-sensitive on/off flags.</summary>
public class AppSetting
{
    public int Id { get; set; }
    [MaxLength(64)] public string Key { get; set; } = "";
    [MaxLength(512)] public string Value { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
