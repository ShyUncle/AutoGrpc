using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Grpc.Net.ClientFactory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AutoGrpc
{
    /// <summary>gRPC-Web 连接模式，和官方 GrpcWebMode 一一对应。</summary>
    public enum AutoGrpcWebMode
    {
        /// <summary>不使用 gRPC-Web，走原生 HTTP/2 gRPC（默认）。</summary>
        None = 0,
        /// <summary>application/grpc-web-text：base64 编码，兼容性最好，支持服务端流。</summary>
        GrpcWebText = 1,
        /// <summary>application/grpc-web：二进制模式，性能更好，同样支持服务端流。</summary>
        GrpcWeb = 2,
    }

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
            return services.AddAutoGrpcClient<TClient>(o => o.Address = address, AutoGrpcWebMode.None);
        }

        /// <summary>
        /// 注册 AutoGrpc 强类型客户端，并指定是否走 gRPC-Web。
        /// 当服务端在浏览器可达的地方（或经过 Nginx/CDN 等只支持 HTTP/1.1 的网关）时，用 gRPC-Web 模式。
        /// <para>
        /// gRPC-Web 模式会自动：
        /// <list type="bullet">
        ///   <item>用 <see cref="GrpcWebHandler"/> 包装 HttpHandler，将 <c>application/grpc</c> 帧转换为 <c>application/grpc-web</c>；</item>
        ///   <item>强制底层 HttpClient 走 HTTP/1.1（<c>HttpVersion=1.1 + VersionPolicy=RequestVersionExact</c>），避免服务端因 HTTP/2 不可达返回 <c>HTTP_1_1_REQUIRED (0xd)</c>。</item>
        /// </list>
        /// </para>
        /// </summary>
        public static IServiceCollection AddAutoGrpcClient<TClient>(
            this IServiceCollection services,
            Uri address,
            AutoGrpcWebMode webMode)
            where TClient : class
        {
            return services.AddAutoGrpcClient<TClient>(o => o.Address = address, webMode);
        }

        /// <summary>
        /// 注册 AutoGrpc 强类型客户端，自行配置底层 gRPC 客户端选项（走原生 gRPC）。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClient<TClient>(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure)
            where TClient : class
        {
            return services.AddAutoGrpcClient<TClient>(configure, AutoGrpcWebMode.None);
        }

        /// <summary>
        /// 注册 AutoGrpc 强类型客户端，自行配置底层 gRPC 客户端选项并选择 gRPC-Web 模式。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClient<TClient>(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure,
            AutoGrpcWebMode webMode)
            where TClient : class
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var clientType = typeof(TClient);
            var nativeClientType = InferNativeClientType(clientType);

            var httpBuilder = AddGrpcClientInternal(services, nativeClientType, configure);

            if (webMode == AutoGrpcWebMode.None)
            {
                // 原生 gRPC：必须开启明文 h2c 支持，否则 http:// 地址会被 SocketsHttpHandler 降级到 HTTP/1.1，
                // 然后被 Kestrel 以 HTTP_1_1_REQUIRED (0xd) 拒绝。
                // 该开关是进程级的，确保只设一次。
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
            }
            else
            {
                var mode = webMode switch
                {
                    AutoGrpcWebMode.GrpcWebText => GrpcWebMode.GrpcWebText,
                    _ => GrpcWebMode.GrpcWeb,
                };

                // gRPC-Web 模式：用 GrpcWebHandler 做协议转换，并强制走 HTTP/1.1，
                // 不允许升级到 HTTP/2，避免出现 HTTP_1_1_REQUIRED 错误。
                httpBuilder.ConfigureChannel(o =>
                {
                    // GrpcWebHandler 作为最外层 handler，内部用 HttpClientHandler 发普通 HTTP/1.1 请求。
                    // 不再设置 GrpcWebHandler.HttpVersion（已过时），通过 Channel 的 HttpVersion + Policy 控制。
                    o.HttpHandler = new GrpcWebHandler(mode, new HttpClientHandler());
                    o.HttpVersion = new Version(1, 1);
                    o.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                });

                // GrpcClientFactory 同时会构造底层 HttpClient，要确保它也走 HTTP/1.1 而不是尝试 h2c 升级。
                httpBuilder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler());
                httpBuilder.ConfigureHttpClient(c =>
                {
                    c.DefaultRequestVersion = new Version(1, 1);
                    c.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                });
            }

            services.TryAddScoped(clientType);
            return services;
        }

        /// <summary>
        /// 批量注册程序集中的所有强类型客户端，走原生 HTTP/2 gRPC。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClients(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure,
            params Assembly[] assemblies)
        {
            return services.AddAutoGrpcClients(configure, AutoGrpcWebMode.None, assemblies);
        }

        /// <summary>
        /// 批量注册程序集中的所有强类型客户端，并指定 gRPC-Web 模式。
        /// </summary>
        public static IServiceCollection AddAutoGrpcClients(
            this IServiceCollection services,
            Action<GrpcClientFactoryOptions> configure,
            AutoGrpcWebMode webMode,
            params Assembly[] assemblies)
        {
            var scanned = assemblies is { Length: > 0 } ? assemblies : AppDomain.CurrentDomain.GetAssemblies();

            var addMethod = typeof(AutoGrpcClientServiceCollectionExtensions)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(AddAutoGrpcClient)
                            && m.IsGenericMethodDefinition
                            && m.GetParameters().Length == 3
                            && m.GetParameters()[1].ParameterType == typeof(Action<GrpcClientFactoryOptions>)
                            && m.GetParameters()[2].ParameterType == typeof(AutoGrpcWebMode));

            foreach (var type in scanned.SelectMany(SafeGetTypes).Where(IsStronglyTypedClient))
            {
                addMethod.MakeGenericMethod(type).Invoke(null, new object?[] { services, configure, webMode });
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
            var constructor = clientType.GetConstructors()
                .FirstOrDefault(c => c.GetParameters().Length == 1);
            if (constructor == null)
            {
                throw new InvalidOperationException(
                    $"类型 {clientType.FullName} 找不到接收原生 gRPC 客户端的单参数构造函数");
            }

            var nativeClientType = constructor.GetParameters()[0].ParameterType;
            if (!IsNativeClient(nativeClientType))
            {
                throw new InvalidOperationException(
                    $"类型 {clientType.FullName} 构造函数的参数 {nativeClientType.FullName} 不是原生 gRPC 客户端类型");
            }

            return nativeClientType;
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
