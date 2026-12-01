using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AutoGrpc
{
    public static class AutoGrpcServiceCollectionExtensions
    {
        public static IServiceCollection AddAutoGrpc(
    this IServiceCollection services,
    params Assembly[] assemblies)
        {
            return services.AddAutoGrpc(null, assemblies);
        }
        /// <summary>
        /// 自动扫描并注册所有标记了 [GrpcService] 的业务类（或标记接口的实现类）。
        /// 不传程序集时，扫描当前已加载的全部程序集，因此契约层与服务端分层部署也能正确发现。
        /// </summary>
        public static IServiceCollection AddAutoGrpc(
            this IServiceCollection services,
            Action<AutoGrpcOptions>? configure = null,
            params Assembly[] assemblies)
        {

            var options = new AutoGrpcOptions();
            configure?.Invoke(options);

            services.TryAddSingleton(options);

            if (options.EnableReflection)
            {
                services.AddGrpcReflection();
            }

            var scanned = assemblies is { Length: > 0 } ? assemblies : AppDomain.CurrentDomain.GetAssemblies();
            // 程序集扫描在启动阶段只做一次：后续三轮注册复用同一份类型快照，
            // 避免 GetTypes() 对每个程序集重复反射。
            var allTypes = scanned.SelectMany(SafeGetTypes).ToArray();

            foreach (var implType in allTypes)
            {
                if (implType.IsClass && !implType.IsAbstract &&
                    implType.Name.EndsWith("GrpcImpl", StringComparison.Ordinal))
                {
                    services.TryAddScoped(implType);
                }
            }

            foreach (var serviceType in allTypes)
            {
                var attribute = serviceType.GetCustomAttribute<GrpcServiceAttribute>(inherit: false);
                if (attribute == null) continue;

                if (serviceType.IsInterface)
                {
                    var implementations = allTypes
                        .Where(t => t.IsClass && !t.IsAbstract && serviceType.IsAssignableFrom(t))
                        .ToList();

                    foreach (var implementation in implementations)
                    {
                        services.TryAddScoped(serviceType, implementation);
                    }
                }
                else
                {
                    services.TryAddScoped(serviceType);
                }
            }

            return services;
        }

        internal static IEnumerable<Type> SafeGetTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null)!;
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }
    }

    public static class AutoGrpcEndpointExtensions
    {
        /// <summary>
        /// 将所有自动生成的服务实现映射到端点路由，并按需映射 gRPC 反射端点。
        /// </summary>
        public static IEndpointRouteBuilder MapAutoGrpcServices(
            this IEndpointRouteBuilder endpoints,
            params Assembly[] assemblies)
        {
            var scanned = assemblies is { Length: > 0 } ? assemblies : AppDomain.CurrentDomain.GetAssemblies();

            var implTypes = scanned
                .SelectMany(AutoGrpcServiceCollectionExtensions.SafeGetTypes)
                .Where(t => t.IsClass && !t.IsAbstract && t.Name.EndsWith("GrpcImpl", StringComparison.Ordinal))
                .ToList();

            var logger = endpoints.ServiceProvider.GetService<ILoggerFactory>()
                ?.CreateLogger("AutoGrpc");

            var genericMapMethod = typeof(GrpcEndpointRouteBuilderExtensions)
                .GetMethods()
                .First(m => m.Name == "MapGrpcService" && m.IsGenericMethodDefinition);

            var options = endpoints.ServiceProvider.GetService<AutoGrpcOptions>();

            foreach (var implType in implTypes)
            {
                var boundMap = genericMapMethod.MakeGenericMethod(implType);
                boundMap.Invoke(null, new object[] { endpoints });
                logger?.LogInformation("AutoGrpc: mapped gRPC service {Service}", implType.FullName);
            }

            if (options == null || options.EnableReflection)
            {
                endpoints.MapGrpcReflectionService();
                logger?.LogInformation("AutoGrpc: gRPC reflection endpoint mapped");
            }

            return endpoints;
        }
    }
}