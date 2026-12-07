using System.Globalization;
using System.Text;

namespace Warp.BridgeBench;

/// <summary>Median and spread (min–max) of each configuration's runs.</summary>
public static class Summary
{
    public static string Render(IReadOnlyList<RunResult> results)
    {
        var text = new StringBuilder();
        text.AppendLine("| Configuration | DB | Runs | Staged/s steady | Staged/s wall | Executed/s steady | Executed/s wall | Cmds/msg | Commits/msg | Save ms/batch | Cmds/save | Receive ms/call | Msgs/receive | Gap ms/batch | Ack ms/call | Send ms/call | CPU ms/msg | Load |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        var groups = results
            .GroupBy(x => (x.Key, x.Db))
            .OrderBy(x => x.Key.Key, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Db, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var runs = group.ToList();
            var receive = runs.ConvertAll(x => x.BrokerAtStaged);
            var send = runs.ConvertAll(x => x.BrokerTimes);
            text.AppendLine(string.Join(
                " | ",
                "| " + group.Key.Key,
                group.Key.Db,
                runs.Count.ToString(CultureInfo.InvariantCulture),
                Cell(runs.Select(x => x.StagedSteady), "0"),
                Cell(runs.Select(x => x.StagedRate), "0"),
                Cell(runs.Select(x => x.ExecutedSteady), "0"),
                Cell(runs.Select(x => x.ExecutedRate), "0"),
                Cell(runs.Select(x => (double?)(x.Mode == "receive" ? x.StagedCommandsPerMessage : x.CommandsPerMessage)), "0.00"),
                Cell(runs.Select(x => (double?)(x.Mode == "receive" ? x.StagedCommitsPerMessage : x.CommitsPerMessage)), "0.00"),
                Cell(runs.Select(x => x.ListenerSaveMs), "0.0"),
                Cell(runs.Select(x => x.ListenerSaveCommands), "0.0"),
                Cell(receive.Select(x => x.Receives > 0 ? x.ReceiveMs / x.Receives : (double?)null), "0.0"),
                Cell(receive.Select(x => x.Receives > 0 ? x.Received / (double)x.Receives : (double?)null), "0.0"),
                Cell(receive.Select(x => x.Gaps > 0 ? x.GapMs / x.Gaps : (double?)null), "0.0"),
                Cell(receive.Select(x => x.Acknowledges > 0 ? x.AcknowledgeMs / x.Acknowledges : (double?)null), "0.0"),
                Cell(send.Select(x => x.Sends > 0 ? x.SendMs / x.Sends : (double?)null), "0.0"),
                Cell(runs.Select(x => (double?)(x.Mode == "receive" ? x.StagedCpuMsPerMessage : x.CpuMsPerMessage)), "0.00"),
                Cell(runs.Select(x => (double?)x.LoadAverage), "0.0")) + " |");
        }

        return text.ToString();
    }

    // "median (min–max)", or a dash when no run has the value.
    private static string Cell(IEnumerable<double?> values, string format)
    {
        var present = values
            .Where(x => x is not null)
            .Select(x => x!.Value)
            .Order()
            .ToList();
        if (present.Count == 0)
        {
            return "–";
        }

        var median = present.Count % 2 == 1 ? present[present.Count / 2] : (present[(present.Count / 2) - 1] + present[present.Count / 2]) / 2;
        if (present.Count == 1)
        {
            return median.ToString(format, CultureInfo.InvariantCulture);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{median.ToString(format, CultureInfo.InvariantCulture)} ({present[0].ToString(format, CultureInfo.InvariantCulture)}–{present[^1].ToString(format, CultureInfo.InvariantCulture)})");
    }
}
