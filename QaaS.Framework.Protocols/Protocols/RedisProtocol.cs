using System.CodeDom.Compiler;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Protocols.ConfigurationObjects.Redis;
using QaaS.Framework.SDK.Extensions;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;
using StackExchange.Redis;

namespace QaaS.Framework.Protocols.Protocols;

public class RedisProtocol(RedisSenderConfig configuration, ILogger logger) : IChunkSender
{
    private IDatabase? _redisDb;
    private ConnectionMultiplexer? _redisConnection;

    internal RedisProtocol(RedisSenderConfig configuration, ILogger logger, IDatabase database)
        : this(configuration, logger) => _redisDb = database;

    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend)
    {
        if (_redisDb == null)
            throw new InvalidOperationException(
                "Redis is not connected. Call Connect() before sending data."
            );

        var toSend = chunkDataToSend.ToArray();
        if (!configuration.UseTransactions)
        {
            var batch = _redisDb.CreateBatch();
            var commands = QueueCommands(batch, toSend);
            batch.Execute();
            // A pipeline has no rollback. Never replay successful commands after a partial failure.
            Task.WhenAll(commands).GetAwaiter().GetResult();
            return toSend.Select(message => message.CloneDetailed()).ToImmutableList();
        }
        var retryCount = 0;
        for (; retryCount < configuration.Retries; retryCount++)
        {
            // Build a fresh transaction for every attempt: a StackExchange.Redis ITransaction cannot be
            // re-executed once it has run, so reusing one across retries would send an empty/invalid batch.
            var redisTransaction = _redisDb.CreateTransaction();
            var commands = QueueCommands(redisTransaction, toSend);
            try
            {
                var result = redisTransaction.ExecuteAsync();
                var committed = result.ConfigureAwait(false).GetAwaiter().GetResult();
                if (!committed || result.Exception?.InnerExceptions.Count > 0)
                    throw new RedisException(
                        result.Exception?.ToString()
                            ?? "Redis transaction did not commit (Execute returned false with no exception)."
                    );
            }
            catch (Exception redisException)
            {
                logger.LogError("Failed to send to redis \n {RedisException}", redisException);
                // The for-loop header increments the retry counter after this delay.
                Thread.Sleep(configuration.RetryIntervalMs);
                continue;
            }
            // EXEC success alone does not mean every command succeeded. Observe command errors
            // outside the retry block: MULTI/EXEC does not roll back successful sibling commands.
            Task.WhenAll(commands).GetAwaiter().GetResult();
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Sent batch of size {BatchSize} to Redis successfully", toSend.Length);
            return toSend.Select(message => message.CloneDetailed()).ToImmutableList();
        }

        throw new RedisException($"Failed to send to redis after {retryCount} retries");
    }

    public SerializationType? GetSerializationType() => null;

    private Task[] QueueCommands(IDatabaseAsync batch, Data<object>[] items)
    {
        if (configuration.CombineSameKeyWrites && TryCombine(batch, items) is { } combined)
            return [combined];

        var commands = new Task[items.Length];
        for (var i = 0; i < items.Length; i++)
            commands[i] = QueueCommand(batch, items[i]);
        return commands;
    }

    private Task? TryCombine(IDatabaseAsync batch, Data<object>[] items)
    {
        var type = configuration.RedisDataType;
        if (
            type == RedisDataType.SetString
            || configuration.When != When.Always
            || configuration.CommandFlags != CommandFlags.None
            || items.Length < 2
            || items[0]?.MetaData?.Redis?.Key is not { } key
        )
            return null;

        // Validate before queuing anything. Fall back to the ordinary path for malformed
        // rows so validation order, diagnostics and server-side errors stay intact.
        foreach (var item in items)
        {
            if (item?.MetaData?.Redis is not { } metadata || metadata.Key != key || item.Body is not byte[])
                return null;

            switch (type)
            {
                case RedisDataType.HashSet when metadata.HashField is null:
                case RedisDataType.SortedSetAdd when metadata.SetScore is not { } score || !double.IsFinite(score):
                case RedisDataType.GeoAdd when metadata.GeoLongitude is not (>= -180 and <= 180)
                    || metadata.GeoLatitude is not (>= -85.05112878 and <= 85.05112878):
                    return null;
            }
        }

        // Redis applies the arguments in order, including repeated members and fields.
        // LPUSH prepends each argument in turn. Do not reverse the input here.
        static RedisValue Body(Data<object> row) => (byte[])row.Body!;
        return type switch
        {
            RedisDataType.ListLeftPush => batch.ListLeftPushAsync(key, Array.ConvertAll(items, Body)),
            RedisDataType.ListRightPush => batch.ListRightPushAsync(key, Array.ConvertAll(items, Body)),
            RedisDataType.SetAdd => batch.SetAddAsync(key, Array.ConvertAll(items, Body)),
            RedisDataType.HashSet => batch.HashSetAsync(
                key,
                Array.ConvertAll(items, static row => new HashEntry(row.MetaData!.Redis!.HashField, Body(row)))
            ),
            RedisDataType.SortedSetAdd => batch.SortedSetAddAsync(
                key,
                Array.ConvertAll(items, static row => new SortedSetEntry(Body(row), row.MetaData!.Redis!.SetScore!.Value))
            ),
            RedisDataType.GeoAdd => batch.GeoAddAsync(
                key,
                Array.ConvertAll(items, static row => new GeoEntry(
                    row.MetaData!.Redis!.GeoLongitude!.Value,
                    row.MetaData.Redis.GeoLatitude!.Value,
                    Body(row)
                ))
            ),
            _ => null,
        };
    }

    private Task QueueCommand(IDatabaseAsync redisTransaction, Data<object> dataToSend)
    {
        var body = dataToSend.GetByteBody();
        var redisKey = dataToSend.MetaData?.Redis?.Key;
        switch (configuration.RedisDataType)
        {
            case RedisDataType.SetString:
                return redisTransaction.StringSetAsync(
                    redisKey,
                    body,
                    when: configuration.When,
                    flags: configuration.CommandFlags
                );

            case RedisDataType.ListLeftPush:
                return redisTransaction.ListLeftPushAsync(
                    redisKey,
                    body,
                    when: configuration.When,
                    flags: configuration.CommandFlags
                );

            case RedisDataType.ListRightPush:
                return redisTransaction.ListRightPushAsync(
                    redisKey,
                    body,
                    configuration.When,
                    flags: configuration.CommandFlags
                );

            case RedisDataType.SetAdd:
                return redisTransaction.SetAddAsync(redisKey, body);

            case RedisDataType.HashSet:
                var hashEntries = new HashEntry[]
                {
                    new(
                        dataToSend.MetaData?.Redis?.HashField
                            ?? throw new ArgumentException(
                                $"Hash field missing for {RedisDataType.HashSet} action"
                            ),
                        body
                    ),
                };
                return redisTransaction.HashSetAsync(
                    redisKey,
                    hashEntries,
                    flags: configuration.CommandFlags
                );

            case RedisDataType.SortedSetAdd:
                return redisTransaction.SortedSetAddAsync(
                    redisKey,
                    body,
                    dataToSend.MetaData?.Redis?.SetScore
                        ?? throw new ArgumentException(
                            $"Set score missing for {RedisDataType.SortedSetAdd} action"
                        ),
                    flags: configuration.CommandFlags
                );

            case RedisDataType.GeoAdd:
                return redisTransaction.GeoAddAsync(
                    redisKey,
                    new GeoEntry(
                        dataToSend.MetaData?.Redis?.GeoLongitude
                            ?? throw new ArgumentException(
                                $"Geo longitude missing for {RedisDataType.GeoAdd} action"
                            ),
                        dataToSend.MetaData?.Redis?.GeoLatitude
                            ?? throw new ArgumentException(
                                $"Geo latitude missing for {RedisDataType.GeoAdd} action"
                            ),
                        body
                    ),
                    flags: configuration.CommandFlags
                );
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(configuration.RedisDataType),
                    configuration.RedisDataType,
                    "RedisDataType given is not supported"
                );
        }
    }

    public void Connect()
    {
        var configurationOptions = configuration.CreateRedisConfigurationOptions();
        TextWriter consoleWriter = new IndentedTextWriter(Console.Out);
        _redisConnection = ConnectionMultiplexer.Connect(configurationOptions, consoleWriter);
        _redisDb = _redisConnection.GetDatabase(configuration.RedisDataBase);
    }

    public void Disconnect()
    {
        _redisConnection?.Close();
        _redisConnection?.Dispose();
    }
}
