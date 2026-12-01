using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using Grpc.Net.Client;
using Grpc.Net.ClientFactory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AutoGrpc
{
    public static class AutoGrpcClientServiceCollectionExtensions
    {
        // 进程内一次性开关标记：原生 gRPC 明文 h2c 支持只需设置一次，避免每个客户端重复写。
        private static int s_h2cEnabled;

        /// <summary>
        /// 注册 AutoGrpc 强类型客户端，使用原生 HTTP/2 gRPC。
        /// <para>
        /// 当连接地址是 <c>http://</c>（明文、无 TLS）时，会自动开启 .NET 的
        /// <c>System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport</c> 开关，
        /// 让 HttpClient 允许通过明文 HTTP/2（h2c）发起 gRPC 调用。
        /// 这对应服务端 Kestrel 单独监听一个 <c>Protocols = Http2</c> 的端口（不与 HTTP/1.1 共享）。
        /// </para>
        /// <para>生产环境强烈建议使用 <c>https://</c>，Kestrel 会通过 ALPN 自动协商 HTTP/2。</para>
        /// </summary>
        public static IServiceCollection AddAutoGrpcClient<TClient>(this IServiceCollection services, Uri address)
            where TClient : class
        {
            return services.AddAutoGrpcClient<TClient>(o => o.Address = address);
        }

        /// <summary>
        /// 注册 AutoGrpc 强类型客户端，自行配置底层 gRPC 客户端选项。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClient<TClient>(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure)
            where TClient : class
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var requestedType = typeof(TClient);
            // 允许直接传生成器生成的 IXxxClient 接口：依赖注入场景下业务代码依赖接口，
            // 传接口是自然写法。这里按 AutoGrpcClientAttribute.InterfaceType 找到实现类，
            // 后续仍按实现类注册，并把接口映射回同一实例。
            var clientType = ResolveClientRegistrationType(requestedType);
            // 先生成器写在类上的元数据（显式声明接口与原生客户端类型）；
            // 只有老版本生成物（无该特性）才回落到构造函数推断。
            var descriptor = ResolveDescriptor(clientType);
            var nativeClientType = descriptor.NativeClientType;

            var httpBuilder = AddGrpcClientInternal(services, nativeClientType, configure);

            // 必须开启明文 h2c 支持，否则 http:// 地址会被 SocketsHttpHandler 降级到 HTTP/1.1，
            // 然后被 Kestrel 以 HTTP_1_1_REQUIRED (0xd) 拒绝。该开关是进程级的，确保只设一次。
            if (System.Threading.Interlocked.Exchange(ref s_h2cEnabled, 1) == 0)
            {
                AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            }

            httpBuilder.ConfigureChannel(o =>
            {
                // 允许在非 TLS 场景下通过 HTTP/2（h2c）发起连接；
                // 服务端需监听一个 Protocols=Http2 的端点（不能与 HTTP/1.1 混合在同一个明文端口上）。
                o.HttpHandler = new HttpClientHandler();
            });

            services.TryAddScoped(clientType);
            // 把生成的 IXxxClient 接口也注册到同一实现：业务代码只依赖接口，
            // 换实现或加装饰器时不需要动调用方。接口来自生成器元数据，不做名字猜测。
            if (descriptor.InterfaceType != null && descriptor.InterfaceType != clientType)
            {
                services.TryAddScoped(descriptor.InterfaceType, sp => sp.GetRequiredService(clientType));
            }
            // 若调用方传的是接口，而生成器声明的接口与它不同（例如手写的父接口），
            // 也把调用方传的接口指向同一实例，保证按接口解析一定拿得到。
            if (requestedType.IsInterface && requestedType != clientType
                && requestedType != descriptor.InterfaceType)
            {
                services.TryAddScoped(requestedType, sp => sp.GetRequiredService(clientType));
            }
            return services;
        }

        /// <summary>客户端类型 → (接口类型, 原生客户端类型) 的解析结果。</summary>
        private readonly struct ClientDescriptor
        {
            public ClientDescriptor(Type? interfaceType, Type nativeClientType)
            {
                InterfaceType = interfaceType;
                NativeClientType = nativeClientType;
            }

            public Type? InterfaceType { get; }
            public Type NativeClientType { get; }
        }

        /// <summary>
        /// 把调用方传入的类型解析为「真正要注册的强类型客户端实现类」。
        /// <para>
        /// 传实现类时原样返回。传生成器生成的 <c>IXxxClient</c> 接口时也支持：
        /// 扫描接口所在程序集，找带 <see cref="AutoGrpcClientAttribute"/> 且
        /// <c>InterfaceType</c> 正好等于该接口的实现类。这样业务代码依赖接口、
        /// 注册时传接口都能工作，不必先知道具体实现类叫什么。
        /// </para>
        /// </summary>
        private static Type ResolveClientRegistrationType(Type requestedType)
        {
            if (!requestedType.IsInterface) return requestedType;

            var matches = new List<Type>();
            // 优先扫接口所在程序集（生成接口与实现类必然在同一契约程序集），
            // 再补扫已加载程序集以覆盖手写接口继承 IXxxClient 的场景。
            var assemblies = new List<Assembly> { requestedType.Assembly };
            assemblies.AddRange(AppDomain.CurrentDomain.GetAssemblies());
            foreach (var asm in assemblies.Distinct())
            {
                foreach (var type in SafeGetTypes(asm))
                {
                    if (!type.IsClass || type.IsAbstract) continue;
                    var attr = type.GetCustomAttributes(typeof(AutoGrpcClientAttribute), inherit: false)
                        .OfType<AutoGrpcClientAttribute>().FirstOrDefault();
                    if (attr == null) continue;
                    if (attr.InterfaceType == requestedType
                        || (requestedType.IsAssignableFrom(attr.InterfaceType)))
                    {
                        if (!matches.Contains(type)) matches.Add(type);
                    }
                }
            }

            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                throw new InvalidOperationException(
                    $"接口 {requestedType.FullName} 找到多个 AutoGrpc 强类型客户端实现：" +
                    string.Join("、", matches.Select(t => t.FullName)) +
                    "。请改用 AddAutoGrpcClient<具体实现类型>() 明确指定。");
            }
            throw new InvalidOperationException(
                $"接口 {requestedType.FullName} 找不到对应的 AutoGrpc 强类型客户端实现。" +
                "请确认契约项目已成功构建（生成类与接口同在契约程序集），" +
                "或直接传生成器生成的强类型客户端类（如 LogServiceClient，带 AutoGrpcClientAttribute）。");
        }

        /// <summary>
        /// 优先读取生成器写入的 <see cref="AutoGrpcClientAttribute"/>；
        /// 缺失时才回落到按单参数构造函数推断（兼容旧生成物）。
        /// </summary>
        private static ClientDescriptor ResolveDescriptor(Type clientType)
        {
            var attribute = clientType
                .GetCustomAttributes(typeof(AutoGrpcClientAttribute), inherit: false)
                .OfType<AutoGrpcClientAttribute>()
                .FirstOrDefault();

            if (attribute != null)
            {
                if (!IsNativeClient(attribute.NativeClientType))
                {
                    throw new InvalidOperationException(
                        $"类型 {clientType.FullName} 的 {nameof(AutoGrpcClientAttribute)} 指向的 " +
                        $"{attribute.NativeClientType.FullName} 不是原生 gRPC 客户端类型");
                }
                return new ClientDescriptor(attribute.InterfaceType, attribute.NativeClientType);
            }

            return new ClientDescriptor(null, InferNativeClientType(clientType));
        }

        /// <summary>
        /// 批量注册程序集中的所有强类型客户端。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClients(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure,
            params Assembly[] assemblies)
        {
            var scanned = assemblies is { Length: > 0 } ? assemblies : AppDomain.CurrentDomain.GetAssemblies();

            var addMethod = typeof(AutoGrpcClientServiceCollectionExtensions)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(AddAutoGrpcClient)
                            && m.IsGenericMethodDefinition
                            && m.GetParameters().Length == 2
                            && m.GetParameters()[1].ParameterType == typeof(Action<GrpcClientFactoryOptions>));

            foreach (var type in scanned.SelectMany(SafeGetTypes).Where(IsStronglyTypedClient))
            {
                addMethod.MakeGenericMethod(type).Invoke(null, new object?[] { services, configure });
            }

            return services;
        }

        private static IHttpClientBuilder AddGrpcClientInternal(
            IServiceCollection services,
            Type nativeClientType,
            Action<GrpcClientFactoryOptions> configure)
        {
            var method = typeof(GrpcClientServiceExtensions)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "AddGrpcClient"
                            && m.IsGenericMethodDefinition
                            && m.GetParameters().Length == 2
                            && m.GetParameters()[1].ParameterType == typeof(Action<GrpcClientFactoryOptions>));
            var bound = method.MakeGenericMethod(nativeClientType);
            return (IHttpClientBuilder)bound.Invoke(null, new object[] { services, configure })!;
        }

        private static Type InferNativeClientType(Type clientType)
        {
            // 常见误用：把 protoc 生成的原生客户端（Xxx.UserServiceClient）传进来。
            // 它本身不是强类型包装类，给出可操作的提示，而不是含糊的"参数类型不对"。
            if (IsProtoNativeClient(clientType))
            {
                throw new InvalidOperationException(
                    $"类型 {clientType.FullName} 是 protoc 生成的原生 gRPC 客户端，不能传给 AddAutoGrpcClient<T>。" +
                    "请传 AutoGrpc 生成的强类型包装客户端（通常在 <契约命名空间>.Services 下，" +
                    "实现了 IGrpcClient / IXxxClient 且带 AutoGrpcClientAttribute）；" +
                    "若要直接使用原生客户端，请改用 Grpc.Net.ClientFactory 的 AddGrpcClient<T>。");
            }

            var constructor = clientType.GetConstructors()
                .FirstOrDefault(c => c.GetParameters().Length == 1);
            if (constructor == null)
            {
                throw new InvalidOperationException(
                    $"类型 {clientType.FullName} 找不到接收原生 gRPC 客户端的单参数构造函数。" +
                    "请确认传的是 AutoGrpc 生成的强类型客户端，而不是业务接口或 DTO。");
            }

            var nativeClientType = constructor.GetParameters()[0].ParameterType;
            if (!IsNativeClient(nativeClientType))
            {
                throw new InvalidOperationException(
                    $"类型 {clientType.FullName} 构造函数的参数 {nativeClientType.FullName} 不是原生 gRPC 客户端类型。" +
                    "请确认传的是 AutoGrpc 生成的强类型客户端（带 AutoGrpcClientAttribute），" +
                    "而不是 protoc 原生客户端或普通业务类型。");
            }

            return nativeClientType;
        }

        /// <summary>识别 protoc 生成的原生客户端：继承 Grpc.Core.ClientBase&lt;T&gt;。</summary>
        private static bool IsProtoNativeClient(Type type)
        {
            if (!type.IsClass || type.IsAbstract) return false;
            for (var t = type.BaseType; t != null; t = t.BaseType)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Grpc.Core.ClientBase<>)) return true;
            }
            return false;
        }

        private static bool IsNativeClient(Type type)
        {
            if (!type.IsClass || type.IsAbstract) return false;
            return type.GetConstructors().Any(c =>
                c.GetParameters().Length == 1 &&
                c.GetParameters()[0].ParameterType == typeof(Grpc.Core.CallInvoker));
        }

        private static bool IsStronglyTypedClient(Type type)
        {
            if (!type.IsClass || type.IsAbstract) return false;
            // 有生成器元数据的（新版本生成物）直接认定，不再检查构造函数形状
            if (type.GetCustomAttributes(typeof(AutoGrpcClientAttribute), inherit: false).Length > 0) return true;
            var constructor = type.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 1);
            return constructor != null && IsNativeClient(constructor.GetParameters()[0].ParameterType);
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
            catch { return Array.Empty<Type>(); }
        }
    }
}
