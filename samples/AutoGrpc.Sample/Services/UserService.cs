using System.Runtime.CompilerServices;

namespace AutoGrpc.Sample;

/// <summary>
/// 业务实现：只写业务逻辑，不继承任何 gRPC 基类、不加 partial、不写 proto。
/// 契约来自 IUserService，四种调用形态由签名自动识别。
/// </summary>
public class UserService : IUserService
{
    private readonly ILogger<UserService> _logger;
    private readonly Dictionary<int, User> _store = new()
    {
        [1] = new User
        {
            Id = 1,
            Name = "张三",
            Email = "zhangsan@example.com",
            Status = UserStatus.Active,
            Price=333,
            LastLoginTime = new DateTime(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc),
            Age = 28,
            Metadata = new Dictionary<string, string> { ["dept"] = "研发", ["level"] = "P6" },
        },
        [2] = new User
        {
            Id = 2,
            Name = "李四",
            Email = "lisi@example.com",
            Status = UserStatus.Disabled,
            Age = null,
            Metadata = new Dictionary<string, string> { ["dept"] = "市场" },
        },
    };

    private int _nextId = 100;

    public UserService(ILogger<UserService> logger)
    {
        _logger = logger;
    }

    public Task<User> GetUser(int userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0) throw new UserNotFoundException(userId);
        if (!_store.TryGetValue(userId, out var user)) throw new UserNotFoundException(userId);
        return Task.FromResult(user);
    }

    public Task<User> CreateUser(
        string name,
        string email,
        UserStatus status = UserStatus.Pending,
        CancellationToken cancellationToken = default)
    {
        var user = new User
        {
            Id = Interlocked.Increment(ref _nextId),
            Name = name,
            Email = email,
            Status = status,
            LastLoginTime = DateTime.UtcNow,
            Metadata = new Dictionary<string, string> { ["source"] = "CreateUser" },
        };
        _store[user.Id] = user;
        _logger.LogInformation("创建用户 {Id} {Name}", user.Id, user.Name);
        return Task.FromResult(user);
    }

    public async IAsyncEnumerable<User> ListUsers([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var user in _store.Values.OrderBy(u => u.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return user;
            await Task.Yield();
        }
    }

    public async Task<int> BatchCreateUsers(IAsyncEnumerable<User> users, CancellationToken cancellationToken = default)
    {
        var count = 0;
        await foreach (var user in users.WithCancellation(cancellationToken))
        {
            user.Id = Interlocked.Increment(ref _nextId);
            user.Metadata["source"] = "BatchCreateUsers";
            _store[user.Id] = user;
            count++;
        }
        return count;
    }

    public async IAsyncEnumerable<User> EchoUsers(
        IAsyncEnumerable<User> users,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var user in users.WithCancellation(cancellationToken))
        {
            user.Name = "echo:" + user.Name;
            yield return user;
        }
    }

    public Task Ping(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Ping 被调用");
        return Task.CompletedTask;
    }

    public Task<string> InternalDiagnostics()
    {
        return Task.FromResult($"users={_store.Count}, nextId={_nextId}");
    }
}
