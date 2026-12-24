using Yarp.ReverseProxy.Configuration;

namespace Orchid.ApiGateway.Authentication;

/// <summary>
/// 클립보드 클러스터로 가는 모든 경로에 기본 인증 정책을 지정하는 프록시 구성 필터입니다.
/// </summary>
/// <remarks>
/// 배포 구성에 적힌 정책보다 우선하므로, 구성에서 정책이 빠지거나 익명으로 바뀌어도 토큰을 요구합니다.
/// </remarks>
public sealed class ClipboardAuthorizationFilter : IProxyConfigFilter
{
    private const string ClipboardClusterId = "clipboard-cluster";
    private const string DefaultPolicy = "default";

    /// <summary>
    /// 클러스터 구성을 그대로 반환합니다.
    /// </summary>
    /// <param name="cluster">클러스터 구성</param>
    /// <param name="cancel">취소 토큰</param>
    /// <returns>변경하지 않은 클러스터 구성</returns>
    public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig cluster, CancellationToken cancel)
    {
        return ValueTask.FromResult(cluster);
    }

    /// <summary>
    /// 클립보드 클러스터를 가리키는 경로에 기본 인증 정책을 지정합니다.
    /// </summary>
    /// <param name="route">경로 구성</param>
    /// <param name="cluster">경로가 가리키는 클러스터 구성</param>
    /// <param name="cancel">취소 토큰</param>
    /// <returns>클립보드 경로이면 인증 정책이 지정된 구성, 아니면 원래 구성</returns>
    public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(route);

        // YARP는 클러스터 ID의 대소문자를 구분하지 않으므로 같은 기준으로 비교한다.
        return ValueTask.FromResult(
            string.Equals(route.ClusterId, ClipboardClusterId, StringComparison.OrdinalIgnoreCase)
                ? route with { AuthorizationPolicy = DefaultPolicy }
                : route);
    }
}
