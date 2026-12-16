using System.Collections.Concurrent;
using System.Data;
using System.Text.Json.Nodes;
using Npgsql;
using QaaS.Framework.Protocols.ConfigurationObjects.Sql;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class SqlConcurrentWritesTests
{
    private sealed class Sender(NpgsqlConnection connection) : PostgreSqlProtocol(
        new PostgreSqlSenderConfig { TableName = "orders" }, Globals.Logger, connection)
    {
        private int _active;
        public ConcurrentQueue<int> Written { get; } = new();

        protected override void InsertChunkToTable(DataTable rows) => Write(rows);
        protected override void RowInsertIntoTable(DataTable rows) => Write(rows);

        private void Write(DataTable rows)
        {
            var active = Interlocked.Increment(ref _active);
            try
            {
                if (active != 1)
                    throw new InvalidOperationException("Overlapping commands on one connection.");
                Thread.Yield();
                foreach (DataRow row in rows.Rows)
                {
                    var id = (int)row["id"];
                    if (id < 0)
                        throw new DataException("Rejected row.");
                    Written.Enqueue(id);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    private static Data<object> Row(int id) => new() { Body = new JsonObject { ["id"] = id } };

    [Test]
    public async Task SingleAndChunkSends_DoNotOverlapOnTheSharedConnection()
    {
        await using var connection = new NpgsqlConnection();
        var sender = new Sender(connection);
        using var gate = new Barrier(4);
        var jobs = Enumerable.Range(0, 4).Select(worker => Task.Factory.StartNew(() =>
        {
            if (!gate.SignalAndWait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Workers did not start.");
            for (var i = 0; i < 64; i++)
            {
                var row = Row(worker * 64 + i);
                var receipt = worker % 2 == 0 ? sender.Send(row) : sender.SendChunk([row]).Single();
                Assert.That(receipt.Body, Is.SameAs(row.Body));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(sender.Written.Order(), Is.EqualTo(Enumerable.Range(0, 256)));
    }

    [Test]
    public async Task RejectedChunk_ReleasesTheConnectionForAnotherWorkerWithoutRetrying()
    {
        await using var connection = new NpgsqlConnection();
        var sender = new Sender(connection);
        Assert.Throws<DataException>(() => sender.SendChunk([Row(-1)]).ToList());
        var row = Row(2);
        var sent = await Task.Run(() => sender.Send(row)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(sent.Body, Is.SameAs(row.Body));
        Assert.That(sender.Written, Is.EqualTo(new[] { 2 }));
    }
}
