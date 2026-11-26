// 演示 .NET 客户端通过 gRPC-Web（HTTP/1.1）调用服务端。
// 用例场景：
//   - 服务端暴露在 Nginx/CDN 等只支持 HTTP/1.1 的网关后面；
//   - Blazor WebAssembly 等非原生 gRPC 客户端环境；
//   - 任何 HTTP/2 不可用的场景（包括经过只转发 HTTP/1.1 的反向代理）。
//
// 注意：gRPC-Web 协议本身不支持「客户端流」和「双向流」（只支持一元 + 服务端流）。
// 若你调用的方法是客户端流 / 双向流，请用原生 gRPC（HTTP/2）模式调用，或者改协议。

using AutoGrpc;
using AutoGrpc.Sample;
using Grpc.Core;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

// 一行开启 gRPC-Web：第三个参数传 AutoGrpcWebMode.GrpcWeb（二进制）或 GrpcWebText（base64，兼容性更好）。
// 底层会自动套 GrpcWebHandler 并强制 HTTP/1.1（HttpVersion=1.1 + RequestVersionExact），
// 避免 HttpClient 尝试升级到 HTTP/2 导致 HTTP_1_1_REQUIRED (0xd) 错误。
// gRPC-Web 客户端必须连 HTTP/1.1 端口（服务端示例里是 5000）。
builder.Services.AddAutoGrpcClient<UserServiceClient>(
    new Uri("http://localhost:5000"),
    AutoGrpcWebMode.GrpcWeb);
builder.Services.AddAutoGrpcClient<HealthCheckClient>(
    new Uri("http://localhost:5000"),
    AutoGrpcWebMode.GrpcWebText);
builder.Services.AddAutoGrpcClient<CalculatorServiceClient>(
    new Uri("http://localhost:5000"),
    AutoGrpcWebMode.GrpcWeb);

var host = builder.Build();
var client = host.Services.GetRequiredService<UserServiceClient>();
var health = host.Services.GetRequiredService<HealthCheckClient>();
var calculator = host.Services.GetRequiredService<CalculatorServiceClient>();

Console.WriteLine("[gRPC-Web] == 一元调用 ==");
var user = await client.GetUser(1);
Console.WriteLine($"GetUser -> {user.Id} {user.Name} {user.Status}");

Console.WriteLine();
Console.WriteLine("[gRPC-Web] == 多参数一元调用 ==");
var created = await client.CreateUser("王五", "wangwu@example.com", UserStatus.Active);
Console.WriteLine($"CreateUser -> id={created.Id} name={created.Name}");

Console.WriteLine();
Console.WriteLine("[gRPC-Web] == 服务端流 ==");
await foreach (var item in client.ListUsers())
{
    Console.WriteLine($"ListUsers -> {item.Id} {item.Name}");
}

Console.WriteLine();
Console.WriteLine("[gRPC-Web] == HealthCheck（包装返回值）==");
Console.WriteLine($"HealthCheck -> {await health.Check()}");

Console.WriteLine();
Console.WriteLine("[gRPC-Web] == 直接契约类 ==");
Console.WriteLine($"Add -> {await calculator.Add(2, 3)}");

Console.WriteLine();
Console.WriteLine("[gRPC-Web] == 业务异常 ==");
try
{
    await client.GetUser(999);
}
catch (RpcException ex)
{
    Console.WriteLine($"GetUser(999) -> {ex.StatusCode}: {ex.Status.Detail}");
}
Console.ReadKey();