using System.Data;
using System.Text.Json.Nodes;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Sql;
using QaaS.Framework.SDK.Session.DataObjects;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

[TestFixture]
public class SqlMaterializationTests
{
    private sealed class Inspector(IDbConnection connection) : MockSqlProtocol(
        "lab", new MsSqlSenderConfig { TableName = "items" }, Globals.Logger, connection)
    {
        internal static DataTable Rows(params object?[] values) =>
            GetDataTableFromRawDataChunk(values.Select(value => new Data<object> { Body = value }));

        internal void Write(DataTable rows) => RowInsertIntoTable(rows);
    }

    [Test]
    public void Rows_PreservesNumericTextAndNullColumnPromotion()
    {
        using var rows = Inspector.Rows(
            new { id = 1, description = (string?)null, suffix = "α" },
            new { id = 2, description = "שלום\n\"∑\"", suffix = "β" }
        );

        Assert.Multiple(() =>
        {
            Assert.That(rows.Columns.Cast<DataColumn>().Select(column => column.ColumnName),
                Is.EqualTo(new[] { "id", "suffix", "description" }));
            Assert.That(rows.Columns.Cast<DataColumn>().All(column => column.DataType == typeof(string)), Is.True);
            Assert.That(rows.Rows[0]["description"], Is.SameAs(DBNull.Value));
            Assert.That(rows.Rows[1]["id"], Is.EqualTo("2"));
            Assert.That(rows.Rows[1]["description"], Is.EqualTo("שלום\n\"∑\""));
        });
    }

    [Test]
    public void Rows_JsonObjectKeepsNativeTypesAndColumnOrder()
    {
        using var rows = Inspector.Rows(new JsonObject { ["name"] = "test", ["id"] = 2 });
        Assert.That(rows.Rows[0].ItemArray, Is.EqualTo(new object[] { "test", 2 }));
    }

    [Test]
    public void Rows_InvalidInputFailsBeforeInsert()
    {
        Assert.That(() => Inspector.Rows(new object?[] { null }), Throws.ArgumentException);
        Assert.That(() => Inspector.Rows(123), Throws.InvalidOperationException);
    }

    [Test]
    public void Rows_NestedValuesAndExactDecimalsKeepTheirJsonRepresentation()
    {
        using var rows = Inspector.Rows(new { value = new { nested = "object" }, amount = 12345678901234567890.123400m });
        Assert.That(rows.Rows[0]["value"], Is.EqualTo("{\"nested\":\"object\"}"));
        Assert.That(rows.Rows[0]["amount"], Is.EqualTo("12345678901234567890.123400"));
    }

    [TestCase("POINT(1 2)", "POINT(1 2)")]
    [TestCase("א(ת)", "א(ת)")]
    [TestCase("point()", "point()")]
    [TestCase("plain", "'plain'")]
    [TestCase("prefix point(1)", "'prefix point(1)'")]
    [TestCase(null, "NULL")]
    public void RowInsert_RetainsFormattingAndCommandCount(string? raw, string expected)
    {
        var connection = new Mock<IDbConnection>();
        var command = new Mock<IDbCommand>();
        command.SetupAllProperties();
        connection.Setup(db => db.CreateCommand()).Returns(command.Object);
        var protocol = new Inspector(connection.Object);
        using var rows = Inspector.Rows(new JsonObject { ["value"] = raw });
        protocol.Write(rows);

        command.Verify(db => db.ExecuteNonQuery(), Times.Once);
        Assert.That(command.Object.CommandText, Is.EqualTo($"INSERT INTO items (value) VALUES ({expected})"));
    }
}
