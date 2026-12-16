using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Warp.Tests.Helpers;

/// <summary>The pages a query reads on PostgreSQL or SQL Server, for tests that pin what a query's cost follows.</summary>
internal static partial class QueryPages
{
    public static async Task<(long Pages, string Detail)> MeasureAsync(DbContext context, IQueryable query, CancellationToken ct)
    {
        await context.Database.OpenConnectionAsync(ct);
        await using var command = query.CreateDbCommand();

        if (context.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            // Shared blocks on the root node include every child node's.
            command.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + command.CommandText;
            var json = (string)(await command.ExecuteScalarAsync(ct))!;
            using var document = JsonDocument.Parse(json);
            var plan = document.RootElement[0].GetProperty("Plan");

            return (plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64(), json);
        }

        // SQL Server reports logical reads per table as informational messages once the reader is done.
        var connection = (SqlConnection)context.Database.GetDbConnection();
        long logicalReads = 0;
        var messages = new System.Text.StringBuilder();
        void OnMessage(object sender, SqlInfoMessageEventArgs e)
        {
            messages.AppendLine(e.Message);
            foreach (Match match in LogicalReads().Matches(e.Message))
            {
                logicalReads += long.Parse(match.Groups["reads"].Value, CultureInfo.InvariantCulture);
            }
        }

        connection.InfoMessage += OnMessage;
        try
        {
            // In the same batch as the query: the setting then applies to the statement whichever way
            // the provider sends it (parameterised commands go through sp_executesql).
            command.CommandText = "SET STATISTICS IO ON; " + command.CommandText;
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                {
                    // Drain: the statistics message follows the result set.
                }
            }
            while (await reader.NextResultAsync(ct));
        }
        finally
        {
            connection.InfoMessage -= OnMessage;
        }

        // No message at all means the measurement is broken, not that the query read nothing.
        messages.Length.ShouldBeGreaterThan(0, "SQL Server sent no STATISTICS IO message");

        return (logicalReads, messages.ToString());
    }

    [GeneratedRegex(@"logical reads (?<reads>\d+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LogicalReads();
}
