using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Orchid.ApiGateway.Authentication;
using Orchid.ApiGateway.Middleware;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string authority = GetRequiredSetting(builder.Configuration, "Authentication:Authority");
string audience = GetRequiredSetting(builder.Configuration, "Authentication:Audience");

// 호스팅 요청 로그는 미들웨어보다 먼저 원본 쿼리를 기록하므로, 구성의 로그 수준과 관계없이 끈다.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.Audience = audience;
    });
builder.Services.AddAuthorization();

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddConfigFilter<ClipboardAuthorizationFilter>();

WebApplication app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();

app.Use((context, next) =>
{
    MoveHubQueryTokenToHeader(context.Request);
    return next(context);
});

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "Orchid.ApiGateway" }));

app.MapReverseProxy();

await app.RunAsync().ConfigureAwait(false);

static string GetRequiredSetting(IConfiguration configuration, string key)
{
    string? value = configuration[key];
    return string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException($"필수 인증 설정 '{key}'이(가) 없어 게이트웨이를 시작할 수 없습니다.")
        : value;
}

// 브라우저 SignalR 클라이언트는 WebSocket에 헤더를 붙일 수 없어 토큰을 쿼리로 보낸다.
// 전달 URL은 YARP 로그에 남으므로, 허브 경로의 토큰은 헤더로 옮기고 쿼리에서 지운다.
static void MoveHubQueryTokenToHeader(HttpRequest request)
{
    const string tokenKey = "access_token";

    if ((!request.Path.StartsWithSegments("/hubs/clipboard", StringComparison.OrdinalIgnoreCase) &&
         !request.Path.StartsWithSegments("/orchid/hubs/clipboard", StringComparison.OrdinalIgnoreCase)) ||
        !request.Query.TryGetValue(tokenKey, out StringValues token))
    {
        return;
    }

    if (!request.Headers.ContainsKey(HeaderNames.Authorization))
    {
        request.Headers.Authorization = $"Bearer {token}";
    }

    request.QueryString = QueryString.Create(
        request.Query.Where(pair => !string.Equals(pair.Key, tokenKey, StringComparison.OrdinalIgnoreCase)));
}
