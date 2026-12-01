# AutoGrpc NuGet 包说明

本仓库发布三个 NuGet 包，版本统一为 **1.0.0**。三者分工明确：**契约层只引用核心包；服务端再加服务端集成包；调用方再加客户端集成包**。

| 包 | 目标框架 | 作用 | 典型引用项目 |
|---|---|---|---|
| `AutoGrpc` | net10.0 | 运行时抽象 + MSBuild 代码生成管线 + 内置生成器 | 契约层类库 |
| `AutoGrpc.AspNetCore` | net10.0 | `AddAutoGrpc()` / `MapAutoGrpcServices()` 服务端集成 | ASP.NET Core 服务端 |
| `AutoGrpc.Client` | net10.0 | `AddAutoGrpcClient<T>()` 强类型客户端注册 | 客户端 / 调用方 |

三个包及其生成器均要求 **.NET 10**，不兼容低版本 .NET。

## 包元数据

三个包共享以下元数据：

| 字段 | 值 |
|---|---|
| 项目主页 | `https://github.com/ShyUncle/AutoGrpc` |
| 仓库地址 | `https://github.com/ShyUncle/AutoGrpc.git`（`type=git`，nuspec 含 commit SHA） |
| 许可证 | MIT（`PackageLicenseExpression=MIT`） |
| 版权 | `Copyright (c) 2026 ShyUncle` |
| 符号包 | 每个 `.nupkg` 配套一个 `.snupkg`，SourceLink 把 PDB 映射到 GitHub 源码 |

SourceLink 由 `Microsoft.SourceLink.GitHub` 提供，`PublishRepositoryUrl`、`EmbedUntrackedSources`、`IncludeSymbols` 均已开启；调试时可直接在 NuGet 包 PDB 中跳转到 GitHub 上对应提交的源码。仓库根目录的 `LICENSE.txt` 为 MIT 全文。

---

## 1. AutoGrpc（核心包）

包内结构：

- `lib/net10.0/AutoGrpc.Abstractions.dll`
  - `[GrpcService]`、`[GrpcField]`、`[GrpcIgnore]` 等契约标记；
  - `DtoMapper`（动态场景/旧生成物的 DTO 映射兜底，访问器缓存为无锁 `ConcurrentDictionary`）；
  - `IGrpcClient`、`GrpcClientInspector` 等客户端辅助类型。
- `build/AutoGrpc.targets`
  - NuGet 自动导入的 MSBuild 管线。消费方无需手写 `Import`。
  - 在 `ResolveReferences` 后把程序集引用与 global using 落盘为 `refs.txt` / `usings.txt`，再调用包内生成器。
- `tools/generator/`
  - `AutoGrpc.Generator.dll` 及 `deps.json` / `runtimeconfig.json`、Roslyn、protobuf、Grpc.Core.Api——生成器以纯 DLL 形态分发，由 `dotnet exec` 运行。
  - 纯 DLL 跨平台通用：Windows / Linux / macOS、x86 / x64 / ARM64 均可运行，无需 apphost 或单文件 exe。可用 `AutoGrpcGeneratorDll` 手工指定生成器路径。
  - 消费方构建时不需要生成器源码，也不需要在消费方编译生成器；构建机需安装 .NET 10 运行时。
  - 打包时以 `SatelliteResourceLanguages=en` 排除 Roslyn 的 13 种语言本地化卫星资源，仅影响诊断消息语言，不影响生成功能；核心包因此约 3.9 MB。
- `README.md`：仓库完整项目文档。
- `PACKAGING.md`：本文档。

核心包依赖：`Google.Protobuf 3.36.2`、`Grpc.Core.Api 2.85.0`、`Grpc.Tools 2.85.0`（`include="All"`，含 Build 资产，**会传递给消费方**）。

> `Grpc.Tools` 必须把 protoc 的 build targets 传到消费方：`AutoGrpc.targets` 只负责把生成的 `.proto` 加入 `@(Protobuf)`，真正执行 protoc、产出消息/服务基类的是 `Grpc.Tools` 的 targets。若设为 `PrivateAssets=All` 或保留默认的 `exclude="Build,Analyzers"`，proto 会静默不编译，生成代码引用的 `XxxRequest` / `XxxResponse` / `XxxBase` 全部缺失，报 CS0234。这一点与官方 `Grpc.AspNetCore` 包声明 `Grpc.Tools include="All"` 的做法一致。

### 契约层用法

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>MyApp.Contracts</RootNamespace>
    <AutoGrpcMode>Both</AutoGrpcMode>
  </PropertyGroup>
  <ItemGroup>
    <!-- 只引用核心包即可：Google.Protobuf / Grpc.Core.Api / Grpc.Tools 均由它传递进来 -->
    <PackageReference Include="AutoGrpc" Version="1.0.0" />
  </ItemGroup>
</Project>
```

```csharp
[GrpcService]
public interface IUserService
{
    Task<User> GetUser(int id);
    IAsyncEnumerable<User> ListUsers();
}
```

`AutoGrpcMode` 取值：`Both`（契约层，默认）、`Server`、`Client`、`None`（仅引用已生成产物的项目）。

生成产物落在 `obj/<配置>/<目标框架>/AutoGrpc/`，包括 `AutoGrpcMappings.g.cs`（字段级内联映射）、`autogrpc.proto`、`{Service}GrpcImpl.g.cs`、`{Service}Client.g.cs`、`I{Service}Client.g.cs`。

---

## 2. AutoGrpc.AspNetCore（服务端集成包）

作用：把契约层生成的 `{Service}GrpcImpl` 绑定到 DI 与 ASP.NET Core 端点。

- `AddAutoGrpc(options, params Assembly[] assemblies)`：扫描程序集，注册业务实现与生成的 `GrpcImpl`；可开启反射端点。
- `MapAutoGrpcServices(params Assembly[] assemblies)`：把生成的服务端绑定映射为 gRPC 端点。
- 生成的 `GrpcImpl` 采用构造函数注入业务实现，不依赖每请求 `GetService`；异常统一映射为 `RpcException`。

依赖：`AutoGrpc 1.0.0`、`Grpc.AspNetCore 2.85.0`、`Grpc.AspNetCore.Server.Reflection 2.85.0`；同时声明 `Microsoft.AspNetCore.App` framework reference，目标框架 net10.0。

用法：

```csharp
builder.Services.AddGrpc();
builder.Services.AddAutoGrpc(
    o => o.EnableReflection = true,
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);

var app = builder.Build();
app.MapAutoGrpcServices(
    typeof(UserService).Assembly,
    typeof(IUserService).Assembly);
app.Run();
```

生产环境建议关闭 reflection，并显式传入程序集，避免扫描全部已加载程序集。

---

## 3. AutoGrpc.Client（客户端集成包）

作用：注册契约层生成的强类型客户端，屏蔽原生 gRPC 客户端构造与 h2c 开关细节。

- `AddAutoGrpcClient<TClient>(Uri address)` / `AddAutoGrpcClient<TClient>(Action<GrpcClientFactoryOptions>)`。
- `TClient` 可传生成器生成的强类型客户端类（如 `UserServiceClient`），也可直接传它实现的接口（如 `IUserServiceClient`）——接口会通过 `AutoGrpcClientAttribute.InterfaceType` 自动解析到实现类，业务代码依赖接口时无需知道实现类名。
- `AddAutoGrpcClients(...)`：批量注册程序集中的所有强类型客户端。
- 读取生成器写在客户端类上的 `AutoGrpcClientAttribute` 解析原生客户端类型；同时把生成的 `I{Service}Client` 注册到同一实现（按实现类或接口解析拿到的是同一实例）。
- `http://` 地址会自动开启 `System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport`；生产环境建议 `https://`，由 TLS + ALPN 协商 HTTP/2。
- 目标框架 net10.0，仅支持 .NET 10，不兼容低版本 .NET。

依赖：`AutoGrpc 1.0.0`、`Grpc.Net.ClientFactory 2.85.0`（其 net10.0 依赖组含 `Grpc.Net.Client 2.85.0` 与 `Microsoft.Extensions.Http 8.0.1`）。

用法：

```csharp
builder.Services.AddAutoGrpcClient<UserServiceClient>(new Uri("https://localhost:5001"));
// 也可以直接传接口：AddAutoGrpcClient<IUserServiceClient>(new Uri("https://localhost:5001"));
var client = host.Services.GetRequiredService<IUserServiceClient>();
var user = await client.GetUser(1);
```

---

## 包之间的关系

```text
契约层  ──引用──>  AutoGrpc（核心）
服务端  ──引用──>  AutoGrpc.AspNetCore ──依赖──> AutoGrpc
客户端  ──引用──>  AutoGrpc.Client      ──依赖──> AutoGrpc
```

三个包必须保持同一版本（1.0.0）。核心包同时承担运行时库与构建管线角色；`build/AutoGrpc.targets` 位于 `build/` 而非 `buildTransitive/`，因此消费方必须直接 `PackageReference` 核心包，不能只靠传递依赖。

---

## 环境与注意事项

- 构建机需要 **.NET SDK 10 + .NET 10 运行时**：三个库与生成器均为 net10.0，生成器以 `dotnet exec` 运行，依赖 .NET 10 运行时。
- 不再兼容低版本 .NET；低版本项目无法引用这三个包。
- 生成器架构兼容：纯 DLL 由 `dotnet exec` 运行，跨平台通用（Windows / Linux / macOS、x86 / x64 / ARM64），无需任何架构专属的 apphost 或单文件 exe；如需强制指定生成器路径，设置 `AutoGrpcGeneratorDll`。
- 核心包仅携带一份生成器 DLL 及其依赖，实测约 3.9 MB（此前双单文件 exe + 兜底 DLL 约 17 MB）。
- DTO 字段映射由生成的 `AutoGrpcMappings.g.cs` 直接赋值，不经过反射；`DtoMapper` 仅作动态/旧生成物兜底。
- 增量构建：`refs.txt`、`usings.txt`、业务源码与生成器 DLL 都纳入 MSBuild `Inputs`，依赖变化后应执行 Rebuild 以确保重新生成。

## 打包与复现

在仓库根目录执行：

```bash
bash pack.sh
```

脚本按三个项目分别 `dotnet pack`，统一 `-p:Version=1.0.0`，输出到 `artifacts/nuget/`。不使用 `-p:PackageId`：命令行全局属性会传播到 `ProjectReference`，可能把核心依赖名改错；各项目的默认 `PackageId` 已等于程序集名。

产物：

- `artifacts/nuget/AutoGrpc.1.0.0.nupkg` + `AutoGrpc.1.0.0.snupkg`
- `artifacts/nuget/AutoGrpc.AspNetCore.1.0.0.nupkg` + `AutoGrpc.AspNetCore.1.0.0.snupkg`
- `artifacts/nuget/AutoGrpc.Client.1.0.0.nupkg` + `AutoGrpc.Client.1.0.0.snupkg`

当前脚本只打本地包，不做 `dotnet nuget push`；发布到 nuget.org 或 GitHub Packages 时需另行指定源与凭据。

本地验证时，在消费项目目录添加 `NuGet.Config`，把 `D:/daydayup/AutoGrpc/artifacts/nuget` 作为包源即可。
