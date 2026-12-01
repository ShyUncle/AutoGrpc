# AutoGrpc

在 C# 里只写普通业务方法、打一个 `[GrpcService]`，编译时自动生成 **标准 .proto 协议文件**、**gRPC 服务端绑定**和**强类型客户端**。业务类不继承任何 gRPC 基类、不加 `partial`、不写一行 protobuf。

传统契约优先流程要写三份互相保持同步的代码：手写 `.proto`、用 Grpc.Tools 生成 C# 消息、再手写一个 `xxxBase` 子类把 rpc 转发到业务方法。AutoGrpc 把第一份的产出和后两份全部自动化，且生成的 `.proto` 是规范 proto3，Go / Python / Java 客户端可以直接拿去用。

---

## 环境要求

| 项目 | 版本 |
|---|---|
| 生成与编译 | .NET SDK 10（本文实测 10.0.404 / MSBuild 18.9.15） |
| 公共库 | `AutoGrpc.Abstractions`、`AutoGrpc.AspNetCore`、`AutoGrpc.Client` 均为 net10.0，仅支持 .NET 10，不再兼容低版本 .NET |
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
    <!-- 根命名空间 = DTO 所在命名空间；proto 消息会自动落到 根命名空间.AutoGrpcGenerated -->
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
    },
    typeof(UserService).Assembly,             // 业务实现所在程序集
    typeof(IUserService).Assembly);           // 契约所在程序集

var app = builder.Build();
app.MapAutoGrpcServices(
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);
app.Run();
```

`AddAutoGrpc` 一次完成三件事：注册 `[GrpcService]` 业务实现类、注册自动生成的 `{Service}GrpcImpl` 绑定类、注册反射服务（若开启）。不传程序集时扫描当前已加载的全部程序集，因此契约层和服务端分层部署也能发现。

> 日志、鉴权、追踪等横切逻辑请用原生 gRPC 的 Interceptor（`options.Interceptors.Add<T>()`），它在 gRPC 管道层生效，不侵入业务调用路径。

### 4. 客户端

```csharp
// 原生 gRPC 走 HTTP/2 端口（示例里是 5001）
builder.Services.AddAutoGrpcClient<UserServiceClient>(new Uri("http://localhost:5001"));

var client = host.Services.GetRequiredService<UserServiceClient>();
var user = await client.GetUser(1);                       // 和调用本地方法一样
await foreach (var item in client.ListUsers()) { ... }
```

`AddAutoGrpcClient<T>` 从生成器写在客户端类上的元数据读取底层原生 gRPC 客户端类型并一并注册；需要自己配置底层行为时用重载 `AddAutoGrpcClient<T>(options => options.Address = ...)`。

---

## 签名怎么映射成 gRPC 形态

| C# 写法 | 生成的 proto |
|---|---|
| `Task<T> M(TDto a, CancellationToken ct)` | 一元 rpc，`TDto` 直接作请求消息 |
| `Task<T> M(int a, string b, ...)` | 一元 rpc + 自动生成 `MRequest` 包装消息（单个标量参数如 `M(int id)` 同样包装） |
| `Task<T> M(CancellationToken ct)` | 一元 rpc，请求用 `google.protobuf.Empty` |
| `IAsyncEnumerable<TDto> M(...)` | 服务端流 `returns (stream T)` |
| `Task<int> M(IAsyncEnumerable<TDto> items, ...)` | 客户端流 `rpc M (stream T)` + `MResponse` 包装（返回值非 message 时） |
| `IAsyncEnumerable<TDto> M(IAsyncEnumerable<TDto> items, ...)` | 双向流 |
| `Task M(...)`（无返回值） | 响应用 `google.protobuf.Empty` |
| `[GrpcIgnore]` 标记的方法 | 不生成 rpc |
| `[GrpcError((int)StatusCode.NotFound)]` 标记的异常 | 抛出后自动转成对应 gRPC 状态码 |

类型映射：`int/long/uint/ulong/float/double/bool/string` → proto 同名标量；`byte[]` → `bytes`；`enum` → proto enum；`DateTime`/`DateTimeOffset` → `google.protobuf.Timestamp`（默认，可用 `AutoGrpcDateTimeAsTimestamp=false` 关掉）；`TimeSpan` → `google.protobuf.Duration`；`T?`（`int?`/`bool?`/`string?` 等）→ `google.protobuf.*Value` 包装，C# 侧仍是 `T?`；`List<T>`/`T[]` → `repeated`；`Dictionary<TK,TV>` → `map`；其余自定义类型 → 自动递归成嵌套 `message`。

**`decimal` 与 `Guid` 用 proto `string` 承载**（proto3 没有这两个标量）。承载格式属于契约的一部分，跨语言调用方必须按同样规则解析：

| CLR 类型 | proto 类型 | 承载格式 |
|---|---|---|
| `decimal` | `string` | 不变文化（`InvariantCulture`），小数点固定为 `.`，如 `1234.56` |
| `Guid` | `string` | `"D"` 格式，小写带连字符，如 `6f9619ff-8b86-d011-b42d-00cf4fc964ff` |
| `decimal?` / `Guid?` | `google.protobuf.StringValue` | 同上；空串表示 `null` |

> 这两个类型必须显式映射：遗漏时生成器会退化成 message，产出 `Decimal amount = 1;` 这类非法 proto，protoc 直接报 `"Decimal" is not defined`。
> `decimal` 的序列化与解析一律走不变文化，避免在 de-DE 这类区域写出 `1234,56` 让对端解析失败。

---

---

## 生成物在哪里

以 `samples/AutoGrpc.Sample.Contracts` 为例，构建一次后：

| 产物 | 路径 |
|---|---|
| 标准 proto | `obj/Release/net10.0/AutoGrpc/Protos/autogrpc.proto` |
| 服务端绑定 | `obj/Release/net10.0/AutoGrpc/{Service}GrpcImpl.g.cs` |
| 强类型客户端 | `obj/Release/net10.0/AutoGrpc/{Service}Client.g.cs` |
| DTO 字段级映射 | `obj/Release/net10.0/AutoGrpc/AutoGrpcMappings.g.cs`（每个 DTO 一对静态映射方法） |
| proto 编译出的消息 | `obj/Release/net10.0/Autogrpc.cs`、`AutogrpcGrpc.cs`（Grpc.Tools 生成） |

生成的 proto 片段（三个服务、含四种流式）：

```proto
service UserService {
  rpc GetUser (GetUserRequest) returns (User);
  rpc CreateUser (CreateUserRequest) returns (User);
  rpc ListUsers (google.protobuf.Empty) returns (stream User);
  rpc BatchCreateUsers (stream User) returns (BatchCreateUsersResponse);
  rpc EchoUsers (stream User) returns (stream User);
  rpc Ping (google.protobuf.Empty) returns (google.protobuf.Empty);
}
```

---

## 管线为什么这么写（踩过的三个坑）

- **钩子要挂对目标**：Grpc.Tools 2.85 的编译入口是 `Protobuf_Compile`（`BeforeTargets="BeforeCompile"`），并不存在 `Protobuf_Generate` 目标。挂错目标的现象是「日志说加了 proto，但 protoc 从没跑过，生成的消息类型找不到」。本管线统一挂在 `PrepareForBuild` 与 `CoreCompile` 上，保证 proto 项在 Grpc.Tools 判定「有没有 proto」之前就位。
- **生成目录必须在 Target 里算**：`$(IntermediateOutputPath)` 由 SDK 的 targets 在求值后期赋值，在 `<PropertyGroup>` 里直接引用会拿到空串，生成物会落到项目根目录并被默认的 `Compile` 通配重复包含。
- **生成的绑定只用 Grpc.Core.Api 的 API**：`IAsyncStreamReader<T>.ReadAllAsync` 并不在 `Grpc.Core.Api` 里（该包只提供 `AsyncStreamReaderExtensions.MoveNext`），契约层不该为它引入 Grpc.Net.* / Grpc.Core 原生包，因此生成代码自带一个 `ReadStream<T>`（内部用 `MoveNext` 驱动）来读流。
- **`CallInvoker` 通过反射读取**：`Grpc.Core.ClientBase.CallInvoker` 是 `protected`，生成客户端的 `CallInvoker` 属性由 `AutoGrpc.GrpcClientInspector` 反射读取（结果缓存一次），用于挂拦截器等高级场景。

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
| 契约直接标在类上（无接口） | `Add -> 5` / `Multiply -> 24` |
| 业务异常 → 状态码 | `GetUser(999) -> NotFound: 用户 999 不存在` |

---

## 已知限制

- **流式参数不能与普通参数混用**：`M(IAsyncEnumerable<T> items, string extra)` 会给出警告并跳过该方法（`CancellationToken`、`ServerCallContext` 不算普通参数）。
- **`DateTime` 映射成 RFC3339 字符串**：仅在 `AutoGrpcDateTimeAsTimestamp=false` 时如此；默认映射为 `google.protobuf.Timestamp`（`DateTime?` 为 null 时不写入该字段）。
- **`DateTime` 按"墙上时间原样"传递**：打包时用 `SpecifyKind(Utc)` 保留时钟数字，不做 `ToUniversalTime` 平移；解包 `ToDateTime()` 原样读出。因此 `DateTime.Now`（本地 15:51）在服务端拿到的仍是 15:51，不会因为时区差出现 8 小时偏移。`Unspecified` 与 `Utc` 时间行为与旧版一致（本就不平移）。若业务需要真正意义上的"绝对时刻"跨时区换算，请用 `DateTimeOffset`（仍走标准 `FromDateTimeOffset`，按 offset 折算到 UTC 存储）。
- **DTO 映射不再走反射热路径**：生成器为每个 DTO 产出字段到字段的静态映射（`AutoGrpcMappings.g.cs`），标量、枚举、可空包装、集合、嵌套消息全部直接赋值；`DtoMapper` 保留为动态场景/旧生成物的兜底，其内部访问器缓存也改为无锁的 `ConcurrentDictionary`。
- **DTO 必须有无参构造函数**：映射层通过缓存的构造委托实例化 DTO；缺失时抛出明确异常（`... 没有公共无参构造函数，无法作为 DTO 使用`），而不是返回 null。
- **首次构建较慢**：源码仓库形态下生成器以独立进程 `dotnet build -c Release` 编译自身（增量后跳过）；引用 NuGet 包时生成器已随包携带，无此开销。源码形态下契约项目会显式依赖生成器项目，避免并行构建时多个项目同时编译生成器造成文件占用。
- **改契约后引用方未更新时，执行一次「重新生成」(Rebuild)**：偶发增量复制滞后，Rebuild 可确保各项目输出一致。

## 生成器的语义分析输入

生成器不是"读源码文本"，而是构造一个与真实编译一致的 Roslyn 编译。它需要两份由 MSBuild 落盘的输入（在 `obj/.../AutoGrpc/` 下）：

| 文件 | 来源 | 作用 |
|---|---|---|
| `refs.txt` | `@(RuntimeCopyLocalItems)` + `@(ReferencePath)` | 程序集引用。含 `ProjectReference`，因此 DTO 可以用另一个工程的业务类型 |
| `usings.txt` | `@(Using)` | 真实 global usings（含 `ImplicitUsings` 展开项），因此不写 `using System;` 也能解析 `DateTime` |

两处细节值得留意，它们都曾导致真实故障：

1. **引用要用实现程序集，不能用 `ref/` 里的引用程序集。** 引用程序集只有元数据没有 IL，Roslyn 用它求不出枚举成员的常量值，`IFieldSymbol.HasConstantValue` 为 `false`，生成的 proto 里枚举会退化成只剩 `XXX_UNSPECIFIED = 0;`。生成器会按程序集简单名把 `ref/` 版本替换为运行时目录里的实现程序集。
2. **global usings 不能硬编码。** 早期实现写死了一份命名空间清单，项目一旦调整 `ImplicitUsings` 就会让类型解析失败并静默降级——典型的后果是 `DateTime?` 变成 `string`（而非 `google.protobuf.Timestamp`）。

---

## 客户端接口与 DI

生成器除强类型客户端类之外，还会产出 `IXxxClient` 接口，并在实现类上打 `[AutoGrpcClient(typeof(IXxxClient), typeof(原生客户端))]` 元数据：

```csharp
var client = host.Services.GetRequiredService<IUserServiceClient>();   // 依赖接口
```

`AddAutoGrpcClient<T>()` 优先读取该元数据来拿原生客户端类型，**不再猜测「唯一的单参数构造函数」**，构造函数签名调整不会破坏注册；同时会把接口注册到同一实现，调用方可以只依赖接口。
只有缺少元数据的旧生成物才回落到构造函数推断。

---

## 测试

```bash
dotnet test AutoGrpc.sln -c Release
```

`tests/AutoGrpc.Tests` 覆盖映射层与生成契约的回归点，其中这几类曾经真实出错：

| 用例 | 防的是什么 |
|---|---|
| `DecimalAndGuid_RoundTrip` | `decimal`/`Guid` 被当成 message，生成非法 proto |
| `Decimal_UsesInvariantCulture_*` | 按当前区域序列化，产出 `1234,56` 让对端解析失败 |
| `EnumReferencedOnlyByDtoProperty_IsStillEmitted` | DTO 字段引用的枚举没进产物，protoc 报类型未定义 |
| `ClientInterface_IsGenerated_*` / `ClientHasMetadataAttribute_*` | 客户端缺接口、DI 只能靠构造函数推断 |
| `DtoReferencingTypeFromAnotherProject_GeneratesNestedMessage` | 跨工程引用的 DTO 类型解析失败，proto 缺 message 定义 |
| `DecimalInsideCrossProjectType_IsStillString` | 引用程序集里算不出 `SpecialType`，`System.Decimal` 被展开成消息 |
| `DateTimeResolvedViaImplicitUsings_MapsToTimestamp` | 硬编码 global usings 导致 `DateTime?` 静默退化成 string |
| `EnumReferencedOnlyByDtoProperty_IsStillEmitted` 的同类问题 | 用 `ref/` 引用程序集求值常量，枚举成员全部丢失 |
| `NullableFields_NullRoundTrip_StaysNull` | 可空字段空值往返丢失 |
| `GeneratedFieldMapping_RoundTripsNullableAndUnspecifiedTimestamp` | 生成的静态字段映射丢值、错解 `Unspecified` 时间或漏掉嵌套消息 |
