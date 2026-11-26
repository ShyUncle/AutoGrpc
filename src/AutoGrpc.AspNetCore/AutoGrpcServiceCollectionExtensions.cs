using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AutoGrpc
{
    /// <summary>AutoGrpc 便捷配置扩展。</summary>
    public static class AutoGrpcOptionsExtensions
    {
        /// <summary>注册一个全局过滤器，按添加顺序执行。</summary>
        public static AutoGrpcOptions AddFilter<TFilter>(this AutoGrpcOptions options) where TFilter : IGrpcFilter
        {
            options.GlobalFilters.Add(typeof(TFilter));
            return options;
        }

        /// <summary>启用 gRPC-Web，并按传入的前端源地址配置 CORS（默认 "*"，仅用于开发）。</summary>
        public static AutoGrpcOptions UseGrpcWeb(this AutoGrpcOptions options, bool enabled = true, params string[] allowedOrigins)
        {
            options.EnableGrpcWeb = enabled;
            if (enabled && allowedOrigins is { Length: > 0 })
            {
                options.GrpcWebAllowedOrigins.Clear();
                foreach (var origin in allowedOrigins)
                    if (!string.IsNullOrWhiteSpace(origin))
                        options.GrpcWebAllowedOrigins.Add(origin);
            }
            return options;
        }
    }

    public static class AutoGrpcServiceCollectionExtensions
    {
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

            // 浏览器调用 gRPC-Web 必须配置 CORS；用户配置了来源时，注册一个专门的策略
            if (options.EnableGrpcWeb && options.GrpcWebAllowedOrigins.Count > 0)
            {
                services.AddCors(cors => cors.AddPolicy("AutoGrpc_Web", BuildCorsPolicy(options.GrpcWebAllowedOrigins)));
            }

            var scanned = assemblies is { Length: > 0 } ? assemblies : AppDomain.CurrentDomain.GetAssemblies();

            foreach (var type in scanned.SelectMany(SafeGetTypes))
            {
                if (type.IsClass && !type.IsAbstract && typeof(IGrpcFilter).IsAssignableFrom(type))
                {
                    services.TryAddScoped(type);
                }
            }

            foreach (var implType in scanned.SelectMany(SafeGetTypes))
            {
                if (implType.IsClass && !implType.IsAbstract &&
                    implType.Name.EndsWith("GrpcImpl", StringComparison.Ordinal))
                {
                    services.TryAddScoped(implType);
                }
            }

            foreach (var serviceType in scanned.SelectMany(SafeGetTypes))
            {
                var attribute = serviceType.GetCustomAttribute<GrpcServiceAttribute>(inherit: false);
                if (attribute == null) continue;

                if (serviceType.IsInterface)
                {
                    var implementations = scanned
                        .SelectMany(SafeGetTypes)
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

        /// <summary>
        /// 注册 gRPC-Web 所需的 CORS 策略：允许 POST、gRPC-Web 需要的 content-type，暴露响应头。
        /// </summary>
        private static Action<CorsPolicyBuilder> BuildCorsPolicy(IList<string> origins)
        {
            return builder =>
            {
                if (origins.Count == 1 && origins[0] == "*")
                {
                    builder.AllowAnyOrigin();
                }
                else
                {
                    builder.WithOrigins(origins.ToArray());
                }

                builder.WithMethods("POST", "OPTIONS");
                builder.WithHeaders(
                    "Content-Type",
                    "x-grpc-web",
                    "x-user-agent",
                    "grpc-timeout",
                    "grpc-encoding",
                    "grpc-accept-encoding",
                    "authorization");
                // 暴露 gRPC-Web 在响应 trailers/headers 中携带的状态头
                builder.WithExposedHeaders(
                    "grpc-status",
                    "grpc-message",
                    "grpc-encoding",
                    "grpc-accept-encoding");
                builder.SetPreflightMaxAge(TimeSpan.FromMinutes(30));
            };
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

    /// <summary>
    /// AutoGrpc 应用管线中间件扩展：在路由之后、端点之前插入 gRPC-Web 与 CORS 支持。
    /// 为了在 Program.cs 里用一行就能完成配置，不再让用户手动拼 UseGrpcWeb/UseCors 顺序。
    /// </summary>
    public static class AutoGrpcApplicationBuilderExtensions
    {
        /// <summary>
        /// 根据 <see cref="AutoGrpcOptions"/> 自动插入 CORS（gRPC-Web 浏览器调用必须）与 UseGrpcWeb 中间件。
        /// 必须在 <c>UseRouting()</c> 之后、<c>MapAutoGrpcServices()</c> 之前调用。
        /// </summary>
        public static IApplicationBuilder UseAutoGrpcWeb(this IApplicationBuilder app)
        {
            var options = app.ApplicationServices.GetService<AutoGrpcOptions>();
            if (options == null || !options.EnableGrpcWeb) return app;

            if (options.GrpcWebAllowedOrigins.Count > 0)
            {
                app.UseCors("AutoGrpc_Web");
            }

            // DefaultEnabled = true：所有 MapGrpcService 端点默认接受 gRPC-Web 请求
            app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
            return app;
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

            // 反射调用 endpoints.MapGrpcService<T>()。
            // 由于 UseGrpcWeb(DefaultEnabled = true) 已在中间件开启，这里无需再逐端点 EnableGrpcWeb()。
            foreach (var implType in implTypes)
            {
                var boundMap = genericMapMethod.MakeGenericMethod(implType);
                boundMap.Invoke(null, new object[] { endpoints });
                logger?.LogInformation("AutoGrpc: mapped gRPC service {Service} (gRPC-Web={WebEnabled})",
                    implType.FullName, options?.EnableGrpcWeb ?? true);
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
