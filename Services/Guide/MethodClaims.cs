using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Coflnet.Sky.ModCommands.Services;

public interface IMethodClaims
{
    /// <summary>Reserves a canonical task name until the UTC expiry, or renews the user's existing reservation for it.</summary>
    Task<bool> Claim(string userId, string method, DateTime expiresAt);
    Task Release(string userId);
    Task<IReadOnlyDictionary<string, string>> Owners();
}

public sealed class MethodClaims : IMethodClaims
{
    internal const string Channel = "sky-mod-commands:task-method-claims";

    // One sorted set keeps both uniqueness checks atomic and bounds the scan by the task catalog.
    // Members contain (user, method) pairs and scores are expiration times in Unix milliseconds.
    private const string ActiveClaims = """
        local time = redis.call('TIME')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        local active = redis.call('ZRANGEBYSCORE', KEYS[1], '(' .. now, '+inf')

        """;

    private const string ClaimScript = ActiveClaims + """
        if tonumber(ARGV[3]) <= now then return 0 end
        local requested = cmsgpack.pack({ARGV[1], ARGV[2]})
        for _, member in ipairs(active) do
            local claim = cmsgpack.unpack(member)
            if member ~= requested and (claim[1] == ARGV[1] or claim[2] == ARGV[2]) then
                return 0
            end
        end
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
        if redis.call('ZADD', KEYS[1], ARGV[3], requested) == 1 then
            redis.call('PUBLISH', KEYS[1], ARGV[2])
        end
        return 1
        """;

    private const string ReleaseScript = """
        for _, member in ipairs(redis.call('ZRANGE', KEYS[1], 0, -1)) do
            if cmsgpack.unpack(member)[1] == ARGV[1] then
                return redis.call('ZREM', KEYS[1], member)
            end
        end
        return 0
        """;

    private const string OwnersScript = ActiveClaims + """
        local owners = {}
        for _, member in ipairs(active) do
            local claim = cmsgpack.unpack(member)
            owners[#owners + 1] = claim[2]
            owners[#owners + 1] = claim[1]
        end
        return owners
        """;

    private readonly IDatabase database;
    private readonly RedisKey key;

    public MethodClaims(IConnectionMultiplexer redis) : this(redis, Channel) { }

    internal MethodClaims(IConnectionMultiplexer redis, RedisKey key)
    {
        database = redis.GetDatabase();
        this.key = key;
    }

    public async Task<bool> Claim(string userId, string method, DateTime expiresAt)
    {
        var expiresAtMs = new DateTimeOffset(expiresAt).ToUnixTimeMilliseconds();
        var result = await database.ScriptEvaluateAsync(ClaimScript, [key], [userId, method, expiresAtMs]);
        return (int)result == 1;
    }

    public Task Release(string userId) => database.ScriptEvaluateAsync(ReleaseScript, [key], [userId]);

    public async Task<IReadOnlyDictionary<string, string>> Owners()
    {
        var entries = (RedisResult[])await database.ScriptEvaluateAsync(OwnersScript, [key]);
        var owners = new Dictionary<string, string>(entries.Length / 2, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entries.Length; i += 2)
            owners.Add((string)entries[i], (string)entries[i + 1]);
        return owners;
    }
}
