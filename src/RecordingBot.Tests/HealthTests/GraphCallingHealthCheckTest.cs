using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Graph.Communications.Client;
using Microsoft.Graph.Communications.Client.Authentication;
using Microsoft.Graph.Communications.Common.Telemetry;
using NSubstitute;
using NUnit.Framework;
using RecordingBot.Services.Contract;
using RecordingBot.Services.Health;
using RecordingBot.Services.ServiceSetup;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace RecordingBot.Tests.HealthTests
{
    [TestFixture]
    public class GraphCallingHealthCheckTest
    {
        private const string TENANT = "11111111-1111-1111-1111-111111111111";
        private const string SECRET_DETAIL = "sensitive detail";
        private const string JOIN = "Calls.JoinGroupCall.All";
        private const string MEDIA = "Calls.AccessMedia.All";
        private const string GUEST = "Calls.JoinGroupCallAsGuest.All";

        private AzureSettings _settings;
        private IRequestAuthenticationProvider _authProvider;
        private Func<HttpRequestMessage, Task> _authenticate;
        private StubHandler _handler;
        private ManualTimeProvider _time;
        private GraphCallingHealthCheck _check;

        [SetUp]
        public void SetUp()
        {
            _settings = new AzureSettings
            {
                AadTenantId = TENANT,
                PlaceCallEndpointUrl = new Uri("https://graph.microsoft.com/v1.0"),
            };
            _authProvider = Substitute.For<IRequestAuthenticationProvider>();
            _authProvider.AuthenticateOutboundRequestAsync(default, default)
                .ReturnsForAnyArgs(call => _authenticate(call.Arg<HttpRequestMessage>()));
            _handler = new StubHandler();
            _time = new ManualTimeProvider();

            var client = Substitute.For<ICommunicationsClient>();
            client.AuthenticationProvider.Returns(_authProvider);
            var botService = Substitute.For<IBotService>();
            botService.Client.Returns(client);
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_handler, disposeHandler: false));

            _check = new GraphCallingHealthCheck(botService, _settings, factory, Substitute.For<IGraphLogger>(), _time);
            GrantRoles(JOIN, MEDIA, GUEST);
        }

        [TearDown]
        public void TearDown()
        {
            _check.Dispose();
            _handler.Dispose();
        }

        [TestCase(HttpStatusCode.NotFound, HealthStatus.Healthy)]
        [TestCase(HttpStatusCode.OK, HealthStatus.Healthy)]
        [TestCase(HttpStatusCode.TooManyRequests, HealthStatus.Degraded)]
        [TestCase(HttpStatusCode.Unauthorized, HealthStatus.Unhealthy)]
        [TestCase(HttpStatusCode.Forbidden, HealthStatus.Unhealthy)]
        [TestCase(HttpStatusCode.BadRequest, HealthStatus.Unhealthy)]
        [TestCase(HttpStatusCode.ServiceUnavailable, HealthStatus.Unhealthy)]
        public async Task MapsGraphStatusCode(HttpStatusCode statusCode, HealthStatus expected)
        {
            _handler.StatusCode = statusCode;

            var result = await RunAsync();

            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(_handler.LastRequest.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(_handler.LastRequest.RequestUri.AbsoluteUri, Does.StartWith("https://graph.microsoft.com/v1.0/communications/calls/"));
            Assert.That(_handler.LastRequest.Headers.Authorization?.Scheme, Is.EqualTo("Bearer"));
            await _authProvider.Received(1).AuthenticateOutboundRequestAsync(Arg.Any<HttpRequestMessage>(), TENANT);
        }

        [Test]
        public async Task MissingTenantIsUnhealthyWithoutAnyRequest()
        {
            _settings.AadTenantId = "";

            var result = await RunAsync();

            AssertFailedAt(result, GraphCallingHealthCheck.CONFIGURATION_STEP);
            Assert.That(_authProvider.ReceivedCalls(), Is.Empty);
            Assert.That(_handler.Calls, Is.Zero);
        }

        [Test]
        public async Task TokenFailureIsUnhealthyWithoutDetails()
        {
            _authenticate = _ => Task.FromException(new InvalidOperationException(SECRET_DETAIL));

            var result = await RunAsync();

            AssertFailedAt(result, GraphCallingHealthCheck.CREDENTIALS_STEP);
            Assert.That(_handler.Calls, Is.Zero);
        }

        [TestCase(JOIN)]
        [TestCase(MEDIA)]
        public async Task MissingRequiredRoleIsUnhealthy(string missing)
        {
            GrantRoles(new[] { JOIN, MEDIA, GUEST }.Where(role => role != missing).ToArray());

            var result = await RunAsync();

            AssertFailedAt(result, GraphCallingHealthCheck.PERMISSIONS_STEP);
            Assert.That(result.Description, Does.Contain(missing));
            Assert.That(_handler.Calls, Is.Zero);
        }

        [Test]
        public async Task MissingGuestRoleIsDegraded()
        {
            GrantRoles(JOIN, MEDIA);

            var result = await RunAsync();

            Assert.That(result.Status, Is.EqualTo(HealthStatus.Degraded));
            Assert.That(result.Description, Does.Contain(GUEST));
            Assert.That(_handler.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task NetworkErrorIsUnhealthyWithoutDetails()
        {
            _handler.Exception = new HttpRequestException(SECRET_DETAIL);

            AssertFailedAt(await RunAsync(), GraphCallingHealthCheck.GRAPH_REQUEST_STEP);
        }

        [Test]
        public async Task ConcurrentRequestsShareOneCheckUntilTheCacheExpires()
        {
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => RunAsync()));
            Assert.That(_handler.Calls, Is.EqualTo(1));

            _time.Now += GraphCallingHealthCheck.CacheDuration;
            await RunAsync();
            Assert.That(_handler.Calls, Is.EqualTo(2));
        }

        [Test]
        public async Task ResponseContainsStepsButNoExceptionText()
        {
            var entries = new Dictionary<string, HealthReportEntry>
            {
                ["thrown"] = new(HealthStatus.Unhealthy, SECRET_DETAIL, TimeSpan.Zero, new Exception(SECRET_DETAIL),
                    new Dictionary<string, object> { ["credentials"] = "failed" }),
            };
            var context = new DefaultHttpContext();
            using var body = new MemoryStream();
            context.Response.Body = body;

            await HealthResponseWriter.WriteAsync(context, new HealthReport(entries, TimeSpan.Zero));

            var json = System.Text.Encoding.UTF8.GetString(body.ToArray());
            Assert.That(json, Does.Contain("\"credentials\": \"failed\""));
            Assert.That(json, Does.Not.Contain(SECRET_DETAIL));
        }

        private Task<HealthCheckResult> RunAsync() => _check.CheckHealthAsync(new HealthCheckContext());

        private void GrantRoles(params string[] roles)
        {
            var token = new JwtSecurityTokenHandler().WriteToken(
                new JwtSecurityToken(claims: roles.Select(role => new Claim("roles", role))));

            _authenticate = request =>
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return Task.CompletedTask;
            };
        }

        private static void AssertFailedAt(HealthCheckResult result, string step)
        {
            Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
            Assert.That(result.Data[step], Is.EqualTo("failed"));
            Assert.That(result.Description, Does.Not.Contain(SECRET_DETAIL));
            Assert.That(result.Exception, Is.Null);
        }

        private sealed class ManualTimeProvider : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.NotFound;
            public Exception Exception { get; set; }
            public int Calls { get; private set; }
            public HttpRequestMessage LastRequest { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Calls++;
                LastRequest = request;
                await Task.Yield();

                return Exception == null ? new HttpResponseMessage(StatusCode) : throw Exception;
            }
        }
    }
}
