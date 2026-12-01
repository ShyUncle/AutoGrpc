using System.Reflection;
using AutoGrpc.Tests.Contracts;
using Xunit;

namespace AutoGrpc.Tests;

/// <summary>
/// 生成契约的回归测试。
/// 之前出现过两类问题，都在这里用反射/特性断言兜住：
/// 1) decimal/Guid 被当成 message 生成 `Decimal amount = 1;`，protoc 直接失败；
/// 2) 客户端只有具体类、没有接口，DI 靠构造函数推断。
/// </summary>
public class GeneratedContractTests
{
    [Fact]
    public void ClientInterface_IsGenerated_AndImplementedByClient()
    {
        var contracts = typeof(IOrderService).Assembly;

        var iface = contracts.GetType("AutoGrpc.Tests.Contracts.IOrderServiceClient");
        Assert.NotNull(iface);
        Assert.True(iface!.IsInterface, "IOrderServiceClient 必须是接口");

        var impl = contracts.GetType("AutoGrpc.Tests.Contracts.OrderServiceClient");
        Assert.NotNull(impl);
        Assert.True(iface.IsAssignableFrom(impl), "OrderServiceClient 必须实现 IOrderServiceClient");
    }

    /// <summary>
    /// 客户端必须携带元数据特性，DI 靠它拿到接口与原生客户端类型，
    /// 而不是猜测「唯一的单参数构造函数」。
    /// </summary>
    [Fact]
    public void ClientHasMetadataAttribute_ForExplicitDiRegistration()
    {
        var impl = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.OrderServiceClient")!;
        var attr = impl.GetCustomAttribute<AutoGrpcClientAttribute>();

        Assert.NotNull(attr);
        Assert.Equal("AutoGrpc.Tests.Contracts.IOrderServiceClient", attr!.InterfaceType.FullName);
        Assert.NotNull(attr.NativeClientType);
        Assert.Contains("OrderService", attr.NativeClientType.FullName);
    }

    /// <summary>四种 rpc 形态都要出现在客户端接口上（含流式）。</summary>
    [Fact]
    public void ClientInterface_CoversAllRpcShapes()
    {
        var iface = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.IOrderServiceClient")!;
        var methods = iface.GetMethods().Select(m => m.Name).ToHashSet();

        Assert.Contains("CreateOrder", methods);   // 一元 + 多参数
        Assert.Contains("GetOrder", methods);      // 一元
        Assert.Contains("ListOrders", methods);    // 服务端流
        Assert.Contains("BatchCreate", methods);   // 客户端流
        Assert.Contains("EchoOrders", methods);    // 双向流
    }

    /// <summary>
    /// 生成的 protobuf 消息里，decimal/Guid 必须用 string 承载。
    /// 注意 protobuf 的 wrapper 规则：proto 里写 google.protobuf.StringValue，
    /// C# 侧属性会生成为原生 string（可空语义由 null 表达），而不是 StringValue 对象；
    /// Int32Value 同理生成为 int?。断言必须按这个规则写，否则测的是错误预期。
    /// </summary>
    [Fact]
    public void DecimalAndGuid_AreMappedToStringOnWire()
    {
        var genOrder = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order")!;

        Assert.Equal(typeof(string), genOrder.GetProperty("Amount")!.PropertyType);
        Assert.Equal(typeof(string), genOrder.GetProperty("Key")!.PropertyType);

        // 可空版本：StringValue → C# 原生 string（null 表示未设置）
        Assert.Equal(typeof(string), genOrder.GetProperty("OptionalAmount")!.PropertyType);
        Assert.Equal(typeof(string), genOrder.GetProperty("OptionalKey")!.PropertyType);

        // 时间必须是 Timestamp，不能退化为 string
        Assert.Equal("Google.Protobuf.WellKnownTypes.Timestamp",
            genOrder.GetProperty("CreatedAt")!.PropertyType.FullName);

        // int? 走 Int32Value → C# 侧 int?
        Assert.Equal(typeof(int?), genOrder.GetProperty("Count")!.PropertyType);
    }

    [Fact]
    public void EnumReferencedOnlyByDtoProperty_IsStillEmitted()
    {
        // Order.Status 是 DTO 字段（不是方法签名），生成的枚举类型必须存在
        var enumType = typeof(IOrderService).Assembly.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.OrderStatus");
        Assert.NotNull(enumType);
        Assert.True(enumType!.IsEnum);
        Assert.Contains("Paid", System.Enum.GetNames(enumType));
    }

    /// <summary>
    /// 生成的字段级映射必须保持 DtoMapper 的语义：Unspecified 时间按 UTC 解释，
    /// 可空值/集合/null 往返后不能丢，也不能靠运行时反射兜底。
    /// </summary>
    [Fact]
    public void GeneratedFieldMapping_RoundTripsNullableAndUnspecifiedTimestamp()
    {
        var asm = typeof(IOrderService).Assembly;
        var mapper = asm.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.AutoGrpcMappings")!;
        var protoType = asm.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order")!;

        var dto = new Order
        {
            Id = 7,
            Name = "映射回归",
            Amount = 1234.56m,
            Key = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff"),
            OptionalAmount = null,
            OptionalKey = null,
            Status = OrderStatus.Paid,
            CreatedAt = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
            Count = 42,
            Tags = new List<string> { "a", "b" },
            Metadata = new Dictionary<string, string> { ["k"] = "v" },
            Splits = new List<decimal> { 1.5m, 2.5m },
        };

        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var proto = Activator.CreateInstance(protoType)!;
        mapper.GetMethod("ToProto_Order", flags)!.Invoke(null, new[] { dto, proto });

        var back = new Order();
        mapper.GetMethod("FromProto_Order", flags)!.Invoke(null, new[] { proto, back });

        Assert.Equal(dto.Id, back.Id);
        Assert.Equal(dto.Amount, back.Amount);
        Assert.Equal(dto.Key, back.Key);
        Assert.Null(back.OptionalAmount);
        Assert.Null(back.OptionalKey);
        Assert.Equal(dto.CreatedAt, back.CreatedAt);
        Assert.Equal(dto.Count, back.Count);
        Assert.Equal(dto.Tags, back.Tags);
        Assert.Equal(dto.Metadata, back.Metadata);
        Assert.Equal(dto.Splits, back.Splits);
    }

    /// <summary>
    /// 本地时间（DateTime.Now 这类 Kind=Local）往返后时钟数字必须原样保留。
    /// 旧实现打包时 ToUniversalTime 平移到 UTC，解包 ToDateTime 返回 UTC，
    /// 业务层 ToString 会差一个时区偏移（东八区差 8 小时）。
    /// </summary>
    [Fact]
    public void GeneratedFieldMapping_LocalDateTime_RoundTripsWallClock()
    {
        var asm = typeof(IOrderService).Assembly;
        var mapper = asm.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.AutoGrpcMappings")!;
        var protoType = asm.GetType("AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order")!;

        // 用明确的本地时间构造，避免依赖运行机器的当前时刻
        var local = new DateTime(2026, 11, 30, 15, 51, 9, DateTimeKind.Local);
        var dto = new Order { Id = 1, CreatedAt = local };

        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var proto = Activator.CreateInstance(protoType)!;
        mapper.GetMethod("ToProto_Order", flags)!.Invoke(null, new[] { dto, proto });

        var back = new Order();
        mapper.GetMethod("FromProto_Order", flags)!.Invoke(null, new[] { proto, back });

        Assert.NotNull(back.CreatedAt);
        // 时钟数字（年/月/日/时/分/秒）必须与传入的本地时间一致，不能被平移
        Assert.Equal(local.Year, back.CreatedAt!.Value.Year);
        Assert.Equal(local.Month, back.CreatedAt.Value.Month);
        Assert.Equal(local.Day, back.CreatedAt.Value.Day);
        Assert.Equal(local.Hour, back.CreatedAt.Value.Hour);
        Assert.Equal(local.Minute, back.CreatedAt.Value.Minute);
        Assert.Equal(local.Second, back.CreatedAt.Value.Second);
    }
}