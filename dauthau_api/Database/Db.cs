using Npgsql;
using NpgsqlTypes;

namespace DauThau;

internal static class Db
{
    internal static NpgsqlCommand Sql(this NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return command;
    }

    internal static NpgsqlParameter AddJson(this NpgsqlCommand command, object value)
        => command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = Json.Write(value) });

    internal static async Task<int> Exec(this NpgsqlConnection connection, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = connection.Sql(sql, values);
        return await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<List<T>> Read<T>(this NpgsqlConnection connection, string sql,
        Func<NpgsqlDataReader, T> map, CancellationToken ct, params object[] values)
    {
        await using var command = connection.Sql(sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<T>();
        while (await reader.ReadAsync(ct)) items.Add(map(reader));
        return items;
    }

    internal static async Task<T?> Scalar<T>(this NpgsqlConnection connection, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = connection.Sql(sql, values);
        var result = await command.ExecuteScalarAsync(ct);
        return result is T value ? value : default;
    }

    internal static string? OptionalString(this NpgsqlDataReader reader, int column)
        => reader.IsDBNull(column) ? null : reader.GetString(column);
}

