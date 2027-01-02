namespace TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

/// <summary>
/// Whether and how a failed job runs again. Each wait is twice the previous one.
/// </summary>
public record JobRetrySettings
{
    public const int MinRetries = 1;
    public const int MaxAllowedRetries = 10;
    public const int MinFirstDelaySeconds = 1;
    public const int MaxFirstDelaySeconds = 3600;
    public const int DefaultMaxRetries = 3;
    public const int DefaultFirstDelaySeconds = 10;

    public bool Enabled { get; set; }

    /// <summary>Runs after the first failed one, before giving up.</summary>
    public int MaxRetries { get; set; } = DefaultMaxRetries;

    /// <summary>Wait before the first retry.</summary>
    public int FirstDelaySeconds { get; set; } = DefaultFirstDelaySeconds;
}
