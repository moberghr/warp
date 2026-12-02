namespace Warp.Core.Services;

/// <summary>
/// Sums <see cref="JobStatSample"/>s and expands each distinct group into its counter keys once. Built per
/// completion flush: the jobs of one flush are nearly always a handful of types and handlers, so the groups
/// are few and found by a linear scan, without hashing the long type names.
/// </summary>
internal sealed class JobStatTally
{
    private readonly List<Group> _groups = [];

    public void Add(in JobStatSample sample)
    {
        for (var i = 0; i < _groups.Count; i++)
        {
            var group = _groups[i];
            if (group.Sample.SameGroupAs(sample))
            {
                group.Count++;
                group.DurationSum += sample.DurationMs ?? 0;

                return;
            }
        }

        _groups.Add(new Group(sample) { Count = 1, DurationSum = sample.DurationMs ?? 0 });
    }

    public void ExpandInto(Action<string, long> add)
    {
        foreach (var group in _groups)
        {
            JobStatsKeys.Expand(group.Sample, group.Count, group.DurationSum, add);
        }
    }

    private sealed class Group(JobStatSample sample)
    {
        public JobStatSample Sample { get; } = sample;

        public long Count { get; set; }

        public long DurationSum { get; set; }
    }
}
