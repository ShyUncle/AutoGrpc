using AutoGrpc;

namespace AutoGrpc.Sample;

public enum UserStatus
{
    Active = 1,
    Disabled = 2,
    Pending = 3,
}

/// <summary>
/// 普通业务 DTO，不含任何 protobuf / gRPC 痕迹。
/// 字段顺序用 [GrpcField] 显式指定；不写则按声明顺序从 1 开始编号。
/// </summary>
public class User
{
    [GrpcField(1)]
    public int Id { get; set; }

    [GrpcField(2)]
    public string Name { get; set; } = "";

    [GrpcField(3)]
    public string Email { get; set; } = "";

    [GrpcField(4)]
    public UserStatus Status { get; set; }

    [GrpcField(5)]
    public DateTime? LastLoginTime { get; set; }

    [GrpcField(6)]
    public int? Age { get; set; }

    [GrpcField(7)]
    public Dictionary<string, string> Metadata { get; set; } = new();
    [GrpcField(8)]
    public decimal? Price { get; set; }
}
