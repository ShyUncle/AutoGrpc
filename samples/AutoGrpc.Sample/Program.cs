using AutoGrpc;
using AutoGrpc.Sample;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

// ====================================================================
// Kestrel 端口规划（无 TLS 开发模式）：
//   - 5001 : HTTP/2（h2c 明文），给 .NET 原生 gRPC 客户端
//
// 为什么明文下要单独一个 HTTP/2 端口？
//   明文（无 TLS）时没有 ALPN 协商机制，Kestrel 无法在一个端口上同时正确处理
//   HTTP/1.1 升级请求与 HTTP/2 Prior Knowledge 请求，
//   会导致原生 gRPC 客户端收到 HTTP_1_1_REQUIRED (0xd)。
//   生产环境用 HTTPS 时，TLS + ALPN 会自动选协议，单端口即可。
// ====================================================================
builder.WebHost.ConfigureKestrel(kestrel =>
{
    // HTTP/2（h2c 明文）：.NET 原生 gRPC 客户端
    // 客户端必须开启 System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport 开关
    // （AutoGrpc 客户端扩展 AddAutoGrpcClient 会自动设置）。
    kestrel.ListenLocalhost(5001, endpoint =>
    {
        endpoint.Protocols = HttpProtocols.Http2;
    });

    // 如需启用 HTTPS（生产推荐），放开下面一段：
    // kestrel.ListenLocalhost(5001, endpoint =>
    // {
    //     endpoint.Protocols = HttpProtocols.Http1AndHttp2;
    //     endpoint.UseHttps(); // 用 dotnet dev-certs https 生成的开发证书
    // });
});

// 官方 gRPC 服务端注册。
// 日志、鉴权、追踪等横切逻辑请用原生 Interceptor，直接在 gRPC 管道层生效：
//   builder.Services.AddGrpc(o => o.Interceptors.Add<MyInterceptor>());
builder.Services.AddGrpc(options =>
{
    options.EnableDetailedErrors = true;
});

// AutoGrpc 注册：扫描契约 → 注册业务实现
builder.Services.AddAutoGrpc(
    options =>
    {
        options.EnableReflection = true;
    },
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);

var app = builder.Build();

// 把生成的服务端绑定映射成端点（含反射端点）
app.MapAutoGrpcServices(
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);

app.Run();