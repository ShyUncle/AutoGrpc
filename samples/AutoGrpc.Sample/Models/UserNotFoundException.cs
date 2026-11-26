using Grpc.Core;

namespace AutoGrpc.Sample;

/// <summary>
/// 业务异常。只加一个特性声明它映射成哪个 gRPC 状态码，
/// 生成的服务端绑定会自动把它翻译成对应的 Status，不需要写 try/catch 或拦截器。
/// </summary>
[GrpcError((int)StatusCode.NotFound)]
public class UserNotFoundException : Exception
{
    public UserNotFoundException(int userId)
        : base($"用户 {userId} 不存在")
    {
        UserId = userId;
    }

    public int UserId { get; }
}
