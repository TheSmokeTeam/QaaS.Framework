using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using QaaS.Framework.Infrastructure;
using QaaS.Framework.Protocols.ConfigurationObjects.Sql;
using QaaS.Framework.SDK.Session.DataObjects;
using QaaS.Framework.Serialization;

namespace QaaS.Framework.Protocols.Protocols;

public abstract class BaseSqlProtocol<TDbConnection> : IChunkReader, IChunkSender
    where TDbConnection : class, IDbConnection
{
    private readonly int _insertionTimeTimeZoneOffsetSummerTime;
    private readonly string? _timeZoneId;
    private readonly double _filterSecondsBeforeRunStartTime;
    private readonly Dictionary<string, string>? _columnTypes;
    private readonly bool _parameterizeRows;
    private readonly Lock _writeLock = new();
    private readonly bool _streamResults;
    private readonly string[]? _columnsToRead;

    /// <summary>Server-side projection; omitted configuration selects all columns.</summary>
    protected string ReadProjection
    {
        get
        {
            if (_columnsToRead == null)
                return "*";
            var columns = _columnsToRead.AsEnumerable();
            if (InsertionTimeField != null)
                columns = columns.Append(InsertionTimeField);
            return string.Join(
                ", ",
                columns.Distinct(StringComparer.Ordinal).Select(QuoteReadColumn)
            );
        }
    }

    protected virtual string QuoteReadColumn(string column) =>
        "\"" + column.Replace("\"", "\"\"") + "\"";

    private protected readonly string TableName;
    protected readonly ILogger Logger;
    protected readonly int CommandTimeoutSeconds;
    protected readonly string[]? ColumnsToFilter;

    protected TDbConnection DbConnection = null!;
    protected string? InsertionTimeField { get; set; }
    public DateTime? StartTimeDbTimeZone { get; set; }

    protected virtual DateTime GetCurrentUtcDateTime() => DateTime.UtcNow;

    protected string? WhereStatement { get; set; }

    protected bool FilterFromStartTime { get; set; }

    protected BaseSqlProtocol(
        SqlReaderConfig configurations,
        ILogger logger,
        TDbConnection? dbConnection = null,
        string? timeZoneId = null
    )
        : this((SqlConfig)configurations, logger, dbConnection, timeZoneId)
    {
        _insertionTimeTimeZoneOffsetSummerTime =
            configurations.InsertionTimeTimeZoneOffsetSummerTime;
        ColumnsToFilter = configurations.ColumnsToIgnore;
        _streamResults = configurations.StreamResults;
        _columnsToRead = configurations.ColumnsToRead?.ToArray();
        if (
            _columnsToRead != null
            && (_columnsToRead.Length == 0 || _columnsToRead.Any(string.IsNullOrWhiteSpace))
        )
            throw new ArgumentException(
                "ColumnsToRead must contain nonempty column names.",
                nameof(configurations)
            );
        _filterSecondsBeforeRunStartTime = configurations.FilterSecondsBeforeRunStartTime;
        WhereStatement = configurations.WhereStatement;
        FilterFromStartTime = configurations.ReadFromRunStartTime;
        InsertionTimeField = configurations.InsertionTimeField;
        if (InsertionTimeField == null && !configurations.AllowNoInsertionTimeField)
            Logger.LogWarning(
                "No {InsertionTimeFieldField} was configured for table {TableName}."
                    + " Reads will use a constant timeout and emitted rows will have no Timestamp."
                    + " Set AllowNoInsertionTimeField=true to suppress this warning.",
                nameof(InsertionTimeField),
                TableName
            );
    }

    protected BaseSqlProtocol(
        SqlConfig configurations,
        ILogger logger,
        TDbConnection? dbConnection = null,
        string? timeZoneId = null
    )
    {
        if (dbConnection != null)
            DbConnection = dbConnection;
        CommandTimeoutSeconds = configurations.CommandTimeoutSeconds;
        _columnTypes = configurations.ColumnTypes;
        _parameterizeRows = configurations.ParameterizeRows;
        TableName = configurations.TableName!;
        Logger = logger;
        _timeZoneId = timeZoneId;
    }

    public SerializationType? GetSerializationType() => SerializationType.Json;

    public IEnumerable<DetailedData<object>> ReadChunk(TimeSpan timeout)
    {
        WaitUntilReadTimeoutIsReached(timeout);
        var rowsDetailedDataEnumerable = GetJsonEnumerableFromQuery(
                InsertionTimeField != null
                    ? GetTableQueryArrangedByInsertionTimeFieldAsc()
                    : GetTableQueryWithoutRegardToInsertionTimeField(),
                CommandTimeoutSeconds,
                ColumnsToFilter
            )
            .Select(row => new DetailedData<object>
            {
                Body = row,
                MetaData = null,
                Timestamp = GetDateTimeFromDateTimeField(row)
                    ?.ConvertDateTimeToUtcByTimeZoneOffset(
                        _insertionTimeTimeZoneOffsetSummerTime,
                        timeZoneId: _timeZoneId
                    ),
            });
        return _streamResults
            ? rowsDetailedDataEnumerable
            : rowsDetailedDataEnumerable.ToImmutableList();
    }

    public virtual IEnumerable<DetailedData<object>> SendChunk(
        IEnumerable<Data<object>> chunkDataToSend
    )
    {
        var dataToSend = chunkDataToSend.ToList();
        var dataTable = GetDataTableFromRawDataChunk(dataToSend);
        // Workers can prepare their own tables concurrently. Commands, COPY
        // streams and transactions share this sender's single open connection.
        lock (_writeLock)
        {
            if (_columnTypes is { Count: > 0 })
                InsertTypedChunkToTable(dataTable);
            else
                InsertChunkToTable(dataTable);
        }
        var chunkInsertionTime = DateTime.UtcNow;
        Logger.LogDebug("Finished sending chunk");
        return dataToSend
            .Select(message => message.CloneDetailed(chunkInsertionTime))
            .ToImmutableList();
    }

    private protected DetailedData<object> SendSingleRow(Data<object> item)
    {
        var row = GetDataTableFromRawDataChunk([item]);
        lock (_writeLock)
            RowInsertIntoTable(row);
        return item.CloneDetailed();
    }

    public virtual void Connect()
    {
        DbConnection.Open();
        StartTimeDbTimeZone =
            GetCurrentUtcDateTime()
                .ConvertDateTimeFromUtcToTimeZoneByTimeZoneOffset(
                    _insertionTimeTimeZoneOffsetSummerTime,
                    timeZoneId: _timeZoneId
                ) - TimeSpan.FromSeconds(_filterSecondsBeforeRunStartTime);
    }

    public virtual void Disconnect()
    {
        DbConnection.Close();
        DbConnection.Dispose();
    }

    /// <summary>
    /// Query an sql table and save the result in a json enumerable where every item is a row in the table
    /// </summary>
    /// <param name="queryCommand"> The query to execute to get the table </param>
    /// <param name="commandTimeoutSeconds">The wait time (in seconds) before terminating the attempt to
    /// execute a read sql command and generating an error</param>
    /// <param name="columnsToIgnore">The columns to ignore in the sql query results, if no columns are given
    /// doesn't ignore any columns</param>
    /// <returns>The result of the query </returns>
    protected IEnumerable<JsonObject> GetJsonEnumerableFromQuery(
        string queryCommand,
        int commandTimeoutSeconds = 30,
        string[]? columnsToIgnore = null
    )
    {
        columnsToIgnore ??= [];
        using var command = CreateDbCommand();
        command.CommandText = queryCommand;
        command.CommandTimeout = commandTimeoutSeconds;
        if (DbConnection.State == ConnectionState.Closed)
            DbConnection.Open();
        try
        {
            using (var reader = ExecuteReader(command)) // Query trigger
            {
                while (reader.Read()) // Results rows reader
                {
                    var row = new JsonObject();
                    for (var col = 0; col < reader.FieldCount; col++)
                    {
                        var columnName = reader.GetName(col);
                        if (columnsToIgnore.Contains(columnName))
                            continue;

                        var value = GetValueFromReader(reader, col);
                        row[columnName] = value == DBNull.Value ? null : JsonValue.Create(value);
                    }

                    yield return row;
                }
            }
        }
        finally
        {
            if (DbConnection.State != ConnectionState.Closed)
                DbConnection.Close();
        }
    }

    /// <summary>
    /// Inserts the datatable to the database using INSERT INTO command and executes it one by one.
    /// </summary>
    protected virtual void RowInsertIntoTable(DataTable chunkDataToSend)
    {
        // Untyped, nonparameterized row sends use the connection command factory.
        using var sqlCommand =
            _parameterizeRows || _columnTypes is { Count: > 0 }
                ? CreateDbCommand()
                : DbConnection.CreateCommand();
        sqlCommand.CommandTimeout = CommandTimeoutSeconds;

        if (chunkDataToSend.Rows.Count == 0)
            return;

        // The column order is fixed for the chunk. Reuse the SQL prefix while
        // retaining one execution and a fresh parameter collection per row.
        var names = chunkDataToSend.Columns.Cast<DataColumn>().Select(column => column.ColumnName);
        var columns = string.Join(", ", names).TrimEnd(',', ' ');
        var command = new StringBuilder($"INSERT INTO {TableName} ({columns}) VALUES (");
        var prefixLength = command.Length;
        foreach (DataRow row in chunkDataToSend.Rows)
        {
            if (_parameterizeRows || _columnTypes is { Count: > 0 })
                sqlCommand.Parameters.Clear();

            command.Length = prefixLength;
            foreach (DataColumn column in chunkDataToSend.Columns)
                command.Append($"{GetParsedSqlParameter(row[column], column.ColumnName, sqlCommand)}, ");

            while (command.Length > prefixLength && command[^1] is ',' or ' ')
                command.Length--;

            sqlCommand.CommandText = command.Append(')').ToString();
            sqlCommand.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Inserts a chunk of data to the desired SQL table
    /// </summary>
    protected abstract void InsertChunkToTable(DataTable chunkData);

    /// <summary>
    /// Inserts explicitly typed chunks with parameters for every value.
    /// Unmapped values are bound as data without date or UDT expression inference.
    /// </summary>
    private void InsertTypedChunkToTable(DataTable chunkData)
    {
        using var transaction = BeginChunkTransaction();
        try
        {
            using var command = CreateDbCommand();
            command.Transaction = transaction;
            command.CommandTimeout = CommandTimeoutSeconds;
            foreach (DataRow row in chunkData.Rows)
            {
                command.Parameters.Clear();
                var values = new List<string>();
                foreach (DataColumn column in chunkData.Columns)
                {
                    var parameterName = $"p{column.Ordinal}";
                    var hasType = _columnTypes!.TryGetValue(column.ColumnName, out var sqlType);
                    if (hasType && string.IsNullOrWhiteSpace(sqlType))
                        throw new ArgumentException(
                            $"The SQL type configured for column '{column.ColumnName}' cannot be empty."
                        );

                    var value = row[column];
                    var parameter = CreateSqlParameter(command, parameterName, value);
                    command.Parameters.Add(parameter);
                    values.Add(GetSqlParameterExpression(parameter, hasType ? sqlType : null));
                }

                command.CommandText =
                    $"INSERT INTO {TableName} ({string.Join(", ", chunkData.Columns.Cast<DataColumn>().Select(c => c.ColumnName))}) VALUES ({string.Join(", ", values)})";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch
        {
            try
            {
                transaction.Rollback();
            }
            catch (Exception rollbackException)
            {
                Logger.LogWarning(
                    rollbackException,
                    "Failed to roll back typed chunk insertion into {TableName}",
                    TableName
                );
            }
            throw;
        }
    }

    /// <summary>Provider-specific typed binding can replace a generic SQL CAST (for example Oracle LOBs).</summary>
    protected virtual string GetSqlParameterExpression(IDbDataParameter parameter, string? sqlType)
    {
        var placeholder = $"{SqlParameterPrefix}{parameter.ParameterName}";
        return sqlType == null ? placeholder : $"CAST({placeholder} AS {sqlType})";
    }

    protected virtual IDbTransaction BeginChunkTransaction() => DbConnection.BeginTransaction();

    protected virtual string SqlParameterPrefix => "@";

    protected virtual IDbDataParameter CreateSqlParameter(
        IDbCommand command,
        string name,
        object? value
    )
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = NormalizeSqlValue(value) ?? DBNull.Value;
        return parameter;
    }

    private static object? NormalizeSqlValue(object? value) =>
        value switch
        {
            JsonValue scalar => NormalizeSqlValue(scalar.GetValue<object?>()),
            JsonNode node => node.ToJsonString(),
            JsonElement element => element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                // Keep exact numeric text for provider conversion, including SQL precisions beyond decimal.
                JsonValueKind.Number => element.GetRawText(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => element.GetRawText(),
            },
            _ => value,
        };

    /// <summary>
    /// Creates the db command object used to execute the query on the db
    /// </summary>
    protected virtual IDbCommand CreateDbCommand() => DbConnection.CreateCommand();

    /// <summary>
    /// Executes a db reader for the given command.
    /// </summary>
    protected virtual IDataReader ExecuteReader(IDbCommand command) => command.ExecuteReader();

    /// <summary>
    /// Returns a string of an sql query to get the table by from user configurations by the insertion time field asc
    /// </summary>
    protected abstract string GetTableQueryArrangedByInsertionTimeFieldAsc();

    /// <summary>
    /// Returns a string of an sql query to get the table by from user configurations without using the insertion time field
    /// </summary>
    protected abstract string GetTableQueryWithoutRegardToInsertionTimeField();

    /// <summary>
    /// Returns a string of an sql query to get the most recently changed/inserted row in the table
    /// </summary>
    protected abstract string GetLatestTableRowQuery();

    /// <summary>
    /// A function that gets a value from a specific columns from a db data reader as a generic object
    /// </summary>
    /// <param name="reader"> The db reader </param>
    /// <param name="col"> The column to get the value from </param>
    /// <returns> The value in the column as an object </returns>
    private object GetValueFromReader(IDataRecord reader, int col)
    {
        object value;
        try
        {
            value = reader.GetValue(col);
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidCastException)
        {
            // Taking care of reading a UDT value (user-defined type)
            Logger.LogDebug(
                "Encountered a problem reading value from column {ColumnIndex},"
                    + " getting its value as string",
                col
            );
            value = reader.GetString(col);
        }

        return value;
    }

    /// <summary>
    /// Waits until a period of time the length of the configured timeout has passed since the last message
    /// received in the database
    /// </summary>
    private void WaitUntilReadTimeoutIsReached(TimeSpan timeout)
    {
        if (InsertionTimeField == null)
        {
            Thread.Sleep(timeout);
            return;
        }

        long? milliSecondsSinceLastTableChange = 0;
        do
        {
            Thread.Sleep((int)timeout.TotalMilliseconds - (int)milliSecondsSinceLastTableChange);
            milliSecondsSinceLastTableChange = GetNumberOfMilliSecondsPassedSinceLastTableChange();
            if (milliSecondsSinceLastTableChange == null)
            {
                Logger.LogWarning(
                    "Encountered an issue when getting the number of milliseconds passed "
                        + "since the last table change in table {TableName}"
                        + ", setting amount of time passed since last table change to the timeout",
                    TableName
                );
                milliSecondsSinceLastTableChange = (long)timeout.TotalMilliseconds;
            }
        } while (milliSecondsSinceLastTableChange < (long)timeout.TotalMilliseconds);

        Logger.LogDebug(
            "Read timeout reached for table {TableName} after {MilliSecondsSinceLastTableChange} milliseconds since the latest change",
            TableName,
            milliSecondsSinceLastTableChange
        );
    }

    /// <summary>
    /// Returns the number of milliseconds that have passed since the last table change, if no table change was ever
    /// made or the latest table change time could not be found return null
    /// </summary>
    protected virtual long? GetNumberOfMilliSecondsPassedSinceLastTableChange()
    {
        if (InsertionTimeField == null)
            return null;
        var latestTableRowQuery = GetLatestTableRowQuery();

        try
        {
            var latestChangeTime = GetDateTimeFromDateTimeField(
                GetJsonEnumerableFromQuery(latestTableRowQuery).FirstOrDefault()
            )!.Value;
            Logger.LogTrace(
                "Executed Query {LatestTableRowQuery} to get the time of the latest change to the"
                    + " table {TableName}, Query result is {LatestChangeTime}",
                latestTableRowQuery,
                TableName,
                latestChangeTime
            );

            return (long)
                (
                    GetCurrentUtcDateTime()
                    - latestChangeTime.ConvertDateTimeToUtcByTimeZoneOffset(
                        _insertionTimeTimeZoneOffsetSummerTime,
                        timeZoneId: _timeZoneId
                    )
                ).TotalMilliseconds;
        }
        catch (InvalidOperationException e)
        {
            Logger.LogWarning(
                "Encountered exception {ExceptionMessage},"
                    + " when searching for the time of the latest change in the table {TableName}",
                e.Message,
                TableName
            );
            return null;
        }
    }

    /// <summary>
    /// Gets a datetime object from the date time field in a row of the table (represented as json)
    /// </summary>
    /// <param name="row"> The row to get the datetime from </param>
    /// <returns> A datetime object with the same date as the datetime field in the given row </returns>
    /// <exception cref="InvalidOperationException"> Raises exception if it could not parse the
    /// insertion time field to datetime or could not find the insertion time field value </exception>
    protected DateTime? GetDateTimeFromDateTimeField(JsonObject? row)
    {
        if (InsertionTimeField == null)
            return null;

        if (row?[InsertionTimeField] == null)
            throw new InvalidOperationException(
                $"Could not find the insertion time field - {InsertionTimeField} with a value"
            );

        return row[InsertionTimeField]?.GetValue<DateTime>()
            ?? throw new InvalidOperationException(
                "Could not parse insertion time field to datetime"
            );
    }

    protected static DataTable GetDataTableFromRawDataChunk(IEnumerable<Data<object>> chunkData)
    {
        var dataTable = new DataTable();
        // JSON numbers are invariant, but native dates must retain the caller's format.
        var jsonNumberCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        jsonNumberCulture.DateTimeFormat = CultureInfo.CurrentCulture.DateTimeFormat;
        foreach (var itemToSend in chunkData)
        {
            // Check if given data item is `JsonObject` already, if not try to convert it to `JsonObject`
            JsonObject? json;
            if (itemToSend.Body?.GetType() == typeof(JsonObject))
                json = itemToSend.Body as JsonObject;
            else
                json =
                    itemToSend.Body == null
                        ? null
                        : JsonSerializer.SerializeToNode(itemToSend.Body)?.AsObject();

            if (json == null)
                throw new ArgumentException("Can't send null json to sql table");
            var row = dataTable.NewRow();
            foreach (var property in json)
            {
                if (
                    !ReferenceEquals(dataTable.Locale, jsonNumberCulture)
                    && property.Value is JsonValue scalar
                    && scalar.TryGetValue<JsonElement>(out var element)
                    && element.ValueKind == JsonValueKind.Number
                )
                    dataTable.Locale = jsonNumberCulture;
                var propertyValue = NormalizeSqlValue(property.Value);

                // Add column metadata to columns
                if (!dataTable.Columns.Contains(property.Key))
                    dataTable.Columns.Add(
                        propertyValue != null
                            ? new DataColumn(property.Key, propertyValue.GetType())
                            : new DataColumn(property.Key, typeof(object))
                    );
                // If column has default type and add it again with correct type
                else if (
                    dataTable.Columns[property.Key]?.DataType == typeof(object)
                    && propertyValue != null
                )
                {
                    dataTable.Columns.Remove(property.Key);
                    dataTable.Columns.Add(new DataColumn(property.Key, propertyValue.GetType()));
                }

                // String columns call ToString() without honoring DataTable.Locale.
                var column = dataTable.Columns[property.Key]!;
                row[column] =
                    column.DataType == typeof(string)
                    && propertyValue is IConvertible convertible
                    && convertible.GetTypeCode() is >= TypeCode.SByte and <= TypeCode.Decimal
                        ? convertible.ToString(dataTable.Locale)
                        : propertyValue ?? DBNull.Value;
            }

            dataTable.Rows.Add(row);
        }

        return dataTable;
    }

    /// <summary>
    /// Parse string by data type to suit Sql query
    /// </summary>
    /// <param name="value">Value to parse</param>
    /// <returns>Parsed value</returns>
    private object? GetParsedSqlParameter(object? value, string columnName, IDbCommand command)
    {
        string? sqlType = null;
        var hasType = _columnTypes?.TryGetValue(columnName, out sqlType) == true;
        if (!hasType && !_parameterizeRows)
            return GetParsedSqlParameter(value);

        if (hasType && string.IsNullOrWhiteSpace(sqlType))
            throw new ArgumentException(
                $"The SQL type configured for column '{columnName}' cannot be empty."
            );

        if (value == null || value == DBNull.Value)
            return "NULL";

        // Explicit types bypass date/UDT inference. Bind native data instead of producing
        // string literals so binary and temporal values keep their provider representation.
        var parameterName = $"p{command.Parameters.Count}";
        var parameter = CreateSqlParameter(command, parameterName, value);
        command.Parameters.Add(parameter);
        return GetSqlParameterExpression(parameter, sqlType);
    }

    private object? GetParsedSqlParameter(object? value)
    {
        const string udtRegexPattern = @"^\b\w+\b\((.*)\)";
        if (value == null || value == DBNull.Value)
            return "NULL";
        if (DateTime.TryParse(value.ToString(), out var time))
            return GetTimeFieldSqlFormat(time);
        if (Regex.IsMatch(value.ToString()!, udtRegexPattern))
            return value;
        return $"'{value}'";
    }

    /// <summary>
    /// Parses the datetime value to suit sql query
    /// </summary>
    /// <param name="time"> Generated datetime value to send </param>
    /// <returns> The datetime as string to suit sql query </returns>
    protected abstract string GetTimeFieldSqlFormat(DateTime time);
}
