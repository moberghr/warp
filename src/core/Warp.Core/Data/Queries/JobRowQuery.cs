using System.Data.Common;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Warp.Core.Entities;

namespace Warp.Core.Data.Queries;

/// <summary>
/// Runs a provider's raw SQL that returns whole <see cref="Job"/> rows, and reads them, without EF Core's
/// query pipeline. For the job claim (rule 6.9), which runs once per claim on every server.
/// <para>
/// <c>FromSqlRaw(...).ToListAsync()</c> spends most of its own time before and after the statement: hashing
/// the query for the compiled-query cache, rebuilding the command from the parameter values and building the
/// row shaper. A worker profile put that at about 40% of the claim's CPU. This sends the same command, built
/// the way <c>ExecuteSqlRaw</c> builds one (same SQL text, the same <c>@p0</c>... parameter names and type
/// mappings), through EF's relational command, so interceptors and diagnostics see it as before, and reads
/// the rows with setters compiled once per model from the table's column mappings, value converters included.
/// </para>
/// <para>
/// A context that tracks queries gets the rows attached, as a tracking query would have returned them.
/// </para>
/// </summary>
public static class JobRowQuery
{
    private static readonly ConditionalWeakTable<IModel, Materializer> Materializers = [];

    /// <summary>
    /// Executes <paramref name="sql"/> (with <c>{0}</c>-style placeholders, as for <c>FromSqlRaw</c>) and
    /// returns its rows as jobs.
    /// </summary>
    /// <param name="context">The context whose connection and transaction the command runs on.</param>
    /// <param name="sql">The provider's statement; it must return complete job rows.</param>
    /// <param name="parameters">The placeholder values, in order.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The rows, in the order the statement returned them.</returns>
    public static Task<List<Job>> ExecuteAsync(DbContext context, string sql, object[] parameters, CancellationToken ct) =>
        context.Database.CreateExecutionStrategy().ExecuteAsync(
            (Context: context, Sql: sql, Parameters: parameters),
            static (_, state, token) => ReadAsync(state.Context, state.Sql, state.Parameters, token),
            null,
            ct);

    private static async Task<List<Job>> ReadAsync(DbContext context, string sql, object[] parameters, CancellationToken ct)
    {
        var command = context.GetService<IRawSqlCommandBuilder>().Build(sql, parameters, context.Model);
        var parameterObject = new RelationalCommandParameterObject(
            context.GetService<IRelationalConnection>(),
            command.ParameterValues,
            null,
            context,
            context.GetService<IRelationalCommandDiagnosticsLogger>(),
            CommandSource.FromSqlQuery);

        var materializer = Materializers.GetValue(context.Model, static x => new Materializer(x));
        var jobs = new List<Job>();
        await using (var reader = await command.RelationalCommand.ExecuteReaderAsync(parameterObject, ct))
        {
            var ordinals = materializer.Ordinals(reader.DbDataReader);
            while (await reader.ReadAsync(ct))
            {
                jobs.Add(materializer.Read(reader.DbDataReader, ordinals));
            }
        }

        if (context.ChangeTracker.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll)
        {
            foreach (var job in jobs)
            {
                context.Attach(job);
            }
        }

        return jobs;
    }

    private sealed class Materializer
    {
        private static readonly MethodInfo GetFieldValueMethod = typeof(DbDataReader).GetMethod(nameof(DbDataReader.GetFieldValue))!;
        private static readonly MethodInfo IsDbNullMethod = typeof(DbDataReader).GetMethod(nameof(DbDataReader.IsDBNull))!;

        private readonly string[] _columns;
        private readonly Action<DbDataReader, int, Job>[] _setters;

        public Materializer(IModel model)
        {
            var entity = model.FindEntityType(typeof(Job))
                ?? throw new InvalidOperationException("The Job entity is not in this context's model.");
            var mappings = entity.GetTableMappings().First().ColumnMappings
                .Where(x => x.Property.PropertyInfo is not null)
                .ToArray();

            _columns = [.. mappings.Select(x => x.Column.Name)];
            _setters = [.. mappings.Select(x => Setter(x.Property, x.TypeMapping))];
        }

        public int[] Ordinals(DbDataReader reader) => [.. _columns.Select(reader.GetOrdinal)];

        public Job Read(DbDataReader reader, int[] ordinals)
        {
            var job = new Job();
            for (var i = 0; i < _setters.Length; i++)
            {
                _setters[i](reader, ordinals[i], job);
            }

            return job;
        }

        // job.Property = reader.IsDBNull(o) ? default : convert(reader.GetFieldValue<TProvider>(o)), the read
        // EF's own shaper does for the column.
        private static Action<DbDataReader, int, Job> Setter(IProperty property, RelationalTypeMapping mapping)
        {
            var reader = Expression.Parameter(typeof(DbDataReader), "reader");
            var ordinal = Expression.Parameter(typeof(int), "ordinal");
            var job = Expression.Parameter(typeof(Job), "job");

            var converter = mapping.Converter;
            var providerType = converter?.ProviderClrType ?? mapping.ClrType;
            providerType = Nullable.GetUnderlyingType(providerType) ?? providerType;

            Expression value = Expression.Call(reader, GetFieldValueMethod.MakeGenericMethod(providerType), ordinal);
            if (converter is not null)
            {
                var fromProvider = converter.ConvertFromProviderExpression;
                value = Expression.Invoke(fromProvider, Expression.Convert(value, fromProvider.Parameters[0].Type));
            }

            var target = Expression.Property(job, property.PropertyInfo!);
            var body = Expression.Assign(
                target,
                Expression.Condition(
                    Expression.Call(reader, IsDbNullMethod, ordinal),
                    Expression.Default(target.Type),
                    Expression.Convert(value, target.Type)));

            return Expression.Lambda<Action<DbDataReader, int, Job>>(body, reader, ordinal, job).Compile();
        }
    }
}
