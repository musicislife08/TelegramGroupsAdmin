namespace TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

/// <summary>
/// Whether and how a failed job runs again. Each wait is twice the previous one.
/// </summary>
public record JobRetrySettings
{
    public bool Enabled { get; set; }

    /// <summary>Runs after the first failed one, before giving up.</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Wait before the first retry.</summary>
    public int FirstDelaySeconds { get; set; } = 10;
}
