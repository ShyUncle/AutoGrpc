# AutoGrpc

在 C# 里只写普通业务方法、打一个 `[GrpcService]`，编译时自动生成 **标准 .proto 协议文件**、**gRPC 服务端绑定**和**强类型客户端**。业务类不继承任何 gRPC 基类、不加 `partial`、不写一行 protobuf。

传统契约优先流程要写三份互相保持同步的代码：手写 `.proto`、用 Grpc.Tools 生成 C# 消息、再手写一个 `xxxBase` 子类把 rpc 转发到业务方法。AutoGrpc 把第一份的产出和后两份全部自动化，且生成的 `.proto` 是规范 proto3，Go / Python / Java 客户端可以直接拿去用。

---

## 环境要求

| 项目 | 版本 |
|---|---|
| 生成与编译 | .NET SDK 10（本文实测 10.0.404 / MSBuild 18.9.15） |
| 契约层公共库 | `AutoGrpc.Abstractions`、`AutoGrpc.Client` 为 netstandard2.0，可被 .NET Framework 4.6.1+ / .NET 6/8/9/10 引用 |
| NuGet | Grpc.Tools 2.85.0、Grpc.AspNetCore 2.85.0、Grpc.Net.ClientFactory 2.85.0、Google.Protobuf 3.36.2 |
| IDE | 代码生成发生在 MSBuild 里，Visual Studio 与 `dotnet build` 行为一致，不依赖 IDE 版本 |

---

## 三步上手（Visual Studio 里）

### 1. 建一个契约层类库，装包并导入管线

新建「类库」(net10.0)，项目文件照抄 `samples/AutoGrpc.Sample.Contracts/AutoGrpc.Sample.Contracts.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <!-- 根命名空间 = DTO 所在命名空间；proto 消息会自动落到 根命名空间.Generated -->
    <RootNamespace>AutoGrpc.Sample</RootNamespace>
    <!-- Both：同时生成 proto、服务端绑定、强类型客户端 -->
    <AutoGrpcMode>Both</AutoGrpcMode>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Google.Protobuf" Version="3.36.2" />
    <PackageReference Include="Grpc.Core.Api" Version="2.85.0" />
    <PackageReference Include="Grpc.Tools" Version="2.85.0" PrivateAssets="All" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="../../src/AutoGrpc.Abstractions/AutoGrpc.Abstractions.csproj" />
  </ItemGroup>

  <Import Project="../../build/AutoGrpc.targets" />
</Project>
```

`AutoGrpcMode` 四个取值：`Both`（契约层用，默认）、`Server`、`Client`、`None`（只做引用方的服务端/客户端项目用，避免重复生成）。`AutoGrpcGeneratedDir` 不填时自动落在该项目的 `obj/<配置>/<目标框架>/AutoGrpc/`。

### 2. 只写契约和 DTO

```csharp
[GrpcService]                       // 也可以标在普通类上，连接口都不用写
public interface IUserService
{
    Task<User> GetUser(int userId, CancellationToken cancellationToken = default);

    Task<User> CreateUser(string name, string email,
        UserStatus status = UserStatus.Pending,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<User> ListUsers(CancellationToken cancellationToken = default);

    Task<int> BatchCreateUsers(IAsyncEnumerable<User> users, CancellationToken cancellationToken = default);

    IAsyncEnumerable<User> EchoUsers(IAsyncEnumerable<User> users, CancellationToken cancellationToken = default);

    Task Ping(CancellationToken cancellationToken = default);

    [GrpcIgnore]                    // 不进 proto，但仍可被本地代码调用
    Task<string> InternalDiagnostics();
}
```

DTO 是干净的业务类，字段编号用 `[GrpcField(n)]` 显式指定（不写则按声明顺序从 1 起编号）：

```csharp
public class User
{
    [GrpcField(1)] public int Id { get; set; }
    [GrpcField(2)] public string Name { get; set; } = "";
    [GrpcField(3)] public UserStatus Status { get; set; }
    [GrpcField(5)] public DateTime? LastLoginTime { get; set; }
    [GrpcField(6)] public int? Age { get; set; }
    [GrpcField(7)] public Dictionary<string, string> Metadata { get; set; } = new();
}
```

### 3. 服务端实现 + 注册

实现类就是普通类，只写业务逻辑：

```csharp
public class UserService : IUserService
{
    public Task<User> GetUser(int userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0) throw new UserNotFoundException(userId);   // 异常自动映射成状态码
        return Task.FromResult(_store[userId]);
    }
    // ...
}
```

```csharp
builder.Services.AddGrpc();
builder.Services.AddAutoGrpc(
    options =>
    {
        options.EnableReflection = true;      // 打开 gRPC 反射，grpcurl / Postman 可直接调试
        options.AddFilter<LoggingFilter>();   // 全局过滤器，按注册顺序包裹每次调用
    },
    typeof(UserService).Assembly,             // 业务实现所在程序集
    typeof(IUserService).Assembly);           // 契约所在程序集

var app = builder.Build();
app.MapAutoGrpcServices(
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);
app.Run();
```

`AddAutoGrpc` 一次完成四件事：注册 `[GrpcService]` 业务实现类、注册自动生成的 `{Service}GrpcImpl` 绑定类、注册反射服务（若开启）、装配全局过滤器。不传程序集时扫描当前已加载的全部程序集，因此契约层和服务端分层部署也能发现。

### 4. 客户端

```csharp
builder.Services.AddAutoGrpcClient<UserServiceClient>(new Uri("http://localhost:5000"));

var client = host.Services.GetRequiredService<UserServiceClient>();
var user = await client.GetUser(1);                       // 和调用本地方法一样
await foreach (var item in client.ListUsers()) { ... }
```

`AddAutoGrpcClient<T>` 从强类型客户端的单参数构造函数自动推断出底层原生 gRPC 客户端并一并注册；需要自己配置底层行为时用重载 `AddAutoGrpcClient<T>(options => options.Address = ...)`。

### 5. 开启 gRPC-Web（让浏览器/Blazor/走 HTTP/1.1 网关也能调用）

服务端**默认已开启** gRPC-Web（`EnableGrpcWeb = true`），只需在中间件位置加一行 `app.UseAutoGrpcWeb()`：

```csharp
var app = builder.Build();

// 浏览器访问必须处理 CORS；开发期直接用 "*"，生产请传真实来源：
//   options.UseGrpcWeb(true, "https://app.example.com");
builder.Services.AddAutoGrpc(options =>
{
    options.EnableReflection = true;
    options.AddFilter<LoggingFilter>();
    // 默认已开 gRPC-Web，要显式指定来源就放开下面这行：
    // options.UseGrpcWeb(true, "*");
}, typeof(UserService).Assembly, typeof(IUserService).Assembly);

app.UseAutoGrpcWeb();                              // 自动插入 CORS + UseGrpcWeb 中间件
app.MapAutoGrpcServices(...);
```

同时 Kestrel 端点要允许 HTTP/1.1 与 HTTP/2 共存（默认就是 `Http1AndHttp2`，明文 h2c 只对 .NET 客户端生效；配 HTTPS 时自动通过 ALPN 协商）：

```csharp
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenLocalhost(5000, e => e.Protocols = HttpProtocols.Http1AndHttp2);
});
```

**浏览器端（JS/TS）**：用生成的 `.proto` 走 `protoc + protoc-gen-grpc-web` 编译出 JS 客户端即可，无需任何服务端代码变更：

```bash
npm install grpc-web google-protobuf
protoc -I=Protos autogrpc.proto \
    --js_out=import_style=commonjs:./generated \
    --grpc-web_out=import_style=commonjs,mode=grpcwebtext:./generated
```

**`.NET` 客户端走 gRPC-Web**（比如经过 Nginx/CDN 只支持 HTTP/1.1）：

```csharp
// 第三个参数传 GrpcWeb（二进制）或 GrpcWebText（base64，兼容 Envoy）
builder.Services.AddAutoGrpcClient<UserServiceClient>(
    new Uri("http://localhost:5000"),
    AutoGrpcWebMode.GrpcWeb);
```

gRPC-Web 协议本身**不支持客户端流和双向流**（受浏览器限制）；需要这两种流式时请走原生 HTTP/2 gRPC。示例工程见 `samples/AutoGrpc.GrpcWebClientSample/`，浏览器演示页在 `samples/AutoGrpc.Sample/wwwroot/index.html`（启动服务后访问 http://localhost:5000/）。

---

## 签名怎么映射成 gRPC 形态

| C# 写法 | 生成的 proto |
|---|---|
| `Task<T> M(TDto a, CancellationToken ct)` | 一元 rpc |
| `Task<T> M(int a, string b, ...)` | 一元 rpc + 自动生成 `MRequest` 包装消息 |
| `Task<T> M(CancellationToken ct)` | 一元 rpc，请求用 `google.protobuf.Empty` |
| `IAsyncEnumerable<TDto> M(...)` | 服务端流 `returns (stream T)` |
| `Task<int> M(IAsyncEnumerable<TDto> items, ...)` | 客户端流 `rpc M (stream T)` |
| `IAsyncEnumerable<TDto> M(IAsyncEnumerable<TDto> items, ...)` | 双向流 |
| `Task M(...)`（无返回值） | 响应用 `google.protobuf.Empty` |
| `[GrpcIgnore]` 标记的方法 | 不生成 rpc |
| `[GrpcError((int)StatusCode.NotFound)]` 标记的异常 | 抛出后自动转成对应 gRPC 状态码 |
| `[GrpcFilter(typeof(X))]` / `options.AddFilter<X>()` | 方法级 / 服务级 / 全局过滤器 |

类型映射：`int/long/bool/double/float/string/byte[]` 直映；`enum` → proto enum；`T?`（值类型）与 `decimal`/`Guid`/`DateTime?` → 对应 wrappers 或字符串承载；`List<T>`/`T[]` → `repeated`；`Dictionary<TK,TV>` → `map`；`DateTime?` → RFC3339 字符串。

---

## 生成物在哪里

以 `samples/AutoGrpc.Sample.Contracts` 为例，构建一次后：

| 产物 | 路径 |
|---|---|
| 标准 proto | `obj/Release/net10.0/AutoGrpc/Protos/autogrpc.proto` |
| 服务端绑定 | `obj/Release/net10.0/AutoGrpc/{Service}GrpcImpl.g.cs` |
| 强类型客户端 | `obj/Release/net10.0/AutoGrpc/{Service}Client.g.cs` |
| proto 编译出的消息 | `obj/Release/net10.0/Autogrpc.cs`、`AutogrpcGrpc.cs`（Grpc.Tools 生成） |

生成的 proto 片段（三个服务、含四种流式）：

```proto
service UserService {
  rpc GetUser (google.protobuf.Int32Value) returns (User);
  rpc CreateUser (CreateUserRequest) returns (User);
  rpc ListUsers (google.protobuf.Empty) returns (stream User);
  rpc BatchCreateUsers (stream User) returns (google.protobuf.Int32Value);
  rpc EchoUsers (stream User) returns (stream User);
  rpc Ping (google.protobuf.Empty) returns (google.protobuf.Empty);
}
```

---

## 管线为什么这么写（踩过的三个坑）

- **钩子要挂对目标**：Grpc.Tools 2.85 的编译入口是 `Protobuf_Compile`（`BeforeTargets="BeforeCompile"`），并不存在 `Protobuf_Generate` 目标。挂错目标的现象是「日志说加了 proto，但 protoc 从没跑过，生成的消息类型找不到」。本管线统一挂在 `PrepareForBuild` 与 `CoreCompile` 上，保证 proto 项在 Grpc.Tools 判定「有没有 proto」之前就位。
- **生成目录必须在 Target 里算**：`$(IntermediateOutputPath)` 由 SDK 的 targets 在求值后期赋值，在 `<PropertyGroup>` 里直接引用会拿到空串，生成物会落到项目根目录并被默认的 `Compile` 通配重复包含。
- **生成的绑定只用 Grpc.Core.Api 的 API**：`IAsyncStreamReader<T>.ReadAllAsync` 是 `Grpc.Net.Common` 的扩展方法，契约层不该为它引入 Grpc.Net.*，因此流式读取用 `MoveNext` 手工驱动。

---

## 实测结果

环境：.NET 10.0.404，`dotnet build AutoGrpc.sln -c Release` 全绿（0 警告 0 错误）；服务端与客户端示例真实对跑通过。

| 用例 | 实测输出 |
|---|---|
| 一元（含 `DateTime?`/`int?`/`map` 往返） | `GetUser -> 1 张三 Active 部门=[dept, 研发]/[level, P6]` |
| 多参数一元 | `CreateUser -> id=101 name=王五` |
| 服务端流 | `ListUsers -> 1 张三` / `ListUsers -> 2 李四` |
| 客户端流 | `BatchCreateUsers -> 共接收 3 条` |
| 双向流 | `EchoUsers -> echo:批量1` / `echo:批量2` |
| 第二个服务 + `BoolValue` 包装返回 | `HealthCheck -> True` |
| 契约直接标在类上（无接口） | `Add -> 5` / `Divide -> 3.5` |
| 业务异常 → 状态码 | `GetUser(999) -> NotFound: 用户 999 不存在` |
| 全局过滤器 | 服务端日志逐条打印 `--> UserService.GetUser 参数 2 个` / `<-- 成功，耗时 0ms` |
| gRPC-Web（HTTP/1.1 + application/grpc-web） | .NET `GrpcWebHandler` 全量用例通过；静态页 `index.html` 200；服务端日志显示所有请求以 `HTTP/1.1 ... application/grpc-web` 进入 |

---

## 已知限制

- **流式参数不能与普通参数混用**：`M(IAsyncEnumerable<T> items, string extra)` 会给出警告并跳过该方法（`CancellationToken`、`ServerCallContext` 不算普通参数）。
- **`DateTime` 映射成 RFC3339 字符串**：proto3 没有日期类型，这是通行做法；`DateTime?` 为 null 时序列化成空串，回读会还原成 null。
- **服务端绑定内部用一次 `MethodInfo.Invoke`**：为了让方法级/服务级/全局过滤器共用同一条管线，转发时统一走反射调用，方法签名本身是强类型的、无运行时 Emit。若要严格满足 NativeAOT/裁剪，可在此基础上把它改成直接调用。
- **首次构建较慢**：生成器以独立进程 `dotnet build -c Release` 编译自身（增量后跳过），首次会多花几十秒。
- **改契约后引用方未更新时，执行一次「重新生成」(Rebuild)**：偶发增量复制滞后，Rebuild 可确保各项目输出一致。
