using System.Reflection;
using System.Text.Json;
using QaaS.Framework.SDK.Session;
using QaaS.Framework.SDK.Session.CommunicationDataObjects;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.SDK.Session.MetaDataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.SDK.Tests;

[TestFixture]
public class CommunicationHistoryTests
{
    public record Sale(int Id);
    public record Cancel(int Id);

    private static CommunicationData<object> Rows(params object?[] items) => new()
    {
        Name = "Events",
        SerializationType = SerializationType.Json,
        Data = items.Select((body, index) => new DetailedData<object>
        {
            Body = body,
            Timestamp = DateTime.UnixEpoch.AddSeconds(index),
            MetaData = new MetaData { IoMatchIndex = index }
        }).ToList()
    };

    [Test]
    public void Restore_TypedEventsAndNulls_RetainsPerRecordTypeAndData()
    {
        var rows = Rows(new Sale(1), new Sale(2), null, new Cancel(2), new Sale(3), 33, "note");
        var saved = SessionDataSerialization.SerializeCommunicationData(rows);
        Assert.That(saved.Data[1].Type, Is.Not.SameAs(saved.Data[0].Type));
        var restored = SessionDataSerialization.DeserializeCommunicationData(saved);
        Assert.That(restored.Data, Is.EqualTo(rows.Data));
        saved.Data[1].Type!.TypeFullName = typeof(Cancel).FullName;
        restored = SessionDataSerialization.DeserializeCommunicationData(saved);
        Assert.That(restored.Data[0].Body, Is.EqualTo(new Sale(1)));
        Assert.That(restored.Data[1].Body, Is.EqualTo(new Cancel(2)));
    }

    [Test]
    public void Restore_MissingOrUnresolvableTypes_StillFailAtTheOffendingRecord()
    {
        var saved = SessionDataSerialization.SerializeCommunicationData(Rows(new Sale(1),new Sale(2)));
        var type = saved.Data[1].Type!;
        type.TypeFullName = "Missing.LocalEvent";
        Assert.Throws<TypeLoadException>(() => SessionDataSerialization.DeserializeCommunicationData(saved));
        type.TypeFullName = typeof(Sale).FullName;
        type.AssemblyName = "NoSuch.LocalAssembly";
        Assert.Throws<FileNotFoundException>(() => SessionDataSerialization.DeserializeCommunicationData(saved));
    }

    [Test]
    public void Restore_UsesExistingEntryAssemblyResolutionForEachOmittedAssembly()
    {
        var type = Assembly.GetEntryAssembly()!.GetTypes().First(t => t.FullName != null && !t.ContainsGenericParameters);
        var rows = new SerializedCommunicationData
        {
            Name = "Events", SerializationType = SerializationType.Json,
            Data = Enumerable.Range(0, 3).Select(_ => new SerializedDetailedData
            {
                Type = new SpecificTypeConfig { TypeFullName = type.FullName }
            }).ToList()
        };
        var restored = SessionDataSerialization.DeserializeCommunicationData(rows);
        Assert.That(restored.Data, Has.Count.EqualTo(3));
        Assert.That(rows.Data.Select(x => x.Type!.AssemblyName), Is.All.EqualTo(Assembly.GetEntryAssembly()!.FullName));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StoreAndRestore_PreservesTheSerializedSessionContract(bool indent)
    {
        var rows = Rows(new Sale(1), new Sale(2), new Cancel(1), null);
        var session = new SessionData { Name = "S", Inputs = [rows], Outputs = [] };
        var options = new JsonSerializerOptions { WriteIndented = indent };
        var expected = JsonSerializer.SerializeToUtf8Bytes(new SerializedSessionData
        {
            Name = session.Name,
            Inputs = [SessionDataSerialization.SerializeCommunicationData(rows)],
            Outputs = []
        }, options);
        var bytes = SessionDataSerialization.SerializeSessionData(session, options);
        Assert.That(bytes, Is.EqualTo(expected));
        var restored = SessionDataSerialization.DeserializeSessionData(bytes, options);
        Assert.That(restored.Inputs!.Single().Data, Is.EqualTo(rows.Data));
    }
}
