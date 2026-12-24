using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace Orchid.UnitTest.Gateway;

/// <summary>
/// 게이트웨이가 클립보드 경로에서만 토큰을 요구하는지 실제 <c>appsettings.json</c> 경로 구성으로 검증합니다.
/// </summary>
public sealed class GatewayAuthenticationTest
{
    private const string Authority = "https://issuer.example.test/realms/test";
    private const string Audience = "orchid-clipboard";
    private const string ClipboardHost = "orchid-clipboard-service";
    private const string WebHost = "orchid-web-service";

    private static readonly SymmetricSecurityKey SigningKey = new(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData("/api/clipboard/push")]
    [InlineData("/hubs/clipboard/negotiate")]
    [InlineData("/orchid/api/clipboard/push")]
    [InlineData("/orchid/hubs/clipboard/negotiate")]
    [InlineData("/api/clipboard")]
    [InlineData("/hubs/clipboard")]
    [InlineData("/orchid/api/clipboard")]
    [InlineData("/orchid/hubs/clipboard")]
    [InlineData("/API/CLIPBOARD/PUSH")]
    [InlineData("/Hubs/Clipboard/Negotiate")]
    [InlineData("/ORCHID/Api/ClipBoard/push")]
    [InlineData("/Orchid/HUBS/clipboard/negotiate")]
    [InlineData("/orchid/%61pi/clipboard/push")]
    public async Task AnonymousClipboardRouteShouldBeUnauthorized(string path)
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();

        // When
        using HttpResponseMessage get = await client.GetAsync(Relative(path));
        using HttpResponseMessage post = await client.PostAsync(Relative(path), content: null);

        // Then
        get.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        post.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        factory.Backend.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnonymousHealthRequestShouldSucceed()
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();

        // When
        using HttpResponseMessage response = await client.GetAsync(Relative("/health"));

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/orchid")]
    [InlineData("/orchid/")]
    [InlineData("/orchid/index.html")]
    public async Task AnonymousWebRequestShouldReachWebCluster(string path)
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();

        // When
        using HttpResponseMessage response = await client.GetAsync(Relative(path));

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        factory.Backend.Requests.Should().ContainSingle().Which.Uri.Host.Should().Be(WebHost);
    }

    [Theory]
    [InlineData("/api/clipboard/push")]
    [InlineData("/hubs/clipboard/negotiate")]
    [InlineData("/orchid/api/clipboard/push")]
    [InlineData("/orchid/hubs/clipboard/negotiate")]
    public async Task ValidTokenShouldReachClipboardCluster(string path)
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string token = CreateToken();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // When
        using HttpResponseMessage response = await client.PostAsync(Relative(path), content: null);

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ForwardedRequest forwarded = factory.Backend.Requests.Should().ContainSingle().Subject;
        forwarded.Uri.Host.Should().Be(ClipboardHost);
        forwarded.Authorization.Should().Be($"Bearer {token}");
    }

    [Theory]
    [InlineData("other-audience", Authority, 5)]
    [InlineData(Audience, "https://other.example.test", 5)]
    [InlineData(Audience, Authority, -30)]
    public async Task InvalidTokenShouldBeUnauthorized(string audience, string issuer, int expiresInMinutes)
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(audience, issuer, expiresInMinutes));

        // When
        using HttpResponseMessage response = await client.PostAsync(Relative("/api/clipboard/push"), content: null);

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        factory.Backend.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/hubs/clipboard")]
    [InlineData("/orchid/hubs/clipboard")]
    [InlineData("/Orchid/Hubs/Clipboard")]
    public async Task HubQueryTokenShouldMoveToHeaderAndStayOutOfLogs(string path)
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string token = CreateToken();

        // When
        using HttpResponseMessage response = await client.GetAsync(Relative($"{path}?id=connection-1&access_token={token}"));

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ForwardedRequest forwarded = factory.Backend.Requests.Should().ContainSingle().Subject;
        forwarded.Uri.Query.Should().Be("?id=connection-1");
        forwarded.Authorization.Should().Be($"Bearer {token}");
        factory.Logs.Messages.Should().Contain(message => message.Contains("Proxying to", StringComparison.Ordinal));
        factory.Logs.Messages.Should().NotContain(message => message.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectedHubQueryTokenShouldStayOutOfLogs()
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string token = CreateToken(audience: "other-audience");

        // When
        using HttpResponseMessage response = await client.GetAsync(Relative($"/hubs/clipboard?access_token={token}"));

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        factory.Logs.Messages.Should().NotContain(message => message.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HubHeaderTokenShouldTakePrecedenceOverQueryToken()
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string headerToken = CreateToken();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", headerToken);

        // When
        using HttpResponseMessage response = await client.GetAsync(Relative("/hubs/clipboard?access_token=ignored"));

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        ForwardedRequest forwarded = factory.Backend.Requests.Should().ContainSingle().Subject;
        forwarded.Uri.Query.Should().BeEmpty();
        forwarded.Authorization.Should().Be($"Bearer {headerToken}");
    }

    [Fact]
    public async Task QueryTokenOutsideHubShouldBeUnauthorized()
    {
        // Given
        using GatewayFactory factory = new();
        using HttpClient client = factory.CreateClient();

        // When
        using HttpResponseMessage response =
            await client.PostAsync(Relative($"/api/clipboard/push?access_token={CreateToken()}"), content: null);

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RouteConfigurationShouldNotDisableAuthentication()
    {
        // Given
        using GatewayFactory factory = new(new Dictionary<string, string>
        {
            ["ReverseProxy:Routes:clipboard-route:ClusterId"] = "Clipboard-Cluster",
            ["ReverseProxy:Routes:clipboard-route:AuthorizationPolicy"] = "anonymous",
        });
        using HttpClient client = factory.CreateClient();

        // When
        using HttpResponseMessage response = await client.PostAsync(Relative("/api/clipboard/push"), content: null);

        // Then
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        factory.Backend.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Authentication:Authority")]
    [InlineData("Authentication:Audience")]
    public void MissingAuthenticationSettingShouldPreventStartup(string key)
    {
        // Given
        using GatewayFactory factory = new(new Dictionary<string, string> { [key] = " " });

        // When
        Action start = () => factory.CreateClient().Dispose();

        // Then
        start.Should().Throw<InvalidOperationException>().WithMessage($"*{key}*");
    }

    private static Uri Relative(string path)
    {
        return new Uri(path, UriKind.Relative);
    }

    private static string CreateToken(string audience = Audience, string issuer = Authority, int expiresInMinutes = 5)
    {
        DateTime expires = DateTime.UtcNow.AddMinutes(expiresInMinutes);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Audience = audience,
            Issuer = issuer,
            NotBefore = expires.AddMinutes(-10),
            IssuedAt = expires.AddMinutes(-10),
            Expires = expires,
            Claims = new Dictionary<string, object> { ["sub"] = "user-1" },
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private sealed record ForwardedRequest(Uri Uri, string? Authorization);

    private sealed class GatewayFactory(IReadOnlyDictionary<string, string>? settings = null)
        : WebApplicationFactory<Program>
    {
        public RecordingBackend Backend { get; } = new();

        public RecordingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Authentication:Authority", Authority);
            builder.UseSetting("Authentication:Audience", Audience);

            // 배포 구성이 로그 수준을 낮춰도 토큰이 남지 않아야 한다.
            builder.UseSetting("Logging:LogLevel:Default", "Trace");
            builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace");
            builder.UseSetting("Logging:LogLevel:Yarp", "Trace");
            foreach ((string key, string value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureLogging(logging => logging.ClearProviders().AddProvider(Logs));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IForwarderHttpClientFactory>(Backend);
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Configuration = new OpenIdConnectConfiguration { Issuer = Authority };
                    options.Configuration.SigningKeys.Add(SigningKey);
                });
            });
        }
    }

    private sealed class RecordingBackend : HttpMessageHandler, IForwarderHttpClientFactory
    {
        public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();

        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context)
        {
            return new HttpMessageInvoker(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new ForwardedRequest(request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue($"{formatter(state, exception)} {exception}");
        }

        public void Dispose()
        {
        }
    }
}
