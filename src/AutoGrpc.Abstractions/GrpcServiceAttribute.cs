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

        /// <summary>
        /// 是否将 DateTime/DateTimeOffset 映射为 google.protobuf.Timestamp（默认 true）。
        /// 为 false 时映射为 RFC3339 字符串。
        /// </summary>
        public bool DateTimeAsTimestamp { get; set; } = true;
    }

    /// <summary>标记一个方法忽略，不被注册为 RPC 方法。</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcIgnoreAttribute : Attribute { }

    /// <summary>显式指定 RPC 方法名（默认取 C# 方法名）。</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcMethodAttribute : Attribute
    {
        public string Name { get; }
        public GrpcMethodAttribute(string name) => Name = name;
    }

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
    /// 标记该属性使用 proto3 optional 语义（显式区分未设置与零值）。
    /// 仅对值类型生效；引用类型与 Nullable<T> 默认已经是 optional 语义。
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcOptionalAttribute : Attribute { }

    /// <summary>
    /// 标记一组属性构成 oneof 联合类型。同一 groupName 的字段在同一时刻只能有一个被设置。
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class GrpcOneOfAttribute : Attribute
    {
        public string GroupName { get; }
        public GrpcOneOfAttribute(string groupName) => GroupName = groupName;
    }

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
    }

    /// <summary>
    /// 所有 AutoGrpc 生成客户端的基础接口，便于统一注入与拦截。
    /// </summary>
    public interface IGrpcClient
    {
        /// <summary>底层 CallInvoker（用于高级场景，如自定义拦截器）。</summary>
        global::Grpc.Core.CallInvoker? CallInvoker { get; }
    }

    /// <summary>
    /// 生成器打在强类型客户端上的元数据，显式声明「接口 → 实现 → 原生 gRPC 客户端」三元组。
    /// <para>
    /// 有了它，DI 注册不再需要靠「找唯一的单参数构造函数」去反推底层客户端类型——
    /// 构造函数签名一改就失效的脆弱做法被彻底去掉。
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class AutoGrpcClientAttribute : Attribute
    {
        /// <summary>对外暴露的客户端接口类型（IXxxClient）。</summary>
        public Type InterfaceType { get; }

        /// <summary>Grpc.Tools 生成的原生客户端类型。</summary>
        public Type NativeClientType { get; }

        public AutoGrpcClientAttribute(Type interfaceType, Type nativeClientType)
        {
            InterfaceType = interfaceType;
            NativeClientType = nativeClientType;
        }
    }

    /// <summary>
    /// 辅助访问原生 gRPC 客户端的受保护成员。
    /// <para>
    /// Grpc.Tools 生成的强类型客户端继承自 <c>Grpc.Core.ClientBase</c>，
    /// 而 <c>CallInvoker</c> 在该基类上是 protected，外部无法直接访问，
    /// 这里通过反射读取（只在构造/首次访问时调用一次，反射结果被缓存）。
    /// </para>
    /// </summary>
    public static class GrpcClientInspector
    {
        private static readonly global::System.Reflection.PropertyInfo? s_callInvoker =
            typeof(global::Grpc.Core.ClientBase).GetProperty(
                "CallInvoker",
                global::System.Reflection.BindingFlags.Instance
                | global::System.Reflection.BindingFlags.Public
                | global::System.Reflection.BindingFlags.NonPublic);

        /// <summary>读取原生客户端底层的 CallInvoker；取不到时返回 null。</summary>
        public static global::Grpc.Core.CallInvoker? GetCallInvoker(object? nativeClient)
        {
            if (nativeClient == null || s_callInvoker == null) return null;
            return s_callInvoker.GetValue(nativeClient) as global::Grpc.Core.CallInvoker;
        }
    }

}
