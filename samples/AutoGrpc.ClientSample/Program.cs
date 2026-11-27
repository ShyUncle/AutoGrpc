using AutoGrpc;
using AutoGrpc.Sample;
using Grpc.Core;
using Grpc.Net.ClientFactory;
var builder = Host.CreateApplicationBuilder(args);

// 示例里只关心调用结果，把 HttpClient / gRPC 的框架日志压到 Warning
builder.Logging.SetMinimumLevel(LogLevel.Warning);

// 只写这一行：强类型客户端 + 底层原生客户端一起注册好。
// 原生 gRPC 必须连 HTTP/2 端口（服务端示例里是 5001，明文 h2c）；
// AddAutoGrpcClient 会自动打开 System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport，
// 无需用户手动设置 AppContext 开关。
// 生产环境连 https:// 地址时，会走 TLS + ALPN 自动协商 HTTP/2，端口任意。
builder.Services.AddAutoGrpcClient<UserServiceClient>(new Uri("http://localhost:5001"));
builder.Services.AddAutoGrpcClient<HealthCheckClient>(new Uri("http://localhost:5001"));
builder.Services.AddAutoGrpcClient<CalculatorServiceClient>(new Uri("http://localhost:5001"));
var host = builder.Build();
var client = host.Services.GetRequiredService<UserServiceClient>();
var health = host.Services.GetRequiredService<IHealthCheckClient>();
var calculator = host.Services.GetRequiredService<ICalculatorServiceClient>();

Console.WriteLine("== 一元调用 ==");
var user = await client.GetUser(1);
Console.WriteLine($"GetUser -> {user.Id} {user.Name} {user.Status} {user.Price}部门={string.Join("/", user.Metadata)}");

Console.WriteLine();
Console.WriteLine("== 多参数一元调用 ==");
var created = await client.CreateUser("王五", "wangwu@example.com", UserStatus.Active);
Console.WriteLine($"CreateUser -> id={created.Id} name={created.Name}");

Console.WriteLine();
Console.WriteLine("== 服务端流 ==");
await foreach (var item in client.ListUsers())
{
    Console.WriteLine($"ListUsers -> {item.Id} {item.Name}");
}

Console.WriteLine();
Console.WriteLine("== 客户端流 ==");
var count = await client.BatchCreateUsers(NewUsers(3));
Console.WriteLine($"BatchCreateUsers -> 共接收 {count} 条");

Console.WriteLine();
Console.WriteLine("== 双向流 ==");
await foreach (var item in client.EchoUsers(NewUsers(2)))
{
    Console.WriteLine($"EchoUsers -> {item.Name}");
}

Console.WriteLine();
Console.WriteLine("== 另一个服务 + 包装返回值 ==");
Console.WriteLine($"HealthCheck -> {await health.Check()}");

Console.WriteLine();
Console.WriteLine("== 契约直接标在类上（不写接口）==");
Console.WriteLine($"Add -> {await calculator.Add(2, 3)}");
Console.WriteLine($"Multiply -> {await calculator.Multiply(2, 3, 4)}");

Console.WriteLine();
Console.WriteLine("== 业务异常自动映射成 gRPC 状态码 ==");
try
{
    await client.GetUser(999);
}
catch (RpcException ex)
{
    Console.WriteLine($"GetUser(999) -> {ex.StatusCode}: {ex.Status.Detail}");
}
Console.ReadKey();
static async IAsyncEnumerable<User> NewUsers(int count)
{
    for (var i = 1; i <= count; i++)
    {
        yield return new User { Name = "批量" + i, Email = $"bulk{i}@example.com" };
        await Task.Yield();
    }
}
