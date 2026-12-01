using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.Telegram.Services;

/// <summary>
/// Service for checking users against CAS (Combot Anti-Spam) database.
/// Moved from ContentDetection pipeline - CAS checks USER status, not message content.
/// Should run on user join to auto-ban known spammers before they can post.
/// </summary>
public class CasCheckService : ICasCheckService
{
    private readonly ILogger<CasCheckService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HybridCache _cache;
    private readonly IServiceScopeFactory _scopeFactory;

    /// <summary>Message of the failure thrown when the CAS API refuses the saved key (401/403).</summary>
    private const string KeyRejectedMessage = "CAS API rejected the API key";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);
    private static readonly HybridCacheEntryOptions CacheOptions = new() { Expiration = CacheDuration };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public CasCheckService(
        ILogger<CasCheckService> logger,
        IHttpClientFactory httpClientFactory,
        HybridCache cache,
        IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _scopeFactory = scopeFactory;
    }

    public async Task<CasCheckResult> CheckUserAsync(UserIdentity user, CasConfig casConfig, CancellationToken cancellationToken = default)
    {
        // Caller is responsible for checking casConfig.Enabled before calling this method

        // The CAS API refuses every request without the operator's Combot API key. Read it before
        // touching the cache: a skipped check must not be cached, so checks start as soon as a key is saved.
        string? apiKey;
        try
        {
            apiKey = await GetApiKeyAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail open like every other CAS failure: a key store problem must not break the join flow.
            _logger.LogWarning(ex, "Could not read the CAS API key; skipping check for {User}", user.ToLogDebug());
            return new CasCheckResult(false, null);
        }

        if (apiKey == null)
        {
            _logger.LogWarning("CAS is enabled but no API key is saved; skipping check for {User}", user.ToLogDebug());
            return new CasCheckResult(false, null);
        }

        // Use GetOrCreateAsync for cache-aside with stampede protection
        // Factory throws on API failure to prevent caching transient errors
        var cacheKey = $"cas_user_{user.Id}";
        try
        {
            return await _cache.GetOrCreateAsync(
                cacheKey,
                async ct => await CallCasApiAsync(user, casConfig, apiKey, ct),
                CacheOptions,
                cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("CAS API"))
        {
            // API failure - fail open (don't cache, retry next time)
            if (ex.Message == KeyRejectedMessage)
            {
                // Not a transient outage: nothing fixes this until an operator saves a valid key.
                _logger.LogError(
                    "CAS rejected the saved API key; CAS checks are failing open until a valid key is saved (check for {User} skipped)",
                    user.ToLogDebug());
            }
            else
            {
                _logger.LogWarning(ex, "CAS check failed for {User}, failing open", user.ToLogDebug());
            }
            return new CasCheckResult(false, null);
        }
    }

    /// <summary>
    /// Read the CAS API key from the encrypted key store. This service is a singleton and
    /// <see cref="IConfigService"/> is scoped, so it is resolved from a scope per check.
    /// </summary>
    private async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var configService = scope.ServiceProvider.GetRequiredService<IConfigService>();
        return await configService.GetCasApiKeyAsync(cancellationToken);
    }

    /// <summary>
    /// Call the CAS API to check if a user is banned. The key travels in the Authorization header,
    /// never in the URL, because the URL is logged.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown on API failure (non-success status, unparseable response, timeout, network error).
    /// Prevents HybridCache from caching transient errors.
    /// </exception>
    private async Task<CasCheckResult> CallCasApiAsync(UserIdentity user, CasConfig casConfig, string apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var httpClient = _httpClientFactory.CreateClient();
            var apiUrl = $"{casConfig.ApiUrl.TrimEnd('/')}/check?user_id={user.Id}";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(casConfig.Timeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (!string.IsNullOrEmpty(casConfig.UserAgent))
            {
                request.Headers.Add("User-Agent", casConfig.UserAgent);
            }

            _logger.LogDebug("CAS check for {User}: Calling {ApiUrl}", user.ToLogDebug(), apiUrl);

            using var response = await httpClient.SendAsync(request, timeoutCts.Token);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException(KeyRejectedMessage);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"CAS API returned {response.StatusCode}");
            }

            var jsonContent = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var casResponse = JsonSerializer.Deserialize<CasApiResponse>(jsonContent, JsonOptions);

            if (casResponse == null)
            {
                throw new InvalidOperationException("CAS API returned unparseable response");
            }

            // CAS API: ok=true means user IS in the ban database (banned)
            // ok=false means user is NOT in the database (not banned)
            var isBanned = casResponse.Ok;
            var reason = isBanned && casResponse.Result != null
                ? $"CAS ban ({casResponse.Result.Offenses} offense(s))"
                : null;

            var result = new CasCheckResult(isBanned, reason);

            if (isBanned)
            {
                _logger.LogInformation("CAS check: {User} is BANNED (reason: {Reason})",
                    user.ToLogInfo(), reason ?? "No reason provided");
            }
            else
            {
                _logger.LogDebug("CAS check: {User} not found in database", user.ToLogDebug());
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("CAS API timed out");
        }
        catch (InvalidOperationException)
        {
            throw; // Re-throw our own exceptions
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"CAS API error: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// CAS API response format.
    /// ok=true means user is banned, ok=false means not found (not banned).
    /// </summary>
    private record CasApiResponse
    {
        public bool Ok { get; init; }
        public CasResult? Result { get; init; }
        public string? Description { get; init; }
    }

    /// <summary>
    /// CAS ban details returned when ok=true.
    /// </summary>
    private record CasResult
    {
        public int Offenses { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("time_added")]
        public DateTimeOffset? TimeAdded { get; init; }
    }
}
