using System.Runtime.CompilerServices;
using AutoGrpc;

namespace AutoGrpc.Sample;

/// <summary>
/// 服务契约：只要在接口上加 [GrpcService]，实现类就会被自动注册为 gRPC 服务。
/// 四种调用形态都由方法签名自动识别，不需要写任何 gRPC 代码。
/// </summary>
[GrpcService]
public interface IUserService
{
    /// <summary>一元调用：根据 ID 查询用户。</summary>
    Task<User> GetUser(int userId, CancellationToken cancellationToken = default);

    /// <summary>多参数一元调用：自动生成 CreateUserRequest 包装消息。</summary>
    Task<User> CreateUser(
        string name,
        string email,
        UserStatus status = UserStatus.Pending,
        CancellationToken cancellationToken = default);

    /// <summary>服务端流：返回值是 IAsyncEnumerable，自动变成 stream 响应。</summary>
    IAsyncEnumerable<User> ListUsers(CancellationToken cancellationToken = default);

    /// <summary>客户端流：参数是 IAsyncEnumerable，自动变成 stream 请求。</summary>
    Task<int> BatchCreateUsers(IAsyncEnumerable<User> users, CancellationToken cancellationToken = default);

    /// <summary>双向流：参数和返回值都是 IAsyncEnumerable。</summary>
    IAsyncEnumerable<User> EchoUsers(IAsyncEnumerable<User> users, CancellationToken cancellationToken = default);

    /// <summary>无参数、无返回值。</summary>
    Task Ping(CancellationToken cancellationToken = default);

    /// <summary>打上 [GrpcIgnore] 的方法不会被暴露成 RPC，但仍可被同程序集代码调用。</summary>
    [GrpcIgnore]
    Task<string> InternalDiagnostics();
}
