namespace AutoGrpc.Tests.Shared;

/// <summary>
/// 故意放在独立工程里的业务类型，用来回归「跨工程引用的 DTO 类型」。
/// <para>
/// 之前的生成器靠 AppDomain + ~/.nuget 猜引用路径，拿不到项目引用的程序集，
/// 于是 proto 里会出现 <c>Money price = 2;</c> 却没有 <c>message Money</c> 定义，
/// protoc 直接报 "Money" is not defined，构建失败。
/// </para>
/// <para>
/// 这里的 <c>decimal</c> 还有第二层含义：它来自「引用程序集」而非本工程源码，
/// Roslyn 对引用程序集里的类型有时算不出 SpecialType，只能靠名称兜底识别。
/// 漏了兜底就会把 System.Decimal 的私有字段当 DTO 展开，生成非法的
/// <c>message Decimal { Byte scale = 1; }</c>。
/// </para>
/// </summary>
public class Money
{
    public decimal Value { get; set; }

    public string Currency { get; set; } = "CNY";
}