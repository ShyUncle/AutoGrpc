#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AutoGrpc
{
    /// <summary>
    /// 标记一个类或接口为 AutoGrpc 自动生成的 gRPC 服务。
    /// 所有公开方法都会被自动注册为 RPC 方法，无需手动写 .proto 和继承基类。
    /// 标记在接口上时，实现该接口的类会自动作为服务实现（通过 DI 解析）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcServiceAttribute : Attribute
    {
        /// <summary>服务名，默认使用类型名（接口会自动去掉前缀 I）。</summary>
        public string? ServiceName { get; set; }

        /// <summary>proto 包名，默认由项目根命名空间推导。</summary>
        public string? Package { get; set; }
    }

    /// <summary>标记一个方法忽略，不被注册为 RPC 方法。</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcIgnoreAttribute : Attribute { }

    /// <summary>
    /// 标记 DTO 字段的 proto 字段编号，若不指定则按声明顺序自动编号。
    /// 同时兼容 protobuf-net 的 [ProtoMember(n)]。
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcFieldAttribute : Attribute
    {
        public int Number { get; }
        public GrpcFieldAttribute(int number) => Number = number;
    }

    /// <summary>标记一个属性不属于 proto 消息（不参与序列化）。</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcIgnoreFieldAttribute : Attribute { }

    /// <summary>
    /// 标记一个异常类为 gRPC 业务异常，自动映射到指定的 StatusCode。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class GrpcErrorAttribute : Attribute
    {
        public int StatusCode { get; }
        public GrpcErrorAttribute(int statusCode) => StatusCode = statusCode;
    }

    /// <summary>
    /// AutoGrpc 运行时配置。放在抽象层，使生成的绑定代码无需依赖 ASP.NET Core。
    /// </summary>
    public class AutoGrpcOptions
    {
        /// <summary>是否自动启用 gRPC 反射服务，默认 true，方便用 grpcui/Postman 调试。</summary>
        public bool EnableReflection { get; set; } = true;

        /// <summary>是否启用详细异常信息，默认关闭以避免泄露堆栈，开发环境可开启。</summary>
        public bool EnableDetailedErrors { get; set; }

        /// <summary>全局过滤器类型列表，按注册顺序执行。</summary>
        public List<Type> GlobalFilters { get; } = new List<Type>();

        /// <summary>
        /// 是否为所有已注册的 AutoGrpc 服务启用 gRPC-Web 支持。
        /// 启用后浏览器 JS / Blazor / 走 HTTP/1.1 的代理可以直接调用本服务，无需 Envoy 转发。
        /// 同时会自动插入 UseGrpcWeb 中间件；若你已自行注册过该中间件，保持默认 false 即可。
        /// 默认 true（默认开，对原有 gRPC HTTP/2 客户端无影响）。
        /// </summary>
        public bool EnableGrpcWeb { get; set; } = true;

        /// <summary>
        /// 允许调用本服务的跨域来源列表（CORS）。
        /// 浏览器 gRPC-Web 调用必须经过 CORS；填入前端站点源地址（如 "https://app.example.com"）。
        /// "*" 表示允许任意来源（仅适合开发环境）；留空则不配置 CORS，由宿主自行处理。
        /// </summary>
        public List<string> GrpcWebAllowedOrigins { get; } = new List<string>();
    }

    /// <summary>
    /// gRPC 过滤器接口，用于实现日志、鉴权、参数校验等横切逻辑。
    /// 支持全局注册、服务级 [GrpcFilter] 和方法级 [GrpcFilter]。
    /// </summary>
    public interface IGrpcFilter
    {
        ValueTask<object?> InvokeAsync(GrpcFilterContext context, Func<ValueTask<object?>> next);
    }

    /// <summary>gRPC 过滤器上下文。</summary>
    public abstract class GrpcFilterContext
    {
        /// <summary>当前调用的服务类型。</summary>
        public abstract Type ServiceType { get; }
        /// <summary>当前调用的方法名。</summary>
        public abstract string MethodName { get; }
        /// <summary>调用参数列表。</summary>
        public abstract object?[] Arguments { get; }
        /// <summary>gRPC 服务调用上下文。</summary>
        public abstract global::Grpc.Core.ServerCallContext ServerCallContext { get; }
        /// <summary>取消令牌。</summary>
        public CancellationToken CancellationToken => ServerCallContext.CancellationToken;
    }

    /// <summary>标记服务类或方法使用指定的过滤器。</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
    public sealed class GrpcFilterAttribute : Attribute
    {
        public Type FilterType { get; }
        public GrpcFilterAttribute(Type filterType) => FilterType = filterType;
    }
}
