using Microsoft.Extensions.Logging;

namespace TelegramGroupsAdmin.UnitTests.TestHelpers;

/// <summary>One log call recorded by <see cref="CapturingLogger{T}"/>: its level and formatted message.</summary>
public sealed record CapturedLogEntry(LogLevel Level, string Message);
