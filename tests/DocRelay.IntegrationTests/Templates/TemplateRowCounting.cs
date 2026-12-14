using System.Collections;
using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocRelay.IntegrationTests.Templates;

/// <summary>Bytes and rows a conditioned load actually read, counted per async flow (the probe's store decorator opens it).</summary>
internal sealed class RowTally
{
    private static readonly AsyncLocal<RowTally?> Current = new();

    public long Bytes;
    public int Rows;

    public static RowTally? Active => Current.Value;

    public static RowTally Begin() => Current.Value = new RowTally();

    public static void End() => Current.Value = null;
}

/// <summary>
/// Test-only (design §21.7 "materialization probe"): wraps the data reader of every Templates statement executed while a
/// <see cref="RowTally"/> is open and counts the UTF-8 bytes of every text value read and every row, at the reader.
/// </summary>
internal sealed class RowCountingInterceptor : DbCommandInterceptor
{
    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result) =>
        RowTally.Active is { } tally ? new CountingReader(result, tally) : result;

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(RowTally.Active is { } tally ? new CountingReader(result, tally) : result);

    private sealed class CountingReader(DbDataReader inner, RowTally tally) : DbDataReader
    {
        private long Count(string? value)
        {
            if (value is not null)
            {
                Interlocked.Add(ref tally.Bytes, Encoding.UTF8.GetByteCount(value));
            }

            return 0;
        }

        private T Seen<T>(T value)
        {
            if (value is string text)
            {
                Count(text);
            }

            return value;
        }

        public override bool Read()
        {
            var more = inner.Read();
            if (more)
            {
                Interlocked.Increment(ref tally.Rows);
            }

            return more;
        }

        public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            var more = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (more)
            {
                Interlocked.Increment(ref tally.Rows);
            }

            return more;
        }

        public override string GetString(int ordinal) => Seen(inner.GetString(ordinal));

        public override object GetValue(int ordinal) => Seen(inner.GetValue(ordinal));

        public override T GetFieldValue<T>(int ordinal) => Seen(inner.GetFieldValue<T>(ordinal));

        public override async Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
            Seen(await inner.GetFieldValueAsync<T>(ordinal, cancellationToken).ConfigureAwait(false));

        public override int GetValues(object[] values)
        {
            var n = inner.GetValues(values);
            for (var i = 0; i < n; i++)
            {
                Seen(values[i]);
            }

            return n;
        }

        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => GetValue(GetOrdinal(name));

        public override int Depth => inner.Depth;

        public override int FieldCount => inner.FieldCount;

        public override bool HasRows => inner.HasRows;

        public override bool IsClosed => inner.IsClosed;

        public override int RecordsAffected => inner.RecordsAffected;

        public override int VisibleFieldCount => inner.VisibleFieldCount;

        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override char GetChar(int ordinal) => inner.GetChar(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            throw new NotSupportedException("the probe counts whole text values only"); // fail closed rather than miscount

        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);

        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);

        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);

        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);

        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);

        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);

        public override string GetName(int ordinal) => inner.GetName(ordinal);

        public override int GetOrdinal(string name) => inner.GetOrdinal(name);

        public override Type GetProviderSpecificFieldType(int ordinal) => inner.GetProviderSpecificFieldType(ordinal);

        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => inner.IsDBNullAsync(ordinal, cancellationToken);

        public override bool NextResult() => inner.NextResult();

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);

        public override IEnumerator GetEnumerator() => ((IEnumerable)inner).GetEnumerator();

        public override System.Data.DataTable? GetSchemaTable() => inner.GetSchemaTable();

        public override void Close() => inner.Close();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
