using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace SorayaGit.Data;

/// <summary>
/// Creates and upgrades the schema on SQL Server. The EF migrations in this project are
/// SQLite-specific, so on SQL Server the schema is derived from the model instead: at every
/// startup the missing tables, columns and indexes are added. Purely additive and idempotent:
/// nothing is ever dropped, renamed or retyped.
/// </summary>
public static class SqlServerSchema
{
    public static void EnsureUpToDate(AppDbContext db, Action<string> log)
    {
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!creator.Exists())
        {
            creator.Create();
            log("==> SQL Server: database created");
        }

        var model = db.GetService<IDesignTimeModel>().Model;
        var relationalModel = model.GetRelationalModel();
        var operations = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, relationalModel);

        var tables = ReadNames(db, "SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID()");
        var columns = ReadNames(db, @"SELECT t.name + '|' + c.name FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id WHERE t.schema_id = SCHEMA_ID()");
        var indexes = ReadNames(db, @"SELECT t.name + '|' + i.name FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id WHERE t.schema_id = SCHEMA_ID() AND i.name IS NOT NULL");

        var pending = new List<MigrationOperation>();
        foreach (var operation in operations)
        {
            switch (operation)
            {
                case CreateTableOperation table when !tables.Contains(table.Name):
                    pending.Add(table);
                    break;

                case CreateTableOperation table:
                    foreach (var column in table.Columns.Where(c => !columns.Contains($"{table.Name}|{c.Name}")))
                    {
                        // Existing rows need a value for a new NOT NULL column.
                        if (!column.IsNullable && column.DefaultValue == null && column.DefaultValueSql == null)
                            column.DefaultValue = InitialValue(relationalModel, table.Name, column);
                        pending.Add(column);
                    }
                    break;

                case CreateIndexOperation index when !indexes.Contains($"{index.Table}|{index.Name}"):
                    pending.Add(index);
                    break;

                case AddForeignKeyOperation foreignKey when !tables.Contains(foreignKey.Table):
                    pending.Add(foreignKey);
                    break;
            }
        }

        if (pending.Count == 0) return;

        var connection = db.GetService<IRelationalConnection>();
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(pending, model))
            command.ExecuteNonQuery(connection);

        log($"==> SQL Server: schema updated ({pending.Count} change(s))");
    }

    /// <summary>The value the entity class itself starts with (e.g. 8443, "none", "[]").</summary>
    private static object? InitialValue(IRelationalModel model, string tableName, AddColumnOperation column)
    {
        object? value = null;
        var property = model.FindTable(tableName, null)?.FindColumn(column.Name)?.PropertyMappings.FirstOrDefault()?.Property;
        if (property?.PropertyInfo != null
            && property.DeclaringType.ClrType.GetConstructor(Type.EmptyTypes) != null)
        {
            value = property.PropertyInfo.GetValue(Activator.CreateInstance(property.DeclaringType.ClrType));
            var converter = property.GetTypeMapping().Converter;
            if (converter != null && value != null) value = converter.ConvertToProvider(value);
        }

        if (value != null) return value;
        if (column.ClrType == typeof(string)) return string.Empty;
        if (column.ClrType == typeof(byte[])) return Array.Empty<byte>();
        return column.ClrType.IsValueType ? Activator.CreateInstance(column.ClrType) : null;
    }

    private static HashSet<string> ReadNames(AppDbContext db, string sql)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        db.Database.OpenConnection();
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read()) names.Add(reader.GetString(0));
        }
        finally
        {
            db.Database.CloseConnection();
        }
        return names;
    }
}
