using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using QaaS.Framework.Protocols.ConfigurationObjects.MongoDb;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public class MongoDbProtocol(MongoDbCollectionSenderConfig configuration, ILogger logger)
    : IChunkSender,
        IDisposable
{
    // The client that holds all the Db's in the mongo server
    private IMongoCollection<BsonDocument>? _mongoCollection;
    private MongoClient? _mongoClient;

    internal MongoDbProtocol(
        MongoDbCollectionSenderConfig configuration,
        ILogger logger,
        IMongoCollection<BsonDocument> collection
    )
        : this(configuration, logger) => _mongoCollection = collection;

    public SerializationType? GetSerializationType() => SerializationType.Json;

    public IEnumerable<DetailedData<object>> SendChunk(IEnumerable<Data<object>> chunkDataToSend)
    {
        var dataToSend = chunkDataToSend.ToList();
        if (dataToSend.Count == 0)
            return [];
        var chunkInsertionTime = DateTime.UtcNow;
        var bsonDocuments = Documents(dataToSend);

        try
        {
            var options =
                configuration.IsOrdered && configuration.BypassDocumentValidation == null
                    ? null
                    : new InsertManyOptions
                    {
                        IsOrdered = configuration.IsOrdered,
                        BypassDocumentValidation = configuration.BypassDocumentValidation,
                    };
            _mongoCollection!.InsertMany(bsonDocuments, options);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Error while sending chunk to MongoDB collection {CollectionName}: {Exception}",
                configuration.CollectionName,
                ex
            );
            throw;
        }

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Finished sending chunk");
        return dataToSend
            .Select(message => message.CloneDetailed(chunkInsertionTime))
            .ToImmutableList();
    }

    private IEnumerable<BsonDocument> Documents(IEnumerable<Data<object>> messages)
    {
        using var writer = new MongoDbDocumentWriter();
        foreach (var message in messages)
        {
            if (configuration.UseBsonDocumentDirectly && message.Body is BsonDocument document)
                yield return (BsonDocument)document.DeepClone();
            else
                yield return writer.Serialize(message.Body);
        }
    }

    public void Connect()
    {
        _mongoClient?.Dispose();
        _mongoClient = new MongoClient(configuration.ConnectionString);
        var mongoDb = _mongoClient.GetDatabase(configuration.DatabaseName);
        _mongoCollection = mongoDb.GetCollection<BsonDocument>(configuration.CollectionName);
    }

    public void Disconnect()
    {
        Dispose();
    }

    public void Dispose()
    {
        _mongoClient?.Dispose();
        _mongoClient = null;
    }
}
