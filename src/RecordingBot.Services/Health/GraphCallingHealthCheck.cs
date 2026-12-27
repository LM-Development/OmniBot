using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Graph.Communications.Common.Telemetry;
using RecordingBot.Services.Contract;
using RecordingBot.Services.ServiceSetup;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RecordingBot.Services.Health
{
    /// <summary>
    /// Checks that the bot can acquire an app-only token, that the token carries the calling permissions
    /// and that Microsoft Graph accepts calling requests made with it.
    /// The endpoint is public, so results must not contain ids, tokens or exception details. Those are only logged.
    /// </summary>
    public sealed class GraphCallingHealthCheck : IHealthCheck, IDisposable
    {
        public const string NAME = "graph-calling";
        public const string HTTP_CLIENT_NAME = "graph-calling-health";

        public const string CONFIGURATION_STEP = "configuration";
        public const string CREDENTIALS_STEP = "credentials";
        public const string PERMISSIONS_STEP = "permissions";
        public const string GRAPH_REQUEST_STEP = "graphRequest";

        public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan _checkTimeout = TimeSpan.FromSeconds(10);

        private static readonly string[] _requiredRoles = ["Calls.JoinGroupCall.All", "Calls.AccessMedia.All"];
        private const string GUEST_JOIN_ROLE = "Calls.JoinGroupCallAsGuest.All";

        private readonly IBotService _botService;
        private readonly AzureSettings _settings;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IGraphLogger _logger;
        private readonly TimeProvider _timeProvider;

        private readonly SemaphoreSlim _lock = new(1, 1);
        private HealthCheckResult _cachedResult;
        private DateTimeOffset _cachedUntil = DateTimeOffset.MinValue;

        public GraphCallingHealthCheck(
            IBotService botService,
            AzureSettings settings,
            IHttpClientFactory httpClientFactory,
            IGraphLogger logger,
            TimeProvider timeProvider = null)
        {
            _botService = botService;
            _settings = settings;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_timeProvider.GetUtcNow() >= _cachedUntil)
                {
                    // Not linked to the caller's token: the result is shared, and a caller that
                    // disconnects must not be able to bypass the cache.
                    using var timeout = new CancellationTokenSource(_checkTimeout);

                    _cachedResult = await RunAsync(timeout.Token).ConfigureAwait(false);
                    _cachedUntil = _timeProvider.GetUtcNow().Add(CacheDuration);
                }

                return _cachedResult;
            }
            finally
            {
                _lock.Release();
            }
        }

        public void Dispose() => _lock.Dispose();

        private async Task<HealthCheckResult> RunAsync(CancellationToken cancellationToken)
        {
            var steps = new Dictionary<string, object>();

            if (string.IsNullOrWhiteSpace(_settings.AadTenantId))
            {
                return Unhealthy(steps, CONFIGURATION_STEP, $"{nameof(AzureSettings)}.{nameof(AzureSettings.AadTenantId)} is not configured.");
            }

            if (_settings.PlaceCallEndpointUrl == null)
            {
                return Unhealthy(steps, CONFIGURATION_STEP, $"{nameof(AzureSettings)}.{nameof(AzureSettings.PlaceCallEndpointUrl)} is not configured.");
            }

            steps[CONFIGURATION_STEP] = "ok";

            // Looking up a call that does not exist exercises the calling API without any side effects.
            var url = $"{_settings.PlaceCallEndpointUrl.AbsoluteUri.TrimEnd('/')}/communications/calls/{Guid.NewGuid()}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            string[] roles;
            try
            {
                await _botService.Client.AuthenticationProvider
                    .AuthenticateOutboundRequestAsync(request, _settings.AadTenantId)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);

                roles = new JwtSecurityTokenHandler()
                    .ReadJwtToken(request.Headers.Authorization?.Parameter)
                    .Claims.Where(claim => claim.Type == "roles")
                    .Select(claim => claim.Value)
                    .ToArray();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Health check failed to acquire a Microsoft Graph token.");
                return Unhealthy(steps, CREDENTIALS_STEP, "Could not acquire a Microsoft Graph token. See the bot's log for details.");
            }

            steps[CREDENTIALS_STEP] = "ok";

            var missingRoles = _requiredRoles.Where(role => !HasRole(roles, role)).ToArray();
            if (missingRoles.Length > 0)
            {
                return Unhealthy(steps, PERMISSIONS_STEP, $"Missing application permissions: {string.Join(", ", missingRoles)}.");
            }

            var canJoinAsGuest = HasRole(roles, GUEST_JOIN_ROLE);
            steps[PERMISSIONS_STEP] = canJoinAsGuest ? "ok" : "degraded";

            HttpStatusCode statusCode;
            try
            {
                using var httpClient = _httpClientFactory.CreateClient(HTTP_CLIENT_NAME);
                using var response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                statusCode = response.StatusCode;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Health check failed to reach the Microsoft Graph calling API.");
                return Unhealthy(steps, GRAPH_REQUEST_STEP, "Could not reach the Microsoft Graph calling API. See the bot's log for details.");
            }

            if (statusCode == HttpStatusCode.TooManyRequests)
            {
                steps[GRAPH_REQUEST_STEP] = "degraded";
                return HealthCheckResult.Degraded("Microsoft Graph is throttling calling requests.", data: steps);
            }

            // Not found is the expected answer, the request was authorized but there is no such call.
            if (statusCode != HttpStatusCode.NotFound && ((int)statusCode < 200 || (int)statusCode > 299))
            {
                _logger.Error($"Health check request to the Microsoft Graph calling API returned {(int)statusCode}.");

                return Unhealthy(steps, GRAPH_REQUEST_STEP, statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? $"Microsoft Graph denied the calling request with status {(int)statusCode}."
                    : $"Microsoft Graph answered the calling request with unexpected status {(int)statusCode}.");
            }

            steps[GRAPH_REQUEST_STEP] = "ok";

            return canJoinAsGuest
                ? HealthCheckResult.Healthy("The bot can make calling requests to Microsoft Graph.", steps)
                : HealthCheckResult.Degraded($"Missing application permission: {GUEST_JOIN_ROLE}. Joining with a display name will fail.", data: steps);
        }

        private static bool HasRole(string[] roles, string role) => roles.Contains(role, StringComparer.OrdinalIgnoreCase);

        private static HealthCheckResult Unhealthy(Dictionary<string, object> steps, string failedStep, string description)
        {
            steps[failedStep] = "failed";
            return HealthCheckResult.Unhealthy(description, data: steps);
        }
    }
}
