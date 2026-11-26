using AutoGrpc;

namespace AutoGrpc.Sample;

/// <summary>
/// 第二个服务契约，用 ServiceName 指定 gRPC 服务名。
/// 无参数请求自动用 google.protobuf.Empty，bool 返回值自动用 google.protobuf.BoolValue。
/// </summary>
[GrpcService(ServiceName = "HealthCheck")]
public interface IHealthCheckService
{
    Task<bool> Check(CancellationToken cancellationToken = default);
}
