using System.Globalization;
using System.Text.RegularExpressions;
using AutoGrpc.Tests.Contracts;
using Google.Protobuf;
using Xunit;
using GenOrder = AutoGrpc.Tests.Contracts.AutoGrpcGenerated.Order;
using GenOrderStatus = AutoGrpc.Tests.Contracts.AutoGrpcGenerated.OrderStatus;

namespace AutoGrpc.Tests;

/// <summary>
/// DTO ↔ protobuf 消息映射的回归测试。
/// 重点覆盖曾经出错的地方：decimal/Guid 被当成消息类型、DateTime? 静默退化为 string。
/// </summary>
public class DtoMapperTests
{
    private static Order MakeOrder() => new()
    {
        Id = 7,
        Name = "订单A",
        Amount = 1234.56m,
        Key = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff"),
        OptionalAmount = 99.95m,
        OptionalKey = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        Status = OrderStatus.Paid,
        CreatedAt = new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Utc),
        Count = 42,
        Tags = new List<string> { "vip", "rush" },
        Metadata = new Dictionary<string, string> { ["channel"] = "app" },
        Splits = new List<decimal> { 100.5m, 200.25m },
    };

    [Fact]
    public void DecimalAndGuid_RoundTrip_PreservesValues()
    {
        var dto = MakeOrder();
        var msg = new GenOrder();
        DtoMapper.PopulateMessage(dto, msg);

        var back = new Order();
        DtoMapper.PopulateDto(msg, back);

        Assert.Equal(dto.Amount, back.Amount);
        Assert.Equal(dto.Key, back.Key);
        Assert.Equal(dto.OptionalAmount, back.OptionalAmount);
        Assert.Equal(dto.OptionalKey, back.OptionalKey);
    }

    /// <summary>
    /// decimal 必须按不变文化承载：若实现用了当前区域，
    /// 在 de-DE 这类小数点为逗号的区域会解析失败，这个用例就会红。
    /// </summary>
    [Fact]
    public void Decimal_UsesInvariantCulture_RegardlessOfCurrentCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var dto = MakeOrder();
            var msg = new GenOrder();
            DtoMapper.PopulateMessage(dto, msg);

            // 序列化后的文本必须是点号小数（InvariantCulture），不能是逗号
            Assert.Equal("1234.56", msg.Amount);

            var back = new Order();
            DtoMapper.PopulateDto(msg, back);
            Assert.Equal(dto.Amount, back.Amount);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void NullableFields_NullRoundTrip_StaysNull()
    {
        var dto = new Order { Id = 1, Name = "空值", Amount = 0m, Key = Guid.Empty };
        var msg = new GenOrder();
        DtoMapper.PopulateMessage(dto, msg);

        var back = new Order();
        DtoMapper.PopulateDto(msg, back);

        Assert.Null(back.OptionalAmount);
        Assert.Null(back.OptionalKey);
        Assert.Null(back.CreatedAt);
        Assert.Null(back.Count);
    }

    [Fact]
    public void Timestamp_KeepsUtcInstant()
    {
        var dto = MakeOrder();
        var msg = new GenOrder();
        DtoMapper.PopulateMessage(dto, msg);

        // 必须真映射成 Timestamp，而不是退化成字符串字段
        Assert.NotNull(msg.CreatedAt);

        var back = new Order();
        DtoMapper.PopulateDto(msg, back);
        Assert.Equal(dto.CreatedAt!.Value, back.CreatedAt!.Value);
    }

    [Fact]
    public void CollectionsAndEnum_RoundTrip()
    {
        var dto = MakeOrder();
        var msg = new GenOrder();
        DtoMapper.PopulateMessage(dto, msg);

        Assert.Equal(GenOrderStatus.Paid, msg.Status);

        var back = new Order();
        DtoMapper.PopulateDto(msg, back);

        Assert.Equal(dto.Status, back.Status);
        Assert.Equal(dto.Tags, back.Tags);
        Assert.Equal("app", back.Metadata["channel"]);
        Assert.Equal(dto.Splits, back.Splits);
    }

    /// <summary>
    /// 序列化再反序列化（走真实 wire 字节），确保映射结果本身是合法 protobuf。
    /// </summary>
    [Fact]
    public void WireRoundTrip_ProducesValidProtobuf()
    {
        var dto = MakeOrder();
        var msg = new GenOrder();
        DtoMapper.PopulateMessage(dto, msg);

        var bytes = msg.ToByteArray();
        Assert.True(bytes.Length > 0);

        var parsed = GenOrder.Parser.ParseFrom(bytes);
        var back = new Order();
        DtoMapper.PopulateDto(parsed, back);

        Assert.Equal(dto.Amount, back.Amount);
        Assert.Equal(dto.Key, back.Key);
        Assert.Equal(dto.Splits, back.Splits);
    }

    [Fact]
    public void DtoWithoutParameterlessCtor_ThrowsClearError()
    {
        // 无无参构造的 DTO 应给出明确异常，而不是运行期返回 null。
        // 走非泛型入口（泛型入口本身有 new() 约束，编译期就挡住了）。
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DtoMapper.FromProto(new GenOrder(), typeof(NoDefaultCtorDto)));
        Assert.Contains("无参构造函数", ex.Message);
    }
}

/// <summary>故意不提供无参构造函数，用于验证错误提示。</summary>
public class NoDefaultCtorDto
{
    public NoDefaultCtorDto(string name) => Name = name;
    public string Name { get; set; }
}