using AutoGrpc;
using AutoGrpc.Sample;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

// ====================================================================
// Kestrel 端口规划（无 TLS 开发模式，双端口分离）：
//   - 5000 : HTTP/1.1  给浏览器 gRPC-Web / 静态页 / REST / Nginx/CDN 网关
//   - 5001 : HTTP/2    给 .NET 原生 gRPC 客户端（h2c 明文）
//
// 为什么不能只用一个端口 Http1AndHttp2？
//   明文（无 TLS）时没有 ALPN 协商机制，Kestrel 无法在一个端口上同时正确处理
//   HTTP/1.1 升级请求与 HTTP/2 Prior Knowledge 请求，
//   会导致原生 gRPC 客户端收到 HTTP_1_1_REQUIRED (0xd)。
//   生产环境用 HTTPS 时，TLS + ALPN 会自动选协议，单端口即可。
// ====================================================================
builder.WebHost.ConfigureKestrel(kestrel =>
{
    // HTTP/1.1：gRPC-Web / 静态页 / 浏览器
    kestrel.ListenLocalhost(5000, endpoint =>
    {
        endpoint.Protocols = HttpProtocols.Http1;
    });

    // HTTP/2（h2c 明文）：.NET 原生 gRPC 客户端
    // 客户端必须开启 System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport 开关
    // （AutoGrpc 客户端扩展 AddAutoGrpcClient 会自动设置）。
    kestrel.ListenLocalhost(5001, endpoint =>
    {
        endpoint.Protocols = HttpProtocols.Http2;
    });

    // 如需启用 HTTPS（生产推荐），放开下面一段，5001 换成 5001 TLS：
    // kestrel.ListenLocalhost(5001, endpoint =>
    // {
    //     endpoint.Protocols = HttpProtocols.Http1AndHttp2;
    //     endpoint.UseHttps(); // 用 dotnet dev-certs https 生成的开发证书
    // });
});

// 官方 gRPC 服务端注册
builder.Services.AddGrpc(options =>
{
    options.EnableDetailedErrors = true;
});

// AutoGrpc 注册：扫描契约 → 注册业务实现 → 接入过滤器 → gRPC-Web/CORS
builder.Services.AddAutoGrpc(
    options =>
    {
        options.EnableReflection = true;
        options.AddFilter<LoggingFilter>();
        // 显式开启 gRPC-Web，并放开 CORS（"*" 仅限开发；生产请传真实前端源）。
        options.UseGrpcWeb(true, "*");
    },
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);

var app = builder.Build();

// 静态文件托管：让浏览器直接访问 http://localhost:5000/ 打开演示页
app.UseDefaultFiles();
app.UseStaticFiles();

// 必须在 UseRouting（被 WebApplication 隐式调用）之后、MapAutoGrpcServices 之前调用。
// 插入顺序：CORS → UseGrpcWeb → 端点路由。
// DefaultEnabled=true，所有 MapGrpcService 端点自动同时接受原生 gRPC 与 gRPC-Web。
app.UseAutoGrpcWeb();

// 把生成的服务端绑定映射成端点（含反射端点）
// 同一组端点同时挂在 5000（HTTP/1.1，由 gRPC-Web 中间件处理）和 5001（HTTP/2，原生 gRPC）。
app.MapAutoGrpcServices(
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);

app.Run();
