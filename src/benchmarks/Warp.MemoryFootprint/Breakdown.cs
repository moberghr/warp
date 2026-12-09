using System.Globalization;
using System.Runtime.InteropServices;

namespace Warp.MemoryFootprint;

/// <summary>
/// Linux-only attribution of the process's resident memory, from /proc/self/smaps, glibc's allocator and the
/// container's cgroup. Classification of each mapping:
/// <list type="bullet">
/// <item><c>img_dll</c> / <c>img_so</c>: mapped assembly images and native libraries (file-backed).</item>
/// <item><c>jit_doublemap</c>: the runtime's W^X double mapping (<c>/memfd:doublemapper</c>): JIT code, stubs
/// and loader heaps. Mapped twice (RW and RX views), so its RSS counts a page twice; PSS counts it once.</item>
/// <item><c>gc_range</c>: anonymous mappings inside a contiguous anonymous span of at least 1 GB (the GC's
/// region reservation; only the committed, touched pages count).</item>
/// <item><c>stack_thread</c>: an rw anonymous mapping right after a small no-access guard (glibc thread stacks).</item>
/// <item><c>malloc_brk</c>: <c>[heap]</c>. Arenas other than the main one are anonymous and land in
/// <c>anon_other</c>; <see cref="Malloc"/> gives the allocator's own totals.</item>
/// <item><c>anon_other</c>: every other anonymous mapping (malloc arenas, runtime bookkeeping, GC card tables).</item>
/// </list>
/// </summary>
public static class Breakdown
{
    private const long GcSpanThreshold = 1L << 30;

    public static Dictionary<string, object?> Smaps()
    {
        var mappings = Parse();
        var categories = new Dictionary<string, long[]>(StringComparer.Ordinal); // rss kB, pss kB, count
        var images = new Dictionary<string, long>(StringComparer.Ordinal);

        var gcSpan = new HashSet<int>();
        var start = 0;
        for (var i = 1; i <= mappings.Count; i++)
        {
            var contiguous = i < mappings.Count
                && mappings[i].Path.Length == 0
                && mappings[i - 1].Path.Length == 0
                && mappings[i].Start == mappings[i - 1].End;
            if (contiguous)
            {
                continue;
            }

            var span = mappings[i - 1].End - mappings[start].Start;
            if (mappings[start].Path.Length == 0 && span >= GcSpanThreshold)
            {
                for (var j = start; j < i; j++)
                {
                    gcSpan.Add(j);
                }
            }

            start = i;
        }

        for (var i = 0; i < mappings.Count; i++)
        {
            var m = mappings[i];
            var category = Classify(mappings, i, gcSpan);
            if (!categories.TryGetValue(category, out var totals))
            {
                totals = new long[3];
                categories[category] = totals;
            }

            totals[0] += m.RssKb;
            totals[1] += m.PssKb;
            totals[2]++;
            if (category is "img_dll" or "img_so")
            {
                images[Path.GetFileName(m.Path)] = images.GetValueOrDefault(Path.GetFileName(m.Path)) + m.RssKb;
            }
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["categories"] = categories.ToDictionary(x => x.Key, x => new { rssKb = x.Value[0], pssKb = x.Value[1], mappings = x.Value[2] }, StringComparer.Ordinal),
            ["dllCount"] = images.Keys.Count(x => x.EndsWith(".dll", StringComparison.Ordinal)),
            ["images"] = images,
        };
    }

    public static Dictionary<string, long> Malloc()
    {
        if (!OperatingSystem.IsLinux())
        {
            return [];
        }

        var info = MallInfo2Native();

        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["arenaBytes"] = (long)info.Arena, // main-arena + other arenas' heap bytes obtained from the OS (not mmapped chunks)
            ["mmapBytes"] = (long)info.Hblkhd, // large chunks served by mmap
            ["inUseBytes"] = (long)info.Uordblks,
            ["freeBytes"] = (long)info.Fordblks, // held by the allocator, free
            ["topReleasable"] = (long)info.Keepcost,
        };
    }

    public static int Trim() => OperatingSystem.IsLinux() ? MallocTrimNative(0) : -1;

    public static Dictionary<string, long> CgroupStat()
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        const string path = "/sys/fs/cgroup/memory.stat";
        if (!File.Exists(path))
        {
            return result;
        }

        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split(' ');
            if (parts.Length == 2 && parts[0] is "anon" or "file" or "shmem" or "kernel_stack" or "sock" or "slab" or "pagetables" or "file_mapped")
            {
                result[parts[0]] = long.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }

        return result;
    }

    private static string Classify(List<Mapping> mappings, int i, HashSet<int> gcSpan)
    {
        var m = mappings[i];
        if (m.Path.EndsWith(".dll", StringComparison.Ordinal))
        {
            return "img_dll";
        }

        if (m.Path.Contains(".so", StringComparison.Ordinal))
        {
            return "img_so";
        }

        if (m.Path.StartsWith("/memfd:doublemapper", StringComparison.Ordinal))
        {
            return "jit_doublemap";
        }

        if (m.Path.Length > 0)
        {
            return m.Path switch
            {
                "[heap]" => "malloc_brk",
                "[stack]" => "stack_main",
                _ => m.Path.StartsWith('/') ? "file_other" : "kernel",
            };
        }

        if (gcSpan.Contains(i))
        {
            return "gc_range";
        }

        var previous = i > 0 ? mappings[i - 1] : null;
        var isStack = previous is not null
            && previous.Path.Length == 0
            && previous.End == m.Start
            && previous.Perms.StartsWith("---", StringComparison.Ordinal)
            && previous.End - previous.Start <= 64 * 1024
            && m.Perms.StartsWith("rw", StringComparison.Ordinal)
            && m.End - m.Start <= 16L * 1024 * 1024;

        return isStack ? "stack_thread" : "anon_other";
    }

    private static List<Mapping> Parse()
    {
        var result = new List<Mapping>();
        if (!OperatingSystem.IsLinux())
        {
            return result;
        }

        Mapping? current = null;
        foreach (var line in File.ReadLines("/proc/self/smaps"))
        {
            if (line.Length > 0 && char.IsAsciiHexDigit(line[0]) && IsHeader(line))
            {
                var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
                var range = parts[0].Split('-');
                current = new Mapping(
                    long.Parse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    long.Parse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    parts[1],
                    parts.Length > 5 ? parts[5].Trim() : string.Empty);
                result.Add(current);
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (line.StartsWith("Rss:", StringComparison.Ordinal))
            {
                current.RssKb = ParseKb(line);
            }
            else if (line.StartsWith("Pss:", StringComparison.Ordinal))
            {
                current.PssKb = ParseKb(line);
            }
        }

        return result;
    }

    private static bool IsHeader(string line)
    {
        // "7f..-7f.. rw-p 00000000 00:00 0   [path]": the first token is a hex range, the second a perms string.
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0 || line.Length < space + 5)
        {
            return false;
        }

        var perms = line.AsSpan(space + 1, 4);

        return line.AsSpan(0, space).Contains('-') && (perms[0] is 'r' or '-') && (perms[3] is 'p' or 's');
    }

    private static long ParseKb(string line) =>
        long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern MallInfo2 MallInfo2Native();

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrimNative(nuint pad);

    [StructLayout(LayoutKind.Sequential)]
    private struct MallInfo2
    {
        public nuint Arena;
        public nuint Ordblks;
        public nuint Smblks;
        public nuint Hblks;
        public nuint Hblkhd;
        public nuint Usmblks;
        public nuint Fsmblks;
        public nuint Uordblks;
        public nuint Fordblks;
        public nuint Keepcost;
    }

    private sealed class Mapping(long start, long end, string perms, string path)
    {
        public long Start { get; } = start;

        public long End { get; } = end;

        public string Perms { get; } = perms;

        public string Path { get; } = path;

        public long RssKb { get; set; }

        public long PssKb { get; set; }
    }
}
